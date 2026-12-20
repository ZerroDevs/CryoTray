using System;
using System.Runtime.InteropServices;

namespace CryoTray.Services
{
    /// <summary>
    /// Lightweight Win32 process memory and CPU-time helpers backed by OpenProcess,
    /// GetProcessMemoryInfo, GetProcessTimes, and EmptyWorkingSet without allocating
    /// managed <see cref="System.Diagnostics.Process"/> instances.
    /// </summary>
    internal static class NativeProcessMemory
    {
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint ProcessSetQuota = 0x0100;

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCounters
        {
            public uint cb;
            public uint PageFaultCount;
            public UIntPtr PeakWorkingSetSize;
            public UIntPtr WorkingSetSize;
            public UIntPtr QuotaPeakPagedPoolUsage;
            public UIntPtr QuotaPagedPoolUsage;
            public UIntPtr QuotaPeakNonPagedPoolUsage;
            public UIntPtr QuotaNonPagedPoolUsage;
            public UIntPtr PagefileUsage;
            public UIntPtr PeakPagefileUsage;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;

            public readonly long ToInt64() => ((long)dwHighDateTime << 32) | dwLowDateTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetProcessMemoryInfo(
            IntPtr hProcess,
            out ProcessMemoryCounters counters,
            uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(
            IntPtr hProcess,
            out FileTime creationTime,
            out FileTime exitTime,
            out FileTime kernelTime,
            out FileTime userTime);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        public static bool TryEmptyCurrentWorkingSet() =>
            EmptyWorkingSet(GetCurrentProcess());

        public static bool TryGetWorkingSetBytes(uint pid, out long workingSetBytes)
        {
            workingSetBytes = 0;
            IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                ProcessMemoryCounters counters = default;
                counters.cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>();
                if (!GetProcessMemoryInfo(handle, out counters, counters.cb))
                {
                    return false;
                }

                workingSetBytes = (long)counters.WorkingSetSize.ToUInt64();
                return true;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        public static bool TryGetWorkingSetAndTimes(
            uint pid,
            out long workingSetBytes,
            out long creationFileTimeUtc,
            out long totalProcessorTimeTicks)
        {
            workingSetBytes = 0;
            creationFileTimeUtc = 0;
            totalProcessorTimeTicks = 0;

            IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                ProcessMemoryCounters counters = default;
                counters.cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>();
                if (!GetProcessMemoryInfo(handle, out counters, counters.cb))
                {
                    return false;
                }

                if (!GetProcessTimes(
                        handle,
                        out FileTime creation,
                        out _,
                        out FileTime kernel,
                        out FileTime user))
                {
                    return false;
                }

                workingSetBytes = (long)counters.WorkingSetSize.ToUInt64();
                creationFileTimeUtc = creation.ToInt64();
                totalProcessorTimeTicks = kernel.ToInt64() + user.ToInt64();
                return true;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        public static bool TryTrimIfAbove(uint pid, long minWorkingSetBytes) =>
            TryTrimIfAbove(pid, minWorkingSetBytes, out _);

        public static bool TryTrimIfAbove(uint pid, long minWorkingSetBytes, out ulong reclaimedBytes)
        {
            reclaimedBytes = 0;
            IntPtr handle = OpenProcess(ProcessQueryLimitedInformation | ProcessSetQuota, false, pid);
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                ProcessMemoryCounters counters = default;
                counters.cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>();
                if (!GetProcessMemoryInfo(handle, out counters, counters.cb))
                {
                    return false;
                }

                ulong beforeWs = counters.WorkingSetSize.ToUInt64();
                if ((long)beforeWs < minWorkingSetBytes)
                {
                    return false;
                }

                if (!EmptyWorkingSet(handle))
                {
                    return false;
                }

                ProcessMemoryCounters after = default;
                after.cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>();
                if (GetProcessMemoryInfo(handle, out after, after.cb))
                {
                    ulong afterWs = after.WorkingSetSize.ToUInt64();
                    if (beforeWs > afterWs)
                    {
                        reclaimedBytes = beforeWs - afterWs;
                    }
                }

                return true;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }
}
