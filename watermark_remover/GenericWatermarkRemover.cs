using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Numerics;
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
            return CreateMarked(input, width, height, null, null, out info);
        }

        public static byte[] CreateMarked(byte[] input, int width, int height, byte[] cleanOriginal, byte[] watermarkedOriginal, out string info)
        {
            info = "";
            if (input == null || input.Length != width * height * 3) { info = "输入像素长度不正确。"; return null; }
            // Exact precomputed masks are fast paths. For every other size, register the
            // canonical watermark opacity layer against the image and transform its boxes.
            List<Rectangle> boxes = null;
            string registrationInfo = "";
            if (cleanOriginal != null && watermarkedOriginal != null && cleanOriginal.Length == input.Length && watermarkedOriginal.Length == input.Length)
                boxes = FindReferenceDifferenceBoxes(cleanOriginal, watermarkedOriginal, width, height);
            if (boxes != null && boxes.Count > 0) registrationInfo = "水印参照差分：精确定位；";
            else
            {
                bool[] mask = BuildMask(width, height);
                if (mask != null) boxes = FindMaskBoxes(mask, width, height);
                else boxes = FindRegisteredBoxes(input, width, height, out registrationInfo);
            }
            if (boxes == null || boxes.Count == 0) { info = string.IsNullOrEmpty(registrationInfo) ? "没有检测到水印图标。" : registrationInfo; return null; }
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
            info = (string.IsNullOrEmpty(registrationInfo) ? "" : registrationInfo + " ") + "红框标记：共标出 " + boxes.Count.ToString() + " 处水印图标；没有修改图片其它像素。";
            return output;
        }

        // When the scan has the actual clean A and watermarked D previews, their
        // absolute difference is the exact watermark mask for this image, independent
        // of our canonical registration. Return every real icon with its true bounds.
        private static List<Rectangle> FindReferenceDifferenceBoxes(byte[] cleanOriginal, byte[] watermarkedOriginal, int width, int height)
        {
            int n = width * height;
            if (cleanOriginal.Length != n * 3 || watermarkedOriginal.Length != n * 3) return null;
            bool[] active = new bool[n]; int count = 0;
            for (int i = 0; i < n; i++)
            {
                int o = i * 3;
                int dr = Math.Abs(watermarkedOriginal[o] - cleanOriginal[o]);
                int dg = Math.Abs(watermarkedOriginal[o + 1] - cleanOriginal[o + 1]);
                int db = Math.Abs(watermarkedOriginal[o + 2] - cleanOriginal[o + 2]);
                int d = Math.Max(dr, Math.Max(dg, db));
                if (d >= 3) { active[i] = true; count++; }
            }
            if (count == 0) return null;
            // Dilate 5x5 to join the bright/dark glyph strokes; keep separate icons separate.
            bool[] horiz = new bool[n]; bool[] dilated = new bool[n];
            const int radius = 2;
            for (int y = 0; y < height; y++)
            {
                int row = y * width, run = 0;
                for (int x = -radius; x < width + radius; x++)
                {
                    int add = x + radius; if (add < width) run += active[row + add] ? 1 : 0;
                    int rem = x - radius - 1; if (rem >= 0) run -= active[row + rem] ? 1 : 0;
                    if (x >= 0 && x < width) horiz[row + x] = run > 0;
                }
            }
            for (int x = 0; x < width; x++)
            {
                int run = 0;
                for (int y = -radius; y < height + radius; y++)
                {
                    int add = y + radius; if (add < height) run += horiz[add * width + x] ? 1 : 0;
                    int rem = y - radius - 1; if (rem >= 0) run -= horiz[rem * width + x] ? 1 : 0;
                    if (y >= 0 && y < height) dilated[y * width + x] = run > 0;
                }
            }
            return FindMaskBoxes(dilated, width, height);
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

        // General fallback for any output size: register the canonical opacity layer by
        // width-scale and translation using a coarse 2D FFT correlation. Then transform
        // the canonical 39 boxes and clip them to the actual target dimensions.
        private static List<Rectangle> FindRegisteredBoxes(byte[] input, int width, int height, out string info)
        {
            info = "";
            try
            {
                int tw = 512, th = 768;
                int hw = Math.Max(1, (int)Math.Round(height * (double)tw / width));
                while (hw > 2048 && tw > 128) { tw /= 2; th = tw * 3 / 2; hw = Math.Max(1, (int)Math.Round(height * (double)tw / width)); }
                int nx = NextPowerOfTwo(tw + tw - 1);
                int ny = NextPowerOfTwo(th + hw - 1);
                long total = (long)nx * ny;
                if (total > 33554432L) { info = "水印模板配准所需内存过大。"; return null; }

                byte[] smallGray;
                using (Bitmap full = ImageMath.CreateBitmapFromRgb(input, width, height))
                using (Bitmap small = new Bitmap(tw, hw, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.DrawImage(full, new Rectangle(0, 0, tw, hw), 0, 0, width, height, GraphicsUnit.Pixel);
                    }
                    smallGray = ReadGray(small);
                }
                double[] highpass = LocalHighPass(smallGray, tw, hw);

                byte[] templateGray;
                const string alphaResource = "PixCakeMemExport.watermark_alpha_2000x3000.png";
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(alphaResource))
                {
                    if (s == null) { info = "内置水印配准模板缺失。"; return null; }
                    using (Bitmap src = new Bitmap(s))
                    using (Bitmap bmp = new Bitmap(tw, th, PixelFormat.Format24bppRgb))
                    {
                        using (Graphics g = Graphics.FromImage(bmp))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.CompositingMode = CompositingMode.SourceCopy;
                            g.DrawImage(src, new Rectangle(0, 0, tw, th));
                        }
                        templateGray = ReadGray(bmp);
                    }
                }
                double mean = 0; for (int i = 0; i < templateGray.Length; i++) mean += templateGray[i]; mean /= templateGray.Length;
                double[] templateZero = new double[tw * th];
                for (int i = 0; i < templateZero.Length; i++) templateZero[i] = templateGray[i] - mean;

                Complex[] targetF = new Complex[nx * ny];
                Complex[] templateF = new Complex[nx * ny];
                for (int y = 0; y < hw; y++) for (int x = 0; x < tw; x++) targetF[y * nx + x] = new Complex(highpass[y * tw + x], 0);
                for (int y = 0; y < th; y++) for (int x = 0; x < tw; x++) templateF[y * nx + x] = new Complex(templateZero[y * tw + x], 0);
                Fft2D(targetF, ny, nx, false);
                Fft2D(templateF, ny, nx, false);
                for (int i = 0; i < targetF.Length; i++) targetF[i] *= Complex.Conjugate(templateF[i]);
                Fft2D(targetF, ny, nx, true);

                double best = 0; int bestSx = 0, bestSy = 0;
                double minOverlap = 0.15 * tw * th;
                // The opacity layer is vertically centred. Restricting to that band avoids
                // locking onto an adjacent repeated watermark row with a much lower score.
                double centerSy = (hw - th) / 2.0;
                double syTolerance = Math.Max(6.0, th * 0.02);
                for (int ky = 0; ky < ny; ky++)
                {
                    int sy = ky >= ny / 2 ? ky - ny : ky;
                    if (Math.Abs(sy - centerSy) > syTolerance) continue;
                    int overlapH = Math.Min(hw, sy + th) - Math.Max(0, sy);
                    if (overlapH <= 0) continue;
                    for (int kx = 0; kx < nx; kx++)
                    {
                        int sx = kx >= nx / 2 ? kx - nx : kx;
                        // The layer shifts only a small part of a period from the horizontal centre.
                        // Keep the search near centre so unrelated high-contrast textures at the
                        // far edges cannot win as a partial-overlap correlation alias.
                        if (Math.Abs(sx) > tw * 0.18) continue;
                        int overlapW = Math.Min(tw, sx + tw) - Math.Max(0, sx);
                        if (overlapW <= 0 || (double)overlapW * overlapH < minOverlap) continue;
                        double v = targetF[ky * nx + kx].Real;
                        if (v < 0) v = -v;
                        if (v > best) { best = v; bestSx = sx; bestSy = sy; }
                    }
                }
                if (best <= 0) { info = "水印模板配准失败：没有找到匹配位置。"; return null; }
                double sxScale = (double)width / tw;
                double syScale = (double)height / hw;
                int dx = (int)Math.Round(bestSx * sxScale);
                int dy = (int)Math.Round(bestSy * syScale);

                bool[] canonical = BuildMask(2000, 3000);
                if (canonical == null) { info = "内置水印位置模板缺失。"; return null; }
                List<Rectangle> sourceBoxes = FindMaskBoxes(canonical, 2000, 3000);
                List<Rectangle> boxes = new List<Rectangle>();
                double scale = (double)width / 2000.0;
                foreach (Rectangle r in sourceBoxes)
                {
                    int rx = (int)Math.Round(r.X * scale) + dx;
                    int ry = (int)Math.Round(r.Y * scale) + dy;
                    int rw = Math.Max(1, (int)Math.Round(r.Width * scale));
                    int rh = Math.Max(1, (int)Math.Round(r.Height * scale));
                    int x0 = Math.Max(0, rx), y0 = Math.Max(0, ry);
                    int x1 = Math.Min(width, rx + rw), y1 = Math.Min(height, ry + rh);
                    if (x1 > x0 && y1 > y0) boxes.Add(new Rectangle(x0, y0, x1 - x0, y1 - y0));
                }
                info = "水印模板配准：宽度缩放 " + scale.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "，偏移 " + dx.ToString() + "," + dy.ToString() + "，交集 " + boxes.Count.ToString() + " 处。";
                return boxes;
            }
            catch (Exception ex) { info = "水印模板配准失败：" + ex.Message; return null; }
        }

        private static double[] LocalHighPass(byte[] gray, int w, int h)
        {
            int iw = w + 1; double[] integral = new double[iw * (h + 1)];
            for (int y = 0; y < h; y++)
            {
                double row = 0;
                for (int x = 0; x < w; x++)
                {
                    row += gray[y * w + x];
                    integral[(y + 1) * iw + x + 1] = integral[y * iw + x + 1] + row;
                }
            }
            double[] hp = new double[w * h];
            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(0, y - 2), y1 = Math.Min(h, y + 3);
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(0, x - 2), x1 = Math.Min(w, x + 3);
                    double sum = integral[y1 * iw + x1] - integral[y0 * iw + x1] - integral[y1 * iw + x0] + integral[y0 * iw + x0];
                    hp[y * w + x] = gray[y * w + x] - sum / ((y1 - y0) * (x1 - x0));
                }
            }
            return hp;
        }

        private static double[] SquareIntegral(double[] values, int w, int h)
        {
            int iw = w + 1; double[] integral = new double[iw * (h + 1)];
            for (int y = 0; y < h; y++)
            {
                double row = 0;
                for (int x = 0; x < w; x++)
                {
                    double v = values[y * w + x];
                    row += v * v;
                    integral[(y + 1) * iw + x + 1] = integral[y * iw + x + 1] + row;
                }
            }
            return integral;
        }

        private static double RectSum(double[] integral, int iw, int x0, int y0, int x1, int y1)
        {
            return integral[y1 * iw + x1] - integral[y0 * iw + x1] - integral[y1 * iw + x0] + integral[y0 * iw + x0];
        }

        private static int NextPowerOfTwo(int n) { int p = 1; while (p < n) p <<= 1; return p; }

        private static void Fft2D(Complex[] a, int h, int w, bool inverse)
        {
            for (int y = 0; y < h; y++) Fft1D(a, y * w, 1, w, inverse);
            for (int x = 0; x < w; x++) Fft1D(a, x, w, h, inverse);
        }

        private static void Fft1D(Complex[] a, int offset, int stride, int n, bool inverse)
        {
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { Complex t = a[offset + i * stride]; a[offset + i * stride] = a[offset + j * stride]; a[offset + j * stride] = t; }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double angle = 2.0 * Math.PI / len * (inverse ? 1.0 : -1.0);
                Complex wlen = new Complex(Math.Cos(angle), Math.Sin(angle));
                int half = len >> 1;
                for (int i = 0; i < n; i += len)
                {
                    Complex w = Complex.One;
                    for (int j = 0; j < half; j++)
                    {
                        int i1 = offset + (i + j) * stride;
                        int i2 = offset + (i + j + half) * stride;
                        Complex u = a[i1]; Complex v = a[i2] * w;
                        a[i1] = u + v; a[i2] = u - v; w *= wlen;
                    }
                }
            }
            if (inverse) for (int i = 0; i < n; i++) a[offset + i * stride] /= n;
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