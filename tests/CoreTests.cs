using System;
using System.Diagnostics;
using PixCakeMemExport;

internal static class CoreTests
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

    // A smooth, textured test frame that models a finished photographic preview.
    private static byte[] BuildPhoto(int w, int h)
    {
        byte[] rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int noise = ((x * 37 + y * 101) % 17) - 8;
                double value = 110.0 + 40.0 * Math.Sin((x + y) * 0.012) + 25.0 * Math.Sin(x * 0.03) + 20.0 * Math.Sin(y * 0.05) + noise;
                int o = (y * w + x) * 3;
                rgb[o] = Clamp(value); rgb[o + 1] = Clamp(value + 6.0); rgb[o + 2] = Clamp(value - 4.0);
            }
        }
        return rgb;
    }

    private static void FillRow(byte[] rgb, int w, int y, int r, int g, int b)
    {
        int o = y * w * 3;
        for (int x = 0; x < w; x++) { rgb[o + x * 3] = (byte)r; rgb[o + x * 3 + 1] = (byte)g; rgb[o + x * 3 + 2] = (byte)b; }
    }

    private static int Main()
    {
        // Preview-size inference follows PixCake's longest-side cap of 3000.
        OriginalImage sizeProbe = new OriginalImage();
        sizeProbe.Width = 6000; sizeProbe.Height = 4000;
        PreviewSize s1 = sizeProbe.InferPreviewSize();
        Check(s1.Width == 3000 && s1.Height == 2000, "preview 6000x4000 -> 3000x2000");
        sizeProbe.Width = 4000; sizeProbe.Height = 6000;
        PreviewSize s2 = sizeProbe.InferPreviewSize();
        Check(s2.Width == 2000 && s2.Height == 3000, "preview 4000x6000 -> 2000x3000");
        sizeProbe.Width = 3984; sizeProbe.Height = 6000;
        PreviewSize s3 = sizeProbe.InferPreviewSize();
        Check(s3.Width == 1992 && s3.Height == 3000, "preview 3984x6000 -> 1992x3000");

        // The native preview hook locator must work from bytes, not a fixed RVA,
        // and must still find Blend after a previous helper changed 0x55 to 0xC3.
        byte[] blendSignature = new byte[]
        {
            0x55, 0x41, 0x57, 0x41, 0x56, 0x41, 0x54, 0x56, 0x57, 0x53,
            0x48, 0x81, 0xEC, 0x90, 0x01, 0x00, 0x00, 0x48, 0x8D, 0xAC,
            0x24, 0x80, 0x00, 0x00, 0x00, 0x0F, 0x29, 0xBD
        };
        byte[] signatureProbe = new byte[80];
        Array.Copy(blendSignature, 0, signatureProbe, 11, blendSignature.Length);
        Check(RuntimeWatermarkHook.IsBlendSignature(signatureProbe, 11), "native Blend signature matches original entry");
        signatureProbe[11] = 0xC3;
        Check(RuntimeWatermarkHook.IsBlendSignature(signatureProbe, 11), "native Blend locator accepts an already-hooked entry");
        signatureProbe[11] = 0x90;
        Check(!RuntimeWatermarkHook.IsBlendSignature(signatureProbe, 11), "native Blend locator rejects an unexpected entry byte");

        // ---- OS process snapshot fallback (used when Process.GetProcessesByName is empty) ----
        Process snapshotSelf = Process.GetCurrentProcess();
        int[] snapshotIds = MemorySession.GetProcessIdsFromSnapshot(snapshotSelf.ProcessName + ".exe");
        Check(Array.IndexOf(snapshotIds, snapshotSelf.Id) >= 0, "Toolhelp process snapshot finds the current process");
        Check(Array.IndexOf(MemorySession.GetProcessIdsFromSnapshotMatching(snapshotSelf.ProcessName), snapshotSelf.Id) >= 0, "Toolhelp substring snapshot finds the current process");
        Check(MemorySession.IsPixcakeProcessName("pixcake.exe")
            && MemorySession.IsPixcakeProcessName("pickcake.exe")
            && !MemorySession.IsPixcakeProcessName("PixCakeMemExport.exe")
            && !MemorySession.IsPixcakeProcessName("PixCakeMemExport.Api.exe")
            && !MemorySession.IsPixcakeProcessName("pixcake-mcp.exe")
            && !MemorySession.IsPixcakeProcessName("pix-worker.exe")
            && !MemorySession.IsPixcakeProcessName("notepad.exe"),
            "process matcher excludes this exporter and unrelated processes");

        // ---- whole-frame integrity (torn / compositor / readback junk) ----
        int fw = 640, fh = 480;
        byte[] cleanPhoto = BuildPhoto(fw, fh);
        Check(!ImageScanner.IsTornFrame(cleanPhoto, fw, fh), "finished textured photo passes frame integrity");

        byte[] flatBackground = BuildPhoto(fw, fh);
        for (int fy = fh / 2; fy < fh; fy++)
        {
            int shade = 108 + (int)((fy - fh / 2) * 0.05);
            FillRow(flatBackground, fw, fy, shade, shade, shade);
        }
        Check(!ImageScanner.IsTornFrame(flatBackground, fw, fh), "finished image with a flat, repeated sky band is accepted");

        byte[] studioBackground = BuildPhoto(fw, fh);
        for (int sy = 24; sy < fh; sy++) FillRow(studioBackground, fw, sy, 112, 112, 112);
        Check(!ImageScanner.IsTornFrame(studioBackground, fw, fh), "photo with a large uniform studio background is accepted");

        byte[] crispGraphic = new byte[fw * fh * 3];
        for (int gy = 0; gy < fh; gy++)
        {
            int bandBase = ((gy / 8) % 2 == 0) ? 100 : 118;
            for (int gx = 0; gx < fw; gx++)
            {
                double gv = bandBase + 20.0 * Math.Sin(gx * 0.11) + ((gx * 13 + gy * 7) % 7) - 3;
                int go = (gy * fw + gx) * 3;
                crispGraphic[go] = Clamp(gv); crispGraphic[go + 1] = Clamp(gv); crispGraphic[go + 2] = Clamp(gv + 8.0);
            }
        }
        Check(!ImageScanner.IsTornFrame(crispGraphic, fw, fh), "crisp horizontal edges without flat bands are not rejected");

        byte[] blackBands = BuildPhoto(fw, fh);
        for (int by = 150; by < 260; by++) FillRow(blackBands, fw, by, 0, 0, 0);
        Check(ImageScanner.IsTornFrame(blackBands, fw, fh), "black unfinished bands are rejected");

        byte[] colourBands = new byte[fw * fh * 3];
        for (int cy = 0; cy < fh; cy++)
        {
            int delta = cy % 2;
            if (cy < 90) FillRow(colourBands, fw, cy, 150 + delta, 150 + delta, 150 + delta);
            else if (cy < 180) FillRow(colourBands, fw, cy, 60 + delta, 210 + delta, 180 + delta);
            else if (cy < 270) FillRow(colourBands, fw, cy, 180 + delta, 90 + delta, 180 + delta);
            else if (cy < 360)
            {
                for (int cx = 0; cx < fw; cx++)
                {
                    double cv = 150.0 + 30.0 * Math.Sin(cx * 0.1) + (cx * 3 + cy * 5) % 5 - 2;
                    int co = (cy * fw + cx) * 3;
                    colourBands[co] = Clamp(cv); colourBands[co + 1] = Clamp(cv); colourBands[co + 2] = Clamp(cv);
                }
            }
            else FillRow(colourBands, fw, cy, 150 + delta, 150 + delta, 150 + delta);
        }
        Check(ImageScanner.IsTornFrame(colourBands, fw, fh), "equal-luminance grey/green/magenta bands are rejected");

        byte[] motionBands = new byte[fw * fh * 3];
        for (int my = 0; my < fh; my++)
        {
            int shift = ((my / 5) % 2 == 0) ? 0 : 25;
            for (int mx = 0; mx < fw; mx++)
            {
                double mv = 100.0 + shift + 30.0 * Math.Sin(mx * 0.1) + ((mx * 7 + my * 13) % 5) - 2;
                int mo = (my * fw + mx) * 3;
                motionBands[mo] = Clamp(mv); motionBands[mo + 1] = Clamp(mv); motionBands[mo + 2] = Clamp(mv);
            }
        }
        Check(ImageScanner.IsTornFrame(motionBands, fw, fh), "repeated medium motion/screen bands are rejected");

        byte[] repeatedRows = new byte[fw * fh * 3];
        for (int ry = 0; ry < 380; ry++)
        {
            int pair = ry / 2;
            for (int rx = 0; rx < fw; rx++)
            {
                double rv = 100.0 + 30.0 * Math.Sin(rx * 0.2 + pair * 0.002) + ((rx * 3 + pair * 5) % 3) - 1;
                int ro = (ry * fw + rx) * 3;
                repeatedRows[ro] = Clamp(rv); repeatedRows[ro + 1] = Clamp(rv); repeatedRows[ro + 2] = Clamp(rv);
            }
        }
        for (int ry = 380; ry < fh; ry++) FillRow(repeatedRows, fw, ry, 130, 130, 130);
        Check(!ImageScanner.IsTornFrame(repeatedRows, fw, fh), "repeated rows alone (without solid-band switches) are not rejected");

        byte[] allZero = new byte[fw * fh * 3];
        Check(ImageScanner.IsTornFrame(allZero, fw, fh), "all-zero unfinished frame is rejected");

        byte[] repeatedSingleRow = new byte[fw * fh * 3];
        for (int sy = 0; sy < fh; sy++)
            for (int sx = 0; sx < fw; sx++)
            {
                double sv = 100.0 + 30.0 * Math.Sin(sx * 0.2);
                int so = (sy * fw + sx) * 3;
                repeatedSingleRow[so] = Clamp(sv); repeatedSingleRow[so + 1] = Clamp(sv); repeatedSingleRow[so + 2] = Clamp(sv);
            }
        Check(ImageScanner.IsTornFrame(repeatedSingleRow, fw, fh), "single repeated row across the whole frame is rejected");
        Console.WriteLine(failures == 0 ? "ALL CORE TESTS PASSED" : failures.ToString() + " CORE TEST(S) FAILED");
        return failures == 0 ? 0 : 1;
    }
}
