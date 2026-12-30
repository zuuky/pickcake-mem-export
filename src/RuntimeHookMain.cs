using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

[assembly: AssemblyTitle("PixCakeRuntimeHook")]
[assembly: AssemblyDescription("Manual signature-based PixCake preview watermark runtime hook")]
[assembly: AssemblyProduct("PixCake Runtime Hook")]
[assembly: AssemblyVersion("3.2.7.0")]
[assembly: AssemblyFileVersion("3.2.7.0")]

namespace PixCakeMemExport
{
    internal static class RuntimeHookProgram
    {
        private static readonly string VersionText = typeof(RuntimeHookProgram).Assembly.GetName().Version.ToString();

        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            if (args == null || args.Length == 0) return InstallOnce();
            string command = args[0].Trim().ToLowerInvariant();
            if (command == "--help" || command == "-h" || command == "/?") { PrintHelp(); return 0; }
            if (command == "--version" || command == "-v" || command == "version") { Console.WriteLine("PixCakeRuntimeHook " + VersionText); return 0; }
            if (command == "install" || command == "--install" || command == "--once") return InstallOnce();
            if (command == "uninstall" || command == "remove" || command == "--uninstall") return Uninstall();
            if (command == "status") return PrintStatus();
            if (command == "watch" || command == "--watch" || command == "--background" || command == "background")
            {
                Console.Error.WriteLine("自动守护/后台模式已停用。请先打开 PixCake，再在 PixCakeMemExport 界面点击“注入HOOK”，或运行 PixCakeRuntimeHook.exe install。");
                return 2;
            }
            Console.Error.WriteLine("未知命令：" + args[0]);
            PrintHelp();
            return 2;
        }

        private static void PrintHelp()
        {
            Console.WriteLine("PixCakeRuntimeHook " + VersionText);
            Console.WriteLine("手动对已启动的 PixCake 注入运行时入口 Hook，跳过原生预览水印绘制。");
            Console.WriteLine("");
            Console.WriteLine("用法：");
            Console.WriteLine("  PixCakeRuntimeHook.exe                 对当前已启动的 PixCake 注入一次 HOOK 后退出");
            Console.WriteLine("  PixCakeRuntimeHook.exe install         同上");
            Console.WriteLine("  PixCakeRuntimeHook.exe uninstall       恢复当前 PixCake 的原始入口字节");
            Console.WriteLine("  PixCakeRuntimeHook.exe status          查看当前 PixCake 的 HOOK 状态");
            Console.WriteLine("  PixCakeRuntimeHook.exe --version       显示版本");
            Console.WriteLine("");
            Console.WriteLine("本程序不常驻、不自动守护。请先启动 PixCake，再手动注入；");
            Console.WriteLine("PixCake 带完整性自检，后台自动或过于频繁的修改可能导致程序报错退出。");
            Console.WriteLine("Hook 只改 GLFilterWaterMark::Blend 的入口字节（0x55 -> 0xC3），不改磁盘文件；");
            Console.WriteLine("需要恢复时运行 uninstall，或直接关闭 PixCake 进程（进程内修改会随进程消失）。");
        }

        private static int InstallOnce()
        {
            List<HookProcessStatus> supported = SupportedStatuses();
            if (supported.Count == 0)
            {
                int[] pids = MemorySession.GetPixcakePids();
                if (pids.Length == 0) Console.WriteLine("未找到正在运行的 PixCake。请先打开 PixCake，再注入 HOOK。");
                else foreach (int pid in pids) PrintOneStatus(RuntimeWatermarkHook.GetStatus(pid));
                return 3;
            }
            bool ok = true;
            foreach (HookProcessStatus before in supported)
            {
                string message;
                if (!RuntimeWatermarkHook.TryInstall(before.Pid, out message))
                { ok = false; Console.Error.WriteLine("PID " + before.Pid + "：" + message); }
            }
            foreach (HookProcessStatus after in RuntimeWatermarkHook.GetPixCakeStatuses()) PrintOneStatus(after);
            return ok ? 0 : 1;
        }

        private static int Uninstall()
        {
            int[] pids = MemorySession.GetPixcakePids();
            Array.Sort(pids);
            if (pids.Length == 0)
            {
                Console.WriteLine("未找到正在运行的 PixCake。若其已关闭，进程内的 HOOK 已随进程退出，无需恢复。");
                return 0;
            }
            List<HookProcessStatus> supported = SupportedStatuses();
            bool ok = true;
            foreach (HookProcessStatus before in supported)
            {
                string message;
                if (!RuntimeWatermarkHook.TryRestore(before.Pid, out message))
                { ok = false; Console.Error.WriteLine("PID " + before.Pid + "：" + message); }
            }
            foreach (HookProcessStatus after in RuntimeWatermarkHook.GetPixCakeStatuses()) PrintOneStatus(after);
            return ok ? 0 : 1;
        }

        private static int PrintStatus()
        {
            int[] pids = MemorySession.GetPixcakePids();
            Array.Sort(pids);
            if (pids.Length == 0) { Console.WriteLine("PixCake：未运行"); return 0; }
            foreach (int pid in pids) PrintOneStatus(RuntimeWatermarkHook.GetStatus(pid));
            return 0;
        }

        private static List<HookProcessStatus> SupportedStatuses()
        {
            List<HookProcessStatus> supported = new List<HookProcessStatus>();
            foreach (HookProcessStatus status in RuntimeWatermarkHook.GetPixCakeStatuses())
                if (status.State != "unsupported") supported.Add(status);
            return supported;
        }

        private static void PrintOneStatus(HookProcessStatus status)
        {
            string state = status.State;
            if (state == "hooked") state = "HOOK 已注入";
            else if (state == "original") state = "HOOK 未注入（原始入口 0x55）";
            else if (state == "unsupported") state = "不支持";
            else state = "状态未知";
            string line = "PID " + status.Pid + "｜" + state + "｜版本 " + (status.Version ?? "?") + "｜Blend 0x" + status.Address.ToString("X");
            if (!string.IsNullOrEmpty(status.Error)) line += "｜" + status.Error;
            Console.WriteLine(line);
        }
    }
}