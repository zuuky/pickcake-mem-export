using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("PixCake Preview Watermark Remover")]
[assembly: System.Reflection.AssemblyDescription("GUI and CLI remove the tiled preview watermark from PixCake 10.0.5.x exports using clean and watermarked original references.")]
[assembly: System.Reflection.AssemblyVersion("1.2.5.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.2.5.0")]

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

        private static string Usage()
        {
            return "PixCakeDewatermark.exe 1.2.5 - 去除当前 PixCake 10.0.5.x 的预览水印\n\n" +
                "不带任何参数启动图形界面：选择带水印的导出图、输出位置，点击“开始去除水印”。\n" +
                "勾选“只标记水印位置（红框）”则只输出带红框的预览图，不修改照片像素。\n" +
                "2000×3000 的预览图使用内置通用深色水印模板，不需要原图、不需要 PixCake、不依赖 D。\n\n" +
                "命令行用法：\n" +
                "  PixCakeDewatermark.exe --input \"带水印的导出图.png\" --original \"原图.jpg\" --out \"无水印.png\"\n\n" +
                "说明：\n" +
                "  --input     已由 PixCakeMemExport 导出的带预览水印图片（PNG/JPG/BMP，需为预览层级尺寸，例如 2000×3000）。\n" +
                "  --original  可选。仅用于非 2000×3000 图片的旧 A/D 精确方式；2000×3000 通用方式不需要它。\n" +
                "  --out       输出的无水印 PNG 路径。\n" +
                "  --pid N     可选：指定 pixcake.exe 进程号；默认选内存占用最大的实例。\n" +
                "  --threshold N  可选：原图匹配阈值百分比，默认 15。\n\n" +
                "v1.2.5: 2000×3000 图片使用内置通用深色水印模板（不依赖 D/PixCake/原图）；--mark-only 只画红框标记水印位置。失败日志会写出来。";
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [STAThread]
        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
            if (args.Length == 0)
            {
                try { IntPtr hwnd = GetConsoleWindow(); if (hwnd != IntPtr.Zero) ShowWindow(hwnd, 0); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new DewatermarkForm());
                return 0;
            }
            if (HasArg(args, "--help") || HasArg(args, "-h") || HasArg(args, "/?")) { Console.WriteLine(Usage()); return 0; }
            string input = GetArg(args, "--input", "");
            string original = GetArg(args, "--original", "");
            string output = GetArg(args, "--out", "");
            if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(output))
            { Console.Error.WriteLine("缺少参数。\n\n" + Usage()); return 1; }
            double threshold;
            string ts = GetArg(args, "--threshold", "15");
            if (!double.TryParse(ts, NumberStyles.Float, CultureInfo.InvariantCulture, out threshold) || threshold < 0.1 || threshold > 100.0)
            { Console.Error.WriteLine("--threshold 必须是 0.1 到 100 的百分比。"); return 1; }
            int pid = 0; int.TryParse(GetArg(args, "--pid", "0"), out pid);
            string logPath;
            bool ok = DewatermarkEngine.Run(input, original, output, threshold, pid,
                delegate(string line) { Console.WriteLine(line); },
                delegate(int pct, string message) { if (!string.IsNullOrEmpty(message)) Console.WriteLine(message); },
                delegate { return false; }, HasArg(args, "--mark-only"), out logPath);
            if (!string.IsNullOrEmpty(logPath)) Console.WriteLine("日志文件：" + logPath);
            return ok ? 0 : 2;
        }
    }
}