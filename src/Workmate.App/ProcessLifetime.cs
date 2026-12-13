using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Workmate;

internal static class ShutdownWatchdog
{
    internal static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(15);
    private static int _armed;

    internal static void Arm()
    {
        if (Interlocked.Exchange(ref _armed, 1) != 0) return;
        // The foreground thread may be blocked in native code or waiting for a task.
        new Thread(() =>
        {
            Thread.Sleep(GracePeriod);
            using var self = Process.GetCurrentProcess();
            self.Kill();
        }) { IsBackground = true, Name = "Workmate shutdown watchdog" }.Start();
    }
}

internal static class WorkmateWorkerProcess
{
    private const uint KillOnJobClose = 0x00002000;
    private const int ExtendedLimitInformation = 9;
    private static readonly Lazy<SafeFileHandle> Job = new(CreateJob);

    internal static Process Start(ProcessStartInfo startInfo)
    {
        var job = Job.Value;
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 " + Path.GetFileName(startInfo.FileName));
        try
        {
            if (!AssignProcessToJobObject(job, process.SafeHandle))
            {
                var error = Marshal.GetLastWin32Error();
                if (!process.HasExited) throw new Win32Exception(error, "无法管理 Workmate 工作进程的生命周期。");
            }
            return process;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); }
            throw;
        }
    }

    private static SafeFileHandle CreateJob()
    {
        // This handle is non-inheritable. Windows closes it even if Workmate crashes.
        var job = CreateJobObject(nint.Zero, null);
        if (job.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error);
        }
        var info = new ExtendedJobLimits { Basic = new BasicJobLimits { LimitFlags = KillOnJobClose } };
        if (SetInformationJobObject(job, ExtendedLimitInformation, in info, (uint)Marshal.SizeOf<ExtendedJobLimits>()))
            return job;
        var failure = Marshal.GetLastWin32Error();
        job.Dispose();
        throw new Win32Exception(failure);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicJobLimits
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
    private struct ExtendedJobLimits
    {
        public BasicJobLimits Basic;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(nint jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass,
        in ExtendedJobLimits information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
