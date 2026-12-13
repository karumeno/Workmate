using System.Diagnostics;
using System.Text.Json;

namespace Workmate;

/// <summary>
/// 全速处理策略。取代原有的“低干扰”策略：原策略只在锁屏或远程会话断开时才跑
/// MarkItDown/OCR，并且强制二者互斥、单线程 MarkItDown、OCR 最多 4 线程、工作进程降为
/// BelowNormal 优先级、OCR 进程每 5 张图或每个 PDF 就重启一次。
///
/// 启用后：只要当前有登录会话就持续处理，MarkItDown 与 OCR 并行，二者都按全部逻辑核心
/// 并发，工作进程使用正常优先级，OCR 工作进程常驻不再频繁重启。
///
/// 全部取值来自程序目录下 processing-service.json 的 FullSpeed 节；
/// 文件或该节缺失时按本类默认值（全速）运行。
/// </summary>
internal sealed record FullSpeedOptions
{
    /// <summary>全速开关。false 时回退到原来的低干扰策略。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>MarkItDown 并发进程数。0 或负数表示使用全部逻辑核心。</summary>
    public int MarkItDownParallelism { get; init; }

    /// <summary>OCR 线程数。0 或负数表示使用全部逻辑核心。</summary>
    public int OcrThreads { get; init; }

    /// <summary>每轮 OCR 从队列取出的附件数量。</summary>
    public int OcrBatchSize { get; init; } = 4;

    /// <summary>MarkItDown 与 OCR 是否可以同时运行。false 时二者仍互斥。</summary>
    public bool AllowConcurrentHeavyWork { get; init; } = true;

    /// <summary>邮件导入进行中是否继续跑附件转换。</summary>
    public bool RunDuringMailImport { get; init; } = true;

    /// <summary>读不到 Windows 会话状态时是否仍然继续处理。</summary>
    public bool RunWhenSessionStateUnknown { get; init; } = true;

    /// <summary>OCR 工作进程是否常驻（不再每 5 张图/每个 PDF 重启）。</summary>
    public bool KeepOcrWorkerAlive { get; init; } = true;

    /// <summary>工作进程优先级：Normal / AboveNormal / High / BelowNormal / Idle。</summary>
    public string WorkerPriority { get; init; } = "Normal";

    private const int MaxWorkers = 64;

    public static FullSpeedOptions Default { get; } = new();

    private static Lazy<FullSpeedOptions> cached = new(() => LoadFromDisk(), LazyThreadSafetyMode.ExecutionAndPublication);

    public static FullSpeedOptions Current => cached.Value;

    internal static void UseDataRoot(string root) =>
        cached = new(() => LoadFromDisk(root), LazyThreadSafetyMode.ExecutionAndPublication);

    internal static FullSpeedOptions LoadFromDisk(string? root = null)
    {
        try
        {
            const string file = "processing-service.json";
            var configured = root is null ? null : Path.Combine(root, file);
            var path = configured is not null && File.Exists(configured) ? configured : Path.Combine(AppContext.BaseDirectory, file);
            if (!File.Exists(path)) return Default;
            var envelope = JsonSerializer.Deserialize<ConfigurationEnvelope>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return envelope?.FullSpeed ?? Default;
        }
        catch { return Default; }
    }

    private sealed record ConfigurationEnvelope(FullSpeedOptions? FullSpeed);

    /// <summary>MarkItDown 并发数；低干扰模式下固定为 1。</summary>
    public int ResolveMarkItDownParallelism(int logicalProcessors)
    {
        var cores = Math.Max(1, logicalProcessors);
        if (!Enabled) return 1;
        return MarkItDownParallelism > 0 ? Math.Min(MarkItDownParallelism, MaxWorkers) : Math.Min(cores, MaxWorkers);
    }

    /// <summary>OCR 线程数；低干扰模式下沿用原来的 CPU数量-3 且不超过 4。</summary>
    public int ResolveOcrThreads(int logicalProcessors)
    {
        var cores = Math.Max(1, logicalProcessors);
        if (!Enabled) return Math.Clamp(cores - 3, 1, 4);
        return OcrThreads > 0 ? Math.Clamp(OcrThreads, 1, MaxWorkers) : Math.Min(cores, MaxWorkers);
    }

    /// <summary>工作进程优先级；低干扰模式下固定为 BelowNormal。</summary>
    public ProcessPriorityClass ResolveWorkerPriority()
    {
        if (!Enabled) return ProcessPriorityClass.BelowNormal;
        return Enum.TryParse<ProcessPriorityClass>(WorkerPriority, true, out var priority) ? priority : ProcessPriorityClass.Normal;
    }

    /// <summary>OCR 进程在两次识别之间是否保留（避免重复加载模型）。</summary>
    public bool ResolveKeepOcrWorkerAlive() => Enabled && KeepOcrWorkerAlive;

    public int ResolveOcrBatchSize() => Math.Clamp(OcrBatchSize, 1, 64);

}
