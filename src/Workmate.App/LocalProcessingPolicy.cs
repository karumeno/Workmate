using System.Runtime.InteropServices;

namespace Workmate;

internal readonly record struct ProcessingResources(double? CpuPercent, ulong AvailableMemory, ulong TotalMemory);

internal static class LocalProcessingPolicy
{
    private const ulong MiB = 1024 * 1024;
    private static readonly object ResourceLock = new();
    private static long? _sampledAt;
    private static (ulong Idle, ulong Total)? _cpuCounters;
    private static ProcessingResources _resources;

    public static bool CanStart(string speed, WindowsUsageSnapshot session, ProcessingResources resources)
    {
        if (!CanContinue(speed, session, resources)) return false;
        if (speed == "idle" && (resources.CpuPercent is null || resources.TotalMemory == 0)) return false;
        if (resources.CpuPercent >= (speed == "full" ? 92 : 75)) return false;
        return HasStartMemory(resources);
    }

    public static bool HasStartMemory(ProcessingResources resources) => resources.TotalMemory == 0 ||
        resources.AvailableMemory >= Math.Min(resources.TotalMemory / 3, Math.Max(768 * MiB, resources.TotalMemory / 10));

    public static bool CanContinue(string speed, WindowsUsageSnapshot session, ProcessingResources resources)
    {
        if (speed == "idle")
        {
            if (!session.IsLoggedOn || (!session.IsLocked && !session.IsDisconnected &&
                session.IdleTime < TimeSpan.FromMinutes(5))) return false;
        }
        else if (!session.IsLoggedOn && !FullSpeedOptions.Current.RunWhenSessionStateUnknown) return false;

        return resources.TotalMemory == 0 ||
            resources.AvailableMemory >= Math.Min(resources.TotalMemory / 6, Math.Max(384 * MiB, resources.TotalMemory / 20));
    }

    public static bool CanContinue(string speed) => CanContinue(speed, WindowsSessionState.GetSnapshot(), GetResources());

    public static string Describe(string speed)
    {
        var session = WindowsSessionState.GetSnapshot();
        if (speed == "idle" && !CanContinue(speed, session, default)) return "等待电脑空闲";
        if (!CanStart(speed, session, GetResources())) return "等待系统资源";
        return speed switch { "idle" => "空闲时处理", "half" => "半速处理中", _ => "全速处理中" };
    }

    public static FullSpeedOptions GetOptions(string speed, ProcessingResources resources, int logicalProcessors)
    {
        var full = speed == "full";
        var configured = FullSpeedOptions.Current with { Enabled = true };
        var cpuBudget = Math.Max(1, full ? logicalProcessors - 1 : logicalProcessors / 2);
        var memoryBudget = resources.TotalMemory == 0 ? 1 :
            (int)Math.Clamp((long)(resources.AvailableMemory / (768 * MiB)) - 1, 1, 64);
        var canShareCpu = full && logicalProcessors > 2 && configured.AllowConcurrentHeavyWork;
        var ocrBudget = canShareCpu ? Math.Max(1, cpuBudget * 2 / 3) : cpuBudget;
        var textBudget = canShareCpu ? cpuBudget - ocrBudget : cpuBudget;
        return configured with
        {
            MarkItDownParallelism = full
                ? Math.Min(memoryBudget, Math.Min(textBudget, configured.ResolveMarkItDownParallelism(logicalProcessors))) : 1,
            OcrThreads = Math.Min(ocrBudget, configured.ResolveOcrThreads(logicalProcessors)),
            AllowConcurrentHeavyWork = canShareCpu && memoryBudget >= 3,
            RunDuringMailImport = full && configured.RunDuringMailImport,
            WorkerPriority = full ? "Normal" : "BelowNormal"
        };
    }

    public static ProcessingResources GetResources()
    {
        lock (ResourceLock)
        {
            var now = Environment.TickCount64;
            if (_sampledAt is long last && now - last < 2000) return _resources;
            _sampledAt = now;
            if (!OperatingSystem.IsWindows()) return default;

            double? cpuPercent = null;
            if (GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
            {
                var total = kernel + user;
                if (_cpuCounters is { } previous && total > previous.Total && idle >= previous.Idle)
                    cpuPercent = Math.Clamp(100 * (1 - (double)(idle - previous.Idle) / (total - previous.Total)), 0, 100);
                _cpuCounters = (idle, total);
            }

            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            _resources = GlobalMemoryStatusEx(ref memory)
                ? new(cpuPercent, memory.AvailablePhysical, memory.TotalPhysical) : new(cpuPercent, 0, 0);
            return _resources;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile;
        public ulong TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}
