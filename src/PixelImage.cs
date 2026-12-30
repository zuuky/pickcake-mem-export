using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PixCakeMemExport
{
    public sealed class PreviewSize
    {
        public int Width;
        public int Height;
    }

    /// <summary>Oriented original photo plus the compact signature used to recognise its memory caches.</summary>
    public sealed class OriginalImage
    {
        public const int SigW = 48;
        public const int SigH = 36;
        public string FilePath;
        public int Width;
        public int Height;
        public float[] Signature;

        public static OriginalImage Load(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException("原图文件不存在。", path);
            OriginalImage image = new OriginalImage();
            image.FilePath = Path.GetFullPath(path);
            using (Bitmap loaded = new Bitmap(path))
            {
                int orientation = 1;
                try
                {
                    foreach (PropertyItem item in loaded.PropertyItems)
                    {
                        if (item.Id == 0x0112 && item.Value != null && item.Value.Length >= 2)
                        {
                            orientation = BitConverter.ToUInt16(item.Value, 0);
                            break;
                        }
                    }
                }
                catch { }
                int w = loaded.Width, h = loaded.Height;
                using (Bitmap oriented = new Bitmap(w, h, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(oriented))
                        g.DrawImage(loaded, new Rectangle(0, 0, w, h));
                    RotateFlipType flip = RotateFlipType.RotateNoneFlipNone;
                    if (orientation == 2) flip = RotateFlipType.RotateNoneFlipX;
                    else if (orientation == 3) flip = RotateFlipType.Rotate180FlipNone;
                    else if (orientation == 4) flip = RotateFlipType.Rotate180FlipX;
                    else if (orientation == 5) flip = RotateFlipType.Rotate90FlipX;
                    else if (orientation == 6) flip = RotateFlipType.Rotate90FlipNone;
                    else if (orientation == 7) flip = RotateFlipType.Rotate270FlipX;
                    else if (orientation == 8) flip = RotateFlipType.Rotate270FlipNone;
                    if (flip != RotateFlipType.RotateNoneFlipNone) oriented.RotateFlip(flip);
                    image.Width = oriented.Width;
                    image.Height = oriented.Height;
                    image.Signature = MakeSignature(oriented);
                }
            }
            return image;
        }

        private static float[] MakeSignature(Bitmap bmp)
        {
            int w = bmp.Width, h = bmp.Height;
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                byte[] data = new byte[bd.Stride * h];
                Marshal.Copy(bd.Scan0, data, 0, data.Length);
                float[] signature = new float[SigW * SigH * 3];
                int index = 0;
                for (int yy = 0; yy < SigH; yy++)
                {
                    int y = (int)(((long)yy * h + h / 2) / SigH);
                    if (y >= h) y = h - 1;
                    for (int xx = 0; xx < SigW; xx++)
                    {
                        int x = (int)(((long)xx * w + w / 2) / SigW);
                        if (x >= w) x = w - 1;
                        int offset = y * bd.Stride + x * 3;
                        signature[index++] = data[offset + 2];
                        signature[index++] = data[offset + 1];
                        signature[index++] = data[offset];
                    }
                }
                return signature;
            }
            finally { bmp.UnlockBits(bd); }
        }

        public PreviewSize InferPreviewSize()
        {
            int level = Math.Min(3000, Math.Max(Width, Height));
            if (level <= 0) throw new InvalidOperationException("原图尺寸无效。");
            PreviewSize size = new PreviewSize();
            if (Width >= Height)
            {
                size.Width = level;
                size.Height = (int)Math.Round((double)Height * level / Width);
            }
            else
            {
                size.Height = level;
                size.Width = (int)Math.Round((double)Width * level / Height);
            }
            if (size.Width < 16 || size.Height < 16)
                throw new InvalidOperationException("原图尺寸无效，无法推算 PixCake 预览尺寸。");
            return size;
        }
    }

    public sealed class PixelFormatSpec
    {
        public string Name;
        public int Bpp;
        public int R;
        public int G;
        public int B;
        public PixelFormatSpec(string name, int bpp, int r, int g, int b)
        {
            Name = name; Bpp = bpp; R = r; G = g; B = b;
        }
    }

    public static class PixelMath
    {
        // These are the layouts observed in PixCake 10.0.5.x image caches.
        public static readonly PixelFormatSpec[] AutoFormats = new PixelFormatSpec[]
        {
            new PixelFormatSpec("RGB24", 3, 0, 1, 2),
            new PixelFormatSpec("RGBA32", 4, 0, 1, 2),
            new PixelFormatSpec("BGRA32", 4, 2, 1, 0),
            new PixelFormatSpec("RGBX32", 4, 0, 1, 2),
            new PixelFormatSpec("BGRX32", 4, 2, 1, 0),
            new PixelFormatSpec("ARGB32", 4, 1, 2, 3)
        };

        public static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        public static byte[] ConvertToRgb24(byte[] raw, int width, int height, PixelFormatSpec fmt)
        {
            if (fmt.Bpp == 3 && fmt.R == 0 && fmt.G == 1 && fmt.B == 2) return raw;
            int pixels = checked(width * height);
            byte[] rgb = new byte[checked(pixels * 3)];
            int src = 0, dst = 0;
            for (int p = 0; p < pixels; p++, src += fmt.Bpp, dst += 3)
            {
                rgb[dst] = raw[src + fmt.R];
                rgb[dst + 1] = raw[src + fmt.G];
                rgb[dst + 2] = raw[src + fmt.B];
            }
            return rgb;
        }

        public static Bitmap ToBitmap(byte[] rgb, int width, int height)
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
            finally { bmp.UnlockBits(bd); }
            return bmp;
        }

        public static byte[] EncodePng(byte[] rgb, int width, int height)
        {
            using (Bitmap bmp = ToBitmap(rgb, width, height))
            using (MemoryStream ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }

    }
}
