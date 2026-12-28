using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PixCakeMemExport
{
    public class PreviewMeta
    {
        public string FileName;
        public int Width;
        public int Height;
        public int OriginalWidth;
        public int OriginalHeight;
        public int CacheLevel;
        public string InfoPath;
        public DateTime Modified;
    }

    public class Candidate
    {
        public ulong Address;
        public string Format;
        public int Width;
        public int Height;
        public int Bpp;
        public int Stride;
        public byte[] Rgb;
        public string Hash;
        public bool FromManual;
        public bool Dewatermarked;
        public double SeamMaxColumn;
        public double SeamProminence;
        public double SeamAvgGradient;
        public double MeanValue;
        public double StdValue;
        public ImageGroup Group;

        public string AddressHex { get { return "0x" + Address.ToString("X"); } }
        public string DimensionText { get { return Width.ToString() + "×" + Height.ToString() + " " + Format; } }
    }

    public class ImageGroup
    {
        public Candidate Rep;
        public List<Candidate> Members = new List<Candidate>();
        public string Hash;
        public string Role = "候选图像";
        public string Note = "";
        public int SpreadDegree;
        public double AvgSpreadDiff;
        public bool IsBest;
        public bool IsOriginal;
        public double OriginalError = double.MaxValue;

        public string AddressText
        {
            get
            {
                if (Members.Count <= 1) return Rep.AddressHex;
                StringBuilder sb = new StringBuilder(Rep.AddressHex);
                for (int i = 1; i < Members.Count && i < 3; i++) sb.Append(", " + Members[i].AddressHex);
                if (Members.Count > 3) sb.Append(", ...");
                return sb.ToString();
            }
        }

        public string FormatText { get { return Rep.Width.ToString() + "×" + Rep.Height.ToString() + " " + Rep.Format; } }
        public string DuplicateText { get { return Members.Count > 1 ? ("逐字节一致副本 " + Members.Count.ToString() + " 个") : ""; } }
        public bool HasUniqueContent { get { return Members.Count == 1; } }
    }

    public class DiffInfo
    {
        public int CountAny;
        public int CountGt2;
        public int MaxDiff;
        public int MinX = int.MaxValue;
        public int MinY = int.MaxValue;
        public int MaxX = -1;
        public int MaxY = -1;
        public double SumAbs;
        public double MeanAbs;
        public double DiffFrac;
        public double FracGt2;
        public double CovX;
        public double CovY;
        public bool HasAny { get { return CountAny > 0; } }
        public int BboxWidth { get { return HasAny ? MaxX - MinX + 1 : 0; } }
        public int BboxHeight { get { return HasAny ? MaxY - MinY + 1 : 0; } }
    }

    public class PixelFormatSpec
    {
        public string Name;
        public int Bpp;
        public int R;
        public int G;
        public int B;
        public int A;
        public PixelFormatSpec(string name, int bpp, int r, int g, int b, int a)
        {
            Name = name; Bpp = bpp; R = r; G = g; B = b; A = a;
        }
    }

    public static class ImageMath
    {
        private static readonly PixelFormatSpec[] formats = new PixelFormatSpec[]
        {
            new PixelFormatSpec("RGB24", 3, 0, 1, 2, -1),
            new PixelFormatSpec("BGR24", 3, 2, 1, 0, -1),
            new PixelFormatSpec("RGBA32", 4, 0, 1, 2, 3),
            new PixelFormatSpec("BGRA32", 4, 2, 1, 0, 3),
            new PixelFormatSpec("ARGB32", 4, 1, 2, 3, 0),
            new PixelFormatSpec("RGBX32", 4, 0, 1, 2, -1),
            new PixelFormatSpec("BGRX32", 4, 2, 1, 0, -1),
            new PixelFormatSpec("Gray8", 1, 0, 0, 0, -1)
        };

        public static string[] FormatNames()
        {
            string[] names = new string[formats.Length];
            for (int i = 0; i < formats.Length; i++) names[i] = formats[i].Name;
            return names;
        }

        public static PixelFormatSpec GetFormat(string name)
        {
            for (int i = 0; i < formats.Length; i++) if (formats[i].Name == name) return formats[i];
            return null;
        }

        public static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(data);
                return BitConverter.ToString(h).Replace("-", "").ToLowerInvariant();
            }
        }

        public static byte[] NormalizeFromRaw(byte[] raw, int width, int height, int stride, bool bottomUp, PixelFormatSpec fmt, out int usedStride)
        {
            if (width <= 0 || height <= 0) throw new ArgumentException("图像宽高必须大于 0。");
            if (stride <= 0) stride = checked(width * fmt.Bpp);
            if (stride < checked(width * fmt.Bpp)) throw new ArgumentException("行跨度小于 宽度×每像素字节数。");
            int last = checked((height - 1) * stride + width * fmt.Bpp);
            if (raw == null || raw.Length < last) throw new ArgumentException("读取到的内存不足，无法覆盖指定宽高。");
            usedStride = stride;
            byte[] rgb = new byte[checked(width * height * 3)];
            for (int y = 0; y < height; y++)
            {
                int sy = bottomUp ? (height - 1 - y) : y;
                int src = sy * stride;
                int dst = y * width * 3;
                if (fmt.Name == "Gray8")
                {
                    for (int x = 0; x < width; x++)
                    {
                        byte v = raw[src + x];
                        rgb[dst + x * 3] = v;
                        rgb[dst + x * 3 + 1] = v;
                        rgb[dst + x * 3 + 2] = v;
                    }
                }
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        int si = src + x * fmt.Bpp;
                        int di = dst + x * 3;
                        rgb[di] = raw[si + fmt.R];
                        rgb[di + 1] = raw[si + fmt.G];
                        rgb[di + 2] = raw[si + fmt.B];
                    }
                }
            }
            return rgb;
        }

        public static DiffInfo ComputeDiff(byte[] a, byte[] b, int width, int height)
        {
            DiffInfo d = new DiffInfo();
            int pixels = checked(width * height);
            int oa = 0;
            int ob = 0;
            for (int p = 0; p < pixels; p++, oa += 3, ob += 3)
            {
                int ar = a[oa], ag = a[oa + 1], ab = a[oa + 2];
                int br = b[ob], bg = b[ob + 1], bb = b[ob + 2];
                if (ar == br && ag == bg && ab == bb) continue;
                int dr = Math.Abs(ar - br), dg = Math.Abs(ag - bg), db = Math.Abs(ab - bb);
                int mx = Math.Max(dr, Math.Max(dg, db));
                d.CountAny++;
                if (mx > 2) d.CountGt2++;
                if (mx > d.MaxDiff) d.MaxDiff = mx;
                d.SumAbs += dr + dg + db;
                if (mx > 2)
                {
                    int x = p % width;
                    int y = p / width;
                    if (x < d.MinX) d.MinX = x;
                    if (x > d.MaxX) d.MaxX = x;
                    if (y < d.MinY) d.MinY = y;
                    if (y > d.MaxY) d.MaxY = y;
                }
            }
            // Use all changed pixels for coverage. Recompute bbox when all differences are <= 2.
            if (d.CountGt2 == 0 && d.CountAny > 0)
            {
                d.MinX = int.MaxValue; d.MinY = int.MaxValue; d.MaxX = -1; d.MaxY = -1;
                oa = 0; ob = 0;
                for (int p = 0; p < pixels; p++, oa += 3, ob += 3)
                {
                    if (a[oa] == b[ob] && a[oa + 1] == b[ob + 1] && a[oa + 2] == b[ob + 2]) continue;
                    int x = p % width; int y = p / width;
                    if (x < d.MinX) d.MinX = x; if (x > d.MaxX) d.MaxX = x;
                    if (y < d.MinY) d.MinY = y; if (y > d.MaxY) d.MaxY = y;
                }
            }
            d.DiffFrac = (double)d.CountAny / pixels;
            d.FracGt2 = (double)d.CountGt2 / pixels;
            d.MeanAbs = d.SumAbs / (pixels * 3.0);
            if (d.HasAny)
            {
                d.CovX = (double)(d.MaxX - d.MinX + 1) / width;
                d.CovY = (double)(d.MaxY - d.MinY + 1) / height;
            }
            return d;
        }

        public static Bitmap CreateBitmapFromRgb(byte[] rgb, int width, int height)
        {
            Bitmap bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                int stride = bd.Stride;
                byte[] row = new byte[stride];
                for (int y = 0; y < height; y++)
                {
                    Array.Clear(row, 0, row.Length);
                    int src = y * width * 3;
                    for (int x = 0; x < width; x++)
                    {
                        int di = x * 3;
                        row[di] = rgb[src + x * 3 + 2];
                        row[di + 1] = rgb[src + x * 3 + 1];
                        row[di + 2] = rgb[src + x * 3];
                    }
                    Marshal.Copy(row, 0, IntPtr.Add(bd.Scan0, y * stride), stride);
                }
            }
            finally
            {
                bmp.UnlockBits(bd);
            }
            return bmp;
        }

        public static Bitmap CreateThumbnail(byte[] rgb, int width, int height, int maxW, int maxH)
        {
            using (Bitmap full = CreateBitmapFromRgb(rgb, width, height))
            {
                double scale = Math.Min((double)maxW / width, (double)maxH / height);
                if (scale > 1.0) scale = 1.0;
                int tw = Math.Max(1, (int)Math.Round(width * scale));
                int th = Math.Max(1, (int)Math.Round(height * scale));
                Bitmap thumb = new Bitmap(tw, th, PixelFormat.Format24bppRgb);
                using (Graphics g = Graphics.FromImage(thumb))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.DrawImage(full, new Rectangle(0, 0, tw, th));
                }
                return thumb;
            }
        }
    }
}
