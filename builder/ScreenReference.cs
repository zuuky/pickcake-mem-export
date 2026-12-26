using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.IO;
using System.Threading;

namespace PixCakeMemExport
{
    // Offline screen-reference matcher. It is only a tie-break aid for choosing which
    // photo cluster is on screen; memory-only scanning still supplies the exported pixels.
    public sealed class ScreenReference
    {
        private const int RefW = 384;
        private const int GridW = 16;
        private const int GridH = 12;
        private int W, H;
        private int[] ir, ig, ib;

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);

        public static ScreenReference CaptureWindow(int pid)
        {
            try
            {
                Process p = Process.GetProcessById(pid);
                IntPtr hwnd = p.MainWindowHandle;
                if (hwnd == IntPtr.Zero) return null;
                // The user may have other windows over PixCake. Bring PixCake forward while
                // the exporter is transparent, take the reference, then the GUI is restored.
                ShowWindow(hwnd, 5);
                SetForegroundWindow(hwnd);
                Thread.Sleep(350);
                RECT r; if (!GetWindowRect(hwnd, out r)) return null;
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                if (w < 200 || h < 200) return null;
                // This process is DPI-unaware: GetWindowRect is virtualized (e.g. 1.5x)
                // while CopyFromScreen works in physical pixels. Scale the rect to the
                // window's actual DPI so the grab matches the whole PixCake window.
                double scaleDpi = 1.0;
                try { uint dpi = GetDpiForWindow(hwnd); if (dpi >= 48 && dpi <= 480) scaleDpi = dpi / 96.0; } catch { }
                int sx = (int)Math.Round(r.Left * scaleDpi), sy = (int)Math.Round(r.Top * scaleDpi);
                int sw = (int)Math.Round(w * scaleDpi), sh = (int)Math.Round(h * scaleDpi);
                using (Bitmap shot = new Bitmap(sw, sh, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(shot))
                        g.CopyFromScreen(sx, sy, 0, 0, new Size(sw, sh), CopyPixelOperation.SourceCopy);
                    return new ScreenReference(shot);
                }
            }
            catch { return null; }
        }

        public ScreenReference(Bitmap shot)
        {
            try
            {
                double scale = Math.Min(1.0, (double)RefW / shot.Width);
                W = Math.Max(32, (int)Math.Round(shot.Width * scale));
                H = Math.Max(24, (int)Math.Round(shot.Height * scale));
                using (Bitmap small = new Bitmap(W, H, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(shot, new Rectangle(0, 0, W, H));
                    }
                    BitmapData bd = small.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                    try
                    {
                        int rb = bd.Stride;
                        byte[] data = new byte[rb * H];
                        Marshal.Copy(bd.Scan0, data, 0, data.Length);
                        int stride = W + 1;
                        ir = new int[stride * (H + 1)]; ig = new int[stride * (H + 1)]; ib = new int[stride * (H + 1)];
                        for (int y = 0; y < H; y++)
                        {
                            int pr = 0, pg = 0, pb = 0;
                            for (int x = 0; x < W; x++)
                            {
                                int o = y * rb + x * 3;
                                // Integral image formula needs the single source pixel,
                                // not a running row prefix.
                                pb = data[o]; pg = data[o + 1]; pr = data[o + 2];
                                int i = (y + 1) * stride + x + 1;
                                int up = y * stride + x + 1;
                                int left = (y + 1) * stride + x;
                                int ul = y * stride + x;
                                ir[i] = ir[up] + ir[left] - ir[ul] + pr;
                                ig[i] = ig[up] + ig[left] - ig[ul] + pg;
                                ib[i] = ib[up] + ib[left] - ib[ul] + pb;
                            }
                        }
                    }
                    finally { small.UnlockBits(bd); }
                }
            }
            catch { W = 0; H = 0; ir = ig = ib = null; }
        }

        private static double RectMean(int[] integral, int stride, int x1, int y1, int x2, int y2)
        {
            if (x2 <= x1 || y2 <= y1) return 0;
            long s = (long)integral[y2 * stride + x2] - integral[y1 * stride + x2] - integral[y2 * stride + x1] + integral[y1 * stride + x1];
            return s / (double)((x2 - x1) * (y2 - y1));
        }

        // Returns the best mean absolute RGB difference between a candidate photo
        // thumbnail and any plausible on-screen photo rectangle. Lower is better.
        public double MatchScore(float[] sig, int srcW, int srcH)
        {
            if (W <= 0 || H <= 0 || sig == null || srcW <= 0 || srcH <= 0) return double.MaxValue;
            // 16 x 12 block averages from the scanner's 48 x 36 signature.
            double[] c = new double[GridW * GridH * 3];
            int p = 0;
            for (int gy = 0; gy < GridH; gy++)
            {
                for (int gx = 0; gx < GridW; gx++)
                {
                    double sr = 0, sg = 0, sb = 0; int cnt = 0;
                    for (int dy = 0; dy < 3; dy++)
                    {
                        int yy = gy * 3 + dy;
                        for (int dx = 0; dx < 3; dx++)
                        {
                            int xx = gx * 3 + dx;
                            int o = (yy * 48 + xx) * 3;
                            sr += sig[o]; sg += sig[o + 1]; sb += sig[o + 2]; cnt++;
                        }
                    }
                    c[p++] = sr / cnt; c[p++] = sg / cnt; c[p++] = sb / cnt;
                }
            }
            double aspect = (double)srcW / srcH;
            double best = double.MaxValue;
            int stride = W + 1;
            for (double wf = 0.28; wf <= 0.86; wf += 0.02)
            {
                double rw = wf * W, rh = rw / aspect;
                if (rh > H * 0.94) continue;
                for (double xf = 0.0; xf <= 0.24; xf += 0.02)
                {
                    double x0 = xf * W;
                    if (x0 + rw > W + 0.5) continue;
                    for (double yf = 0.0; yf <= 0.28; yf += 0.02)
                    {
                        double y0 = yf * H;
                        if (y0 + rh > H + 0.5) continue;
                        double err = 0; int ci = 0;
                        for (int gy = 0; gy < GridH; gy++)
                        {
                            int ya = (int)Math.Round(y0 + rh * gy / GridH);
                            int yb = (int)Math.Round(y0 + rh * (gy + 1) / GridH);
                            if (yb <= ya) yb = ya + 1;
                            if (yb > H) yb = H; if (ya < 0) ya = 0; if (ya >= yb) { err = double.MaxValue; break; }
                            for (int gx = 0; gx < GridW; gx++)
                            {
                                int xa = (int)Math.Round(x0 + rw * gx / GridW);
                                int xb = (int)Math.Round(x0 + rw * (gx + 1) / GridW);
                                if (xb <= xa) xb = xa + 1;
                                if (xb > W) xb = W; if (xa < 0) xa = 0; if (xa >= xb) { err = double.MaxValue; break; }
                                err += Math.Abs(c[ci++] - RectMean(ir, stride, xa, ya, xb, yb));
                                err += Math.Abs(c[ci++] - RectMean(ig, stride, xa, ya, xb, yb));
                                err += Math.Abs(c[ci++] - RectMean(ib, stride, xa, ya, xb, yb));
                            }
                            if (err == double.MaxValue) break;
                        }
                        if (err == double.MaxValue) continue;
                        err /= (GridW * GridH * 3);
                        if (err < best) best = err;
                    }
                }
            }
            return best;
        }
    }
}
