using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Text;

namespace PixCakeMemExport
{
    public class ExportOptions
    {
        public string OutputDirectory;
        public string BaseName;
        public bool SaveJpeg = true;
        public bool SaveBefore = true;
        public bool SaveReport = true;
        public bool BoxWatermarks;
        public byte[] WatermarkCleanRgb;
        public byte[] WatermarkReferenceRgb;
        public bool Overwrite;
        public int ProcessId;
        public string SourceDescription = "";
        public Candidate Original;
        public DiffInfo DiffToOriginal;
        public string BeforeBaseName;
        public string ComparisonBaseName;
        public string ReportBaseName;
    }

    public class ExportResult
    {
        public List<string> Files = new List<string>();
        public string BaseName;
        public string PixelSha256;
    }

    public static class ExportService
    {
        public static ExportResult Export(Candidate image, ExportOptions opt, Action<string> log)
        {
            if (image == null) throw new InvalidOperationException("没有可导出的图像。");
            if (string.IsNullOrEmpty(opt.BaseName)) throw new ArgumentException("文件名前缀不能为空。");
            string dir = Path.GetFullPath(opt.OutputDirectory);
            Directory.CreateDirectory(dir);
            string baseName = SanitizeName(opt.BaseName.Trim());
            baseName = StripKnownExtension(baseName);
            ExportResult result = new ExportResult();
            result.BaseName = baseName;
            byte[] exportRgb = image.Rgb;
            if (opt.BoxWatermarks)
            {
                string boxInfo;
                byte[] marked = GenericWatermarkRemover.CreateMarked(image.Rgb, image.Width, image.Height, opt.WatermarkCleanRgb, opt.WatermarkReferenceRgb, out boxInfo);
                if (marked != null)
                {
                    exportRgb = marked;
                    log(boxInfo);
                }
                else log("未添加水印红框：" + boxInfo);
            }
            result.PixelSha256 = ImageMath.Sha256Hex(exportRgb);
            string png = Path.Combine(dir, baseName + ".png");
            string jpg = Path.Combine(dir, baseName + ".jpg");
            string before = null;
            string comparison = null;
            string report = null;
            if (opt.SaveBefore && !string.IsNullOrEmpty(opt.BeforeBaseName) && opt.Original != null)
            {
                before = Path.Combine(dir, StripKnownExtension(SanitizeName(opt.BeforeBaseName)) + ".png");
                comparison = Path.Combine(dir, StripKnownExtension(SanitizeName(string.IsNullOrEmpty(opt.ComparisonBaseName) ? "对比_编辑前后" : opt.ComparisonBaseName)) + ".jpg");
            }
            if (opt.SaveReport)
            {
                string rn = string.IsNullOrEmpty(opt.ReportBaseName) ? (baseName + "_导出信息") : opt.ReportBaseName;
                report = Path.Combine(dir, StripKnownExtension(SanitizeName(rn)) + ".txt");
            }
            List<string> targets = new List<string>();
            targets.Add(png); if (opt.SaveJpeg) targets.Add(jpg); if (before != null) { targets.Add(before); targets.Add(comparison); } if (report != null) targets.Add(report);
            if (!opt.Overwrite)
            {
                foreach (string p in targets) if (File.Exists(p)) throw new IOException("文件已存在：" + p);
            }
            log("正在生成无损 PNG ...");
            using (Bitmap bmp = ImageMath.CreateBitmapFromRgb(exportRgb, image.Width, image.Height))
            {
                try { bmp.SetResolution(300f, 300f); } catch { }
                bmp.Save(png, ImageFormat.Png);
                result.Files.Add(png);
                if (opt.SaveJpeg)
                {
                    log("正在生成 JPG（质量 95）...");
                    SaveJpeg(bmp, jpg, 95L);
                    result.Files.Add(jpg);
                }
            }
            log("已写入：" + png);
            if (before != null && !string.IsNullOrEmpty(before))
            {
                log("正在保存编辑前对照与局部对比 ...");
                SavePng(opt.Original.Rgb, opt.Original.Width, opt.Original.Height, before);
                result.Files.Add(before);
                SaveComparison(opt.Original.Rgb, image.Rgb, image.Width, image.Height, opt.DiffToOriginal, comparison);
                result.Files.Add(comparison);
            }
            if (report != null)
            {
                File.WriteAllText(report, BuildReport(image, opt, result, png, jpg, before, comparison), new UTF8Encoding(false));
                result.Files.Add(report);
            }
            return result;
        }

        private static void SavePng(byte[] rgb, int w, int h, string path)
        {
            using (Bitmap bmp = ImageMath.CreateBitmapFromRgb(rgb, w, h))
            {
                try { bmp.SetResolution(300f, 300f); } catch { }
                bmp.Save(path, ImageFormat.Png);
            }
        }

        private static void SaveJpeg(Bitmap bmp, string path, long quality)
        {
            ImageCodecInfo codec = null;
            ImageCodecInfo[] encoders = ImageCodecInfo.GetImageEncoders();
            foreach (ImageCodecInfo e in encoders)
            {
                if (e.MimeType == "image/jpeg") { codec = e; break; }
            }
            if (codec == null) throw new InvalidOperationException("系统中没有可用的 JPEG 编码器。");
            EncoderParameters ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            bmp.Save(path, codec, ep);
        }

        private static void SaveComparison(byte[] beforeRgb, byte[] afterRgb, int w, int h, DiffInfo diff, string path)
        {
            int cx = w / 2, cy = h / 2, side = (int)(Math.Min(w, h) * 0.55);
            if (diff != null && diff.HasAny && diff.CovX < 0.65 && diff.CovY < 0.65)
            {
                cx = (diff.MinX + diff.MaxX) / 2;
                cy = (diff.MinY + diff.MaxY) / 2;
                side = (int)Math.Ceiling(Math.Max(diff.BboxWidth, diff.BboxHeight) * 1.5);
                side = Math.Max(side, 360);
                side = Math.Min(side, Math.Min(w, h));
            }
            int left = Math.Max(0, Math.Min(w - side, cx - side / 2));
            int top = Math.Max(0, Math.Min(h - side, cy - side / 2));
            Rectangle crop = new Rectangle(left, top, side, side);
            int tile = 700;
            int footer = 42;
            using (Bitmap beforeBmp = ImageMath.CreateBitmapFromRgb(beforeRgb, w, h))
            using (Bitmap afterBmp = ImageMath.CreateBitmapFromRgb(afterRgb, w, h))
            using (Bitmap sheet = new Bitmap(tile * 2, tile + footer, PixelFormat.Format24bppRgb))
            using (Graphics g = Graphics.FromImage(sheet))
            {
                g.Clear(Color.FromArgb(24, 24, 24));
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.DrawImage(beforeBmp, new Rectangle(0, 0, tile, tile), crop, GraphicsUnit.Pixel);
                g.DrawImage(afterBmp, new Rectangle(tile, 0, tile, tile), crop, GraphicsUnit.Pixel);
                using (Font f = new Font("Segoe UI", 11F, FontStyle.Regular, GraphicsUnit.Point))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(232, 232, 232)))
                {
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.DrawString("BEFORE  (from PixCake memory cache)", f, b, 12f, tile + 12f);
                    g.DrawString("AFTER  (edited, from PixCake memory cache)", f, b, tile + 12f, tile + 12f);
                }
                SaveJpeg(sheet, path, 95L);
            }
        }

        private static string BuildReport(Candidate image, ExportOptions opt, ExportResult result, string png, string jpg, string before, string comparison)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("PixCake 内存缓存图片导出信息");
            sb.AppendLine("导出时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("源进程 PID：" + opt.ProcessId.ToString());
            sb.AppendLine("导出源：" + opt.SourceDescription);
            sb.AppendLine("图像尺寸：" + image.Width.ToString() + " × " + image.Height.ToString() + "，格式：" + image.Format);
            sb.AppendLine("读取地址：" + image.AddressHex + (image.FromManual ? "（手动参数）" : "（自动扫描）"));
            sb.AppendLine("像素 SHA-256：" + result.PixelSha256);
            sb.AppendLine("说明：导出的是当前支持的 PixCake 10.0.5.x 内存中的 RGB 预览/编辑缓存，经程序直接读取或像素还原后保存为无损 PNG，不是重新编码的屏幕截图。");
            if (image.Dewatermarked)
                sb.AppendLine("去水印：原内存编辑预览含预览水印；已用无水印原图、带水印原图和带水印编辑预览，按白色半透明叠加模型还原为无水印像素。");
            sb.AppendLine();
            sb.AppendLine("文件：");
            foreach (string f in result.Files) sb.AppendLine("  " + f);
            if (!string.IsNullOrEmpty(jpg)) sb.AppendLine("JPG：JPEG 质量 95，画质有损；无损版本请使用 PNG。");
            if (!string.IsNullOrEmpty(before) && opt.DiffToOriginal != null && opt.DiffToOriginal.HasAny)
            {
                DiffInfo d = opt.DiffToOriginal;
                sb.AppendLine();
                sb.AppendLine("与编辑前对照的差异：");
                sb.AppendLine("  差异像素：" + d.CountAny.ToString() + "（" + d.DiffFrac.ToString("P2") + "），最大通道差：" + d.MaxDiff.ToString());
                sb.AppendLine("  差异范围：x=" + d.MinX.ToString() + ".." + d.MaxX.ToString() + "，y=" + d.MinY.ToString() + ".." + d.MaxY.ToString());
                sb.AppendLine("  对比图：" + (comparison ?? ""));
            }
            return sb.ToString();
        }

        private static string StripKnownExtension(string name)
        {
            string ext = Path.GetExtension(name);
            if (string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase))
                return name.Substring(0, name.Length - ext.Length);
            return name;
        }

        private static string SanitizeName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "pixcake_export";
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(name.Length);
            foreach (char c in name) sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            string s = sb.ToString().Trim().TrimEnd('.');
            if (s.Length == 0) return "pixcake_export";
            return s;
        }
    }
}
