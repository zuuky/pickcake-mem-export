using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PixCakeMemExport
{
    public class MemoryRegion
    {
        public ulong Base;
        public ulong Size;
        public uint Protect;
        public uint Type;
        public ulong End { get { return Base + Size; } }
    }

    public sealed class MemorySession : IDisposable
    {
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint PROCESS_VM_READ = 0x0010;
        private IntPtr handle;
        private int pid;
        private bool disposed;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr h, IntPtr address, IntPtr buffer, UIntPtr size, out UIntPtr bytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern UIntPtr VirtualQueryEx(IntPtr h, IntPtr address, out MEMORY_BASIC_INFORMATION info, UIntPtr length);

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

        public int Pid { get { return pid; } }

        private MemorySession(int processId, IntPtr processHandle)
        {
            pid = processId;
            handle = processHandle;
        }

        public static MemorySession Open(int processId)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, processId);
            if (h == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error, "无法打开进程 " + processId + "（Win32 错误 " + error + "）。请确认 PixCake 正在运行，必要时以管理员身份运行本工具。");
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
                bool ok = ReadProcessMemory(handle, new IntPtr(unchecked((long)address)), pin.AddrOfPinnedObject(), (UIntPtr)length, out read);
                if (!ok || read.ToUInt64() != (ulong)length) return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                pin.Free();
            }
            return buffer;
        }

        public byte[] ReadChunked(ulong address, int length)
        {
            if (length <= 0) return new byte[0];
            byte[] result = new byte[length];
            int offset = 0;
            while (offset < length)
            {
                int n = Math.Min(4 * 1024 * 1024, length - offset);
                byte[] chunk = Read(address + (ulong)offset, n);
                if (chunk == null)
                {
                    // Fall back to page-sized pieces for buffers crossing unusual mappings.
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
                else
                {
                    Buffer.BlockCopy(chunk, 0, result, offset, n);
                }
                offset += n;
            }
            return result;
        }

        public List<MemoryRegion> EnumReadableRegions()
        {
            if (disposed) throw new ObjectDisposedException("MemorySession");
            List<MemoryRegion> list = new List<MemoryRegion>();
            ulong address = 0;
            ulong limit = 0x7FFFFFFF0000UL;
            while (address < limit)
            {
                MEMORY_BASIC_INFORMATION info;
                UIntPtr got = VirtualQueryEx(handle, new IntPtr(unchecked((long)address)), out info, (UIntPtr)Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION)));
                if (got == UIntPtr.Zero) break;
                ulong b = (ulong)info.BaseAddress.ToInt64();
                ulong s = info.RegionSize.ToUInt64();
                if (s == 0) break;
                if (info.State == 0x1000 && IsReadable(info.Protect) && (info.Type == 0x20000 || info.Type == 0x40000))
                {
                    MemoryRegion region = new MemoryRegion();
                    region.Base = b;
                    region.Size = s;
                    region.Protect = info.Protect;
                    region.Type = info.Type;
                    list.Add(region);
                }
                if (b + s <= address) break;
                address = b + s;
            }
            return list;
        }

        private static bool IsReadable(uint protect)
        {
            if ((protect & 0x100) != 0) return false;
            uint p = protect & 0xff;
            return p == 0x02 || p == 0x04 || p == 0x08 || p == 0x20 || p == 0x40 || p == 0x80;
        }

        public void Dispose()
        {
            if (!disposed)
            {
                disposed = true;
                if (handle != IntPtr.Zero)
                {
                    CloseHandle(handle);
                    handle = IntPtr.Zero;
                }
            }
        }
    }
}