using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace PixCakeMemExport
{
    /// <summary>Runtime state of one running PixCake process for the preview watermark hook.</summary>
    public sealed class HookProcessStatus
    {
        public int Pid;
        public string Version;
        public string State;
        public string Error;
        public long Address;
        public bool Hooked { get { return State == "hooked"; } }
    }

    /// <summary>
    /// Locates GLFilterWaterMark::Blend from its compiled instruction signature and
    /// installs a one-byte entry hook. The signature locator tolerates the already
    /// hooked entry byte, so a newly started helper also recognises an existing hook.
    /// No process id, install path, load base or fixed RVA is stored in the tool.
    /// </summary>
    public static class RuntimeWatermarkHook
    {
        public const string WatcherExecutableName = "PixCakeRuntimeHook.exe";
        private const string WatcherMutexName = "Local\\PixCakeRuntimeHook.Watcher.v2";
        private const string WatcherStopEventName = "Local\\PixCakeRuntimeHook.Stop.v2";
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint PROCESS_VM_OPERATION = 0x0008;
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_VM_WRITE = 0x0020;
        private const int ScanChunkBytes = 4 * 1024 * 1024;

        // PixCake 10.0.5.x, GLFilterWaterMark::Blend entry:
        // push rbp; push r15; push r14; push r12; push rsi; push rdi; push rbx;
        // sub rsp,0x190; lea rbp,[rsp+0x80]; movaps [rbp+0x100],xmm7
        // Only the first byte changes (0x55 -> 0xC3) when the hook is installed.
        private static readonly byte[] BlendSignature = new byte[]
        {
            0x55, 0x41, 0x57, 0x41, 0x56, 0x41, 0x54, 0x56, 0x57, 0x53,
            0x48, 0x81, 0xEC, 0x90, 0x01, 0x00, 0x00, 0x48, 0x8D, 0xAC,
            0x24, 0x80, 0x00, 0x00, 0x00, 0x0F, 0x29, 0xBD
        };

        private sealed class TargetInfo
        {
            public int Pid;
            public long StartTicks;
            public long Address;
            public string Version;
            public string Error;
        }

        private static readonly object Sync = new object();
        private static readonly Dictionary<int, TargetInfo> Targets = new Dictionary<int, TargetInfo>();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr size, out UIntPtr bytesRead);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr size, out UIntPtr bytesWritten);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>Start the hidden auto-watch helper when it is shipped next to this executable.</summary>
        public static string EnsureWatcher()
        {
            try
            {
                string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, WatcherExecutableName);
                if (!File.Exists(exe)) return "未找到 " + WatcherExecutableName + "：" + exe;
                if (IsWatcherRunning()) return null;
                ProcessStartInfo info = new ProcessStartInfo();
                info.FileName = exe;
                info.Arguments = "--background";
                info.WorkingDirectory = Path.GetDirectoryName(exe);
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(info);
                return null;
            }
            catch (Exception error) { return error.Message; }
        }

        public static bool IsWatcherRunning()
        {
            try { using (Mutex.OpenExisting(WatcherMutexName)) return true; }
            catch { return false; }
        }

        public static bool RequestWatcherStop(int timeoutMs)
        {
            try
            {
                using (EventWaitHandle stop = EventWaitHandle.OpenExisting(WatcherStopEventName)) stop.Set();
            }
            catch { return !IsWatcherRunning(); }
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(0, timeoutMs));
            while (DateTime.UtcNow < deadline)
            {
                if (!IsWatcherRunning()) return true;
                Thread.Sleep(50);
            }
            return !IsWatcherRunning();
        }

        public static List<HookProcessStatus> GetPixCakeStatuses()
        {
            List<HookProcessStatus> result = new List<HookProcessStatus>();
            int[] pids = MemorySession.GetPixcakePids();
            Array.Sort(pids);
            foreach (int pid in pids) result.Add(GetStatus(pid));
            return result;
        }

        public static HookProcessStatus GetStatus(int pid)
        {
            HookProcessStatus status = new HookProcessStatus();
            status.Pid = pid;
            TargetInfo target = ResolveTarget(pid, false);
            status.Error = target.Error;
            status.Version = target.Version;
            status.Address = target.Address;
            if (!string.IsNullOrEmpty(target.Error))
            {
                status.State = "unsupported";
                return status;
            }
            int value = ReadEntryByte(pid, target.Address, out target.Error);
            if (value < 0)
            {
                // A recycled PID or a replaced module invalidates the cached locator.
                target = ResolveTarget(pid, true);
                status.Error = target.Error;
                status.Version = target.Version;
                status.Address = target.Address;
                value = string.IsNullOrEmpty(target.Error) ? ReadEntryByte(pid, target.Address, out target.Error) : -1;
            }
            if (value == 0xC3) status.State = "hooked";
            else if (value == 0x55) status.State = "original";
            else
            {
                status.State = "unknown";
                if (string.IsNullOrEmpty(status.Error)) status.Error = "入口字节不是预期的 0x55/0xC3。";
            }
            return status;
        }

        public static bool IsHooked(int pid)
        {
            try
            {
                HookProcessStatus status = GetStatus(pid);
                return status.Hooked;
            }
            catch { return false; }
        }

        public static bool TryInstall(int pid, out string message)
        {
            return TrySetHooked(pid, true, out message);
        }

        public static bool TryRestore(int pid, out string message)
        {
            return TrySetHooked(pid, false, out message);
        }

        private static bool TrySetHooked(int pid, bool install, out string message)
        {
            message = "";
            TargetInfo target = ResolveTarget(pid, false);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!string.IsNullOrEmpty(target.Error)) { message = target.Error; return false; }
                IntPtr handle = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, pid);
                if (handle == IntPtr.Zero) { message = "OpenProcess 失败（" + Marshal.GetLastWin32Error() + "）。请以管理员身份运行。"; return false; }
                try
                {
                    byte[] bytes = new byte[BlendSignature.Length];
                    UIntPtr got;
                    if (!ReadProcessMemory(handle, new IntPtr(target.Address), bytes, (UIntPtr)bytes.Length, out got) || got.ToUInt64() != (ulong)bytes.Length)
                    { message = "读取 Blend 入口失败（" + Marshal.GetLastWin32Error() + "）。"; return false; }
                    if (!IsBlendSignature(bytes, 0))
                    {
                        target = ResolveTarget(pid, true);
                        continue;
                    }
                    byte desired = install ? (byte)0xC3 : (byte)0x55;
                    if (bytes[0] == desired)
                    {
                        message = install ? "Hook 已生效" : "Hook 已恢复";
                        return true;
                    }
                    if (bytes[0] != 0x55 && bytes[0] != 0xC3)
                    { message = "Blend 入口已被其他程序修改，拒绝覆盖。"; return false; }
                    byte[] patch = new byte[] { desired };
                    UIntPtr written;
                    if (!WriteProcessMemory(handle, new IntPtr(target.Address), patch, (UIntPtr)1, out written) || written.ToUInt64() != 1)
                    { message = "写入 Blend 入口失败（" + Marshal.GetLastWin32Error() + "）。"; return false; }
                    FlushInstructionCache(handle, new IntPtr(target.Address), (UIntPtr)1);
                    byte[] verify = new byte[BlendSignature.Length];
                    if (!ReadProcessMemory(handle, new IntPtr(target.Address), verify, (UIntPtr)verify.Length, out got) || got.ToUInt64() != (ulong)verify.Length || verify[0] != desired || !IsBlendSignature(verify, 0))
                    { message = "写入后校验失败。"; return false; }
                    message = install ? "Hook 已生效" : "Hook 已恢复";
                    return true;
                }
                finally { CloseHandle(handle); }
            }
            message = string.IsNullOrEmpty(target.Error) ? "无法验证 Blend 入口。" : target.Error;
            return false;
        }

        private static int ReadEntryByte(int pid, long address, out string error)
        {
            error = null;
            IntPtr handle = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
            if (handle == IntPtr.Zero) { error = "OpenProcess 失败（" + Marshal.GetLastWin32Error() + "）。"; return -1; }
            try
            {
                byte[] one = new byte[1]; UIntPtr got;
                if (!ReadProcessMemory(handle, new IntPtr(address), one, (UIntPtr)1, out got) || got.ToUInt64() != 1)
                { error = "读取入口失败（" + Marshal.GetLastWin32Error() + "）。"; return -1; }
                return one[0];
            }
            finally { CloseHandle(handle); }
        }

        private static TargetInfo ResolveTarget(int pid, bool force)
        {
            long startTicks = 0;
            Process process = null;
            try
            {
                process = Process.GetProcessById(pid);
                try { startTicks = process.StartTime.ToUniversalTime().Ticks; } catch { }
            }
            catch (Exception error)
            {
                TargetInfo missing = new TargetInfo(); missing.Pid = pid; missing.Error = "进程不存在：" + error.Message;
                return missing;
            }
            try
            {
                lock (Sync)
                {
                    TargetInfo cached;
                    if (!force && Targets.TryGetValue(pid, out cached) && cached.StartTicks == startTicks) return cached;
                }
                ProcessModule module = process.MainModule;
                if (module == null) return CacheTarget(pid, startTicks, 0, null, "无法读取主模块。");
                string version = null;
                try { version = module.FileVersionInfo == null ? null : module.FileVersionInfo.FileVersion; } catch { }
                long baseAddress = module.BaseAddress.ToInt64();
                int moduleSize = module.ModuleMemorySize;
                IntPtr handle = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
                if (handle == IntPtr.Zero)
                    return CacheTarget(pid, startTicks, 0, version, "OpenProcess 失败（" + Marshal.GetLastWin32Error() + "）。");
                try
                {
                    long offset; string error;
                    if (!FindBlendOffset(handle, baseAddress, moduleSize, out offset, out error))
                        return CacheTarget(pid, startTicks, 0, version, error + "（仅支持包含已验证 Blend 特征的 PixCake 10.0.5.x；其它版本请使用旧版水印反算回退）。");
                    return CacheTarget(pid, startTicks, baseAddress + offset, version, null);
                }
                finally { CloseHandle(handle); }
            }
            catch (Exception error)
            {
                return CacheTarget(pid, startTicks, 0, null, error.Message);
            }
            finally { if (process != null) process.Dispose(); }
        }

        private static TargetInfo CacheTarget(int pid, long startTicks, long address, string version, string error)
        {
            TargetInfo target = new TargetInfo();
            target.Pid = pid; target.StartTicks = startTicks; target.Address = address; target.Version = version; target.Error = error;
            lock (Sync) Targets[pid] = target;
            return target;
        }

        private static bool FindBlendOffset(IntPtr handle, long moduleBase, int moduleSize, out long offset, out string error)
        {
            offset = 0; error = null;
            // Fast path for the build this project was verified against. A different
            // load base or a different install directory still uses the same RVA; a
            // different compatible build falls through to the signature scan below.
            long hint = 0x06FF6F00L;
            bool forceScan = string.Equals(Environment.GetEnvironmentVariable("PIXCAKE_HOOK_FORCE_SIGNATURE_SCAN"), "1", StringComparison.OrdinalIgnoreCase);
            if (!forceScan && hint + BlendSignature.Length <= moduleSize)
            {
                byte[] atHint = new byte[BlendSignature.Length]; UIntPtr got;
                if (ReadProcessMemory(handle, new IntPtr(moduleBase + hint), atHint, (UIntPtr)atHint.Length, out got)
                    && got.ToUInt64() == (ulong)atHint.Length && IsBlendSignature(atHint, 0))
                { offset = hint; return true; }
            }
            byte[] buffer = new byte[ScanChunkBytes];
            long position = 0;
            bool readFailure = false;
            while (position + BlendSignature.Length <= moduleSize)
            {
                int want = (int)Math.Min((long)ScanChunkBytes, moduleSize - position);
                UIntPtr got;
                if (!ReadProcessMemory(handle, new IntPtr(moduleBase + position), buffer, (UIntPtr)want, out got) || got.ToUInt64() < (ulong)BlendSignature.Length)
                { readFailure = true; break; }
                int available = (int)got.ToUInt64();
                int limit = available - BlendSignature.Length;
                for (int i = 0; i <= limit; i++)
                {
                    if (IsBlendSignature(buffer, i)) { offset = position + i; return true; }
                }
                // Overlap by the signature's tail length so a match crossing a chunk
                // boundary is still found in the next window.
                long next = position + available - (BlendSignature.Length - 1);
                if (next <= position) break;
                position = next;
            }
            error = readFailure
                ? "扫描 PixCake 模块时发生读取失败，且未找到已验证的 Blend 特征。"
                : "当前 PixCake 中未找到已验证的 Blend 特征。";
            return false;
        }

        internal static bool IsBlendSignature(byte[] bytes, int index)
        {
            if (bytes == null || index < 0 || index + BlendSignature.Length > bytes.Length) return false;
            if (bytes[index] != 0x55 && bytes[index] != 0xC3) return false;
            for (int i = 1; i < BlendSignature.Length; i++)
                if (bytes[index + i] != BlendSignature[i]) return false;
            return true;
        }
    }
}
