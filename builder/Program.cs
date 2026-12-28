using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

[assembly: AssemblyTitle("PixCake 内存图片导出器")]
[assembly: AssemblyDescription("从 PixCake 进程内存缓存中提取已编辑图片，支持自动识别和手动参数")]
[assembly: AssemblyProduct("PixCakeMemExport")]
[assembly: AssemblyVersion("2.14.5.0")]
[assembly: AssemblyFileVersion("2.14.5.0")]

namespace PixCakeMemExport
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            bool headless = HasArg(args, "--auto") || HasArg(args, "--manual") || HasArg(args, "--help");
            if (headless) return HeadlessMain(args);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        private static bool HasArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length; i++) if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string GetArg(string[] args, string name, string fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            }
            return fallback;
        }

        private static int FindPixcakePid()
        {
            Process best = null;
            Process[] ps = Process.GetProcessesByName("pixcake");
            foreach (Process p in ps)
            {
                try { if (best == null || p.WorkingSet64 > best.WorkingSet64) best = p; }
                catch { }
            }
            int pid = best != null ? best.Id : 0;
            if (best != null) best.Dispose();
            return pid;
        }

        private static int HeadlessMain(string[] args)
        {
            StringBuilder log = new StringBuilder();
            Action<string> logLine = delegate(string s) { log.AppendLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + s); };
            string outDir = GetArg(args, "--out", Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "导出结果"));
            string logPath = GetArg(args, "--log", Path.Combine(outDir, "pixcake_export_cli.log"));
            int exit = 1;
            try
            {
                if (HasArg(args, "--help"))
                {
                    logLine("PixCakeMemExport.exe 无界面模式（可选）：");
                    logLine("  --auto --original PATH [--original-threshold N] [--pid N] [--out DIR] [--name PREFIX] [--no-jpg] [--no-before] [--no-report] [--no-box-watermarks] [--overwrite] [--log FILE]");
                    logLine("    --no-box-watermarks  不把水印位置用红框标在导出图上（默认会框，仅 2000×3000 模板）");
                    logLine("    --original PATH  必填：当前图片的原图文件；程序由此推算扫描尺寸，不读取缓存元数据");
                    logLine("    --original-threshold N  匹配阈值百分比，默认 15；匹配误差 < N% 的候选才纳入同源家族");
                    logLine("不带参数启动则打开图形界面。");
                    exit = 0;
                }
                else if (HasArg(args, "--auto"))
                {
                    int pid = 0;
                    int.TryParse(GetArg(args, "--pid", "0"), out pid);
                    if (pid <= 0) pid = FindPixcakePid();
                    if (pid <= 0) throw new Exception("未找到 pixcake.exe 进程。");
                    PreviewMeta meta = null;
                    OriginalReference originalRef = null;
                    double originalThreshold = 10.0;
                    string ot = GetArg(args, "--original-threshold", "15");
                    if (!double.TryParse(ot, NumberStyles.Float, CultureInfo.InvariantCulture, out originalThreshold) || originalThreshold < 0.1 || originalThreshold > 100)
                        throw new Exception("--original-threshold 必须是 0.1 到 100 之间的百分比数字（默认 15）。");
                    string originalPath = GetArg(args, "--original", "");
                    if (!string.IsNullOrEmpty(originalPath))
                    {
                        originalRef = OriginalReference.Load(originalPath);
                        logLine("原图参照：" + originalPath + "，尺寸 " + originalRef.Width.ToString() + "×" + originalRef.Height.ToString());
                        // No metadata/cache-directory lookup at all when an original is supplied.
                        meta = PixCakeMeta.InferFromOriginal(originalPath, originalRef.Width, originalRef.Height);
                        if (meta != null) logLine("已按上传原图推算扫描尺寸：" + meta.Width + "×" + meta.Height + "（不读取缓存元数据）。");
                    }
                    else
                    {
                        throw new Exception("自动模式必须用 --original 指定当前图片对应的原图；不再读取缓存元数据。");
                    }
                    if (meta == null) throw new Exception("原图尺寸无效：请用 --original 指定可读取的原图。");
                    logLine("PID=" + pid + "，扫描目标：" + meta.FileName + "，尺寸 " + meta.Width + "×" + meta.Height + "，匹配阈值 " + originalThreshold.ToString("0.##", CultureInfo.InvariantCulture) + "%");
                    using (MemorySession mem = MemorySession.Open(pid))
                    {
                        ScanResult r = AutoScanner.Scan(mem, meta.Width, meta.Height, delegate(string msg, int pct, int max) { }, delegate { return false; }, null, originalRef, originalThreshold);
                        logLine(r.Summary);
                        if (r.OriginalMatched) logLine("已按上传原图内容确认照片簇（原图相似误差 " + (r.OriginalScore * 100.0 / 255.0).ToString("F2", CultureInfo.InvariantCulture) + "%，越小越像）。");
                        else if (r.OriginalScore < double.MaxValue) logLine("原图匹配误差 " + (r.OriginalScore * 100.0 / 255.0).ToString("F2", CultureInfo.InvariantCulture) + "% 未达阈值（当前阈值 " + originalThreshold.ToString("0.##", CultureInfo.InvariantCulture) + "%），可调高 --original-threshold 重试。");
                        int hidden = 0;
                        foreach (ImageGroup g in r.Groups)
                        {
                            if (g.IsBest || g.IsOriginal || g.Role.StartsWith("其他编辑阶段") || g.Role.StartsWith("带水印") || g.Role.StartsWith("干净"))
                                logLine("  " + g.Role + " | " + g.AddressText + " | " + g.FormatText + " | " + g.Note);
                            else hidden++;
                        }
                        if (hidden > 0) logLine("  （另有 " + hidden + " 个内部参照或无关缓存图像已省略）");
                        if (!r.AutoSucceeded || r.Best == null) throw new Exception("自动识别未能确认当前编辑版本；请使用 --manual 指定地址或从 GUI 的候选列表中选择。");
                        ImageGroup chosen = r.Best;
                        Candidate img = chosen.Rep;
                        ExportOptions opt = new ExportOptions();
                        opt.OutputDirectory = outDir;
                        opt.BaseName = GetArg(args, "--name", meta.FileName + "_已编辑_" + meta.Width + "x" + meta.Height);
                        opt.SaveJpeg = !HasArg(args, "--no-jpg");
                        opt.SaveBefore = !HasArg(args, "--no-before") && r.Original != null;
                        opt.SaveReport = !HasArg(args, "--no-report");
                        opt.BoxWatermarks = !HasArg(args, "--no-box-watermarks");
                        opt.Overwrite = HasArg(args, "--overwrite");
                        opt.ProcessId = pid;
                        opt.SourceDescription = chosen.Role + " @ " + chosen.Rep.AddressHex + "（自动识别）";
                        if (r.Original != null && r.Original.Rep != null) opt.WatermarkCleanRgb = r.Original.Rep.Rgb;
                        if (r.WatermarkReference != null && r.WatermarkReference.Rep != null) opt.WatermarkReferenceRgb = r.WatermarkReference.Rep.Rgb;
                        if (opt.SaveBefore)
                        {
                            opt.Original = r.Original.Rep;
                            opt.DiffToOriginal = r.BestOriginalDiff;
                            opt.BeforeBaseName = meta.FileName + "_编辑前对照_" + meta.Width + "x" + meta.Height;
                            opt.ComparisonBaseName = "人脸局部对比_左编辑前_右编辑后";
                        }
                        opt.ReportBaseName = opt.BaseName + "_导出信息";
                        ExportResult er = ExportService.Export(img, opt, logLine);
                        logLine("导出完成：像素 SHA-256 " + er.PixelSha256);
                        exit = 0;
                    }
                }
                else if (HasArg(args, "--manual"))
                {
                    int pid = 0;
                    int.TryParse(GetArg(args, "--pid", "0"), out pid);
                    if (pid <= 0) pid = FindPixcakePid();
                    if (pid <= 0) throw new Exception("未找到 pixcake.exe 进程，请用 --pid 指定。");
                    string addrText = GetArg(args, "--addr", "");
                    string ascii = addrText.Trim();
                    if (ascii.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) ascii = ascii.Substring(2);
                    ulong addr;
                    if (!ulong.TryParse(ascii, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out addr)) throw new Exception("--addr 地址无效，应为十六进制。");
                    int w, h;
                    if (!int.TryParse(GetArg(args, "--width", ""), out w) || !int.TryParse(GetArg(args, "--height", ""), out h) || w <= 0 || h <= 0) throw new Exception("--width / --height 无效。");
                    PixelFormatSpec fmt = ImageMath.GetFormat(GetArg(args, "--format", "RGB24"));
                    if (fmt == null) throw new Exception("--format 无效。可选：" + string.Join(", ", ImageMath.FormatNames()));
                    int stride;
                    string st = GetArg(args, "--stride", "0");
                    if (!int.TryParse(st, out stride) || stride <= 0) stride = checked(w * fmt.Bpp);
                    long total = (long)(h - 1) * stride + (long)w * fmt.Bpp;
                    if (total <= 0 || total > 512L * 1024 * 1024) throw new Exception("读取大小无效。");
                    using (MemorySession mem = MemorySession.Open(pid))
                    {
                        byte[] raw = mem.ReadChunked(addr, (int)total);
                        if (raw == null) throw new Exception("无法读取该地址的内存。");
                        int usedStride;
                        byte[] rgb = ImageMath.NormalizeFromRaw(raw, w, h, stride, HasArg(args, "--bottom-up"), fmt, out usedStride);
                        Candidate c = new Candidate();
                        c.Address = addr; c.Width = w; c.Height = h; c.Format = fmt.Name; c.Bpp = fmt.Bpp; c.Stride = usedStride;
                        c.Rgb = rgb; c.Hash = ImageMath.Sha256Hex(rgb); c.FromManual = true;
                        ExportOptions opt = new ExportOptions();
                        opt.OutputDirectory = outDir;
                        opt.BaseName = GetArg(args, "--name", "pixcake_手动_" + w + "x" + h);
                        opt.SaveJpeg = !HasArg(args, "--no-jpg");
                        opt.SaveBefore = false;
                        opt.SaveReport = !HasArg(args, "--no-report");
                        opt.BoxWatermarks = !HasArg(args, "--no-box-watermarks");
                        opt.Overwrite = HasArg(args, "--overwrite");
                        opt.ProcessId = pid;
                        opt.SourceDescription = "手动参数 @ 0x" + addr.ToString("X") + "（" + fmt.Name + "）";
                        opt.ReportBaseName = opt.BaseName + "_导出信息";
                        ExportResult er = ExportService.Export(c, opt, logLine);
                        logLine("导出完成：像素 SHA-256 " + er.PixelSha256);
                        exit = 0;
                    }
                }
            }
            catch (Exception ex)
            {
                logLine("失败：" + ex.Message);
                if (ex.StackTrace != null) logLine(ex.StackTrace);
                exit = 1;
            }
            try
            {
                string ld = Path.GetDirectoryName(Path.GetFullPath(logPath));
                if (!string.IsNullOrEmpty(ld)) Directory.CreateDirectory(ld);
                File.AppendAllText(logPath, log.ToString(), new UTF8Encoding(false));
            }
            catch { }
            return exit;
        }
    }
}
