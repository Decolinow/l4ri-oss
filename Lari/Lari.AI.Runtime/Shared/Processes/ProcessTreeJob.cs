using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lari.AI.Runtime.Shared.Processes;

/// <summary>
/// Ties a started process and everything it starts to one Windows job object that kills them all when it is closed, so a child
/// that outlives its parent (and keeps its pipes open) does not run on after the run that started it has ended. On other systems
/// it does nothing: the caller still kills the tree of a parent that is running.
/// </summary>
internal sealed class ProcessTreeJob : IDisposable
{
    private nint _handle;

    private ProcessTreeJob(nint handle, bool restrictedUserInterface = false)
    {
        _handle = handle;
        HasUserInterfaceRestrictions = restrictedUserInterface;
    }

    /// <summary>True when the job also refuses the process access to the desktop, the clipboard, the display settings and the user's handles.</summary>
    public bool HasUserInterfaceRestrictions { get; }

    /// <summary>True when the process is in a job; false on systems without one and when the job could not be made.</summary>
    public bool IsActive => Volatile.Read(ref _handle) != 0;

    /// <summary>
    /// Puts <paramref name="process"/> in a new kill-on-close job (a child cannot leave it: breakaway is not allowed), or returns an inert
    /// instance when that is not possible. With <paramref name="restrictUserInterface"/> the job also takes away the process's access to
    /// the desktop, the clipboard, the display settings, global atoms and the user's handles; if those limits cannot be set the process
    /// still runs in the kill-on-close job.
    /// </summary>
    public static ProcessTreeJob Attach(Process process, bool restrictUserInterface = false)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!OperatingSystem.IsWindows())
        {
            return new ProcessTreeJob(0);
        }

        return AttachWindows(process, restrictUserInterface);
    }

    [SupportedOSPlatform("windows")]
    private static ProcessTreeJob AttachWindows(Process process, bool restrictUserInterface)
    {
        var job = NativeMethods.CreateJobObjectW(0, null);
        if (job == 0)
        {
            return new ProcessTreeJob(0);
        }

        var info = new NativeMethods.ExtendedLimitInformation();
        info.BasicLimitInformation.LimitFlags = NativeMethods.KillOnJobClose;
        var restricted = false;
        var size = Marshal.SizeOf<NativeMethods.ExtendedLimitInformation>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!NativeMethods.SetInformationJobObject(job, NativeMethods.ExtendedLimitInformationClass, buffer, (uint)size)
                || !NativeMethods.AssignProcessToJobObject(job, process.Handle))
            {
                NativeMethods.CloseHandle(job);
                return new ProcessTreeJob(0);
            }

            if (restrictUserInterface)
            {
                restricted = SetUserInterfaceRestrictions(job);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The process ended before it could be assigned; there is nothing left to tie.
            NativeMethods.CloseHandle(job);
            return new ProcessTreeJob(0);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return new ProcessTreeJob(job, restricted);
    }

    [SupportedOSPlatform("windows")]
    private static bool SetUserInterfaceRestrictions(nint job)
    {
        var restrictions = new NativeMethods.BasicUiRestrictions { UiRestrictionsClass = NativeMethods.UiLimitAll };
        var size = Marshal.SizeOf<NativeMethods.BasicUiRestrictions>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(restrictions, buffer, false);
            return NativeMethods.SetInformationJobObject(job, NativeMethods.BasicUiRestrictionsClass, buffer, (uint)size);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Closes the job: every process still in it is killed.</summary>
    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0 && OperatingSystem.IsWindows())
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    [SupportedOSPlatform("windows")]
    private static class NativeMethods
    {
        public const uint KillOnJobClose = 0x2000;
        public const int ExtendedLimitInformationClass = 9;
        public const int BasicUiRestrictionsClass = 4;

        // HANDLES, READCLIPBOARD, WRITECLIPBOARD, SYSTEMPARAMETERS, DISPLAYSETTINGS, GLOBALATOMS, DESKTOP, EXITWINDOWS.
        public const uint UiLimitAll = 0x1 | 0x2 | 0x4 | 0x8 | 0x10 | 0x20 | 0x40 | 0x80;

        [StructLayout(LayoutKind.Sequential)]
        public struct BasicUiRestrictions
        {
            public uint UiRestrictionsClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BasicLimitInformationData
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ExtendedLimitInformation
        {
            public BasicLimitInformationData BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern nint CreateJobObjectW(nint attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetInformationJobObject(nint job, int informationClass, nint information, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AssignProcessToJobObject(nint job, nint process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(nint handle);
    }
}
