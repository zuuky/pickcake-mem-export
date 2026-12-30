using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;

[assembly: AssemblyTitle("PixCakeRuntimeHook")]
[assembly: AssemblyDescription("Signature-based PixCake preview watermark runtime hook")]
[assembly: AssemblyProduct("PixCake Runtime Hook")]
[assembly: AssemblyVersion("3.2.6.0")]
[assembly: AssemblyFileVersion("3.2.6.0")]

namespace PixCakeMemExport
{
    internal static class RuntimeHookProgram
    {
        private static readonly string VersionText = typeof(RuntimeHookProgram).Assembly.GetName().Version.ToString();
        private static bool quiet;

        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            if (args == null || args.Length == 0) return Watch(false);
            string command = args[0].Trim().ToLowerInvariant();
            if (command == "--help" || command == "-h" || command == "/?") { PrintHelp(); return 0; }
            if (command == "--version" || command == "-v" || command == "version") { Console.WriteLine("PixCakeRuntimeHook " + VersionText); return 0; }
            if (command == "--background" || command == "background") return Watch(true);
            if (command == "watch" || command == "--watch") return Watch(false);
            if (command == "install" || command == "--once") return InstallOnce();
            if (command == "uninstall" || command == "remove" || command == "--uninstall") return Uninstall();
            if (command == "status") return PrintStatus();
            Console.Error.WriteLine("未知命令：" + args[0]);
            PrintHelp();
            return 2;
        }

        private static void PrintHelp()
        {
            Console.WriteLine("PixCakeRuntimeHook " + VersionText);
            Console.WriteLine("通过运行时入口 Hook 跳过 PixCake 原生预览水印绘制。");
            Console.WriteLine("");
            Console.WriteLine("用法：");
            Console.WriteLine("  PixCakeRuntimeHook.exe                 启动自动守护，立即应用并持续维持 Hook");
            Console.WriteLine("  PixCakeRuntimeHook.exe --background    同上，但不输出控制台日志（由主程序自动启动）");
            Console.WriteLine("  PixCakeRuntimeHook.exe install         仅对当前 PixCake 应用一次，然后退出");
            Console.WriteLine("  PixCakeRuntimeHook.exe uninstall       停止自动守护并恢复原生入口字节");
            Console.WriteLine("  PixCakeRuntimeHook.exe status          查看自动守护和每个 PixCake 的 Hook 状态");
            Console.WriteLine("  PixCakeRuntimeHook.exe --version       显示版本");
            Console.WriteLine("");
            Console.WriteLine("Hook 在内存中只改 GLFilterWaterMark::Blend 的 1 个入口字节（0x55 -> 0xC3），");
            Console.WriteLine("不改安装目录、不升级 PixCake。函数通过字节特征定位，适应不同安装路径、PID 和 ASLR 加载基址。");
            Console.WriteLine("关闭控制台不会自动恢复 Hook；运行 uninstall 可停止守护并恢复。");
        }

        private static int Watch(bool background)
        {
            quiet = background;
            bool created;
            Mutex mutex = null;
            try { mutex = new Mutex(true, "Local\\PixCakeRuntimeHook.Watcher.v2", out created); }
            catch (Exception error) { if (!quiet) Console.Error.WriteLine("无法创建自动守护实例：" + error.Message); return 1; }
            if (!created)
            {
                mutex.Dispose();
                if (!quiet) Console.WriteLine("自动守护已在运行。");
                return 0;
            }
            EventWaitHandle stop = null;
            try
            {
                bool eventCreated;
                stop = new EventWaitHandle(false, EventResetMode.ManualReset, "Local\\PixCakeRuntimeHook.Stop.v2", out eventCreated);
                if (!quiet)
                {
                    Console.WriteLine("PixCakeRuntimeHook " + VersionText);
                    Console.WriteLine("自动守护已启动：自动应用并维持预览水印 Hook。");
                    Console.WriteLine("按 Ctrl+C 结束守护；Hook 会保留在正在运行的 PixCake 中。要恢复请运行 PixCakeRuntimeHook.exe uninstall。");
                }
                Dictionary<int, string> lastStates = new Dictionary<int, string>();
                bool noProcessPrinted = false;
                ConsoleCancelEventHandler cancel = delegate(object sender, ConsoleCancelEventArgs e) { e.Cancel = true; try { stop.Set(); } catch { } };
                Console.CancelKeyPress += cancel;
                while (!stop.WaitOne(0))
                {
                    int[] pids = MemorySession.GetPixcakePids();
                    Array.Sort(pids);
                    if (pids.Length == 0)
                    {
                        lastStates.Clear();
                        if (!quiet && !noProcessPrinted) { Console.WriteLine("等待 PixCake 启动..."); noProcessPrinted = true; }
                    }
                    else
                    {
                        noProcessPrinted = false;
                        foreach (int pid in pids)
                        {
                            try
                            {
                                HookProcessStatus status = RuntimeWatermarkHook.GetStatus(pid);
                                if (status.State == "original")
                                {
                                    string message;
                                    RuntimeWatermarkHook.TryInstall(pid, out message);
                                    status = RuntimeWatermarkHook.GetStatus(pid);
                                }
                                string key = status.State + "|" + (status.Error ?? "");
                                string previous;
                                if (!lastStates.TryGetValue(pid, out previous) || previous != key)
                                {
                                    lastStates[pid] = key;
                                    if (!quiet) PrintOneStatus(status);
                                }
                            }
                            catch (Exception error)
                            {
                                if (!quiet) Console.Error.WriteLine("PID " + pid + " 查询失败：" + error.Message);
                            }
                        }
                    }
                    if (stop.WaitOne(700)) break;
                }
                Console.CancelKeyPress -= cancel;
                return 0;
            }
            catch (Exception error)
            {
                if (!quiet) Console.Error.WriteLine("自动守护异常：" + error.Message);
                return 1;
            }
            finally
            {
                if (stop != null) stop.Dispose();
                try { mutex.ReleaseMutex(); } catch { }
                mutex.Dispose();
            }
        }

        private static int InstallOnce()
        {
            int[] pids = MemorySession.GetPixcakePids();
            Array.Sort(pids);
            if (pids.Length == 0) { Console.WriteLine("未找到正在运行的 PixCake。"); return 3; }
            bool ok = true;
            foreach (int pid in pids)
            {
                string message;
                if (!RuntimeWatermarkHook.TryInstall(pid, out message)) { ok = false; Console.Error.WriteLine("PID " + pid + "：" + message); }
                else { HookProcessStatus status = RuntimeWatermarkHook.GetStatus(pid); PrintOneStatus(status); }
            }
            return ok ? 0 : 1;
        }

        private static int Uninstall()
        {
            bool stopped = RuntimeWatermarkHook.RequestWatcherStop(5000);
            Console.WriteLine(stopped ? "自动守护已停止。" : "未检测到自动守护进程。");
            int[] pids = MemorySession.GetPixcakePids();
            Array.Sort(pids);
            if (pids.Length == 0) { Console.WriteLine("未找到正在运行的 PixCake。"); return 0; }
            bool ok = true;
            foreach (int pid in pids)
            {
                string message;
                if (!RuntimeWatermarkHook.TryRestore(pid, out message)) { ok = false; Console.Error.WriteLine("PID " + pid + "：" + message); }
                else { HookProcessStatus status = RuntimeWatermarkHook.GetStatus(pid); PrintOneStatus(status); }
            }
            return ok ? 0 : 1;
        }

        private static int PrintStatus()
        {
            Console.WriteLine("自动守护：" + (RuntimeWatermarkHook.IsWatcherRunning() ? "运行中" : "未运行"));
            int[] pids = MemorySession.GetPixcakePids();
            Array.Sort(pids);
            if (pids.Length == 0) { Console.WriteLine("PixCake：未运行"); return 0; }
            foreach (int pid in pids) PrintOneStatus(RuntimeWatermarkHook.GetStatus(pid));
            return 0;
        }

        private static void PrintOneStatus(HookProcessStatus status)
        {
            string state = status.State;
            if (state == "hooked") state = "Hook 已生效";
            else if (state == "original") state = "未 Hook（入口为原始 0x55）";
            else if (state == "unsupported") state = "未支持";
            else state = "状态未知";
            string line = "PID " + status.Pid + "｜" + state + "｜版本 " + (status.Version ?? "?") + "｜Blend 0x" + status.Address.ToString("X");
            if (!string.IsNullOrEmpty(status.Error)) line += "｜" + status.Error;
            Console.WriteLine(line);
        }
    }
}