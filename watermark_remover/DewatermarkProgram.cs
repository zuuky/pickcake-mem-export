using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

[assembly: System.Reflection.AssemblyTitle("PixCake Preview Watermark Remover")]
[assembly: System.Reflection.AssemblyDescription("Removes the tiled preview watermark from exported PixCake 10.0.5.x images using the clean and watermarked original references in PixCake memory.")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

namespace PixCakeMemExport
{
    internal static class DewatermarkProgram
    {
        private static string GetArg(string[] args, string name, string def)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return def;
        }

        private static bool HasArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static int FindPixcakePid()
        {
            Process best = null;
            foreach (Process p in Process.GetProcessesByName("pixcake"))
            {
                try { if (best == null || p.WorkingSet64 > best.WorkingSet64) { if (best != null) best.Dispose(); best = p; } else p.Dispose(); }
                catch { try { p.Dispose(); } catch { } }
            }
            int pid = best == null ? 0 : best.Id;
            if (best != null) best.Dispose();
            return pid;
        }

        private static byte[] LoadRgb24(string path, out int width, out int height)
        {
            using (Bitmap loaded = new Bitmap(path))
            {
                width = loaded.Width; height = loaded.Height;
                using (Bitmap bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp)) g.DrawImage(loaded, new Rectangle(0, 0, width, height));
                    BitmapData bd = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                    try
                    {
                        byte[] data = new byte[bd.Stride * height];
                        Marshal.Copy(bd.Scan0, data, 0, data.Length);
                        byte[] rgb = new byte[checked(width * height * 3)];
                        for (int y = 0; y < height; y++)
                        {
                            int si = y * bd.Stride;
                            int di = y * width * 3;
                            for (int x = 0; x < width; x++)
                            {
                                rgb[di + x * 3] = data[si + x * 3 + 2];
                                rgb[di + x * 3 + 1] = data[si + x * 3 + 1];
                                rgb[di + x * 3 + 2] = data[si + x * 3];
                            }
                        }
                        return rgb;
                    }
                    finally { bmp.UnlockBits(bd); }
                }
            }
        }

        private static string Usage()
        {
            return "PixCakeDewatermark.exe 1.0 - 专门去除当前 PixCake 10.0.5.x 的预览水印\n\n" +
                "用法：\n" +
                "  PixCakeDewatermark.exe --input \"带水印的导出图.png\" --original \"原图.jpg\" --out \"无水印.png\"\n\n" +
                "说明：\n" +
                "  --input     已由 PixCakeMemExport 导出、仍带预览水印的图片（PNG/JPG/BMP）。\n" +
                "  --original  当前图片对应的原图文件。程序读取 PixCake 内存，找到同一张照片的\n" +
                "              无水印原图与带水印原图两个参照，再用它们精确反算输入图的水印像素。\n" +
                "  --out       输出的无水印 PNG 路径。\n" +
                "  --pid N     可选：指定 pixcake.exe 的进程号；默认选内存占用最大的实例。\n" +
                "  --threshold N  可选：原图匹配阈值百分比，默认 10。\n\n" +
                "要求：PixCake 仍在运行，当前图片的原图/带水印原图参照还在内存中；\n" +
                "      输入图片尺寸必须与当前内存中的原图一致。只支持 PixCake 10.0.5.x。";
        }

        [STAThread]
        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
            if (args.Length == 0 || HasArg(args, "--help") || HasArg(args, "-h")) { Console.WriteLine(Usage()); return args.Length == 0 ? 1 : 0; }
            string input = GetArg(args, "--input", "");
            string original = GetArg(args, "--original", "");
            string output = GetArg(args, "--out", "");
            if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(original) || string.IsNullOrEmpty(output))
            { Console.Error.WriteLine("缺少参数。\n\n" + Usage()); return 1; }
            double threshold = 10.0;
            string ts = GetArg(args, "--threshold", "10");
            if (!double.TryParse(ts, NumberStyles.Float, CultureInfo.InvariantCulture, out threshold) || threshold < 0.1 || threshold > 100.0)
            { Console.Error.WriteLine("--threshold 必须是 0.1 到 100 的百分比。"); return 1; }
            int pid = 0; int.TryParse(GetArg(args, "--pid", "0"), out pid);
            if (pid <= 0) pid = FindPixcakePid();
            if (pid <= 0) { Console.Error.WriteLine("未找到 pixcake.exe。请保持 PixCake 打开并载入当前图片。"); return 1; }
            OriginalReference origRef = OriginalReference.Load(original);
            int iw, ih; byte[] inputRgb = LoadRgb24(input, out iw, out ih);
            if (iw != origRef.Width || ih != origRef.Height)
            { Console.Error.WriteLine("输入图片尺寸 " + iw + "×" + ih + " 与原图 " + origRef.Width + "×" + origRef.Height + " 不一致。"); return 1; }
            using (MemorySession mem = MemorySession.Open(pid))
            {
                Console.WriteLine("正在读取 PixCake 内存，寻找无水印原图和带水印原图参照（PID " + pid + "）...");
                ScanResult r = AutoScanner.Scan(mem, origRef.Width, origRef.Height,
                    delegate(string msg, int pct, int max) { },
                    delegate { return false; }, null, origRef, threshold);
                if (r.Original == null || r.WatermarkReference == null)
                {
                    Console.Error.WriteLine("未找到完整的水印参照：需要同一内存中的无水印原图(A)和带水印原图(D)。");
                    Console.Error.WriteLine("扫描摘要：" + r.Summary);
                    return 2;
                }
                if (r.Original.Rep.Width != iw || r.Original.Rep.Height != ih)
                { Console.Error.WriteLine("内存参照尺寸与输入图片不一致。"); return 2; }
                Console.WriteLine("已找到无水印原图 A @ " + r.Original.Rep.AddressHex + "；带水印原图 D @ " + r.WatermarkReference.Rep.AddressHex);
                Console.WriteLine("正在去除预览水印（白色半透明叠加反算）...");
                byte[] clean = AutoScanner.RemoveWhiteWatermark(inputRgb, r.Original.Rep.Rgb, r.WatermarkReference.Rep.Rgb);
                if (clean == null) { Console.Error.WriteLine("去水印失败：参照尺寸或像素长度不一致。"); return 2; }
                string outDir = Path.GetDirectoryName(Path.GetFullPath(output));
                if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                using (Bitmap bmp = ImageMath.CreateBitmapFromRgb(clean, iw, ih))
                {
                    bmp.Save(output, ImageFormat.Png);
                }
                Console.WriteLine("已写入无水印 PNG：" + Path.GetFullPath(output));
                Console.WriteLine("像素 SHA-256：" + ImageMath.Sha256Hex(clean));
                return 0;
            }
        }
    }
}
