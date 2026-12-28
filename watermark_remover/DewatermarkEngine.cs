using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace PixCakeMemExport
{
    internal static class DewatermarkEngine
    {
        private sealed class Noop { }

        public static int FindPixcakePid()
        {
            System.Diagnostics.Process best = null;
            foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcessesByName("pixcake"))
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

        // Process one image. All messages go to log (GUI/console) and to pixcake_dewatermark.log.
        public static bool Run(string input, string original, string output, double threshold, int pid,
            Action<string> log, Action<int, string> progress, Func<bool> cancelled, bool markOnly, out string logPath)
        {
            logPath = null;
            Action<string> safeLog = delegate(string s) { if (log != null) { try { log(s); } catch { } } };
            try
            {
                if (string.IsNullOrEmpty(output)) { safeLog("输出路径为空。"); return false; }
                string outFull;
                string outDir = null;
                List<string> openFailures = new List<string>();
                try
                {
                    outFull = Path.GetFullPath(output);
                    outDir = Path.GetDirectoryName(outFull);
                    if (string.IsNullOrEmpty(outDir)) outDir = Directory.GetCurrentDirectory();
                    Directory.CreateDirectory(outDir);
                }
                catch (Exception ex)
                {
                    safeLog("无法准备输出目录：" + ex.Message);
                    return false;
                }

                // The selected output directory (Downloads/Desktop etc.) may be protected by
                // Windows Controlled Folder Access or contain a read-only/locked old log.
                // Logging must never block watermark removal. Try several safe locations.
                List<string> candidates = new List<string>();
                candidates.Add(Path.Combine(outDir, "pixcake_dewatermark.log"));
                candidates.Add(Path.Combine(outDir, "pixcake_dewatermark_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log"));
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(local)) candidates.Add(Path.Combine(Path.Combine(local, "PixCakeMemExport"), "pixcake_dewatermark.log"));
                candidates.Add(Path.Combine(Path.Combine(Path.GetTempPath(), "PixCakeMemExport"), "pixcake_dewatermark.log"));
                candidates.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pixcake_dewatermark.log"));

                StreamWriter writer = null;
                foreach (string candidate in candidates)
                {
                    try
                    {
                        string d = Path.GetDirectoryName(candidate);
                        if (!string.IsNullOrEmpty(d)) Directory.CreateDirectory(d);
                        FileStream fs = new FileStream(candidate, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                        writer = new StreamWriter(fs, new UTF8Encoding(false));
                        logPath = candidate;
                        break;
                    }
                    catch (Exception ex) { openFailures.Add(candidate + " -> " + ex.GetType().Name + ": " + ex.Message); }
                }
                try
                {
                    Action<string> L = delegate(string s)
                    {
                        if (writer != null)
                        {
                            try { writer.WriteLine(s); writer.Flush(); } catch { }
                        }
                        safeLog(s);
                    };
                    if (writer == null)
                    {
                        L("警告：日志文件无法写入，运行日志仍显示在界面/控制台。已尝试以下位置：");
                        foreach (string f in openFailures) L("  " + f);
                    }
                    else if (openFailures.Count > 0)
                    {
                        L("提示：首选日志位置不可写，已改用：" + logPath);
                        foreach (string f in openFailures) L("  不可写: " + f);
                    }
                    return RunCore(input, original, outFull, threshold, pid, L,
                        progress != null ? progress : delegate(int p, string m) { },
                        cancelled != null ? cancelled : delegate { return false; }, markOnly);
                }
                finally
                {
                    if (writer != null) { try { writer.Flush(); writer.Dispose(); } catch { } }
                }
            }
            catch (Exception ex)
            {
                safeLog("去水印过程发生异常：" + ex.ToString());
                return false;
            }
        }

        private static bool RunCore(string input, string original, string output, double threshold, int pid,
            Action<string> L, Action<int, string> progress, Func<bool> cancelled, bool markOnly)
        {
            L("===== PixCake 预览水印去除 v1.2.4 =====");
            L("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            L("输入带水印图片: " + (string.IsNullOrEmpty(input) ? "(空)" : Path.GetFullPath(input)));
            if (string.IsNullOrEmpty(input) || !File.Exists(input)) { L("失败：输入图片不存在。"); return false; }
            if (string.Equals(Path.GetFullPath(input), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
            { L("失败：输出路径不能和输入图片相同。"); return false; }
            L("原图（可选，匹配用）: " + (string.IsNullOrEmpty(original) ? "(未提供)" : Path.GetFullPath(original)));
            L("输出: " + Path.GetFullPath(output));
            L("阈值: " + threshold.ToString("0.##", CultureInfo.InvariantCulture) + "%");
            int iw, ih;
            byte[] inputRgb = LoadRgb24(input, out iw, out ih);
            L("输入图片尺寸: " + iw.ToString() + "×" + ih.ToString());

            // v1.2: The dark watermark on this PC can be removed WITHOUT D and without
            // the original/PixCake. Use the embedded generic templates for previews.
            bool canMark = (iw == 2000 && ih == 3000) || (iw == 2160 && ih == 2880);
            if (markOnly)
            {
                if (!canMark) { L("失败：红框标记目前支持 2000×3000 或 2160×2880 预览图。"); return false; }
                L("模式: 只标记水印位置（红框），不修改图片像素；不依赖原图/D/PixCake。");
                return SaveMarked(inputRgb, iw, ih, output, L);
            }
            if (iw == 2000 && ih == 3000)
            {
                L("去水印方式: 内置通用深色水印模板（不依赖原图、不依赖水印参照 D、不要求 PixCake 运行）");
                L("说明：已跳过 A/D 精确反算，直接根据上传图片自身的水印对比度估计透明度并反向淡化。");
                return SaveGeneric(inputRgb, iw, ih, output, L);
            }

            if (string.IsNullOrEmpty(original) || !File.Exists(original))
            { L("失败：输入不是 2000×3000，通用模板不适用；需要上传原图、保持 PixCake 运行以使用 A/D 精确方式。"); return false; }

            OriginalReference origRef = OriginalReference.Load(original);
            PreviewMeta meta = PixCakeMeta.InferFromOriginal(original, origRef.Width, origRef.Height);
            if (meta == null) { L("失败：无法根据原图推算预览尺寸。"); return false; }
            int scanW = meta.Width, scanH = meta.Height;
            L("原图尺寸: " + origRef.Width.ToString() + "×" + origRef.Height.ToString());
            L("按原图推算的扫描尺寸: " + scanW.ToString() + "×" + scanH.ToString());
            if (iw != scanW || ih != scanH)
            {
                L("失败：输入图片尺寸与当前预览层级不一致。需要 " + scanW.ToString() + "×" + scanH.ToString() + "，实际 " + iw.ToString() + "×" + ih.ToString() + "。");
                L("请上传 PixCakeMemExport 导出的 2000×3000 等预览尺寸图片；原图只用于“原图（匹配用）”，不要把它当成待去水印图片。");
                return false;
            }

            if (pid <= 0) pid = FindPixcakePid();
            if (pid <= 0) { L("失败：未找到 pixcake.exe。请先打开 PixCake 并载入当前图片。"); return false; }
            L("PixCake PID: " + pid.ToString());
            using (MemorySession mem = MemorySession.Open(pid))
            {
                L("已只读连接 PixCake 内存。");
                ScanResult r = AutoScanner.Scan(mem, scanW, scanH,
                    delegate(string msg, int pct, int max) { if (progress != null) progress(pct, msg); },
                    cancelled, null, origRef, threshold);
                if (cancelled()) { L("扫描已取消。"); return false; }
                L("扫描摘要: " + r.Summary);
                if (!string.IsNullOrEmpty(r.Diagnostics))
                {
                    L("---- 扫描诊断 ----");
                    foreach (string line in r.Diagnostics.Replace("\r\n", "\n").Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)) L("  " + line);
                }
                ImageGroup clean = r.Original != null ? r.Original : r.Best;
                if (clean == null || clean.Rep == null || clean.Rep.Rgb == null)
                { L("失败：扫描未找到可用的无水印原图 A。"); return false; }
                L("无水印原图 A: " + clean.Rep.AddressHex + " | " + clean.Rep.Format + " | " + clean.Rep.Width.ToString() + "×" + clean.Rep.Height.ToString());
                if (r.WatermarkReference == null || r.WatermarkReference.Rep == null || r.WatermarkReference.Rep.Rgb == null)
                {
                    L("失败：缺少带水印原图 D（或当前原图对应的 watermark_templates 模板）。");
                    L("原因说明：当前照片的带水印原图参照不在内存里，也没有按原图 SHA-256 保存的模板，因此无法精确反算这层预览水印。");
                    L("已找到无水印原图 A，但没有 D，不能使用公式 E=255-(255-C)*(255-A)/(255-D)。");
                    return false;
                }
                L("带水印原图 D: " + r.WatermarkReference.Rep.AddressHex + " | " + r.WatermarkReference.Rep.Format + " | " + r.WatermarkReference.Rep.Width.ToString() + "×" + r.WatermarkReference.Rep.Height.ToString());
                if (clean.Rep.Width != iw || clean.Rep.Height != ih || r.WatermarkReference.Rep.Width != iw || r.WatermarkReference.Rep.Height != ih)
                { L("失败：输入图片与内存参照 A/D 的尺寸不一致。"); return false; }
                L("正在按 A/D 参照反算预览水印...");
                byte[] cleanRgb = AutoScanner.RemoveWhiteWatermark(inputRgb, clean.Rep.Rgb, r.WatermarkReference.Rep.Rgb);
                if (cleanRgb == null) { L("失败：去水印计算返回空（参照尺寸或像素长度不一致）。"); return false; }
                try
                {
                    string outDir = Path.GetDirectoryName(output);
                    if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                    using (Bitmap bmp = ImageMath.CreateBitmapFromRgb(cleanRgb, iw, ih)) bmp.Save(output, ImageFormat.Png);
                }
                catch (UnauthorizedAccessException ex)
                {
                    L("失败：输出文件写入被拒绝：" + Path.GetFullPath(output));
                    L("原因：" + ex.Message);
                    L("请点击“选择输出位置”改到可写目录（例如 D:\\安装包\\导出结果），不要输出到被 Windows 保护的 Downloads 等目录；或用记事本另存日志。");
                    return false;
                }
                catch (Exception ex)
                {
                    L("失败：输出 PNG 写入失败：" + ex.Message);
                    return false;
                }
                L("成功：已写入无水印 PNG：" + Path.GetFullPath(output));
                L("像素 SHA-256：" + ImageMath.Sha256Hex(cleanRgb));
                return true;
            }
        }

        private static bool SaveMarked(byte[] inputRgb, int iw, int ih, string output, Action<string> L)
        {
            string info;
            byte[] marked = GenericWatermarkRemover.CreateMarked(inputRgb, iw, ih, out info);
            if (!string.IsNullOrEmpty(info)) L(info);
            if (marked == null) { L("失败：红框标记没有生成结果。"); return false; }
            return SavePng(marked, iw, ih, output, L);
        }

        private static bool SavePng(byte[] pixels, int iw, int ih, string output, Action<string> L)
        {
            try
            {
                string outDir = Path.GetDirectoryName(output);
                if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                using (Bitmap bmp = ImageMath.CreateBitmapFromRgb(pixels, iw, ih)) bmp.Save(output, ImageFormat.Png);
            }
            catch (UnauthorizedAccessException ex)
            {
                L("失败：输出文件写入被拒绝：" + Path.GetFullPath(output));
                L("原因：" + ex.Message);
                L("请点击“选择输出位置”改到可写目录（例如 D:\\安装包\\导出结果）。");
                return false;
            }
            catch (Exception ex)
            {
                L("失败：输出 PNG 写入失败：" + ex.Message);
                return false;
            }
            L("成功：已写入 PNG：" + Path.GetFullPath(output));
            L("像素 SHA-256：" + ImageMath.Sha256Hex(pixels));
            return true;
        }

        private static bool SaveGeneric(byte[] inputRgb, int iw, int ih, string output, Action<string> L)
        {
            string info;
            byte[] clean = GenericWatermarkRemover.TryRemove(inputRgb, iw, ih, out info);
            if (!string.IsNullOrEmpty(info)) L(info);
            if (clean == null) { L("失败：通用去水印没有生成结果。"); return false; }
            try
            {
                string outDir = Path.GetDirectoryName(output);
                if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                using (Bitmap bmp = ImageMath.CreateBitmapFromRgb(clean, iw, ih)) bmp.Save(output, ImageFormat.Png);
            }
            catch (UnauthorizedAccessException ex)
            {
                L("失败：输出文件写入被拒绝：" + Path.GetFullPath(output));
                L("原因：" + ex.Message);
                L("请点击“选择输出位置”改到可写目录（例如 D:\\安装包\\导出结果）。");
                return false;
            }
            catch (Exception ex)
            {
                L("失败：输出 PNG 写入失败：" + ex.Message);
                return false;
            }
            L("成功：已写入无水印 PNG：" + Path.GetFullPath(output));
            L("像素 SHA-256：" + ImageMath.Sha256Hex(clean));
            return true;
        }
    }
}