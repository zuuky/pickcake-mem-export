using System;
using System.Collections.Generic;
using PixCakeMemExport;

internal static class RegressionTests
{
    private static int failures;

    private static void Check(bool condition, string name)
    {
        if (condition) Console.WriteLine("PASS " + name);
        else { failures++; Console.WriteLine("FAIL " + name); }
    }

    private static byte Clamp(double value)
    {
        if (value < 0) return 0;
        if (value > 255) return 255;
        return (byte)Math.Floor(value + 0.5);
    }

    private static byte[] MakePhoto(int width, int height, int seed)
    {
        byte[] rgb = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int noise = ((x * 37 + y * 101 + seed * 13) % 17) - 8;
                double value = 110.0 + 40.0 * Math.Sin((x + y) * 0.012 + seed * 0.2)
                    + 25.0 * Math.Sin(x * 0.03 + seed) + 20.0 * Math.Sin(y * 0.05 + seed) + noise;
                int o = (y * width + x) * 3;
                rgb[o] = Clamp(value); rgb[o + 1] = Clamp(value + 6.0); rgb[o + 2] = Clamp(value - 4.0);
            }
        }
        return rgb;
    }

    private static CandidateHit Hit(byte[] rgb, ulong address, double error)
    {
        CandidateHit hit = new CandidateHit();
        hit.Address = address;
        hit.Format = "RGB24";
        hit.Rgb = rgb;
        hit.Hash = PixelMath.Sha256Hex(rgb);
        hit.OriginalError = error;
        return hit;
    }

    private static int Main()
    {
        // Native Blend signature locator: original and already-hooked entry bytes are both accepted.
        byte[] blendSignature = new byte[]
        {
            0x55, 0x41, 0x57, 0x41, 0x56, 0x41, 0x54, 0x56, 0x57, 0x53,
            0x48, 0x81, 0xEC, 0x90, 0x01, 0x00, 0x00, 0x48, 0x8D, 0xAC,
            0x24, 0x80, 0x00, 0x00, 0x00, 0x0F, 0x29, 0xBD
        };
        byte[] probe = new byte[64];
        Array.Copy(blendSignature, 0, probe, 9, blendSignature.Length);
        Check(RuntimeWatermarkHook.IsBlendSignature(probe, 9), "Blend signature accepts the original 0x55 entry");
        probe[9] = 0xC3;
        Check(RuntimeWatermarkHook.IsBlendSignature(probe, 9), "Blend signature accepts the injected 0xC3 entry");
        probe[9] = 0x90;
        Check(!RuntimeWatermarkHook.IsBlendSignature(probe, 9), "Blend signature rejects an unexpected entry byte");
        probe[9] = 0xC3; probe[10] = 0;
        Check(!RuntimeWatermarkHook.IsBlendSignature(probe, 9), "Blend signature rejects a mismatched body");

        // Only the main PixCake executables should be accepted; helper processes must not be.
        Check(MemorySession.IsPixcakeProcessName("pixcake.exe") && MemorySession.IsPixcakeProcessName("pickcake.exe"),
            "main PixCake executable names are accepted");
        Check(MemorySession.IsPixcakeProcessName("C:\\Program Files\\pickcake\\pixcake_2\\pixcake.exe"),
            "full path to pixcake.exe is accepted");
        Check(!MemorySession.IsPixcakeProcessName("pixcake-mcp.exe"),
            "pixcake-mcp helper is not treated as the main process");
        Check(!MemorySession.IsPixcakeProcessName("pix-worker.exe"),
            "pix-worker is not treated as the main process");
        Check(!MemorySession.IsPixcakeProcessName("PixCakeMemExport.exe"),
            "this exporter is not treated as PixCake");

        // HOOK feedback must be cleared when the live process/HOOK state changes, but not during a scan session.
        HookFeedbackTracker tracker = new HookFeedbackTracker();
        bool clearMessage, clearError;
        tracker.ObserveStatus("status-A", false, "initial", "", out clearMessage, out clearError);
        tracker.TrackActionFeedback("injected", "");
        tracker.ObserveStatus("status-A", false, "injected", "", out clearMessage, out clearError);
        Check(!clearMessage, "hook feedback stays while the live status is unchanged");
        tracker.ObserveStatus("status-B", false, "injected", "", out clearMessage, out clearError);
        Check(clearMessage, "stale hook message is cleared after the live status changes");
        tracker.TrackActionFeedback("message", "error");
        tracker.ObserveStatus("status-C", true, "message", "error", out clearMessage, out clearError);
        Check(!clearMessage && !clearError, "scan-session UI is not overwritten by hook feedback clearing");
        tracker.ObserveStatus("status-D", false, "message", "error", out clearMessage, out clearError);
        Check(clearMessage && clearError, "stale hook message and error are cleared without a session");

        // Frame integrity acceptance and rejection on newly generated patterns.
        int width = 128, height = 96;
        byte[] photo = MakePhoto(width, height, 1);
        Check(!ImageScanner.IsTornFrame(photo, width, height), "finished textured preview passes frame integrity");
        Check(ImageScanner.IsTornFrame(new byte[width * height * 3], width, height), "all-zero unfinished frame is rejected");

        // Selection: newest complete frame by buffer address, not by the largest signature error.
        byte[] originalRgb = MakePhoto(width, height, 1);
        byte[] olderEdit = MakePhoto(width, height, 2);
        byte[] newerEdit = MakePhoto(width, height, 3);
        Check(!ImageScanner.IsTornFrame(olderEdit, width, height) && !ImageScanner.IsTornFrame(newerEdit, width, height),
            "synthetic edit frames pass frame integrity");
        List<CandidateHit> hits = new List<CandidateHit>();
        hits.Add(Hit(originalRgb, 0x100000, 0.0));
        hits.Add(Hit(olderEdit, 0x200000, 12.0));
        hits.Add(Hit(newerEdit, 0x300000, 5.0));
        ScanOutcome selected = ImageScanner.Analyze(hits, width, height);
        Check(selected.Edited && selected.Image != null, "scanner returns a complete edit candidate");
        Check(selected.Image != null && selected.Image.Addresses.Length > 0 && selected.Image.Addresses[0] == "0x300000",
            "scanner chooses the highest buffer address rather than the highest error");

        List<CandidateHit> originalOnly = new List<CandidateHit>();
        originalOnly.Add(Hit(originalRgb, 0x100000, 0.0));
        ScanOutcome only = ImageScanner.Analyze(originalOnly, width, height);
        Check(!only.Edited && only.Image != null, "original-only cache is not published as an edited image");

        Console.WriteLine(failures == 0 ? "ALL REGRESSION TESTS PASSED" : failures.ToString() + " REGRESSION TEST(S) FAILED");
        return failures == 0 ? 0 : 1;
    }
}
