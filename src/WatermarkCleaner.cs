using System;
using System.IO;

namespace PixCakeMemExport
{
    /// <summary>Per-channel inverse of PixCake's translucent preview watermark.</summary>
    public sealed class WatermarkModel
    {
        public readonly double[] Slope = new double[] { 1.0, 1.0, 1.0 };

        /// <summary>A = clean original, D = watermarked original. Estimate (1 - alpha) per channel.</summary>
        public static WatermarkModel Fit(byte[] cleanOriginal, byte[] watermarkedOriginal)
        {
            if (cleanOriginal == null || watermarkedOriginal == null || cleanOriginal.Length != watermarkedOriginal.Length)
                throw new ArgumentException("水印参照尺寸不一致。");
            WatermarkModel model = new WatermarkModel();
            for (int ch = 0; ch < 3; ch++)
            {
                double sx = 0, sy = 0, sxx = 0, sxy = 0;
                long n = 0;
                for (int i = ch; i < cleanOriginal.Length; i += 3)
                {
                    int a = cleanOriginal[i], d = watermarkedOriginal[i];
                    if (Math.Abs(d - a) < 3) continue;
                    sx += a; sy += d; sxx += (double)a * a; sxy += (double)d * a; n++;
                }
                double denominator = n * sxx - sx * sx;
                double m = n > 1000 && denominator > 0 ? (n * sxy - sx * sy) / denominator : 1.0;
                if (double.IsNaN(m) || m < 0.5 || m > 1.05) m = 1.0;
                model.Slope[ch] = m;
            }
            return model;
        }

        /// <summary>
        /// C = watermarked edit. For pixels touched by the watermark: B = A + (C - D) / (1 - alpha).
        /// Pixels where D and A agree within rounding are copied from C unchanged. A global
        /// division would wrongly boost every edited pixel outside the watermark.
        /// </summary>
        public byte[] Invert(byte[] watermarkedEdit, byte[] cleanOriginal, byte[] watermarkedOriginal)
        {
            if (watermarkedEdit == null || cleanOriginal == null || watermarkedOriginal == null)
                throw new ArgumentException("水印输入为空。");
            if (watermarkedEdit.Length != cleanOriginal.Length || watermarkedEdit.Length != watermarkedOriginal.Length)
                throw new ArgumentException("水印输入尺寸不一致。");
            byte[] result = (byte[])watermarkedEdit.Clone();
            int length = watermarkedEdit.Length;
            for (int i = 0; i < length; i += 3)
            {
                int strength = 0;
                for (int ch = 0; ch < 3; ch++)
                {
                    int diff = Math.Abs(watermarkedOriginal[i + ch] - cleanOriginal[i + ch]);
                    if (diff > strength) strength = diff;
                }
                if (strength < 2) continue; // watermark is below byte rounding here
                for (int ch = 0; ch < 3; ch++)
                {
                    double value = cleanOriginal[i + ch]
                        + (watermarkedEdit[i + ch] - watermarkedOriginal[i + ch]) / Slope[ch];
                    if (value < 0.0) value = 0.0;
                    else if (value > 255.0) value = 255.0;
                    result[i + ch] = (byte)(int)Math.Floor(value + 0.5);
                }
            }
            return result;
        }
    }

    public static class WatermarkCleaner
    {
        public static bool IsWatermarkDifference(PixelDiff d)
        {
            return d != null && d.HasAny && d.MaxDiff > 0 && d.MaxDiff <= 96
                && d.FracGt2 >= 0.001 && d.FracGt2 <= 0.05
                && d.CovX >= 0.85 && d.CovY >= 0.85;
        }

        /// <summary>
        /// Pearson correlation between (candidate - clean original) and (D - A).
        /// Only watermark-strength pixels participate, so ordinary photo edits do not
        /// look like a watermark. A successful inverse makes this correlation vanish.
        /// </summary>
        public static double Correlation(byte[] candidate, byte[] cleanOriginal, byte[] watermarkedOriginal)
        {
            long n = 0;
            double sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0;
            for (int i = 0; i < candidate.Length; i++)
            {
                int w = watermarkedOriginal[i] - cleanOriginal[i];
                if (Math.Abs(w) < 2) continue;
                int d = candidate[i] - cleanOriginal[i];
                sx += d; sy += w; sxx += (double)d * d; syy += (double)w * w; sxy += (double)d * w; n++;
            }
            if (n < 1000) return 0;
            double vx = n * sxx - sx * sx, vy = n * syy - sy * sy;
            if (vx <= 0 || vy <= 0) return 0;
            return (n * sxy - sx * sy) / Math.Sqrt(vx * vy);
        }
    }

    /// <summary>Stores the live D frame by original-file SHA-256 + preview size. This survives PixCake reusing D's memory.</summary>
    public static class WatermarkStore
    {
        private static readonly object Gate = new object();
        public static string TemplatesDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "watermark_templates");

        public static void Configure(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return;
            TemplatesDirectory = Path.GetFullPath(directory);
            try { Directory.CreateDirectory(TemplatesDirectory); } catch { }
        }

        public static string PathFor(string originalSha256, int width, int height)
        {
            return Path.Combine(TemplatesDirectory, originalSha256 + "_" + width.ToString() + "x" + height.ToString() + ".png");
        }

        public static byte[] Load(string originalSha256, int width, int height)
        {
            try
            {
                string path = PathFor(originalSha256, width, height);
                if (!File.Exists(path)) return null;
                int w, h;
                byte[] rgb = PixelMath.LoadRgb24(path, out w, out h);
                if (w != width || h != height) return null;
                return rgb;
            }
            catch { return null; }
        }

        public static bool SaveIfMissing(string originalSha256, int width, int height, byte[] rgb)
        {
            string temp = null;
            try
            {
                lock (Gate)
                {
                    string path = PathFor(originalSha256, width, height);
                    if (File.Exists(path)) return true;
                    Directory.CreateDirectory(TemplatesDirectory);
                    temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(temp, PixelMath.EncodePng(rgb, width, height));
                    if (File.Exists(path)) { File.Delete(temp); temp = null; return true; }
                    File.Move(temp, path);
                    temp = null;
                    return true;
                }
            }
            catch
            {
                try { if (temp != null && File.Exists(temp)) File.Delete(temp); } catch { }
                return false;
            }
        }

        public static bool Delete(string originalSha256, int width, int height)
        {
            try
            {
                string path = PathFor(originalSha256, width, height);
                if (File.Exists(path)) { File.Delete(path); return true; }
            }
            catch { }
            return false;
        }
    }
}