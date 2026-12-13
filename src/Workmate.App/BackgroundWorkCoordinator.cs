namespace Workmate;

internal static class BackgroundWorkCoordinator
{
    private static int _mailImportCount;
    private static readonly object HeavyWorkGate = new();
    private static int _heavyWorkCount;
    private static bool _exclusiveHeavyWork;
    public static bool IsMailImportActive => Volatile.Read(ref _mailImportCount) > 0;

    /// <summary>邮件导入进行中是否应当延后附件转换（全速模式下默认不延后）。</summary>
    public static bool IsMailImportBlocking(FullSpeedOptions? options = null)
    {
        var effective = options ?? FullSpeedOptions.Current;
        return IsMailImportActive && !(effective.Enabled && effective.RunDuringMailImport);
    }

    public static IDisposable EnterMailImport()
    {
        Interlocked.Increment(ref _mailImportCount);
        return new Releaser();
    }

    public static bool TryEnterHeavyWork(out IDisposable? lease, FullSpeedOptions? options = null)
    {
        var canShare = (options ?? FullSpeedOptions.Current) is { Enabled: true, AllowConcurrentHeavyWork: true };
        lock (HeavyWorkGate)
        {
            if (_exclusiveHeavyWork || (!canShare && _heavyWorkCount > 0))
            {
                lease = null;
                return false;
            }
            _heavyWorkCount++;
            _exclusiveHeavyWork = !canShare;
            lease = new HeavyWorkReleaser();
            return true;
        }
    }

    private sealed class Releaser : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                Interlocked.Decrement(ref _mailImportCount);
        }
    }

    private sealed class HeavyWorkReleaser : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            lock (HeavyWorkGate)
            {
                _heavyWorkCount--;
                _exclusiveHeavyWork = false;
            }
        }
    }
}
