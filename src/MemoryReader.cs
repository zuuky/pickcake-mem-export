using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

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
            Process[] processes = Process.GetProcessesByName("pixcake");
            int[] ids = new int[processes.Length];
            try
            {
                for (int i = 0; i < processes.Length; i++) ids[i] = processes[i].Id;
            }
            finally
            {
                foreach (Process p in processes) { try { p.Dispose(); } catch { } }
            }
            return ids;
        }

        /// <summary>Explicit PID is pinned. Otherwise select the largest pixcake.exe instance.</summary>
        public static int ResolvePixcakePid(int requestedPid)
        {
            if (requestedPid > 0)
            {
                Process p = null;
                try
                {
                    p = Process.GetProcessById(requestedPid);
                    if (!string.Equals(p.ProcessName, "pixcake", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("PID " + requestedPid + " 不是 pixcake.exe。");
                    return requestedPid;
                }
                catch (ArgumentException)
                {
                    throw;
                }
                finally
                {
                    if (p != null) p.Dispose();
                }
            }

            Process[] processes = Process.GetProcessesByName("pixcake");
            int chosen = 0;
            int fallback = 0;
            long chosenWorkingSet = -1;
            try
            {
                foreach (Process p in processes)
                {
                    try
                    {
                        if (fallback == 0) fallback = p.Id;
                        long ws;
                        try { ws = p.WorkingSet64; } catch { continue; }
                        if (ws > chosenWorkingSet) { chosenWorkingSet = ws; chosen = p.Id; }
                    }
                    catch { }
                }
            }
            finally
            {
                foreach (Process p in processes) { try { p.Dispose(); } catch { } }
            }
            if (chosen > 0) return chosen;
            if (fallback > 0) return fallback;
            throw new InvalidOperationException("未找到 pixcake.exe。请先启动 PixCake 并打开图片；若 PixCake 以管理员身份运行，请以相同或更高权限启动本 API。");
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
