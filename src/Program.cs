using System;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;

[assembly: AssemblyTitle("PixCakeMemExport API")]
[assembly: AssemblyDescription("Local HTTP API for extracting edited PixCake preview caches from memory without the preview watermark")]
[assembly: AssemblyProduct("PixCakeMemExport")]
[assembly: AssemblyVersion("3.2.6.0")]
[assembly: AssemblyFileVersion("3.2.6.0")]

namespace PixCakeMemExport
{
    internal sealed class Options
    {
        public string Prefix = "http://127.0.0.1:5187/";
        public string TemplatesDirectory;
        public string OriginalPath;
        public double ThresholdPercent = 15.0;
        public int IntervalMs = 2000;
        public int Pid;
        public int WaitMs;
        public bool NoHook;
        public bool Help;
        public bool Version;

        public static Options Parse(string[] args)
        {
            Options options = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string name = args[i];
                if (name == "--help" || name == "-h" || name == "/?") { options.Help = true; continue; }
                if (name == "--version") { options.Version = true; continue; }
                if (name == "--no-hook") { options.NoHook = true; continue; }
                if (i + 1 >= args.Length) throw new ArgumentException("参数缺少值：" + name);
                string value = args[++i];
                if (name == "--listen") options.Prefix = value;
                else if (name == "--templates") options.TemplatesDirectory = value;
                else if (name == "--original") options.OriginalPath = value;
                else if (name == "--threshold") { if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out options.ThresholdPercent)) throw new ArgumentException("--threshold 必须是数字。"); }
                else if (name == "--interval-ms") { if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out options.IntervalMs)) throw new ArgumentException("--interval-ms 必须是整数。"); }
                else if (name == "--pid") { if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out options.Pid)) throw new ArgumentException("--pid 必须是整数。"); }
                else if (name == "--wait-ms") { if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out options.WaitMs)) throw new ArgumentException("--wait-ms 必须是整数。"); }
                else throw new ArgumentException("未知参数：" + name);
            }
            if (!options.Prefix.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !options.Prefix.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("--listen 必须是 http:// 或 https:// 前缀。");
            if (!options.Prefix.EndsWith("/", StringComparison.Ordinal)) options.Prefix += "/";
            Uri checkedUri;
            if (!Uri.TryCreate(options.Prefix, UriKind.Absolute, out checkedUri)) throw new ArgumentException("--listen 不是有效 URL。");
            if (options.ThresholdPercent < 0.1 || options.ThresholdPercent > 100.0) throw new ArgumentException("--threshold 必须在 0.1 到 100 之间。");
            if (options.IntervalMs < 200 || options.IntervalMs > 60000) throw new ArgumentException("--interval-ms 必须在 200 到 60000 之间。");
            if (options.Pid < 0) throw new ArgumentException("--pid 不能为负数。");
            if (options.WaitMs < 0 || options.WaitMs > 60000) throw new ArgumentException("--wait-ms 必须在 0 到 60000 之间。");
            return options;
        }

        public static string HelpText()
        {
            return string.Join(Environment.NewLine, new string[]
            {
                "PixCakeMemExport API 3.2.6 — 从 PixCake 内存提取无水印编辑版预览",
                "",
                "用法：PixCakeMemExport.Api.exe [选项]",
                "  --listen URL          监听前缀，默认 http://127.0.0.1:5187/（仅推荐本地回环地址）",
                "  --templates DIR       水印参照 D 的缓存目录，默认 <exe目录>\\watermark_templates",
                "  --original PATH       启动后立即为这张原图创建一个监控会话",
                "  --threshold N         原图匹配阈值百分比，默认 15，范围 0.1..100",
                "  --interval-ms N       会话循环间隔毫秒，默认 2000，范围 200..60000",
                "  --pid N               固定 PixCake 进程 PID；默认每次循环重新选择最大的 pixcake.exe",
                "  --wait-ms N           配合 --original，创建后最多等待 N 毫秒的首次图片",
                "  --no-hook             不自动启动原生预览 Hook 守护（仅用于诊断或兼容回退）",
                "  --help, --version     显示帮助或版本",
                "",
                "HTTP API（均为 JSON，图片接口返回 image/png）：",
                "  GET    /health",
                "  GET    /v1/sessions",
                "  POST   /v1/sessions            {\"originalPath\":\"...\",\"waitMs\":10000}",
                "  GET    /v1/sessions/{id}",
                "  GET    /v1/sessions/{id}/image?waitMs=20000",
                "  DELETE /v1/sessions/{id}",
                "",
                "默认只监听 127.0.0.1，不启用身份验证，请不要暴露到不可信网络。"
            });
        }
    }

    internal static class Program
    {
        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Options options;
            try { options = Options.Parse(args); }
            catch (Exception error)
            {
                Console.Error.WriteLine("参数错误：" + error.Message);
                Console.Error.WriteLine(Options.HelpText());
                return 2;
            }
            if (options.Help) { Console.WriteLine(Options.HelpText()); return 0; }
            if (options.Version) { Console.WriteLine("PixCakeMemExport API 3.2.6"); return 0; }

            if (!string.IsNullOrEmpty(options.TemplatesDirectory)) WatermarkStore.Configure(options.TemplatesDirectory);
            string hookError = options.NoHook ? null : RuntimeWatermarkHook.EnsureWatcher();
            ExtractionManager manager = new ExtractionManager();
            ApiServer server = null;
            try
            {
                server = new ApiServer(options.Prefix, manager);
                server.Start();
                Console.WriteLine("PixCakeMemExport API 3.2.6");
                Console.WriteLine("Listening: " + options.Prefix);
                Console.WriteLine("Templates: " + WatermarkStore.TemplatesDirectory);
                Console.WriteLine("Health: " + options.Prefix + "health");
                if (!string.IsNullOrEmpty(hookError)) Console.Error.WriteLine("Hook 自动守护启动提示：" + hookError);

                if (!string.IsNullOrWhiteSpace(options.OriginalPath))
                {
                    try
                    {
                        ExtractionSession session = manager.Create(options.OriginalPath, options.ThresholdPercent, options.IntervalMs, options.Pid);
                        if (options.WaitMs > 0) session.WaitForImage(options.WaitMs);
                        Console.WriteLine("Session: " + session.Id + " (" + (session.Snapshot()["state"] ?? "") + ")");
                        Console.WriteLine("Image: " + options.Prefix + "v1/sessions/" + session.Id + "/image");
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine("自动会话创建失败：" + error.Message);
                    }
                }
                Console.WriteLine("按 Ctrl+C 停止服务。");
                ManualResetEvent exit = new ManualResetEvent(false);
                Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e) { e.Cancel = true; exit.Set(); };
                exit.WaitOne();
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("启动失败：" + error.Message);
                return 1;
            }
            finally
            {
                if (server != null) { try { server.Stop(); } catch { } }
            }
        }
    }
}
