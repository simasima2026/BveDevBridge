using System;
using System.Runtime.InteropServices;

namespace BveDevBridge.Profiling
{
    /// <summary>
    /// CPU time really used, in 100 ns units, to tell a busy thread from a waiting one. Windows advances these
    /// clocks in steps of about 16 ms, so they are meaningful for long frames and for sums, not for one short frame.
    /// </summary>
    internal static class CpuClock
    {
        private static IntPtr uiThread;

        /// <summary>Call on the UI thread. The handle is kept until the process ends.</summary>
        public static void Bind()
        {
            if (uiThread == IntPtr.Zero) uiThread = OpenThread(0x0800 /* THREAD_QUERY_LIMITED_INFORMATION */, false, GetCurrentThreadId());
        }

        public static long UiThread => uiThread != IntPtr.Zero && GetThreadTimes(uiThread, out _, out _, out long kernel, out long user) ? kernel + user : 0;

        /// <summary>All threads of BVE together, including those of the graphics driver.</summary>
        public static long Process => GetProcessTimes(GetCurrentProcess(), out _, out _, out long kernel, out long user) ? kernel + user : 0;

        /// <summary>Busy time of all logical processors, every program included.</summary>
        public static long System => GetSystemTimes(out long idle, out long kernel, out long user) ? kernel + user - idle : 0; // kernel contains idle

        /// <summary>Pages brought in for BVE since it started, from memory or from disk.</summary>
        public static uint PageFaults
        {
            get
            {
                var counters = new MemoryCounters { Size = (uint)Marshal.SizeOf(typeof(MemoryCounters)) };
                return GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.Size) ? counters.PageFaultCount : 0;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryCounters
        {
            public uint Size, PageFaultCount;
            public UIntPtr PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool, Pagefile, PeakPagefile;
        }

        [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32")] private static extern IntPtr OpenThread(uint access, bool inherit, uint id);
        [DllImport("kernel32")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32")] private static extern bool GetThreadTimes(IntPtr thread, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32")] private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32", EntryPoint = "K32GetProcessMemoryInfo")] private static extern bool GetProcessMemoryInfo(IntPtr process, ref MemoryCounters counters, uint size);
    }
}
