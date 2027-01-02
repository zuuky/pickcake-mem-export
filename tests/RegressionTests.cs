using System;
using System.Collections.Generic;
using System.Drawing;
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
        byte[] probe = new byte[128];
        Array.Copy(blendSignature, 0, probe, 9, blendSignature.Length);
        Check(RuntimeWatermarkHook.IsBlendSignature(probe, 9), "Blend signature accepts the original 0x55 entry");
        probe[9] = 0xC3;
        Check(RuntimeWatermarkHook.IsBlendSignature(probe, 9), "Blend signature accepts the injected 0xC3 entry");
        probe[9] = 0x90;
        Check(!RuntimeWatermarkHook.IsBlendSignature(probe, 9), "Blend signature rejects an unexpected entry byte");
        probe[9] = 0xC3; probe[10] = 0;
        Check(!RuntimeWatermarkHook.IsBlendSignature(probe, 9), "Blend signature rejects a mismatched body");

        // The second preview watermark entry has a longer, unique signature.
        byte[] customizeSignature = new byte[]
        {
            0x55, 0x41, 0x57, 0x41, 0x56, 0x41, 0x54, 0x56, 0x57, 0x53,
            0x48, 0x81, 0xEC, 0x60, 0x01, 0x00, 0x00, 0x48, 0x8D, 0xAC,
            0x24, 0x80, 0x00, 0x00, 0x00, 0x0F, 0x29, 0xB5, 0xD0, 0x00,
            0x00, 0x00, 0x48, 0xC7, 0x85, 0xC8, 0x00, 0x00, 0x00, 0xFE,
            0xFF, 0xFF, 0xFF, 0x4C, 0x89, 0x8D
        };
        Array.Clear(probe, 0, probe.Length);
        Array.Copy(customizeSignature, 0, probe, 11, customizeSignature.Length);
        Check(RuntimeWatermarkHook.IsCustomizeBlendSignature(probe, 11),
            "customize-watermark signature accepts the original 0x55 entry");
        probe[11] = 0xC3;
        Check(RuntimeWatermarkHook.IsCustomizeBlendSignature(probe, 11),
            "customize-watermark signature accepts the injected 0xC3 entry");
        probe[11] = 0x90;
        Check(!RuntimeWatermarkHook.IsCustomizeBlendSignature(probe, 11),
            "customize-watermark signature rejects an unexpected entry byte");
        probe[11] = 0xC3; probe[12] = 0;
        Check(!RuntimeWatermarkHook.IsCustomizeBlendSignature(probe, 11),
            "customize-watermark signature rejects a mismatched body");

        // The third entry is the preview grid/Logo renderer used by PixCake 10.0.5.
        byte[] previewGridSignature = new byte[]
        {
            0x55, 0x41, 0x57, 0x41, 0x56, 0x41, 0x55, 0x41, 0x54, 0x56,
            0x57, 0x53, 0x48, 0x81, 0xEC, 0xE8, 0x01, 0x00, 0x00, 0x48,
            0x8D, 0xAC, 0x24, 0x80, 0x00, 0x00, 0x00, 0x0F, 0x29, 0xBD,
            0x50, 0x01, 0x00, 0x00, 0x0F, 0x29, 0xB5, 0x40, 0x01, 0x00,
            0x00, 0x48, 0xC7, 0x85, 0x38, 0x01, 0x00, 0x00, 0xFE, 0xFF,
            0xFF, 0xFF, 0x48, 0x89, 0xD7, 0x48, 0x89, 0xCE, 0x48, 0x8B,
            0x01, 0x48, 0x8D, 0x95
        };
        Array.Clear(probe, 0, probe.Length);
        Check(previewGridSignature.Length == 64, "preview-grid signature keeps the verified 64-byte entry length");
        Array.Copy(previewGridSignature, 0, probe, 17, previewGridSignature.Length);
        Check(RuntimeWatermarkHook.IsPreviewGridSignature(probe, 17),
            "preview-grid signature accepts the original 0x55 entry");
        probe[17] = 0xC3;
        Check(RuntimeWatermarkHook.IsPreviewGridSignature(probe, 17),
            "preview-grid signature accepts the injected 0xC3 entry");
        probe[17] = 0x90;
        Check(!RuntimeWatermarkHook.IsPreviewGridSignature(probe, 17),
            "preview-grid signature rejects an unexpected entry byte");
        probe[17] = 0xC3; probe[18] = 0;
        Check(!RuntimeWatermarkHook.IsPreviewGridSignature(probe, 17),
            "preview-grid signature rejects a mismatched body");
        Check(RuntimeWatermarkHook.TargetCount == 3, "all three watermark entries are registered for one process");

        HookProcessStatus partialHook = new HookProcessStatus();
        partialHook.State = "partial";
        partialHook.Targets.Add(new HookTargetStatus { State = "hooked" });
        partialHook.Targets.Add(new HookTargetStatus { State = "original" });
        partialHook.Targets.Add(new HookTargetStatus { State = "original" });
        Check(!partialHook.Hooked && partialHook.AnyHooked && partialHook.HookedTargetCount == 1
            && partialHook.TargetCount == 3, "a partially hooked process still requires automatic cleanup");

        // Only the main PixCake executables should be accepted; helper processes must not be.
        Check(MemorySession.IsPixcakeProcessName("pixcake.exe") && MemorySession.IsPixcakeProcessName("PIXCAKE.EXE"),
            "only the exact pixcake.exe process name is accepted");
        Check(!MemorySession.IsPixcakeProcessName("pickcake.exe"), "pickcake.exe is not treated as PixCake");
        Check(MemorySession.IsPixcakeProcessName("C:\\Program Files\\pickcake\\pixcake_2\\pixcake.exe"),
            "full path to pixcake.exe is accepted");
        Check(!MemorySession.IsPixcakeProcessName("pixcake-mcp.exe"),
            "pixcake-mcp helper is not treated as the main process");
        Check(!MemorySession.IsPixcakeProcessName("pix-worker.exe"),
            "pix-worker is not treated as the main process");
        Check(!MemorySession.IsPixcakeProcessName("PixCakeMemExport.exe"),
            "this exporter is not treated as PixCake");

        // Auto-injection is one-shot per process lifetime, including reused PIDs.
        AutoHookPolicy autoPolicy = new AutoHookPolicy();
        Check(autoPolicy.TryClaim(10, 123, false), "a new original process requests automatic injection");
        Check(!autoPolicy.TryClaim(10, 123, false), "the same process lifetime is not injected repeatedly");
        Check(autoPolicy.TryClaim(11, 123, false), "a new PID requests automatic injection");
        Check(autoPolicy.TryClaim(10, 124, false), "a reused PID with a new start time is a new lifetime");
        AutoHookPolicy alreadyHooked = new AutoHookPolicy();
        Check(!alreadyHooked.TryClaim(12, 456, true), "an already fully hooked process needs no automatic injection");
        Check(!alreadyHooked.TryClaim(12, 456, false), "a manually unloaded, already handled process is not auto-reinjected");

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

        // Selection: newest complete frame by buffer address, not simply by the lowest error.
        byte[] originalRgb = MakePhoto(width, height, 1);
        byte[] olderEdit = MakePhoto(width, height, 2);
        byte[] newerEdit = MakePhoto(width, height, 3);
        Check(!ImageScanner.IsTornFrame(olderEdit, width, height) && !ImageScanner.IsTornFrame(newerEdit, width, height),
            "synthetic edit frames pass frame integrity");
        List<CandidateHit> hits = new List<CandidateHit>();
        hits.Add(Hit(originalRgb, 0x100000, 0.0));
        hits.Add(Hit(olderEdit, 0x200000, 3.0));
        hits.Add(Hit(newerEdit, 0x300000, 5.0));
        ScanOutcome selected = ImageScanner.Analyze(hits, width, height);
        Check(selected.Edited && selected.Image != null, "scanner returns a complete edit candidate");
        Check(selected.Image != null && selected.Image.Addresses.Length > 0 && selected.Image.Addresses[0] == "0x300000",
            "scanner keeps the newest state instead of blindly choosing the lowest error");
        Check(selected.Candidates != null && selected.Candidates.Count == 2,
            "scanner exposes every complete edited frame as a selectable candidate");
        Check(selected.Candidates[0].Sha256 == selected.Image.Sha256 && selected.Candidates[1].Sha256 == PixelMath.Sha256Hex(olderEdit),
            "the default candidate is first and older complete edits remain selectable");

        // A sparse brightening overlay is a watermark copy of a clean frame, not a newer edit.
        byte[] cleanEdit = MakePhoto(width, height, 4);
        byte[] watermarkedEdit = (byte[])cleanEdit.Clone();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if ((x + y) % 16 != 0) continue;
                int p = (y * width + x) * 3;
                watermarkedEdit[p] = Clamp(watermarkedEdit[p] + 20);
                watermarkedEdit[p + 1] = Clamp(watermarkedEdit[p + 1] + 20);
                watermarkedEdit[p + 2] = Clamp(watermarkedEdit[p + 2] + 20);
            }
        }
        Check(!ImageScanner.IsTornFrame(cleanEdit, width, height) && !ImageScanner.IsTornFrame(watermarkedEdit, width, height),
            "clean and watermarked edit twins pass frame integrity");
        List<CandidateHit> twinHits = new List<CandidateHit>();
        twinHits.Add(Hit(originalRgb, 0x100000, 0.0));
        twinHits.Add(Hit(watermarkedEdit, 0x500000, 5.0));
        twinHits.Add(Hit(cleanEdit, 0x400000, 4.0));
        ScanOutcome twinSelected = ImageScanner.Analyze(twinHits, width, height);
        Check(twinSelected.Image != null && twinSelected.Image.Addresses[0] == "0x400000"
            && twinSelected.Image.Sha256 == PixelMath.Sha256Hex(cleanEdit),
            "scanner prefers the clean twin over a higher-address watermark copy");
        Check(twinSelected.Candidates != null && twinSelected.Candidates.Count == 2
            && twinSelected.Candidates[0].Sha256 == PixelMath.Sha256Hex(cleanEdit),
            "the clean default remains first while the other complete frame stays selectable");

        // A real newer edit can also look like a sparse overlay relative to an older
        // clean state. Only the newest preview may substitute its clean twin; a subtle
        // newer edit must survive even though its original error is higher.
        byte[] cleanStateA = MakePhoto(width, height, 7);
        byte[] cleanStateB = (byte[])cleanStateA.Clone();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if ((x + y) % 16 != 8) continue;
                int p = (y * width + x) * 3;
                cleanStateB[p] = Clamp(cleanStateB[p] + 20);
                cleanStateB[p + 1] = Clamp(cleanStateB[p + 1] + 20);
                cleanStateB[p + 2] = Clamp(cleanStateB[p + 2] + 20);
            }
        }
        byte[] stateBPreview = (byte[])cleanStateB.Clone();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if ((x + y) % 16 != 0) continue;
                int p = (y * width + x) * 3;
                stateBPreview[p] = Clamp(stateBPreview[p] + 20);
                stateBPreview[p + 1] = Clamp(stateBPreview[p + 1] + 20);
                stateBPreview[p + 2] = Clamp(stateBPreview[p + 2] + 20);
            }
        }
        List<CandidateHit> stateHits = new List<CandidateHit>();
        stateHits.Add(Hit(originalRgb, 0x100000, 0.0));
        stateHits.Add(Hit(cleanStateA, 0x400000, 4.0));
        stateHits.Add(Hit(cleanStateB, 0x500000, 5.0));
        stateHits.Add(Hit(stateBPreview, 0x600000, 5.5));
        ScanOutcome stateSelected = ImageScanner.Analyze(stateHits, width, height);
        Check(stateSelected.Image != null && stateSelected.Image.Sha256 == PixelMath.Sha256Hex(cleanStateB),
            "scanner keeps the clean frame of the newest edit state");
        Check(stateSelected.Candidates != null && stateSelected.Candidates.Count == 3,
            "all distinct complete edit states are listed for manual confirmation");

        // A higher-address RGBA buffer with a worse match is a compositor intermediate, not the result.
        byte[] rgbaAtlas = MakePhoto(width, height, 6);
        CandidateHit rgbaHit = Hit(rgbaAtlas, 0x600000, 8.0);
        rgbaHit.Format = "RGBA32";
        List<CandidateHit> formatHits = new List<CandidateHit>();
        formatHits.Add(Hit(originalRgb, 0x100000, 0.0));
        formatHits.Add(Hit(cleanEdit, 0x400000, 4.0));
        formatHits.Add(rgbaHit);
        ScanOutcome formatSelected = ImageScanner.Analyze(formatHits, width, height);
        Check(formatSelected.Image != null && formatSelected.Image.Format == "RGB24"
            && formatSelected.Image.Addresses[0] == "0x400000",
            "scanner avoids a higher-address intermediate pixel format");
        Check(formatSelected.Candidates != null && formatSelected.Candidates.Count == 2,
            "alternative pixel-format frames remain selectable without changing the default");

        // Multiple buffers can contain near-identical copies of the same rendered effect.
        // They should collapse, while a real localized edit above the delta threshold stays.
        byte[] duplicateBase = MakePhoto(width, height, 9);
        byte[] nearCopy = (byte[])duplicateBase.Clone();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if ((x + y) % 10 != 0) continue;
                int p = (y * width + x) * 3;
                nearCopy[p] = Clamp(nearCopy[p] + 5);
                nearCopy[p + 1] = Clamp(nearCopy[p + 1] + 5);
                nearCopy[p + 2] = Clamp(nearCopy[p + 2] + 5);
            }
        }
        List<CandidateHit> nearHits = new List<CandidateHit>();
        nearHits.Add(Hit(originalRgb, 0x100000, 0.0));
        nearHits.Add(Hit(duplicateBase, 0x400000, 4.0));
        nearHits.Add(Hit(nearCopy, 0x500000, 4.1));
        ScanOutcome nearSelected = ImageScanner.Analyze(nearHits, width, height);
        Check(nearSelected.Candidates != null && nearSelected.Candidates.Count == 1,
            "near-identical rendering copies collapse into one candidate");

        byte[] localizedEdit = (byte[])duplicateBase.Clone();
        for (int y = 10; y < 15; y++)
        {
            for (int x = 10; x < 15; x++)
            {
                int p = (y * width + x) * 3;
                localizedEdit[p] = Clamp(localizedEdit[p] + 30);
                localizedEdit[p + 1] = Clamp(localizedEdit[p + 1] + 30);
                localizedEdit[p + 2] = Clamp(localizedEdit[p + 2] + 30);
            }
        }
        List<CandidateHit> localizedHits = new List<CandidateHit>();
        localizedHits.Add(Hit(originalRgb, 0x100000, 0.0));
        localizedHits.Add(Hit(duplicateBase, 0x400000, 4.0));
        localizedHits.Add(Hit(localizedEdit, 0x500000, 4.1));
        ScanOutcome localizedSelected = ImageScanner.Analyze(localizedHits, width, height);
        Check(localizedSelected.Candidates != null && localizedSelected.Candidates.Count == 1
            && localizedSelected.Candidates[0].Sha256 == PixelMath.Sha256Hex(localizedEdit),
            "a newer localized edit is never merged away and stays as the candidate representative");

        // Live view matching: the candidate that reproduces what PixCake is currently
        // displaying must outrank a stale edit state after the same resampling pipeline.
        int liveWidth = 360, liveHeight = 480;
        byte[] liveBase = MakePhoto(liveWidth, liveHeight, 5);
        byte[] liveEdited = (byte[])liveBase.Clone();
        for (int y = 0; y < liveHeight; y++)
        {
            for (int x = 0; x < liveWidth; x++)
            {
                int p = (y * liveWidth + x) * 3;
                liveEdited[p] = Clamp(liveEdited[p] * 0.86 + 18);
                liveEdited[p + 1] = Clamp(liveEdited[p + 1] * 0.92 + 10);
                liveEdited[p + 2] = Clamp(liveEdited[p + 2] * 0.94 + 8);
                if (x > 90 && x < 150 && y > 120 && y < 190)
                {
                    liveEdited[p] = Clamp(liveEdited[p] - 30);
                    liveEdited[p + 1] = Clamp(liveEdited[p + 1] + 25);
                }
            }
        }
        byte[] liveDisplay = LivePreviewMatcher.ResizeRgb24(liveEdited, liveWidth, liveHeight, 180, 240);
        double liveGray, liveEdge, liveResidual;
        double staleScore = LivePreviewMatcher.ScoreRgb24(
            LivePreviewMatcher.ResizeRgb24(liveBase, liveWidth, liveHeight, 180, 240),
            liveDisplay, 180, 240, out liveGray, out liveEdge, out liveResidual);
        double staleResidual = liveResidual;
        double editedScore = LivePreviewMatcher.ScoreRgb24(
            LivePreviewMatcher.ResizeRgb24(liveEdited, liveWidth, liveHeight, 180, 240),
            liveDisplay, 180, 240, out liveGray, out liveEdge, out liveResidual);
        Check(editedScore > staleScore + 0.02,
            "live view matcher prefers the frame shown in the current PixCake view");
        Check(liveGray > 0.98 && liveEdge > 0.9 && liveResidual < staleResidual,
            "live view match requires strong structure and color agreement");
        Check(LivePreviewMatcher.CombineScore(0.9, 0.8, 0.0) > LivePreviewMatcher.CombineScore(0.8, 0.8, 0.0),
            "live view score rewards higher structure correlation");
        Check(LivePreviewMatcher.CombineScore(0.9, 0.8, 16.0) < LivePreviewMatcher.CombineScore(0.9, 0.8, 0.0),
            "live view score penalizes color residual");

        // A detailed finished photo must not be rejected by the seam prefilter.
        // These are the measured metrics of the new image (thatch/foliage detail).
        ImageScanner.SeamStats detailedSeam = new ImageScanner.SeamStats();
        detailedSeam.Mean = 85.83; detailedSeam.Std = 64.6;
        detailedSeam.AvgGradient = 22.66; detailedSeam.MaxColumn = 47.97; detailedSeam.Prominence = 27.39;
        Check(ImageScanner.SeamWithinLimits(detailedSeam, false),
            "seam gate accepts a detailed finished photo in the strict pass");
        ImageScanner.SeamStats veryDetailed = detailedSeam; veryDetailed.AvgGradient = 40.0;
        Check(!ImageScanner.SeamWithinLimits(veryDetailed, false) && ImageScanner.SeamWithinLimits(veryDetailed, true),
            "very detailed photos still fall back to the relaxed seam pass");
        ImageScanner.SeamStats wrapBand = detailedSeam; wrapBand.AvgGradient = 5.0; wrapBand.MaxColumn = 70.0;
        Check(!ImageScanner.SeamWithinLimits(wrapBand, false) && ImageScanner.SeamWithinLimits(wrapBand, true),
            "a strong single-column seam is still filtered by the strict pass");
        ImageScanner.SeamStats noise = detailedSeam; noise.AvgGradient = 120.0;
        Check(!ImageScanner.SeamWithinLimits(noise, true), "very noisy memory windows are still rejected");

        // A legitimate dark border on the source image must not be mistaken for a seam.
        // The measured interior of the AI-color preview is clean (max column 22.27).
        Check(ImageScanner.SeamEdgeMargin(2267) >= 4
            && 2264 > 2267 - 2 - ImageScanner.SeamEdgeMargin(2267),
            "seam column search ignores the outer image border");
        ImageScanner.SeamStats borderedSeam = new ImageScanner.SeamStats();
        borderedSeam.Mean = 206.82; borderedSeam.Std = 42.59;
        borderedSeam.AvgGradient = 3.25; borderedSeam.MaxColumn = 22.27; borderedSeam.Prominence = 20.29;
        Check(ImageScanner.SeamWithinLimits(borderedSeam, false),
            "a finished image with a dark outer border passes the seam gate on its interior");

        // Brightness fallback locates the photo when the gradient component merges
        // with window UI, as happened with the detailed new image.
        int capW = 900, capH = 600;
        byte[] capture = new byte[capW * capH * 3];
        for (int i = 0; i < capture.Length; i++) capture[i] = 9;
        byte[] photoPixels = MakePhoto(300, 400, 11);
        for (int y = 0; y < 400; y++)
            Buffer.BlockCopy(photoPixels, y * 300 * 3, capture, ((80 + y) * capW + 250) * 3, 300 * 3);
        Rectangle foundPhoto;
        bool found = LivePreviewMatcher.TryFindPhotoByBrightness(capture, capW, capH, 0.75, out foundPhoto);
        Check(found && Math.Abs(foundPhoto.X - 250) <= 2 && Math.Abs(foundPhoto.Y - 80) <= 2
            && Math.Abs(foundPhoto.Width - 300) <= 2 && Math.Abs(foundPhoto.Height - 400) <= 2,
            "brightness fallback recovers the displayed photo rectangle");

        // Zooming out moves the displayed photo below the canvas middle. Detection
        // must locate it by its own bright run, not by assuming a central row.
        int lowerW = 900, lowerH = 1000;
        byte[] lowerCapture = new byte[lowerW * lowerH * 3];
        for (int i = 0; i < lowerCapture.Length; i++) lowerCapture[i] = 9;
        byte[] lowerPhoto = MakePhoto(300, 400, 12);
        for (int y = 0; y < 400; y++)
            Buffer.BlockCopy(lowerPhoto, y * 300 * 3, lowerCapture, ((520 + y) * lowerW + 250) * 3, 300 * 3);
        Rectangle lowerFound;
        bool lowerOk = LivePreviewMatcher.TryFindPhotoByBrightness(lowerCapture, lowerW, lowerH, 0.75, out lowerFound);
        Check(lowerOk && Math.Abs(lowerFound.X - 250) <= 2 && Math.Abs(lowerFound.Y - 520) <= 2
            && Math.Abs(lowerFound.Width - 300) <= 2 && Math.Abs(lowerFound.Height - 400) <= 2,
            "brightness fallback locates a zoomed-out photo below the vertical middle");

        // A zoomed-in photo is clipped by the canvas. The visible region must be
        // compared against the matching top/bottom or left/right candidate crop.
        List<Rectangle> zoomHypotheses = LivePreviewMatcher.BuildCropHypotheses(new Rectangle(0, 0, 976, 740), 2267, 3000);
        Check(zoomHypotheses.Count == 2 && zoomHypotheses[0].Width == 2267
            && Math.Abs(zoomHypotheses[0].Height - 1719) <= 1 && zoomHypotheses[0].Y == 0
            && zoomHypotheses[1].Y + zoomHypotheses[1].Height == 3000,
            "zoomed display produces top and bottom candidate crop hypotheses");
        List<Rectangle> narrowHypotheses = LivePreviewMatcher.BuildCropHypotheses(new Rectangle(0, 0, 400, 600), 300, 400);
        Check(narrowHypotheses.Count == 2 && narrowHypotheses[0].Height == 400
            && Math.Abs(narrowHypotheses[0].Width - 267) <= 1 && narrowHypotheses[0].X == 0
            && narrowHypotheses[1].X + narrowHypotheses[1].Width == 300,
            "horizontally clipped display produces left and right candidate crop hypotheses");
        List<Rectangle> fullHypotheses = LivePreviewMatcher.BuildCropHypotheses(new Rectangle(0, 0, 300, 400), 300, 400);
        Check(fullHypotheses.Count == 1 && fullHypotheses[0].Width == 300 && fullHypotheses[0].Height == 400,
            "a fully visible photo uses the complete candidate");

        byte[] regionSource = MakePhoto(120, 180, 23);
        byte[] regionResize = LivePreviewMatcher.ResizeRgb24Region(regionSource, 120, 180,
            new Rectangle(0, 0, 120, 180), 60, 90);
        byte[] directResize = LivePreviewMatcher.ResizeRgb24(regionSource, 120, 180, 60, 90);
        bool sameResize = regionResize.Length == directResize.Length;
        for (int i = 0; sameResize && i < regionResize.Length; i++)
            if (regionResize[i] != directResize[i]) sameResize = false;
        Check(sameResize, "region resize matches full resize when the whole image is used");

        // A displayed view that still matches the original signature means PixCake has
        // not produced an edited preview, so unconfirmed memory windows must not be used.
        int sigW = 240, sigH = 360;
        byte[] sigImage = MakePhoto(sigW, sigH, 21);
        float[] displaySig = new float[48 * 36 * 3];
        int sigIndex = 0;
        for (int yy = 0; yy < 36; yy++)
        {
            int y = (int)(((long)yy * sigH + sigH / 2) / 36);
            if (y >= sigH) y = sigH - 1;
            for (int xx = 0; xx < 48; xx++)
            {
                int x = (int)(((long)xx * sigW + sigW / 2) / 48);
                if (x >= sigW) x = sigW - 1;
                int o = (y * sigW + x) * 3;
                displaySig[sigIndex++] = sigImage[o];
                displaySig[sigIndex++] = sigImage[o + 1];
                displaySig[sigIndex++] = sigImage[o + 2];
            }
        }
        Check(LivePreviewMatcher.DisplaySignatureError(sigImage, sigW, sigH, displaySig) < 0.01,
            "display signature comparison recognizes an unchanged original view");
        byte[] changedImage = (byte[])sigImage.Clone();
        for (int i = 0; i < changedImage.Length; i++) changedImage[i] = Clamp(changedImage[i] * 0.55 + 10);
        Check(LivePreviewMatcher.DisplaySignatureError(changedImage, sigW, sigH, displaySig) > 2.0,
            "display signature comparison flags a materially changed view");

        List<CandidateHit> originalOnly = new List<CandidateHit>();
        originalOnly.Add(Hit(originalRgb, 0x100000, 0.0));
        ScanOutcome only = ImageScanner.Analyze(originalOnly, width, height);
        Check(!only.Edited && only.Image != null, "original-only cache is not published as an edited image");
        Check(only.Candidates == null || only.Candidates.Count == 0, "original-only cache exposes no edited candidates");

        Console.WriteLine(failures == 0 ? "ALL REGRESSION TESTS PASSED" : failures.ToString() + " REGRESSION TEST(S) FAILED");
        return failures == 0 ? 0 : 1;
    }
}
