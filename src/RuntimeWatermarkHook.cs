using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PixCakeMemExport
{
    /// <summary>Runtime state of one watermark draw entry in a PixCake process.</summary>
    public sealed class HookTargetStatus
    {
        public string Name;
        public long Address;
        public string State;
        public string Error;
        public bool Hooked { get { return State == "hooked"; } }
    }

    /// <summary>Runtime state of all watermark draw entries in one PixCake process.</summary>
    public sealed class HookProcessStatus
    {
        public int Pid;
        public string Version;
        public long StartTicks;
        public string State;
        public string Error;
        public long Address;
        public readonly List<HookTargetStatus> Targets = new List<HookTargetStatus>();

        public int TargetCount { get { return Targets.Count; } }

        public int HookedTargetCount
        {
            get
            {
                int count = 0;
                foreach (HookTargetStatus target in Targets) if (target.Hooked) count++;
                return count;
            }
        }

        public bool Hooked { get { return State == "hooked"; } }
        public bool AnyHooked { get { return HookedTargetCount > 0; } }
    }

    /// <summary>
    /// Locates PixCake's preview watermark draw entries from compiled instruction
    /// signatures and installs one-byte entry hooks in the same process. The signature
    /// locators tolerate an already hooked entry byte, so repeated manual injections
    /// recognise the active hooks. Hint RVAs are only acceleration hints and are always
    /// checked against the full signatures. Process ID, install path and load base are
    /// not persisted.
    /// </summary>
    public static class RuntimeWatermarkHook
    {
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint PROCESS_VM_OPERATION = 0x0008;
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_VM_WRITE = 0x0020;
        private const int ScanChunkBytes = 4 * 1024 * 1024;

        // PixCake 10.0.5.x, GLFilterWaterMark::Blend entry:
        // push rbp; push r15; push r14; push r12; push rsi; push rdi; push rbx;
        // sub rsp,0x190; lea rbp,[rsp+0x80]; movaps [rbp+0x100],xmm7
        // Only the first byte changes (0x55 -> 0xC3) when the hook is installed.
        private static readonly byte[] WaterMarkBlendSignature = new byte[]
        {
            0x55, 0x41, 0x57, 0x41, 0x56, 0x41, 0x54, 0x56, 0x57, 0x53,
            0x48, 0x81, 0xEC, 0x90, 0x01, 0x00, 0x00, 0x48, 0x8D, 0xAC,
            0x24, 0x80, 0x00, 0x00, 0x00, 0x0F, 0x29, 0xBD
        };

        // PixCake 10.0.5.x, GLFilterCustomizeWatermark::Blend entry:
        // push rbp; push r15; push r14; push r12; push rsi; push rdi; push rbx;
        // sub rsp,0x160; lea rbp,[rsp+0x80]; movaps [rbp+0xd0],xmm6; ...
        // The longer signature is unique in the main module. Only the first byte
        // changes (0x55 -> 0xC3) when the hook is installed.
        private static readonly byte[] CustomizeWatermarkBlendSignature = new byte[]
        {
            0x55, 0x41, 0x57, 0x41, 0x56, 0x41, 0x54, 0x56, 0x57, 0x53,
            0x48, 0x81, 0xEC, 0x60, 0x01, 0x00, 0x00, 0x48, 0x8D, 0xAC,
            0x24, 0x80, 0x00, 0x00, 0x00, 0x0F, 0x29, 0xB5, 0xD0, 0x00,
            0x00, 0x00, 0x48, 0xC7, 0x85, 0xC8, 0x00, 0x00, 0x00, 0xFE,
            0xFF, 0xFF, 0xFF, 0x4C, 0x89, 0x8D
        };

        // PixCake 10.0.5.x, RenderWcpu entry (the CPU preview grid/Logo overlay):
        // push rbp; push r15; push r14; push r13; push r12; push rsi; push rdi; push rbx;
        // sub rsp,0x1e8; lea rbp,[rsp+0x80]; movaps [rbp+0x150],xmm7; ...
        // The 64-byte signature is unique in the main module. Only the first byte
        // changes (0x55 -> 0xC3) when the hook is installed. Skipping this entry leaves
        // the already composed CPU pixels untouched, so normal retouch results remain.
        private static readonly byte[] RenderWcpuPreviewWatermarkSignature = new byte[]
        {
            0x55, 0x41, 0x57, 0x41, 0x56, 0x41, 0x55, 0x41, 0x54, 0x56,
            0x57, 0x53, 0x48, 0x81, 0xEC, 0xE8, 0x01, 0x00, 0x00, 0x48,
            0x8D, 0xAC, 0x24, 0x80, 0x00, 0x00, 0x00, 0x0F, 0x29, 0xBD,
            0x50, 0x01, 0x00, 0x00, 0x0F, 0x29, 0xB5, 0x40, 0x01, 0x00,
            0x00, 0x48, 0xC7, 0x85, 0x38, 0x01, 0x00, 0x00, 0xFE, 0xFF,
            0xFF, 0xFF, 0x48, 0x89, 0xD7, 0x48, 0x89, 0xCE, 0x48, 0x8B,
            0x01, 0x48, 0x8D, 0x95
        };

        private sealed class HookTargetDefinition
        {
            public string Name;
            public long HintRva;
            public byte[] Signature;
        }

        private sealed class ResolvedHookTarget
        {
            public HookTargetDefinition Definition;
            public long Address;
            public string Error;
        }

        private sealed class ProcessTargetInfo
        {
            public int Pid;
            public long StartTicks;
            public string Version;
            public string Error;
            public readonly List<ResolvedHookTarget> Targets = new List<ResolvedHookTarget>();
        }

        private static readonly HookTargetDefinition[] Definitions = new HookTargetDefinition[]
        {
            new HookTargetDefinition
            {
                Name = "GLFilterWaterMark::Blend",
                HintRva = 0x06FF6F00L,
                Signature = WaterMarkBlendSignature
            },
            new HookTargetDefinition
            {
                Name = "GLFilterCustomizeWatermark::Blend",
                HintRva = 0x0705B5A0L,
                Signature = CustomizeWatermarkBlendSignature
            },
            new HookTargetDefinition
            {
                Name = "RenderWcpu（预览网格/Logo 水印）",
                HintRva = 0x069A0D10L,
                Signature = RenderWcpuPreviewWatermarkSignature
            }
        };

        private static readonly object Sync = new object();
        private static readonly Dictionary<int, ProcessTargetInfo> Targets = new Dictionary<int, ProcessTargetInfo>();

        internal static int TargetCount { get { return Definitions.Length; } }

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
            ProcessTargetInfo info = ResolveTargets(pid, false);
            bool retry;
            HookProcessStatus status = BuildStatus(pid, info, out retry);
            if (!retry) return status;
            info = ResolveTargets(pid, true);
            return BuildStatus(pid, info, out retry);
        }

        private static HookProcessStatus BuildStatus(int pid, ProcessTargetInfo info, out bool retry)
        {
            retry = false;
            HookProcessStatus status = new HookProcessStatus();
            status.Pid = pid;
            status.Version = info.Version;
            status.StartTicks = info.StartTicks;
            status.State = "unsupported";
            status.Error = info.Error;
            int hooked = 0;
            int unknown = 0;
            string firstTargetError = null;
            foreach (ResolvedHookTarget resolved in info.Targets)
            {
                HookTargetStatus target = new HookTargetStatus();
                target.Name = resolved.Definition.Name;
                target.Address = resolved.Address;
                target.State = "unknown";
                status.Targets.Add(target);
                if (!string.IsNullOrEmpty(resolved.Error))
                {
                    target.State = "error";
                    target.Error = resolved.Error;
                    unknown++;
                    if (firstTargetError == null) firstTargetError = resolved.Error;
                    continue;
                }
                if (status.Address == 0) status.Address = resolved.Address;
                string readError;
                int value = ReadEntryByte(pid, resolved.Address, out readError);
                if (value < 0)
                {
                    target.State = "error";
                    target.Error = readError;
                    retry = true;
                    unknown++;
                    if (firstTargetError == null) firstTargetError = readError;
                }
                else if (value == 0xC3)
                {
                    target.State = "hooked";
                    hooked++;
                }
                else if (value == 0x55)
                {
                    target.State = "original";
                }
                else
                {
                    target.State = "unknown";
                    target.Error = target.Name + " 入口字节不是预期的 0x55/0xC3（0x" + value.ToString("X2") + "）。";
                    unknown++;
                    if (firstTargetError == null) firstTargetError = target.Error;
                }
            }
            if (!string.IsNullOrEmpty(info.Error))
            {
                status.State = "unsupported";
                return status;
            }
            if (unknown > 0)
            {
                status.State = hooked > 0 ? "partial" : "unknown";
                status.Error = firstTargetError;
                return status;
            }
            if (hooked == status.Targets.Count) status.State = "hooked";
            else if (hooked == 0) status.State = "original";
            else status.State = "partial";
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
            ProcessTargetInfo info = ResolveTargets(pid, false);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!string.IsNullOrEmpty(info.Error)) { message = info.Error; return false; }
                IntPtr handle = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, pid);
                if (handle == IntPtr.Zero)
                {
                    message = "OpenProcess 失败（" + Marshal.GetLastWin32Error() + "）。请以管理员身份运行。";
                    return false;
                }
                bool retry = false;
                try
                {
                    if (TryPatchTargets(handle, info, install, out message, out retry)) return true;
                }
                finally { CloseHandle(handle); }
                if (!retry || attempt == 1)
                {
                    if (string.IsNullOrEmpty(message)) message = "无法验证水印入口。";
                    return false;
                }
                info = ResolveTargets(pid, true);
            }
            message = "无法验证水印入口。";
            return false;
        }

        private static bool TryPatchTargets(IntPtr handle, ProcessTargetInfo info, bool install, out string message, out bool retry)
        {
            message = "";
            retry = false;
            int count = info.Targets.Count;
            byte[] initial = new byte[count];
            List<int> changed = new List<int>();
            for (int i = 0; i < count; i++)
            {
                ResolvedHookTarget target = info.Targets[i];
                if (!string.IsNullOrEmpty(target.Error)) { message = target.Error; return false; }
                byte[] bytes = new byte[target.Definition.Signature.Length];
                UIntPtr got;
                if (!ReadProcessMemory(handle, new IntPtr(target.Address), bytes, (UIntPtr)bytes.Length, out got)
                    || got.ToUInt64() != (ulong)bytes.Length)
                {
                    message = "读取 " + target.Definition.Name + " 入口失败（" + Marshal.GetLastWin32Error() + "）。";
                    retry = true;
                    return false;
                }
                if (!IsTargetSignature(target.Definition, bytes, 0))
                {
                    message = "未找到预期的 " + target.Definition.Name + " 特征。";
                    retry = true;
                    return false;
                }
                if (bytes[0] != 0x55 && bytes[0] != 0xC3)
                {
                    message = target.Definition.Name + " 入口已被其他程序修改，拒绝覆盖。";
                    return false;
                }
                initial[i] = bytes[0];
            }
            byte desired = install ? (byte)0xC3 : (byte)0x55;
            for (int i = 0; i < count; i++)
            {
                if (initial[i] == desired) continue;
                string writeError;
                if (!WriteEntryByte(handle, info.Targets[i].Address, desired, out writeError))
                {
                    RollbackTargets(handle, info, changed, initial);
                    message = "写入 " + info.Targets[i].Definition.Name + " 入口失败：" + writeError;
                    return false;
                }
                changed.Add(i);
            }
            for (int i = 0; i < count; i++)
            {
                byte[] verify = new byte[info.Targets[i].Definition.Signature.Length];
                UIntPtr got;
                if (!ReadProcessMemory(handle, new IntPtr(info.Targets[i].Address), verify, (UIntPtr)verify.Length, out got)
                    || got.ToUInt64() != (ulong)verify.Length
                    || verify[0] != desired
                    || !IsTargetSignature(info.Targets[i].Definition, verify, 0))
                {
                    RollbackTargets(handle, info, changed, initial);
                    message = "写入后校验 " + info.Targets[i].Definition.Name + " 入口失败。";
                    return false;
                }
            }
            message = (install ? "Hook 已生效（" : "Hook 已恢复（") + count + " 个入口）";
            return true;
        }

        private static bool WriteEntryByte(IntPtr handle, long address, byte value, out string error)
        {
            error = null;
            byte[] patch = new byte[] { value };
            UIntPtr written;
            if (!WriteProcessMemory(handle, new IntPtr(address), patch, (UIntPtr)1, out written) || written.ToUInt64() != 1)
            {
                error = "错误码 " + Marshal.GetLastWin32Error();
                return false;
            }
            FlushInstructionCache(handle, new IntPtr(address), (UIntPtr)1);
            return true;
        }

        private static void RollbackTargets(IntPtr handle, ProcessTargetInfo info, List<int> changed, byte[] initial)
        {
            for (int i = changed.Count - 1; i >= 0; i--)
            {
                int index = changed[i];
                string ignored;
                WriteEntryByte(handle, info.Targets[index].Address, initial[index], out ignored);
            }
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

        private static ProcessTargetInfo ResolveTargets(int pid, bool force)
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
                ProcessTargetInfo missing = new ProcessTargetInfo();
                missing.Pid = pid; missing.Error = "进程不存在：" + error.Message;
                return missing;
            }
            try
            {
                lock (Sync)
                {
                    ProcessTargetInfo cached;
                    if (!force && Targets.TryGetValue(pid, out cached) && cached.StartTicks == startTicks) return cached;
                }
                ProcessModule module = process.MainModule;
                if (module == null) return ErrorInfo(pid, startTicks, null, "无法读取主模块。");
                string version = null;
                try { version = module.FileVersionInfo == null ? null : module.FileVersionInfo.FileVersion; } catch { }
                long baseAddress = module.BaseAddress.ToInt64();
                int moduleSize = module.ModuleMemorySize;
                IntPtr handle = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
                if (handle == IntPtr.Zero)
                    return ErrorInfo(pid, startTicks, version, "OpenProcess 失败（" + Marshal.GetLastWin32Error() + "）。");
                try
                {
                    ProcessTargetInfo info = new ProcessTargetInfo();
                    info.Pid = pid; info.StartTicks = startTicks; info.Version = version;
                    string firstError = null;
                    bool transientError = false;
                    foreach (HookTargetDefinition definition in Definitions)
                    {
                        ResolvedHookTarget target = new ResolvedHookTarget();
                        target.Definition = definition;
                        long offset; string error; bool readFailure;
                        if (FindTargetOffset(handle, baseAddress, moduleSize, definition, out offset, out error, out readFailure))
                            target.Address = baseAddress + offset;
                        else
                        {
                            target.Error = error;
                            if (readFailure) transientError = true;
                            if (firstError == null) firstError = error;
                        }
                        info.Targets.Add(target);
                    }
                    info.Error = firstError;
                    if (!transientError) lock (Sync) Targets[pid] = info;
                    return info;
                }
                finally { CloseHandle(handle); }
            }
            catch (Exception error)
            {
                return ErrorInfo(pid, startTicks, null, error.Message);
            }
            finally { if (process != null) process.Dispose(); }
        }

        private static ProcessTargetInfo ErrorInfo(int pid, long startTicks, string version, string error)
        {
            ProcessTargetInfo info = new ProcessTargetInfo();
            info.Pid = pid; info.StartTicks = startTicks; info.Version = version; info.Error = error;
            return info;
        }

        private static bool FindTargetOffset(IntPtr handle, long moduleBase, int moduleSize, HookTargetDefinition target, out long offset, out string error, out bool readFailure)
        {
            offset = 0; error = null; readFailure = false;
            byte[] signature = target.Signature;
            long hint = target.HintRva;
            bool forceScan = string.Equals(Environment.GetEnvironmentVariable("PIXCAKE_HOOK_FORCE_SIGNATURE_SCAN"), "1", StringComparison.OrdinalIgnoreCase);
            if (!forceScan && hint + signature.Length <= moduleSize)
            {
                byte[] atHint = new byte[signature.Length]; UIntPtr got;
                if (ReadProcessMemory(handle, new IntPtr(moduleBase + hint), atHint, (UIntPtr)atHint.Length, out got)
                    && got.ToUInt64() == (ulong)atHint.Length && IsTargetSignature(target, atHint, 0))
                { offset = hint; return true; }
            }
            byte[] buffer = new byte[ScanChunkBytes];
            long position = 0;
            while (position + signature.Length <= moduleSize)
            {
                int want = (int)Math.Min((long)ScanChunkBytes, moduleSize - position);
                UIntPtr got;
                if (!ReadProcessMemory(handle, new IntPtr(moduleBase + position), buffer, (UIntPtr)want, out got) || got.ToUInt64() < (ulong)signature.Length)
                { readFailure = true; break; }
                int available = (int)got.ToUInt64();
                int limit = available - signature.Length;
                for (int i = 0; i <= limit; i++)
                {
                    if (IsTargetSignature(target, buffer, i)) { offset = position + i; return true; }
                }
                long next = position + available - (signature.Length - 1);
                if (next <= position) break;
                position = next;
            }
            error = readFailure
                ? "扫描 PixCake 模块时发生读取失败，且未找到 " + target.Name + " 特征。"
                : "当前 PixCake 中未找到 " + target.Name + " 特征。";
            return false;
        }

        private static bool IsTargetSignature(HookTargetDefinition target, byte[] bytes, int index)
        {
            if (bytes == null || index < 0 || index + target.Signature.Length > bytes.Length) return false;
            if (bytes[index] != 0x55 && bytes[index] != 0xC3) return false;
            for (int i = 1; i < target.Signature.Length; i++)
                if (bytes[index + i] != target.Signature[i]) return false;
            return true;
        }

        internal static bool IsBlendSignature(byte[] bytes, int index)
        {
            return IsTargetSignature(Definitions[0], bytes, index);
        }

        internal static bool IsCustomizeBlendSignature(byte[] bytes, int index)
        {
            return IsTargetSignature(Definitions[1], bytes, index);
        }

        internal static bool IsPreviewGridSignature(byte[] bytes, int index)
        {
            return IsTargetSignature(Definitions[2], bytes, index);
        }
    }
}
