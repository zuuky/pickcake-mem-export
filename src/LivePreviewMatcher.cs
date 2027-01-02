using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;

namespace PixCakeMemExport
{
    /// <summary>Result of matching the extracted candidates against PixCake's live window.</summary>
    public sealed class LivePreviewMatch
    {
        public bool Captured;
        public bool PhotoLocated;
        public bool Applied;
        public bool DisplayIsOriginal;
        public double DisplayOriginalErrorPercent;
        public string ChosenSha256;
        public double Score;
        public double GrayCorrelation;
        public double EdgeCorrelation;
        public double ColorResidual;
        public double Margin;
        public string Note = "";
    }

    /// <summary>
    /// Orders candidates by what PixCake is actually showing. The live window is
    /// captured read-only with PrintWindow at physical resolution; the photo rectangle
    /// is located from image structure and every candidate is resized to it and scored
    /// by grayscale structure, edge structure and color residual. The displayed photo
    /// is also compared with the original signature; a view that still matches the
    /// original is reported as unedited. This never writes to PixCake and never modifies
    /// the extracted pixels. When no frame matches the live view, or the view cannot be
    /// read, the caller must not publish the unverified frames.
    /// </summary>
    internal static class LivePreviewMatcher
    {
        private const uint PW_RENDERFULLCONTENT = 2;
        private const int ComparisonHeight = 320;
        private const double MinGrayCorrelation = 0.90;
        private const double MinEdgeCorrelation = 0.55;
        private const double TieScoreMargin = 0.005;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);
        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        public static bool TryRank(List<ScannedImage> candidates, int pid, out LivePreviewMatch result)
        {
            return TryRank(candidates, pid, null, out result);
        }

        public static bool TryRank(List<ScannedImage> candidates, int pid, float[] originalSignature, out LivePreviewMatch result)
        {
            result = new LivePreviewMatch();
            result.DisplayOriginalErrorPercent = -1.0;
            if (candidates == null || candidates.Count == 0) return false;
            Bitmap capture = null;
            try
            {
                string error;
                if (!TryCaptureWindow(pid, out capture, out error))
                {
                    result.Note = "无法读取 PixCake 当前窗口画面"
                        + (string.IsNullOrEmpty(error) ? "" : "（" + error + "）") + "。";
                    return false;
                }
                result.Captured = true;
                byte[] captureRgb = BitmapToRgb24(capture);
                double aspect = (double)candidates[0].Width / Math.Max(1, candidates[0].Height);
                Rectangle photo;
                if (!TryFindPhotoRectangle(captureRgb, capture.Width, capture.Height, aspect, out photo))
                {
                    result.Note = "未能在 PixCake 窗口画面中定位当前照片。";
                    return false;
                }
                result.PhotoLocated = true;
                // Both the displayed photo and every candidate must go through the same
                // resampler. Mixing GDI+ bicubic for one side with bilinear for the other
                // adds aliasing that narrows the gap between distinct edit states.
                int dh = ComparisonHeight;
                int dw = Math.Max(32, (int)Math.Round(dh * (double)photo.Width / photo.Height));
                byte[] photoRgb = CropRgb24(captureRgb, capture.Width, capture.Height, photo);
                byte[] display = ResizeRgb24(photoRgb, photo.Width, photo.Height, dw, dh);
                if (originalSignature != null && originalSignature.Length == 48 * 36 * 3)
                    result.DisplayOriginalErrorPercent = DisplaySignatureError(photoRgb, photo.Width, photo.Height, originalSignature);
                int count = candidates.Count;
                double[] scores = new double[count];
                double[] grays = new double[count];
                double[] edges = new double[count];
                double[] residuals = new double[count];
                int best = -1;
                for (int i = 0; i < count; i++)
                {
                    scores[i] = double.NegativeInfinity;
                    residuals[i] = 255.0;
                    ScannedImage candidate = candidates[i];
                    if (candidate == null || candidate.Rgb == null || candidate.Width <= 0 || candidate.Height <= 0) continue;
                    if ((long)candidate.Width * candidate.Height * 3 > candidate.Rgb.LongLength) continue;
                    byte[] resized = ResizeRgb24(candidate.Rgb, candidate.Width, candidate.Height, dw, dh);
                    double gray, edge, residual;
                    double score = ScoreRgb24(resized, display, dw, dh, out gray, out edge, out residual);
                    scores[i] = score; grays[i] = gray; edges[i] = edge; residuals[i] = residual;
                    if (best < 0 || score > scores[best]) best = i;
                }
                if (best < 0 || grays[best] < MinGrayCorrelation || edges[best] < MinEdgeCorrelation)
                {
                    if (result.DisplayOriginalErrorPercent >= 0.0 && result.DisplayOriginalErrorPercent <= 2.0)
                    {
                        result.DisplayIsOriginal = true;
                        result.Note = "PixCake 当前画面与未编辑原图基本一致，尚未生成编辑预览。";
                    }
                    else
                    {
                        result.Note = "PixCake 当前画面与内存候选不够相似（可能正在显示其它图片或编辑预览尚未生成），未采用这些候选。";
                    }
                    return false;
                }
                int top = best;
                bool tie = false;
                for (int i = 0; i < count; i++)
                {
                    if (i == top || double.IsNegativeInfinity(scores[i])) continue;
                    if (scores[top] - scores[i] > TieScoreMargin) continue;
                    if (MaxAddress(candidates[i]) > MaxAddress(candidates[top])) { top = i; tie = true; }
                }
                double second = double.NegativeInfinity;
                for (int i = 0; i < count; i++)
                    if (i != top && scores[i] > second) second = scores[i];
                result.ChosenSha256 = candidates[top].Sha256;
                result.Score = scores[top];
                result.GrayCorrelation = grays[top];
                result.EdgeCorrelation = edges[top];
                result.ColorResidual = residuals[top];
                result.Margin = double.IsNegativeInfinity(second) ? 1.0 : scores[top] - second;
                result.Note = "已按 PixCake 当前显示画面匹配默认候选（结构相关 "
                    + result.GrayCorrelation.ToString("0.000", CultureInfo.InvariantCulture)
                    + "，边缘相关 " + result.EdgeCorrelation.ToString("0.000", CultureInfo.InvariantCulture)
                    + (tie ? "，分数接近时参考较新地址" : "") + "）。";
                if (top != 0)
                {
                    ScannedImage chosen = candidates[top];
                    candidates.RemoveAt(top);
                    candidates.Insert(0, chosen);
                }
                result.Applied = true;
                return true;
            }
            catch (Exception ex)
            {
                result.Note = "画面匹配异常：" + ex.Message + "。";
                return false;
            }
            finally
            {
                if (capture != null) capture.Dispose();
            }
        }

        private static ulong MaxAddress(ScannedImage image)
        {
            ulong max = 0;
            if (image == null || image.Addresses == null) return max;
            foreach (string text in image.Addresses)
            {
                if (string.IsNullOrEmpty(text)) continue;
                string value = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text.Substring(2) : text;
                ulong parsed;
                if (ulong.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsed) && parsed > max) max = parsed;
            }
            return max;
        }

        private static IntPtr FindMainWindow(int pid)
        {
            try
            {
                Process process = Process.GetProcessById(pid);
                if (!string.Equals(process.ProcessName, "pixcake", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
                IntPtr handle = process.MainWindowHandle;
                if (handle != IntPtr.Zero) return handle;
            }
            catch { return IntPtr.Zero; }
            IntPtr found = IntPtr.Zero;
            try
            {
                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    uint windowPid;
                    GetWindowThreadProcessId(hWnd, out windowPid);
                    if (windowPid != (uint)pid || !IsWindowVisible(hWnd)) return true;
                    found = hWnd;
                    return false;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        internal static bool TryCaptureWindow(int pid, out Bitmap bitmap, out string error)
        {
            bitmap = null; error = null;
            IntPtr hwnd = FindMainWindow(pid);
            if (hwnd == IntPtr.Zero) { error = "未找到 PixCake 主窗口"; return false; }
            if (IsIconic(hwnd)) { error = "窗口已最小化"; return false; }
            IntPtr previous = IntPtr.Zero;
            bool changed = false;
            try
            {
                try { previous = SetThreadDpiAwarenessContext(new IntPtr(-4)); changed = true; }
                catch (EntryPointNotFoundException) { }
                catch (DllNotFoundException) { }
                NativeRect rect;
                if (!GetWindowRect(hwnd, out rect)) { error = "读取窗口位置失败"; return false; }
                int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
                if (width < 200 || height < 200 || width > 16384 || height > 16384) { error = "窗口尺寸不适合读取"; return false; }
                Bitmap bmp = null;
                try
                {
                    bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        IntPtr hdc = g.GetHdc();
                        bool ok;
                        try { ok = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT); }
                        finally { g.ReleaseHdc(hdc); }
                        if (!ok) { bmp.Dispose(); error = "PrintWindow 调用失败"; return false; }
                    }
                    if (!HasVisibleContent(bmp)) { bmp.Dispose(); error = "窗口画面为空"; return false; }
                    bitmap = bmp;
                    return true;
                }
                catch
                {
                    if (bmp != null) bmp.Dispose();
                    throw;
                }
            }
            finally
            {
                if (changed) { try { SetThreadDpiAwarenessContext(previous); } catch { } }
            }
        }

        private static bool HasVisibleContent(Bitmap bitmap)
        {
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                int stride = data.Stride;
                byte[] row = new byte[stride];
                long bright = 0, total = 0;
                for (int y = 0; y < bitmap.Height; y += 8)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), row, 0, stride);
                    for (int x = 0; x < bitmap.Width; x += 8)
                    {
                        int o = x * 3;
                        int lum = (row[o + 2] * 299 + row[o + 1] * 587 + row[o] * 114) / 1000;
                        total++;
                        if (lum > 40) bright++;
                    }
                }
                return total > 0 && bright > total / 100;
            }
            finally { bitmap.UnlockBits(data); }
        }

        private static byte[] BitmapToRgb24(Bitmap bitmap)
        {
            int w = bitmap.Width, h = bitmap.Height;
            byte[] rgb = new byte[w * h * 3];
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                byte[] row = new byte[data.Stride];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, data.Stride);
                    int dst = y * w * 3;
                    for (int x = 0; x < w; x++)
                    {
                        rgb[dst++] = row[x * 3 + 2];
                        rgb[dst++] = row[x * 3 + 1];
                        rgb[dst++] = row[x * 3];
                    }
                }
            }
            finally { bitmap.UnlockBits(data); }
            return rgb;
        }

        private static byte[] CropRgb24(byte[] rgb, int width, int height, Rectangle region)
        {
            byte[] crop = new byte[region.Width * region.Height * 3];
            for (int y = 0; y < region.Height; y++)
            {
                int sy = Math.Min(height - 1, Math.Max(0, region.Y + y));
                int sx = Math.Min(width - 1, Math.Max(0, region.X));
                int count = Math.Min(region.Width, width - sx) * 3;
                if (count <= 0) continue;
                Buffer.BlockCopy(rgb, (sy * width + sx) * 3, crop, y * region.Width * 3, count);
            }
            return crop;
        }

        internal static bool TryFindPhotoRectangle(byte[] rgb, int w, int h, double expectedAspect, out Rectangle photo)
        {
            if (TryFindPhotoByGradient(rgb, w, h, expectedAspect, out photo)) return true;
            // High-detail photos can merge their gradient component with window UI.
            // A brightness rectangle on the dark canvas is a robust second opinion.
            return TryFindPhotoByBrightness(rgb, w, h, expectedAspect, out photo);
        }

        internal static bool TryFindPhotoByGradient(byte[] rgb, int w, int h, double expectedAspect, out Rectangle photo)
        {
            photo = Rectangle.Empty;
            if (rgb == null || rgb.Length < w * h * 3) return false;
            if (w < 200 || h < 200) return false;
            const int scale = 4;
            int sw = w / scale, sh = h / scale;
            if (sw < 40 || sh < 40) return false;
            float[] small = new float[sw * sh];
            for (int sy = 0; sy < sh; sy++)
            {
                for (int sx = 0; sx < sw; sx++)
                {
                    float sum = 0;
                    for (int dy = 0; dy < scale; dy++)
                    {
                        int rowBase = ((sy * scale + dy) * w + sx * scale) * 3;
                        for (int dx = 0; dx < scale; dx++)
                        {
                            int o = rowBase + dx * 3;
                            sum += rgb[o] * 0.299f + rgb[o + 1] * 0.587f + rgb[o + 2] * 0.114f;
                        }
                    }
                    small[sy * sw + sx] = sum / (scale * scale);
                }
            }
            float[] grad = new float[sw * sh];
            for (int y = 1; y < sh - 1; y++)
            {
                for (int x = 1; x < sw - 1; x++)
                {
                    int i = y * sw + x;
                    float gx = -small[i - sw - 1] - 2 * small[i - 1] - small[i + sw - 1]
                        + small[i - sw + 1] + 2 * small[i + 1] + small[i + sw + 1];
                    float gy = -small[i - sw - 1] - 2 * small[i - sw] - small[i - sw + 1]
                        + small[i + sw - 1] + 2 * small[i + sw] + small[i + sw + 1];
                    grad[i] = (float)Math.Sqrt(gx * gx + gy * gy);
                }
            }
            byte[] mask = new byte[sw * sh];
            for (int i = 0; i < mask.Length; i++) if (grad[i] > 12f) mask[i] = 1;
            byte[] temp = new byte[mask.Length];
            for (int y = 0; y < sh; y++)
            {
                for (int x = 0; x < sw; x++)
                {
                    if (mask[y * sw + x] == 0) continue;
                    int x0 = Math.Max(0, x - 2), x1 = Math.Min(sw - 1, x + 2);
                    for (int xx = x0; xx <= x1; xx++) temp[y * sw + xx] = 1;
                }
            }
            byte[] dilated = new byte[mask.Length];
            for (int y = 0; y < sh; y++)
            {
                for (int x = 0; x < sw; x++)
                {
                    if (temp[y * sw + x] == 0) continue;
                    int y0 = Math.Max(0, y - 2), y1 = Math.Min(sh - 1, y + 2);
                    for (int yy = y0; yy <= y1; yy++) dilated[yy * sw + x] = 1;
                }
            }
            int[] labels = new int[sw * sh];
            int[] stack = new int[sw * sh];
            int labelValue = 0, bestArea = 0;
            int bestX0 = 0, bestY0 = 0, bestX1 = 0, bestY1 = 0;
            for (int start = 0; start < dilated.Length; start++)
            {
                if (dilated[start] == 0 || labels[start] != 0) continue;
                labelValue++;
                int top = 0;
                stack[top++] = start;
                labels[start] = labelValue;
                int area = 0, minX = sw, maxX = -1, minY = sh, maxY = -1;
                while (top > 0)
                {
                    int idx = stack[--top];
                    int x = idx % sw, y = idx / sw;
                    area++;
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                    if (x > 0) { int n = idx - 1; if (dilated[n] != 0 && labels[n] == 0) { labels[n] = labelValue; stack[top++] = n; } }
                    if (x + 1 < sw) { int n = idx + 1; if (dilated[n] != 0 && labels[n] == 0) { labels[n] = labelValue; stack[top++] = n; } }
                    if (y > 0) { int n = idx - sw; if (dilated[n] != 0 && labels[n] == 0) { labels[n] = labelValue; stack[top++] = n; } }
                    if (y + 1 < sh) { int n = idx + sw; if (dilated[n] != 0 && labels[n] == 0) { labels[n] = labelValue; stack[top++] = n; } }
                }
                if (minX <= 0 || minY <= 0 || maxX >= sw - 1 || maxY >= sh - 1) continue;
                int boxW = maxX - minX + 1, boxH = maxY - minY + 1;
                double fill = (double)area / (boxW * boxH);
                if (fill < 0.5 || area < 300) continue;
                if (area > bestArea)
                {
                    bestArea = area;
                    bestX0 = minX; bestY0 = minY; bestX1 = maxX; bestY1 = maxY;
                }
            }
            if (bestArea == 0) return false;
            int cx0 = Math.Max(0, bestX0 * scale - 8);
            int cy0 = Math.Max(0, bestY0 * scale - 8);
            int cx1 = Math.Min(w, (bestX1 + 1) * scale + 8);
            int cy1 = Math.Min(h, (bestY1 + 1) * scale + 8);
            if (cx1 - cx0 < 80 || cy1 - cy0 < 80) return false;
            float[] lum = new float[w * h];
            for (int i = 0, o = 0; i < lum.Length; i++, o += 3)
                lum[i] = rgb[o] * 0.299f + rgb[o + 1] * 0.587f + rgb[o + 2] * 0.114f;
            List<float> ring = new List<float>();
            int rpad = 24;
            for (int x = cx0; x < cx1; x += 4)
            {
                for (int y = Math.Max(0, cy0 - rpad); y < cy0; y += 4) ring.Add(lum[y * w + x]);
                for (int y = cy1; y < Math.Min(h, cy1 + rpad); y += 4) ring.Add(lum[y * w + x]);
            }
            for (int y = cy0; y < cy1; y += 4)
            {
                for (int x = Math.Max(0, cx0 - rpad); x < cx0; x += 4) ring.Add(lum[y * w + x]);
                for (int x = cx1; x < Math.Min(w, cx1 + rpad); x += 4) ring.Add(lum[y * w + x]);
            }
            if (ring.Count == 0) return false;
            ring.Sort();
            float background = ring[ring.Count / 2];
            float threshold = background + 6f;
            int innerTop = Math.Min(cy1 - 1, cy0 + 12);
            int innerBottom = Math.Max(innerTop + 1, cy1 - 12);
            int left = -1, right = -1;
            for (int x = cx0; x < cx1; x++)
            {
                float sum = 0;
                for (int y = innerTop; y < innerBottom; y++) sum += lum[y * w + x];
                float mean = sum / Math.Max(1, innerBottom - innerTop);
                if (mean > threshold) { if (left < 0) left = x; right = x; }
            }
            if (left < 0) return false;
            int top2 = -1, bottom = -1;
            for (int y = cy0; y < cy1; y++)
            {
                float sum = 0;
                for (int x = left; x <= right; x++) sum += lum[y * w + x];
                float mean = sum / (right - left + 1);
                if (mean > threshold) { if (top2 < 0) top2 = y; bottom = y; }
            }
            if (top2 < 0) return false;
            int width = right - left + 1, height = bottom - top2 + 1;
            if (width < 80 || height < 80) return false;
            if (expectedAspect > 0.05)
            {
                double aspect = (double)width / height;
                if (aspect < expectedAspect * 0.94 || aspect > expectedAspect * 1.06) return false;
                int aspectHeight = (int)Math.Round(width / expectedAspect);
                if (aspectHeight >= 80 && top2 + aspectHeight <= h)
                {
                    // A photo is displayed with its true aspect. Deriving the height
                    // from the width trims soft shadow/border rows picked up by the
                    // brightness threshold and keeps the comparison pixel-aligned.
                    height = aspectHeight;
                }
            }
            if ((double)width * height < (double)w * h * 0.005) return false;
            photo = new Rectangle(left, top2, width, height);
            return true;
        }

        internal static bool TryFindPhotoByBrightness(byte[] rgb, int w, int h, double expectedAspect, out Rectangle photo)
        {
            photo = Rectangle.Empty;
            if (rgb == null || rgb.Length < w * h * 3) return false;
            if (w < 200 || h < 200 || expectedAspect <= 0.05) return false;
            float[] lum = new float[w * h];
            int[] histogram = new int[256];
            for (int i = 0, o = 0; i < lum.Length; i++, o += 3)
            {
                float value = rgb[o] * 0.299f + rgb[o + 1] * 0.587f + rgb[o + 2] * 0.114f;
                lum[i] = value;
                histogram[(int)value]++;
            }
            int background = 0;
            for (int i = 1; i < 256; i++) if (histogram[i] > histogram[background]) background = i;
            int yTop = h * 12 / 100, yBottom = h * 86 / 100;
            int xMin = w * 2 / 100, xMax = w * 72 / 100;
            if (yBottom <= yTop || xMax <= xMin) return false;
            float columnThreshold = background + 10f;
            int gapLimit = Math.Max(3, w * 4 / 1000);
            int bestStart = -1, bestEnd = -1;
            int x = xMin;
            while (x < xMax)
            {
                if (ColumnMean(lum, w, x, yTop, yBottom) <= columnThreshold) { x++; continue; }
                int start = x, last = x, gap = 0;
                x++;
                while (x < xMax)
                {
                    if (ColumnMean(lum, w, x, yTop, yBottom) > columnThreshold) { last = x; gap = 0; }
                    else { gap++; if (gap > gapLimit) break; }
                    x++;
                }
                if (last - start > bestEnd - bestStart) { bestStart = start; bestEnd = last; }
            }
            if (bestStart < 0) return false;
            int width = bestEnd - bestStart + 1;
            if (width < w * 8 / 100) return false;
            // Find the top edge by walking up from the middle of the photo until the
            // canvas background appears; UI above the canvas stays separated by it.
            int midRow = (yTop + yBottom) / 2;
            float rowThreshold = background + 6f;
            int top = midRow;
            while (top > 0 && RowMean(lum, w, bestStart, bestEnd, top - 1) > rowThreshold) top--;
            if (top < h * 3 / 100) top = h * 3 / 100;
            int height = (int)Math.Round(width / expectedAspect);
            if (height < h * 8 / 100 || top + height > h) return false;
            if (RowMean(lum, w, bestStart, bestEnd, top + height / 2) <= rowThreshold) return false;
            photo = new Rectangle(bestStart, top, width, height);
            return true;
        }

        private static float ColumnMean(float[] lum, int width, int x, int y0, int y1)
        {
            float sum = 0;
            for (int y = y0; y < y1; y++) sum += lum[y * width + x];
            return sum / Math.Max(1, y1 - y0);
        }

        private static float RowMean(float[] lum, int width, int x0, int x1, int y)
        {
            float sum = 0;
            int row = y * width;
            for (int x = x0; x <= x1; x++) sum += lum[row + x];
            return sum / Math.Max(1, x1 - x0 + 1);
        }

        /// <summary>
        /// Compares the displayed photo rectangle with the original photo's 48x36
        /// signature. If the display still matches the original, PixCake has not
        /// produced an edited preview yet.
        /// </summary>
        internal static double DisplaySignatureError(byte[] rgb, int w, int h, float[] signature)
        {
            if (rgb == null || signature == null || signature.Length != 48 * 36 * 3) return -1.0;
            if (w < 16 || h < 16) return -1.0;
            double sum = 0.0;
            int index = 0;
            for (int yy = 0; yy < 36; yy++)
            {
                int y = (int)(((long)yy * h + h / 2) / 36);
                if (y >= h) y = h - 1;
                for (int xx = 0; xx < 48; xx++)
                {
                    int x = (int)(((long)xx * w + w / 2) / 48);
                    if (x >= w) x = w - 1;
                    int o = (y * w + x) * 3;
                    sum += Math.Abs(rgb[o] - signature[index++]);
                    sum += Math.Abs(rgb[o + 1] - signature[index++]);
                    sum += Math.Abs(rgb[o + 2] - signature[index++]);
                }
            }
            return sum / signature.Length * 100.0 / 255.0;
        }

        internal static byte[] ResizeRgb24(byte[] source, int sw, int sh, int dw, int dh)
        {
            byte[] dest = new byte[dw * dh * 3];
            int[] x0 = new int[dw], x1 = new int[dw];
            float[] wx = new float[dw];
            for (int x = 0; x < dw; x++)
            {
                double sx = (x + 0.5) * sw / dw - 0.5;
                int ix = (int)Math.Floor(sx);
                float fx = (float)(sx - ix);
                if (ix < 0) { ix = 0; fx = 0; }
                if (ix >= sw - 1) { ix = sw - 1; fx = 0; }
                x0[x] = ix; x1[x] = Math.Min(sw - 1, ix + 1); wx[x] = fx;
            }
            for (int y = 0; y < dh; y++)
            {
                double sy = (y + 0.5) * sh / dh - 0.5;
                int iy = (int)Math.Floor(sy);
                float fy = (float)(sy - iy);
                if (iy < 0) { iy = 0; fy = 0; }
                if (iy >= sh - 1) { iy = sh - 1; fy = 0; }
                int iy1 = Math.Min(sh - 1, iy + 1);
                int row0 = iy * sw * 3, row1 = iy1 * sw * 3;
                int dstRow = y * dw * 3;
                for (int x = 0; x < dw; x++)
                {
                    int ax = x0[x] * 3, bx = x1[x] * 3;
                    float fx = wx[x], fy0 = 1f - fy, fx0 = 1f - fx;
                    int o00 = row0 + ax, o01 = row0 + bx, o10 = row1 + ax, o11 = row1 + bx;
                    float w00 = fx0 * fy0, w01 = fx * fy0, w10 = fx0 * fy, w11 = fx * fy;
                    int d = dstRow + x * 3;
                    for (int c = 0; c < 3; c++)
                    {
                        float v = source[o00 + c] * w00 + source[o01 + c] * w01
                            + source[o10 + c] * w10 + source[o11 + c] * w11;
                        int iv = (int)(v + 0.5f);
                        if (iv < 0) iv = 0; else if (iv > 255) iv = 255;
                        dest[d + c] = (byte)iv;
                    }
                }
            }
            return dest;
        }

        internal static double ScoreRgb24(byte[] candidate, byte[] display, int w, int h,
            out double gray, out double edge, out double residual)
        {
            int n = w * h;
            float[] lumA = new float[n];
            float[] lumB = new float[n];
            for (int i = 0; i < n; i++)
            {
                int o = i * 3;
                lumA[i] = candidate[o] * 0.299f + candidate[o + 1] * 0.587f + candidate[o + 2] * 0.114f;
                lumB[i] = display[o] * 0.299f + display[o + 1] * 0.587f + display[o + 2] * 0.114f;
            }
            gray = Pearson(lumA, lumB);
            float[] edgeA = new float[n];
            float[] edgeB = new float[n];
            ComputeGradient(lumA, w, h, edgeA);
            ComputeGradient(lumB, w, h, edgeB);
            edge = Pearson(edgeA, edgeB);
            double totalResidual = 0;
            for (int c = 0; c < 3; c++)
            {
                double sx = 0, sy = 0, sxx = 0, sxy = 0;
                for (int i = 0; i < n; i++)
                {
                    double xv = candidate[i * 3 + c], yv = display[i * 3 + c];
                    sx += xv; sy += yv; sxx += xv * xv; sxy += xv * yv;
                }
                double denom = n * sxx - sx * sx;
                double a = Math.Abs(denom) < 1e-9 ? 1.0 : (n * sxy - sx * sy) / denom;
                double b = (sy - a * sx) / n;
                double err = 0;
                for (int i = 0; i < n; i++)
                {
                    double xv = candidate[i * 3 + c];
                    double predicted = a * xv + b;
                    err += Math.Abs(display[i * 3 + c] - predicted);
                }
                totalResidual += err / n;
            }
            residual = totalResidual / 3.0;
            return CombineScore(gray, edge, residual);
        }

        internal static double CombineScore(double gray, double edge, double residual)
        {
            double color = 1.0 - residual / 32.0;
            if (color < 0.0) color = 0.0;
            if (color > 1.0) color = 1.0;
            return gray + edge + color;
        }

        private static double Pearson(float[] a, float[] b)
        {
            int n = a.Length;
            if (n == 0) return 0.0;
            double sa = 0, sb = 0;
            for (int i = 0; i < n; i++) { sa += a[i]; sb += b[i]; }
            double ma = sa / n, mb = sb / n;
            double va = 0, vb = 0, cov = 0;
            for (int i = 0; i < n; i++)
            {
                double da = a[i] - ma, db = b[i] - mb;
                va += da * da; vb += db * db; cov += da * db;
            }
            if (va <= 1e-12 || vb <= 1e-12) return 0.0;
            double r = cov / Math.Sqrt(va * vb);
            if (r < -1.0) r = -1.0; else if (r > 1.0) r = 1.0;
            return r;
        }

        private static void ComputeGradient(float[] lum, int w, int h, float[] output)
        {
            for (int y = 1; y < h - 1; y++)
            {
                int row = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    int i = row + x;
                    float gx = -lum[i - w - 1] - 2f * lum[i - 1] - lum[i + w - 1]
                        + lum[i - w + 1] + 2f * lum[i + 1] + lum[i + w + 1];
                    float gy = -lum[i - w - 1] - 2f * lum[i - w] - lum[i - w + 1]
                        + lum[i + w - 1] + 2f * lum[i + w] + lum[i + w + 1];
                    output[i] = (float)Math.Sqrt(gx * gx + gy * gy);
                }
            }
        }
    }
}
