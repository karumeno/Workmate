using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace Workmate;

internal sealed record WindowsUsageSnapshot(
    bool IsLoggedOn,
    bool IsRemoteDesktop,
    bool IsLocked,
    bool IsDisconnected,
    TimeSpan IdleTime,
    bool CanRunHeavyWork,
    bool IsHighThroughput = false);

internal static class HeavyWorkTuning
{
    /// <summary>工作进程优先级；全速模式下由配置决定，低干扰模式固定 BelowNormal。</summary>
    public static ProcessPriorityClass WorkerProcessPriority => FullSpeedOptions.Current.ResolveWorkerPriority();

    public static int MarkItDownParallelism(WindowsUsageSnapshot snapshot, int logicalProcessors, FullSpeedOptions? options = null) =>
        snapshot.CanRunHeavyWork ? (options ?? FullSpeedOptions.Current).ResolveMarkItDownParallelism(logicalProcessors) : 0;

    public static int OcrThreadCount(WindowsUsageSnapshot snapshot, int logicalProcessors, FullSpeedOptions? options = null) =>
        snapshot.CanRunHeavyWork ? (options ?? FullSpeedOptions.Current).ResolveOcrThreads(logicalProcessors) : 0;
}

internal static class WindowsUsagePolicy
{
    /// <summary>
    /// 全速模式下只要有登录会话就允许处理，不再等待锁屏或远程会话断开；
    /// 关闭全速时保持原来的“用户离开才跑”语义。
    /// </summary>
    public static bool CanRunHeavyWork(bool isLoggedOn, bool isLocked, bool isDisconnected, TimeSpan idleTime,
        FullSpeedOptions? options = null) =>
        isLoggedOn && ((options ?? FullSpeedOptions.Current).Enabled || isLocked || isDisconnected);

}

internal static class WindowsSessionState
{
    private const uint DesktopSwitchDesktop = 0x0100;
    private static readonly object MonitorGate = new();
    private static int _eventLockState = -1;
    private static string? _statePath;
    private static bool _monitoring;

    public static void StartMonitoring(string statePath)
    {
        lock (MonitorGate)
        {
            if (_monitoring) return;
            _statePath = statePath;
            RestorePersistedState();
            SystemEvents.SessionSwitch += OnSessionSwitch;
            _monitoring = true;
        }
    }

    public static void StopMonitoring()
    {
        lock (MonitorGate)
        {
            if (!_monitoring) return;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            _monitoring = false;
        }
    }

    public static bool CanRunHeavyWork => GetSnapshot().CanRunHeavyWork;
    public static WindowsUsageSnapshot GetSnapshot()
    {
        try
        {
            var sessionId = Process.GetCurrentProcess().SessionId;
            if (!TryReadInt32(sessionId, WtsInfoClass.ConnectState, out var stateValue) ||
                !Enum.IsDefined(typeof(WtsConnectState), stateValue) ||
                !TryGetIdleTime(out var idleTime))
            {
                return FailSafe();
            }

            var state = (WtsConnectState)stateValue;
            var isLoggedOn = sessionId > 0 && state is not WtsConnectState.Listen
                and not WtsConnectState.Down and not WtsConnectState.Init;
            var isDisconnected = state == WtsConnectState.Disconnected;
            var isRemoteDesktop = TryReadUInt16(sessionId, WtsInfoClass.ClientProtocolType, out var protocol) && protocol == 2;
            var eventLockState = Volatile.Read(ref _eventLockState);
            var isLocked = eventLockState >= 0
                ? eventLockState == 1
                : TryReadSessionLocked(sessionId, out var reportedLocked)
                    ? reportedLocked
                    : state == WtsConnectState.Active && IsInputDesktopLocked();
            var canRun = WindowsUsagePolicy.CanRunHeavyWork(isLoggedOn, isLocked, isDisconnected, idleTime);
            return new WindowsUsageSnapshot(isLoggedOn, isRemoteDesktop, isLocked, isDisconnected, idleTime, canRun,
                FullSpeedOptions.Current.Enabled);
        }
        catch
        {
            return FailSafe();
        }
    }

    private static WindowsUsageSnapshot FailSafe()
    {
        // 读不到会话状态时，全速模式默认继续处理，低干扰模式默认暂停。
        var options = FullSpeedOptions.Current;
        return new(false, false, false, false, TimeSpan.Zero, options.Enabled && options.RunWhenSessionStateUnknown);
    }

    private static void OnSessionSwitch(object sender, SessionSwitchEventArgs args)
    {
        if (args.Reason == SessionSwitchReason.SessionLock) SetEventLockState(true);
        else if (args.Reason == SessionSwitchReason.SessionUnlock) SetEventLockState(false);
    }

    private static void SetEventLockState(bool isLocked)
    {
        Interlocked.Exchange(ref _eventLockState, isLocked ? 1 : 0);
        try
        {
            if (string.IsNullOrWhiteSpace(_statePath)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            var state = new PersistedSessionState(CurrentBootUtcTicks(), isLocked);
            File.WriteAllText(_statePath, JsonSerializer.Serialize(state));
        }
        catch { }
    }

    private static void RestorePersistedState()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_statePath) || !File.Exists(_statePath)) return;
            var state = JsonSerializer.Deserialize<PersistedSessionState>(File.ReadAllText(_statePath));
            if (state is null) return;
            var bootDifference = Math.Abs(CurrentBootUtcTicks() - state.BootUtcTicks);
            if (bootDifference <= TimeSpan.FromMinutes(5).Ticks)
                Interlocked.Exchange(ref _eventLockState, state.IsLocked ? 1 : 0);
        }
        catch { }
    }

    private static long CurrentBootUtcTicks() =>
        (DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64)).UtcTicks;

    private sealed record PersistedSessionState(long BootUtcTicks, bool IsLocked);

    private static bool TryGetIdleTime(out TimeSpan idleTime)
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
        {
            idleTime = TimeSpan.Zero;
            return false;
        }

        var elapsedMilliseconds = unchecked((uint)Environment.TickCount - info.LastInputTick);
        idleTime = TimeSpan.FromMilliseconds(elapsedMilliseconds);
        return true;
    }

    private static bool IsInputDesktopLocked()
    {
        var desktop = OpenInputDesktop(0, false, DesktopSwitchDesktop);
        if (desktop == IntPtr.Zero) return true;
        try { return !SwitchDesktop(desktop); }
        finally { CloseDesktop(desktop); }
    }

    private static bool TryReadInt32(int sessionId, WtsInfoClass infoClass, out int value)
    {
        value = 0;
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out var buffer, out var bytes)) return false;
        try
        {
            if (buffer == IntPtr.Zero || bytes < sizeof(int)) return false;
            value = Marshal.ReadInt32(buffer);
            return true;
        }
        finally { WTSFreeMemory(buffer); }
    }

    private static bool TryReadUInt16(int sessionId, WtsInfoClass infoClass, out ushort value)
    {
        value = 0;
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out var buffer, out var bytes)) return false;
        try
        {
            if (buffer == IntPtr.Zero || bytes < sizeof(ushort)) return false;
            value = unchecked((ushort)Marshal.ReadInt16(buffer));
            return true;
        }
        finally { WTSFreeMemory(buffer); }
    }

    private static bool TryReadSessionLocked(int sessionId, out bool isLocked)
    {
        isLocked = false;
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsInfoClass.SessionInfoEx,
                out var buffer, out var bytes)) return false;
        try
        {
            // WTSINFOEX_LEVEL1 is aligned after Level. SessionFlags is at 16
            // in a 64-bit process and at 12 in a 32-bit process. On Windows 8+:
            // 0 = locked, 1 = unlocked.
            var flagsOffset = IntPtr.Size == 8 ? 16 : 12;
            if (buffer == IntPtr.Zero || bytes < flagsOffset + sizeof(int) ||
                Marshal.ReadInt32(buffer, 0) != 1) return false;
            var flags = Marshal.ReadInt32(buffer, flagsOffset);
            if (flags is not 0 and not 1) return false;
            isLocked = flags == 0;
            return true;
        }
        finally { WTSFreeMemory(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint LastInputTick;
    }

    private enum WtsInfoClass { ConnectState = 8, ClientProtocolType = 16, SessionInfoEx = 25 }
    private enum WtsConnectState { Active, Connected, ConnectQuery, Shadow, Disconnected, Idle, Listen, Reset, Down, Init }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, WtsInfoClass infoClass, out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr buffer);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint desiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SwitchDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
}

internal sealed class HeavyWorkPausedException : Exception
{
    public HeavyWorkPausedException() : base("后台转换已暂停，条件满足后会继续处理。") { }
}
