using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace PixCakeMemExport
{
    // D-free fallback for the dark watermark style seen on the second PixCake 10.0.5 PC.
    // A tiny mask derived from the previously saved A/D pair locates the tiled logo. The
    // actual opacity is estimated from the uploaded image itself (the logo is darker than
    // its local background), so no D (and no PixCake process) is needed at runtime.
    internal static class GenericWatermarkRemover
    {
        private static string MaskResourceFor(int width, int height)
        {
            if (width == 2000 && height == 3000) return "PixCakeMemExport.watermark_mask_2000x3000.png";
            if (width == 2160 && height == 2880) return "PixCakeMemExport.watermark_mask_2160x2880.png";
            return null;
        }

        public static byte[] TryRemove(byte[] input, int width, int height, out string info)
        {
            info = "";
            if (width != 2000 || height != 3000)
            {
                info = "内置通用水印模板仅适配 2000×3000 预览（实际 " + width.ToString() + "×" + height.ToString() + "）。";
                return null;
            }
            int n = width * height;
            if (input == null || input.Length != n * 3) { info = "输入像素长度不正确。"; return null; }
            bool[] mask = BuildMask(width, height);
            if (mask == null) { info = "内置水印位置模板缺失或读取失败。"; return null; }
            info = "内置通用水印模板已加载：2000×3000，不依赖原图/水印参照 D/PixCake 进程。";

            byte[] gray = new byte[n];
            for (int i = 0, j = 0; i < n; i++, j += 3)
                gray[i] = (byte)((input[j] * 299 + input[j + 1] * 587 + input[j + 2] * 114 + 500) / 1000);

            // Closing removes dark thin strokes. It estimates the clean background needed
            // to measure the logo opacity from this actual image.
            byte[] tmp1 = new byte[n], closed = new byte[n];
            Morph(gray, width, height, 5, true, tmp1);       // 11×11 square dilation
            Morph(tmp1, width, height, 5, false, closed);    // ...then erosion = closing

            byte[] output = (byte[])input.Clone();
            int changed = 0;
            for (int i = 0; i < n; i++)
            {
                if (!mask[i]) continue;
                int bg = closed[i];
                int fg = gray[i];
                if (bg <= 0 || fg >= bg) continue;
                double alpha = 1.0 - (double)fg / bg;
                if (alpha > 0.25) alpha = 0.25;
                if (alpha < 0.003) continue;
                double factor = 1.0 / (1.0 - alpha);
                int o = i * 3;
                int rr = (int)(input[o] * factor); if (rr > 255) rr = 255;
                int gg = (int)(input[o + 1] * factor); if (gg > 255) gg = 255;
                int bb = (int)(input[o + 2] * factor); if (bb > 255) bb = 255;
                output[o] = (byte)rr; output[o + 1] = (byte)gg; output[o + 2] = (byte)bb;
                changed++;
            }
            info += " 已估计并反向淡化 " + changed.ToString() + " 个水印像素。";
            return output;
        }


        public static byte[] CreateMarked(byte[] input, int width, int height, out string info)
        {
            info = "";
            if ((width != 2000 || height != 3000) && (width != 2160 || height != 2880))
            { info = "红框标记目前支持 2000×3000 和 2160×2880 预览图（实际 " + width.ToString() + "×" + height.ToString() + "）。"; return null; }
            if (input == null || input.Length != width * height * 3) { info = "输入像素长度不正确。"; return null; }
            bool[] mask = BuildMask(width, height);
            if (mask == null) { info = "内置水印位置模板缺失或读取失败。"; return null; }
            // Count and box the actual watermark components detected in the mask.
            // Do not use a fixed number: the same detector works for any mask with a different icon count.
            List<Rectangle> boxes = FindMaskBoxes(mask, width, height);
            if (boxes.Count == 0) { info = "当前模板没有检测到水印图标。"; return null; }
            byte[] output = (byte[])input.Clone();
            int thickness = 4;
            foreach (Rectangle box in boxes)
            {
                int x = box.X, y = box.Y, w = box.Width, h = box.Height;
                int x0 = Math.Max(0, x - 2), y0 = Math.Max(0, y - 2), x1 = Math.Min(width - 1, x + w + 1), y1 = Math.Min(height - 1, y + h + 1);
                for (int t = 0; t < thickness; t++)
                {
                    for (int xx = x0; xx <= x1; xx++)
                    {
                        SetRed(output, width, xx, Math.Min(height - 1, y0 + t)); SetRed(output, width, xx, Math.Max(0, y1 - t));
                    }
                    for (int yy = y0; yy <= y1; yy++)
                    {
                        SetRed(output, width, Math.Min(width - 1, x0 + t), yy); SetRed(output, width, Math.Max(0, x1 - t), yy);
                    }
                }
            }
            info = "红框标记：共标出 " + boxes.Count.ToString() + " 处水印图标；没有修改图片其它像素。";
            return output;
        }

        private static List<Rectangle> FindMaskBoxes(bool[] mask, int width, int height)
        {
            List<Rectangle> boxes = new List<Rectangle>();
            bool[] seen = new bool[mask.Length];
            int[] stack = new int[mask.Length];
            for (int start = 0; start < mask.Length; start++)
            {
                if (!mask[start] || seen[start]) continue;
                int sp = 0; stack[sp++] = start; seen[start] = true;
                int minX = width, minY = height, maxX = 0, maxY = 0, area = 0;
                while (sp > 0)
                {
                    int p = stack[--sp]; int y = p / width, x = p - y * width; area++;
                    if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
                    int y0 = Math.Max(0, y - 1), y1 = Math.Min(height - 1, y + 1);
                    int x0 = Math.Max(0, x - 1), x1 = Math.Min(width - 1, x + 1);
                    for (int yy = y0; yy <= y1; yy++)
                    {
                        int row = yy * width;
                        for (int xx = x0; xx <= x1; xx++)
                        {
                            int q = row + xx;
                            if (mask[q] && !seen[q]) { seen[q] = true; stack[sp++] = q; }
                        }
                    }
                }
                if (area >= 200) boxes.Add(new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1));
            }
            return boxes;
        }

        private static void SetRed(byte[] data, int width, int x, int y)
        {
            int i = (y * width + x) * 3;
            data[i] = 255; data[i + 1] = 0; data[i + 2] = 0;
        }

        private static bool[] BuildMask(int width, int height)
        {
            try
            {
                string resourceName = MaskResourceFor(width, height);
                if (resourceName == null) return null;
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
                {
                    if (s == null) return null;
                    using (Bitmap source = new Bitmap(s))
                    {
                        if (source.Width != width || source.Height != height) return null;
                        using (Bitmap rgb = new Bitmap(width, height, PixelFormat.Format24bppRgb))
                        {
                            using (Graphics g = Graphics.FromImage(rgb))
                            {
                                g.CompositingMode = CompositingMode.SourceCopy;
                                g.DrawImage(source, new Rectangle(0, 0, width, height));
                            }
                            byte[] raw = ReadGray(rgb);
                            bool[] mask = new bool[width * height];
                            for (int i = 0; i < mask.Length; i++) mask[i] = raw[i] > 127;
                            return mask;
                        }
                    }
                }
            }
            catch { return null; }
        }

        private static byte[] ReadGray(Bitmap bmp)
        {
            int w = bmp.Width, h = bmp.Height;
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                byte[] row = new byte[bd.Stride];
                byte[] result = new byte[w * h];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(bd.Scan0, y * bd.Stride), row, 0, bd.Stride);
                    for (int x = 0; x < w; x++) result[y * w + x] = row[x * 3];
                }
                return result;
            }
            finally { bmp.UnlockBits(bd); }
        }

        private static void Morph(byte[] src, int w, int h, int radius, bool max, byte[] dst)
        {
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(0, x - radius), x1 = Math.Min(w - 1, x + radius);
                    int best = src[row + x0];
                    for (int xx = x0 + 1; xx <= x1; xx++)
                    {
                        int v = src[row + xx];
                        if (max ? v > best : v < best) best = v;
                    }
                    dst[row + x] = (byte)best;
                }
            }
            byte[] temp = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(0, y - radius), y1 = Math.Min(h - 1, y + radius);
                for (int x = 0; x < w; x++)
                {
                    int best = dst[y0 * w + x];
                    for (int yy = y0 + 1; yy <= y1; yy++)
                    {
                        int v = dst[yy * w + x];
                        if (max ? v > best : v < best) best = v;
                    }
                    temp[y * w + x] = (byte)best;
                }
            }
            Buffer.BlockCopy(temp, 0, dst, 0, w * h);
        }
    }
}