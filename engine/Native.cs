using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace LingServe
{
    public sealed class Job : IDisposable
    {
        IntPtr h;

        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS { public ulong a, b, c, d, e, f; }

        [StructLayout(LayoutKind.Sequential)]
        struct BASIC_LIMIT
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct EXT_LIMIT
        {
            public BASIC_LIMIT Basic;
            public IO_COUNTERS Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct UI_LIMIT { public uint Flags; }

        [StructLayout(LayoutKind.Sequential)]
        struct ACCOUNTING
        {
            public long TotalUserTime, TotalKernelTime, ThisPeriodUserTime, ThisPeriodKernelTime;
            public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateJobObject(IntPtr attrs, string name);
        [DllImport("kernel32.dll")]
        static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, int len);
        [DllImport("kernel32.dll")]
        static extern bool QueryInformationJobObject(IntPtr job, int cls, IntPtr info, int len, IntPtr ret);
        [DllImport("kernel32.dll")]
        static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
        [DllImport("kernel32.dll")]
        static extern bool TerminateJobObject(IntPtr job, uint code);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);

        const uint KILL_ON_CLOSE = 0x2000, PROC_MEMORY = 0x100, JOB_MEMORY = 0x200, ACTIVE_PROCESS = 0x8, BREAKAWAY_OK = 0x800;

        public Job(int memLimitMb, int maxProcs)
        {
            h = CreateJobObject(IntPtr.Zero, null);
            var e = new EXT_LIMIT();
            e.Basic.LimitFlags = KILL_ON_CLOSE;
            if (memLimitMb > 0)
            {
                e.Basic.LimitFlags |= JOB_MEMORY;
                e.JobMemoryLimit = (UIntPtr)((ulong)memLimitMb * 1024UL * 1024UL);
            }
            if (maxProcs > 0)
            {
                e.Basic.LimitFlags |= ACTIVE_PROCESS;
                e.Basic.ActiveProcessLimit = (uint)maxProcs;
            }
            Set(9, e);
            var ui = new UI_LIMIT { Flags = 0x1 | 0x2 | 0x4 | 0x8 | 0x10 | 0x20 | 0x40 };
            Set(4, ui);
        }

        void Set<T>(int cls, T v) where T : struct
        {
            int n = Marshal.SizeOf(typeof(T));
            IntPtr p = Marshal.AllocHGlobal(n);
            try { Marshal.StructureToPtr(v, p, false); SetInformationJobObject(h, cls, p, n); }
            finally { Marshal.FreeHGlobal(p); }
        }

        public bool Assign(Process p)
        {
            try { return AssignProcessToJobObject(h, p.Handle); } catch { return false; }
        }

        public void Kill() { if (h != IntPtr.Zero) TerminateJobObject(h, 1); }

        public long CpuTicks()
        {
            int n = Marshal.SizeOf(typeof(ACCOUNTING));
            IntPtr p = Marshal.AllocHGlobal(n);
            try
            {
                if (!QueryInformationJobObject(h, 1, p, n, IntPtr.Zero)) return 0;
                var a = (ACCOUNTING)Marshal.PtrToStructure(p, typeof(ACCOUNTING));
                return a.TotalUserTime + a.TotalKernelTime;
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        public int ActiveProcesses()
        {
            int n = Marshal.SizeOf(typeof(ACCOUNTING));
            IntPtr p = Marshal.AllocHGlobal(n);
            try
            {
                if (!QueryInformationJobObject(h, 1, p, n, IntPtr.Zero)) return 0;
                return (int)((ACCOUNTING)Marshal.PtrToStructure(p, typeof(ACCOUNTING))).ActiveProcesses;
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        public void Dispose()
        {
            if (h != IntPtr.Zero) { CloseHandle(h); h = IntPtr.Zero; }
        }
    }

    public static class Net
    {
        [StructLayout(LayoutKind.Sequential)]
        struct TcpRow { public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort, Pid; }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int af, int cls, int reserved);

        public static Dictionary<int, int> ListeningPorts()
        {
            var map = new Dictionary<int, int>();
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buf, ref size, false, 2, 3, 0) != 0) return map;
                int count = Marshal.ReadInt32(buf);
                IntPtr row = IntPtr.Add(buf, 4);
                int rs = Marshal.SizeOf(typeof(TcpRow));
                for (int i = 0; i < count; i++)
                {
                    var r = (TcpRow)Marshal.PtrToStructure(row, typeof(TcpRow));
                    int port = (int)(((r.LocalPort & 0xFF) << 8) | ((r.LocalPort >> 8) & 0xFF));
                    if (!map.ContainsKey(port)) map[port] = (int)r.Pid;
                    row = IntPtr.Add(row, rs);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return map;
        }
    }
}
