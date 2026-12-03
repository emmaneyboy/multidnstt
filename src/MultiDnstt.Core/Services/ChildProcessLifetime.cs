using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MultiDnstt.Core.Services;

/// <summary>Windows terminates these children if the desktop process exits without cleanup.</summary>
public sealed class ChildProcessLifetime : IDisposable
{
    private readonly SafeFileHandle _job;

    public ChildProcessLifetime()
    {
        _job = CreateJobObjectW(IntPtr.Zero, null);
        var info = new ExtendedLimitInformation { BasicLimits = new() { LimitFlags = 0x2000 } }; // KILL_ON_JOB_CLOSE
        if (_job.IsInvalid || !SetInformationJobObject(_job, 9, ref info, Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastWin32Error();
            _job.Dispose();
            throw new Win32Exception(error, "Could not initialize tunnel process cleanup.");
        }
    }

    public void Start(Process process)
    {
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start {process.StartInfo.FileName}.");
        }

        try
        {
            var assigned = AssignProcessToJobObject(_job, process.SafeHandle);
            var error = Marshal.GetLastWin32Error();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (!assigned && !process.HasExited)
            {
                throw new Win32Exception(error, $"Could not supervise {process.StartInfo.FileName}.");
            }
        }
        catch
        {
            StopAsync(process).GetAwaiter().GetResult();
            throw;
        }
    }

    public static async Task StopAsync(Process process)
    {
        if (!process.HasExited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // The process exited between the status check and Kill.
            }
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
    }

    public void Dispose() => _job.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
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
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations;
        public ulong ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimits;
        public IoCounters Io;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass,
        ref ExtendedLimitInformation info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
