using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace PixCakeMemExport
{
    // Reference built from a user-selected original photo. It is used only to choose
    // which memory cluster is the currently edited picture; exports still read PixCake memory.
    public sealed class OriginalReference
    {
        public string FilePath;
        public int Width;
        public int Height;
        public float[] Signature;
        public Bitmap Preview;

        public static OriginalReference Load(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) throw new FileNotFoundException("原图文件不存在", path);
            OriginalReference r = new OriginalReference();
            r.FilePath = path;
            using (Bitmap loaded = new Bitmap(path))
            {
                int orientation = 1;
                try
                {
                    foreach (PropertyItem p in loaded.PropertyItems)
                    {
                        if (p.Id == 0x0112 && p.Value != null && p.Value.Length >= 2) { orientation = BitConverter.ToUInt16(p.Value, 0); break; }
                    }
                }
                catch { }
                int w = loaded.Width, h = loaded.Height;
                using (Bitmap oriented = new Bitmap(w, h, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(oriented)) g.DrawImage(loaded, new Rectangle(0, 0, w, h));
                    RotateFlipType rf = RotateFlipType.RotateNoneFlipNone;
                    if (orientation == 2) rf = RotateFlipType.RotateNoneFlipX;
                    else if (orientation == 3) rf = RotateFlipType.Rotate180FlipNone;
                    else if (orientation == 4) rf = RotateFlipType.Rotate180FlipX;
                    else if (orientation == 5) rf = RotateFlipType.Rotate90FlipX;
                    else if (orientation == 6) rf = RotateFlipType.Rotate90FlipNone;
                    else if (orientation == 7) rf = RotateFlipType.Rotate270FlipX;
                    else if (orientation == 8) rf = RotateFlipType.Rotate270FlipNone;
                    if (rf != RotateFlipType.RotateNoneFlipNone) oriented.RotateFlip(rf);
                    r.Width = oriented.Width; r.Height = oriented.Height;
                    r.Signature = MakeSignature(oriented);
                    double ps = Math.Min(1.0, 640.0 / Math.Max(oriented.Width, oriented.Height));
                    int pw = Math.Max(1, (int)Math.Round(oriented.Width * ps)), ph = Math.Max(1, (int)Math.Round(oriented.Height * ps));
                    r.Preview = new Bitmap(pw, ph, PixelFormat.Format24bppRgb);
                    using (Graphics pg = Graphics.FromImage(r.Preview))
                    {
                        pg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        pg.DrawImage(oriented, new Rectangle(0, 0, pw, ph));
                    }
                }
            }
            return r;
        }

        private static float[] MakeSignature(Bitmap bmp)
        {
            const int SW = 48, SH = 36;
            int w = bmp.Width, h = bmp.Height;
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                byte[] data = new byte[bd.Stride * h];
                Marshal.Copy(bd.Scan0, data, 0, data.Length);
                float[] s = new float[SW * SH * 3];
                int idx = 0;
                for (int yy = 0; yy < SH; yy++)
                {
                    int y = (int)(((long)yy * h + h / 2) / SH); if (y >= h) y = h - 1;
                    for (int xx = 0; xx < SW; xx++)
                    {
                        int x = (int)(((long)xx * w + w / 2) / SW); if (x >= w) x = w - 1;
                        int o = y * bd.Stride + x * 3;
                        s[idx++] = data[o + 2]; s[idx++] = data[o + 1]; s[idx++] = data[o];
                    }
                }
                return s;
            }
            finally { bmp.UnlockBits(bd); }
        }

        public double MatchScore(float[] candidate)
        {
            if (candidate == null || Signature == null || candidate.Length != Signature.Length) return double.MaxValue;
            double sum = 0;
            for (int i = 0; i < Signature.Length; i++) sum += Math.Abs(Signature[i] - candidate[i]);
            return sum / Signature.Length;
        }
    }
}
