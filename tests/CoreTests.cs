using System;
using System.Diagnostics;
using System.IO;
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

    private static byte SampleAlpha(byte[] rgb, int w, int h, double x, double y)
    {
        if (x < 0 || y < 0 || x > w - 1 || y > h - 1) return 0;
        int x0 = (int)x, y0 = (int)y;
        double fx = x - x0, fy = y - y0;
        int x1 = Math.Min(w - 1, x0 + 1), y1 = Math.Min(h - 1, y0 + 1);
        double top = rgb[(y0 * w + x0) * 3] * (1 - fx) + rgb[(y0 * w + x1) * 3] * fx;
        double bottom = rgb[(y1 * w + x0) * 3] * (1 - fx) + rgb[(y1 * w + x1) * 3] * fx;
        return (byte)Math.Floor(top * (1 - fy) + bottom * fy + 0.5);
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

    private static int Main(string[] args)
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

        // The native watermarks hook locator must work from bytes, not a fixed RVA,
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

        int width = 2048, height = 256, pixels = width * height;
        byte[] A = new byte[pixels * 3];
        byte[] B = new byte[pixels * 3];
        byte[] D = new byte[pixels * 3];
        byte[] C = new byte[pixels * 3];
        bool[] mask = new bool[pixels];
        const double alpha = 0.18;
        const double tint = 200.0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int p = y * width + x;
                int o = p * 3;
                bool wm = (x % 128) < 8 && (y % 32) < 8;
                mask[p] = wm;
                for (int ch = 0; ch < 3; ch++)
                {
                    int baseValue = 30 + ((x * 150 / (width - 1) + y * 7 + ch * 37) % 151);
                    int edited = baseValue + 40;
                    A[o + ch] = (byte)baseValue;
                    B[o + ch] = (byte)edited;
                    D[o + ch] = wm ? Clamp((1.0 - alpha) * baseValue + alpha * tint) : (byte)baseValue;
                    C[o + ch] = wm ? Clamp((1.0 - alpha) * edited + alpha * tint) : (byte)edited;
                }
            }
        }

        PixelDiff diff = PixelMath.ComputeDiff(A, D, width, height);
        Console.WriteLine("  diff: fracGt2=" + diff.FracGt2.ToString("F4") + " max=" + diff.MaxDiff.ToString() + " covX=" + diff.CovX.ToString("F3") + " covY=" + diff.CovY.ToString("F3"));
        Check(WatermarkCleaner.IsWatermarkDifference(diff), "sparse full-frame watermark difference is recognised");
        WatermarkModel model = WatermarkModel.Fit(A, D);
        Check(Math.Abs(model.Slope[0] - (1.0 - alpha)) < 0.015 && Math.Abs(model.Slope[1] - (1.0 - alpha)) < 0.015 && Math.Abs(model.Slope[2] - (1.0 - alpha)) < 0.015, "per-channel alpha slope fit");

        double before = WatermarkCleaner.Correlation(C, A, D);
        byte[] cleaned = model.Invert(C, A, D);
        double after = WatermarkCleaner.Correlation(cleaned, A, D);
        Console.WriteLine("  correlation: before=" + before.ToString("F4") + " after=" + after.ToString("F4"));
        Check(Math.Abs(before) > 0.8, "watermarked edit correlates strongly before inversion");
        Check(Math.Abs(after) < 0.08, "watermark correlation disappears after inversion");

        bool outsidePreserved = true;
        int maxError = 0;
        for (int p = 0; p < pixels; p++)
        {
            int o = p * 3;
            bool inMask = false;
            for (int ch = 0; ch < 3; ch++) if (Math.Abs(D[o + ch] - A[o + ch]) >= 2) inMask = true;
            for (int ch = 0; ch < 3; ch++)
            {
                if (!inMask && cleaned[o + ch] != C[o + ch]) outsidePreserved = false;
                int error = Math.Abs(cleaned[o + ch] - B[o + ch]);
                if (inMask && error > maxError) maxError = error;
            }
        }
        Check(outsidePreserved, "edited pixels below watermark rounding are copied byte-exactly");
        Check(maxError <= 2, "watermarked edit pixels recover the ground truth within rounding (max " + maxError.ToString() + ")");

        // End-to-end D-free fallback: synthesize a watermarked edit from the embedded
        // canonical alpha layer, then let the universal remover discover its transform.
        int templateW, templateH;
        byte[] alphaRgb = PixelMath.LoadRgb24(args[0], out templateW, out templateH);
        Check(templateW == 3000 && templateH == 4500, "universal alpha template has expected size");
        int w2 = 900, h2 = 600, n2 = w2 * h2;
        byte[] clean2 = new byte[n2 * 3], edited2 = new byte[n2 * 3], watermarked2 = new byte[n2 * 3];
        double[] tint2 = new double[] { 190.80288696289062, 188.46664428710938, 186.76123046875 };
        double scale2 = 0.405, tx2 = 60.0, ty2 = -560.0;
        for (int y2 = 0; y2 < h2; y2++)
        {
            for (int x2 = 0; x2 < w2; x2++)
            {
                int p2 = y2 * w2 + x2, o2 = p2 * 3;
                double alpha2 = SampleAlpha(alphaRgb, templateW, templateH, 1.5 * (x2 - tx2) / scale2, 1.5 * (y2 - ty2) / scale2) * (0.25 / 255.0);
                for (int c2 = 0; c2 < 3; c2++)
                {
                    int baseValue2 = 112 + ((x2 * 37 + y2 * 53 + c2 * 19) % 86);
                    bool editPatch = x2 < w2 / 3 && y2 > h2 / 4 && y2 < h2 * 3 / 4;
                    int editValue2 = editPatch ? Math.Min(255, baseValue2 + 40) : baseValue2;
                    clean2[o2 + c2] = (byte)baseValue2;
                    edited2[o2 + c2] = (byte)editValue2;
                    watermarked2[o2 + c2] = Clamp((1.0 - alpha2) * editValue2 + alpha2 * tint2[c2]);
                }
            }
        }
        string universalInfo;
        byte[] universal = UniversalWatermarkFallback.TryRemove(watermarked2, clean2, w2, h2, out universalInfo);
        Check(universal != null, "universal fallback registers and removes watermark (" + universalInfo + ")");
        if (universal != null)
        {
            double sum = 0; int maxDiff = 0;
            for (int i = 0; i < universal.Length; i++) { int dv = Math.Abs(universal[i] - edited2[i]); sum += dv; if (dv > maxDiff) maxDiff = dv; }
            double mean = sum / universal.Length;
            Check(mean < 0.6 && maxDiff <= 4, "universal fallback recovers synthetic edit (mae " + mean.ToString("F3") + ", max " + maxDiff.ToString() + ")");
        }


        // Arbitrary-size path under a global color grade: raw trusted-pixel registration
        // cannot see the watermark, so TryRemove must use compensated residual registration.
        int w3 = 1200, h3 = 800, n3 = w3 * h3;
        byte[] clean3 = new byte[n3 * 3], graded3 = new byte[n3 * 3], watermarked3 = new byte[n3 * 3];
        double scale3 = 0.55, tx3 = 80.0, ty3 = -650.0;
        double[] factor3 = new double[] { 0.86, 0.96, 1.08 };
        double[] offset3 = new double[] { 18.0, 8.0, -10.0 };
        for (int y3 = 0; y3 < h3; y3++)
        {
            for (int x3 = 0; x3 < w3; x3++)
            {
                int p3 = y3 * w3 + x3, o3 = p3 * 3;
                double alpha3 = SampleAlpha(alphaRgb, templateW, templateH, 1.5 * (x3 - tx3) / scale3, 1.5 * (y3 - ty3) / scale3) * (0.25 / 255.0);
                for (int c3 = 0; c3 < 3; c3++)
                {
                    int baseValue3 = 70 + ((x3 * 29 + y3 * 41 + c3 * 13) % 90);
                    int gradedValue3 = (int)Clamp(factor3[c3] * baseValue3 + offset3[c3]);
                    clean3[o3 + c3] = (byte)baseValue3;
                    graded3[o3 + c3] = (byte)gradedValue3;
                    watermarked3[o3 + c3] = Clamp((1.0 - alpha3) * gradedValue3 + alpha3 * tint2[c3]);
                }
            }
        }
        string compensatedInfo;
        byte[] compensated = UniversalWatermarkFallback.TryRemove(watermarked3, clean3, w3, h3, out compensatedInfo);
        Check(compensated != null, "global-grade fallback registers at arbitrary size (" + compensatedInfo + ")");
        if (compensated != null)
        {
            double sum3 = 0; int maxDiff3 = 0;
            for (int i3 = 0; i3 < compensated.Length; i3++) { int d3 = Math.Abs(compensated[i3] - graded3[i3]); sum3 += d3; if (d3 > maxDiff3) maxDiff3 = d3; }
            double mean3 = sum3 / compensated.Length;
            Console.WriteLine("  compensated result: mae=" + mean3.ToString("F3") + " max=" + maxDiff3.ToString());
            Check(mean3 < 0.8 && maxDiff3 <= 6, "global-grade fallback recovers the graded edit (mae " + mean3.ToString("F3") + ", max " + maxDiff3.ToString() + ")");
        }

        string oldDirectory = WatermarkStore.TemplatesDirectory;
        string tempDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            WatermarkStore.Configure(tempDirectory);
            byte[] small = new byte[24 * 16 * 3];
            for (int i = 0; i < small.Length; i++) small[i] = (byte)(i * 17);
            bool saved = WatermarkStore.SaveIfMissing("testsource", 24, 16, small);
            byte[] loaded = WatermarkStore.Load("testsource", 24, 16);
            Check(saved, "watermark reference can be persisted");
            Check(loaded != null && loaded.Length == small.Length, "persisted watermark reference can be reloaded");
            if (loaded != null)
            {
                bool equal = true;
                for (int i = 0; i < small.Length; i++) if (small[i] != loaded[i]) { equal = false; break; }
                Check(equal, "persisted watermark reference round-trips RGB pixels");
            }
        }
        finally
        {
            WatermarkStore.Configure(oldDirectory);
            try { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true); } catch { }
        }

        // ---- standalone blind removal of the newer warm-white grid watermark ----
        int gridW, gridH;
        byte[] gridRgb = PixelMath.LoadRgb24(args[1], out gridW, out gridH);
        Check(gridW == 3000 && gridH == 4500, "warm grid alpha template has expected size");
        int blindW = 1023, blindH = 1522;
        byte[] blindClean = new byte[blindW * blindH * 3];
        byte[] blindMarked = new byte[blindW * blindH * 3];
        double[] gridTint = new double[] { 243.38380432128906, 231.62486267089844, 215.93228149414062 };
        double gridScale = blindW / 2000.0;
        for (int yb = 0; yb < blindH; yb++)
        {
            for (int xb = 0; xb < blindW; xb++)
            {
                int pb = yb * blindW + xb, ob = pb * 3;
                double alphaB = SampleAlpha(gridRgb, gridW, gridH, 1.5 * xb / gridScale, 1.5 * yb / gridScale) * (0.5 / 255.0);
                double background = 104.0 + 20.0 * Math.Sin((xb + yb) * 0.009) + 11.0 * Math.Sin(xb * 0.023)
                    + 9.0 * Math.Sin(yb * 0.037) + (((xb * 31 + yb * 17) % 9) - 4);
                for (int cb = 0; cb < 3; cb++)
                {
                    byte baseByte = Clamp(background + cb * 6.0);
                    blindClean[ob + cb] = baseByte;
                    blindMarked[ob + cb] = Clamp((1.0 - alphaB) * baseByte + alphaB * gridTint[cb]);
                }
            }
        }
        bool blindRemoved;
        string blindInfo;
        byte[] blindResult = UniversalWatermarkFallback.TryRemoveBlind(blindMarked, blindW, blindH, out blindRemoved, out blindInfo);
        Check(blindRemoved && blindResult != null && blindInfo.IndexOf("grid", StringComparison.Ordinal) >= 0,
            "warm grid style is detected by blind removal (" + blindInfo + ")");
        if (blindRemoved && blindResult != null)
        {
            double beforeSum = 0.0, afterSum = 0.0;
            for (int ib = 0; ib < blindResult.Length; ib++)
            {
                beforeSum += Math.Abs(blindMarked[ib] - blindClean[ib]);
                afterSum += Math.Abs(blindResult[ib] - blindClean[ib]);
            }
            double beforeMean = beforeSum / blindResult.Length, afterMean = afterSum / blindResult.Length;
            Console.WriteLine("  blind grid result: mae " + beforeMean.ToString("F3") + " -> " + afterMean.ToString("F3"));
            Check(afterMean < beforeMean * 0.60 && afterMean < 0.8,
                "blind grid removal substantially reduces watermark error (mae " + beforeMean.ToString("F3") + " -> " + afterMean.ToString("F3") + ")");
        }

        // ---- OS process snapshot fallback (used when Process.GetProcessesByName is empty) ----
        Process snapshotSelf = Process.GetCurrentProcess();
        int[] snapshotIds = MemorySession.GetProcessIdsFromSnapshot(snapshotSelf.ProcessName + ".exe");
        Check(Array.IndexOf(snapshotIds, snapshotSelf.Id) >= 0, "Toolhelp process snapshot finds the current process");
        Check(Array.IndexOf(MemorySession.GetProcessIdsFromSnapshotMatching(snapshotSelf.ProcessName), snapshotSelf.Id) >= 0, "Toolhelp substring snapshot finds the current process");
        Check(MemorySession.IsPixcakeProcessName("pixcake.exe")
            && MemorySession.IsPixcakeProcessName("pickcake.exe")
            && !MemorySession.IsPixcakeProcessName("PixCakeMemExport.exe")
            && !MemorySession.IsPixcakeProcessName("PixCakeMemExport.Api.exe")
            && !MemorySession.IsPixcakeProcessName("PixCakeRuntimeHook.exe")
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
