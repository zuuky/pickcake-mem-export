using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PixCakeMemExport
{
    public sealed class MemoryRegion
    {
        public ulong Base;
        public ulong Size;
        public ulong End { get { return Base + Size; } }
    }

    /// <summary>Read-only access to another process (PixCake).</summary>
    public sealed class MemorySession : IDisposable
    {
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_PRIVATE = 0x20000;
        private const uint MEM_MAPPED = 0x40000;
        private const uint PAGE_GUARD = 0x100;
        private const ulong MaxUserAddress = 0x7FFFFFFF0000UL;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr handle, IntPtr address, IntPtr buffer, UIntPtr size, out UIntPtr bytesRead);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern UIntPtr VirtualQueryEx(IntPtr handle, IntPtr address, out MEMORY_BASIC_INFORMATION info, UIntPtr length);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLengthW(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int maxCount);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [StructLayout(LayoutKind.Explicit, Size = 48)]
        private struct MEMORY_BASIC_INFORMATION
        {
            [FieldOffset(0)] public IntPtr BaseAddress;
            [FieldOffset(8)] public IntPtr AllocationBase;
            [FieldOffset(16)] public uint AllocationProtect;
            [FieldOffset(24)] public UIntPtr RegionSize;
            [FieldOffset(32)] public uint State;
            [FieldOffset(36)] public uint Protect;
            [FieldOffset(40)] public uint Type;
        }

        private IntPtr handle;
        private readonly int pid;
        private bool disposed;

        private MemorySession(int processId, IntPtr processHandle)
        {
            pid = processId;
            handle = processHandle;
        }

        public int Pid { get { return pid; } }

        public static int[] GetPixcakePids()
        {
            int dotNetCount, snapshotCount, windowCount;
            return CollectPixcakePids(out dotNetCount, out snapshotCount, out windowCount);
        }

        private static int[] CollectPixcakePids(out int dotNetCount, out int snapshotCount, out int windowCount)
        {
            dotNetCount = 0; snapshotCount = 0; windowCount = 0;
            List<int> ids = new List<int>();
            int self = CurrentProcessId();
            Process[] processes = null;
            try { processes = Process.GetProcessesByName("pixcake"); }
            catch { }
            if (processes != null)
            {
                dotNetCount = processes.Length;
                try
                {
                    foreach (Process p in processes)
                    {
                        try
                        {
                            int id = p.Id;
                            if (id != self && !ids.Contains(id)) ids.Add(id);
                        }
                        catch { }
                    }
                }
                finally
                {
                    foreach (Process p in processes) { try { p.Dispose(); } catch { } }
                }
            }
            // Some GUI hosts have seen Process.GetProcessesByName return an empty list
            // while the OS snapshot still lists the app. Always merge several independent
            // enumerations, accept executable names that contain pixcake/pickcake, and
            // never confuse this exporter (PixCakeMemExport*.exe) or the current process
            // with PixCake itself.
            List<int> snapshot = new List<int>();
            foreach (int id in GetProcessIdsFromSnapshotWhere(IsPixcakeProcessName))
                if (id != self && !snapshot.Contains(id)) snapshot.Add(id);
            snapshotCount = snapshot.Count;
            foreach (int id in snapshot) if (!ids.Contains(id)) ids.Add(id);
            int[] windows = GetPixcakePidsFromWindows();
            windowCount = windows.Length;
            foreach (int id in windows) if (id != self && !ids.Contains(id)) ids.Add(id);
            return ids.ToArray();
        }

        internal static int[] GetProcessIdsFromSnapshot(string exeName)
        {
            const uint TH32CS_SNAPPROCESS = 0x00000002;
            List<int> ids = new List<int>();
            if (string.IsNullOrEmpty(exeName)) return ids.ToArray();
            IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return ids.ToArray();
            try
            {
                PROCESSENTRY32W entry = new PROCESSENTRY32W();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                if (Process32FirstW(snapshot, ref entry))
                {
                    do
                    {
                        if (string.Equals(entry.szExeFile, exeName, StringComparison.OrdinalIgnoreCase))
                            ids.Add((int)entry.th32ProcessID);
                    } while (Process32NextW(snapshot, ref entry));
                }
            }
            finally { CloseHandle(snapshot); }
            return ids.ToArray();
        }

        internal static int[] GetProcessIdsFromSnapshotMatching(string fragment)
        {
            if (string.IsNullOrEmpty(fragment)) return new int[0];
            return GetProcessIdsFromSnapshotWhere(delegate(string name)
            {
                return name.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;
            });
        }

        /// <summary>
        /// True only for the real PixCake executable family. A plain substring match
        /// would otherwise also match PixCakeMemExport.exe (this tool) and its API.
        /// </summary>
        internal static bool IsPixcakeProcessName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.IndexOf("MemExport", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            // The standalone native hook helper is named PixCakeRuntimeHook.exe;
            // it must never be mistaken for the target application or its window.
            if (name.IndexOf("RuntimeHook", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return name.IndexOf("pixcake", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("pickcake", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int[] GetProcessIdsFromSnapshotWhere(Func<string, bool> predicate)
        {
            const uint TH32CS_SNAPPROCESS = 0x00000002;
            List<int> ids = new List<int>();
            if (predicate == null) return ids.ToArray();
            IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return ids.ToArray();
            try
            {
                PROCESSENTRY32W entry = new PROCESSENTRY32W();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                if (Process32FirstW(snapshot, ref entry))
                {
                    do
                    {
                        if (predicate(entry.szExeFile ?? "")) ids.Add((int)entry.th32ProcessID);
                    } while (Process32NextW(snapshot, ref entry));
                }
            }
            finally { CloseHandle(snapshot); }
            return ids.ToArray();
        }

        private static int CurrentProcessId()
        {
            using (Process current = Process.GetCurrentProcess()) return current.Id;
        }

        private static int[] GetPixcakePidsFromWindows()
        {
            List<int> ids = new List<int>();
            HashSet<int> seen = new HashSet<int>();
            int self = CurrentProcessId();
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                try
                {
                    if (!IsWindowVisible(hWnd)) return true;
                    uint pid;
                    GetWindowThreadProcessId(hWnd, out pid);
                    if (pid == 0 || (int)pid == self) return true;
                    int id = (int)pid;
                    if (!seen.Add(id)) return true;
                    if (IsPixcakeProcess(id))
                    {
                        ids.Add(id);
                        return true;
                    }
                    string title = GetWindowTitle(hWnd);
                    if (!string.IsNullOrEmpty(title) && title.IndexOf("像素蛋糕", StringComparison.Ordinal) >= 0)
                        ids.Add(id);
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            return ids.ToArray();
        }

        private static bool IsPixcakeProcess(int processId)
        {
            Process p = null;
            try
            {
                p = Process.GetProcessById(processId);
                string name = p.ProcessName ?? "";
                if (IsPixcakeProcessName(name)) return true;
                if (name.IndexOf("MemExport", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                try
                {
                    string path = p.MainModule.FileName;
                    if (!string.IsNullOrEmpty(path) && IsPixcakeProcessName(Path.GetFileName(path))) return true;
                }
                catch { }
            }
            catch { }
            finally { if (p != null) p.Dispose(); }
            return false;
        }

        private static string GetWindowTitle(IntPtr hWnd)
        {
            try
            {
                int length = GetWindowTextLengthW(hWnd);
                if (length <= 0) return "";
                StringBuilder builder = new StringBuilder(length + 1);
                GetWindowTextW(hWnd, builder, builder.Capacity);
                return builder.ToString();
            }
            catch { return ""; }
        }

        /// <summary>Explicit PID is pinned. Otherwise select the largest pixcake.exe instance.</summary>
        public static int ResolvePixcakePid(int requestedPid)
        {
            if (requestedPid > 0)
            {
                if (Array.IndexOf(GetPixcakePids(), requestedPid) < 0)
                    throw new ArgumentException("PID " + requestedPid + " 不是正在运行的 pixcake.exe。");
                return requestedPid;
            }

            int dotNetCount, snapshotCount, windowCount;
            int[] ids = CollectPixcakePids(out dotNetCount, out snapshotCount, out windowCount);
            int chosen = 0;
            int fallback = 0;
            long chosenWorkingSet = -1;
            foreach (int id in ids)
            {
                if (fallback == 0) fallback = id;
                Process p = null;
                try
                {
                    p = Process.GetProcessById(id);
                    long ws;
                    try { ws = p.WorkingSet64; } catch { continue; }
                    if (ws > chosenWorkingSet) { chosenWorkingSet = ws; chosen = id; }
                }
                catch { }
                finally
                {
                    if (p != null) p.Dispose();
                }
            }
            if (chosen > 0) return chosen;
            if (fallback > 0) return fallback;
            throw new InvalidOperationException("未找到 pixcake.exe。请先启动 PixCake 并打开图片；若 PixCake 以管理员身份运行，请以相同或更高权限启动本工具。"
                + "（枚举：.NET=" + dotNetCount + "，Toolhelp=" + snapshotCount + "，窗口=" + windowCount + "）");
        }

        public static MemorySession Open(int processId)
        {
            if (processId <= 0) throw new ArgumentOutOfRangeException("processId");
            IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, processId);
            if (h == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error, "无法打开 pixcake.exe 进程 " + processId + "（Win32 " + error + "）。请确认 PixCake 正在运行，并且两个进程的权限级别兼容。");
            }
            return new MemorySession(processId, h);
        }

        public byte[] Read(ulong address, int length)
        {
            if (disposed) throw new ObjectDisposedException("MemorySession");
            if (length <= 0) return new byte[0];
            if (address == 0) return null;
            byte[] buffer = new byte[length];
            GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                UIntPtr read;
                bool ok = ReadProcessMemory(handle, new IntPtr(unchecked((long)address)), pin.AddrOfPinnedObject(), (UIntPtr)(uint)length, out read);
                if (!ok || read.ToUInt64() != (ulong)length) return null;
            }
            catch { return null; }
            finally { pin.Free(); }
            return buffer;
        }

        public byte[] ReadChunked(ulong address, int length)
        {
            if (disposed) throw new ObjectDisposedException("MemorySession");
            if (length <= 0) return new byte[0];
            byte[] result = new byte[length];
            int offset = 0;
            while (offset < length)
            {
                int n = Math.Min(4 * 1024 * 1024, length - offset);
                byte[] chunk = Read(address + (ulong)offset, n);
                if (chunk != null)
                {
                    Buffer.BlockCopy(chunk, 0, result, offset, n);
                }
                else
                {
                    int sub = 0;
                    while (sub < n)
                    {
                        int m = Math.Min(65536, n - sub);
                        byte[] piece = Read(address + (ulong)(offset + sub), m);
                        if (piece == null) return null;
                        Buffer.BlockCopy(piece, 0, result, offset + sub, m);
                        sub += m;
                    }
                }
                offset += n;
            }
            return result;
        }

        public List<MemoryRegion> EnumReadableRegions()
        {
            if (disposed) throw new ObjectDisposedException("MemorySession");
            List<MemoryRegion> regions = new List<MemoryRegion>();
            ulong address = 0;
            while (address < MaxUserAddress)
            {
                MEMORY_BASIC_INFORMATION info;
                UIntPtr got = VirtualQueryEx(handle, new IntPtr(unchecked((long)address)), out info, (UIntPtr)Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION)));
                if (got == UIntPtr.Zero) break;
                ulong b = (ulong)info.BaseAddress.ToInt64();
                ulong s = info.RegionSize.ToUInt64();
                if (s == 0) break;
                if (info.State == MEM_COMMIT && (info.Type == MEM_PRIVATE || info.Type == MEM_MAPPED) && IsReadable(info.Protect))
                {
                    MemoryRegion region = new MemoryRegion();
                    region.Base = b;
                    region.Size = s;
                    regions.Add(region);
                }
                if (b + s <= address) break;
                address = b + s;
            }
            return regions;
        }

        private static bool IsReadable(uint protect)
        {
            if ((protect & PAGE_GUARD) != 0) return false;
            uint p = protect & 0xff;
            return p == 0x02 || p == 0x04 || p == 0x08 || p == 0x20 || p == 0x40 || p == 0x80;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (handle != IntPtr.Zero)
            {
                CloseHandle(handle);
                handle = IntPtr.Zero;
            }
        }
    }
}
