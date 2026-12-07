using System.Runtime.InteropServices;

namespace SerenaMcpProxy;

/// <summary>
/// Anonymous Windows job object with KILL_ON_JOB_CLOSE: the proxy assigns itself, so every Serena
/// instance it starts (and everything those instances start) is killed when the proxy process dies,
/// even on a hard kill. A job object knows its boundary by itself: when the last handle closes, its
/// content dies. Why not "kill processes whose parent is gone": the next build reuses such nodes and
/// the wanted ones cannot be told apart.
/// </summary>
sealed class ProcessJob : IDisposable
{
    const int ExtendedLimitInformation = 9;
    const uint KillOnJobClose = 0x2000;

    readonly IntPtr _handle;

    ProcessJob(IntPtr handle) => _handle = handle;

    /// <summary>Create an anonymous job and put the current process (with its future children) into it.</summary>
    public static ProcessJob? TryJoin(out string? error)
    {
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero)
        {
            error = $"job object not created: {LastError()}";
            return null;
        }

        var limits = new ExtendedLimitInformationStruct
        {
            BasicLimitInformation = new BasicLimitInformation { LimitFlags = KillOnJobClose },
        };

        var size = Marshal.SizeOf<ExtendedLimitInformationStruct>();
        var pointer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(limits, pointer, false);
            if (!SetInformationJobObject(handle, ExtendedLimitInformation, pointer, (uint)size))
            {
                error = $"job object not configured: {LastError()}";
                CloseHandle(handle);
                return null;
            }
        }
        finally { Marshal.FreeHGlobal(pointer); }

        if (!AssignProcessToJobObject(handle, GetCurrentProcess()))
        {
            error = $"process did not join the job object: {LastError()}";
            CloseHandle(handle);
            return null;
        }

        error = null;
        return new ProcessJob(handle);
    }

    public void Dispose() => CloseHandle(_handle);

    static string LastError() => $"code {Marshal.GetLastWin32Error()}";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateJobObject(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(IntPtr job, int informationClass, IntPtr information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimitInformationStruct
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
