namespace Workmate.Plugin.Abstractions;

public static class PluginContract
{
    public const string Version = "1.0";
    public const int MajorVersion = 1;
}

public enum ModuleCategory { Core, MailTransport, MailArchiveSource, MailParser, AttachmentProcessor, LocalViewer, AgentIntegration, KnowledgeSource, AiProcessor }
public enum ModuleIsolation { InProcess, WorkerProcess, PythonWorker }
public enum ModuleResourceClass { Light, Network, DiskHeavy, CpuHeavy, MemoryHeavy }
public enum ModuleState { Discovered, Initialized, Running, Stopped, Disabled, Faulted, Reserved }

public sealed record ModuleDescriptor(
    string Id,
    string Name,
    string Version,
    string ContractVersion,
    ModuleCategory Category,
    ModuleIsolation Isolation,
    ModuleResourceClass ResourceClass,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string>? SupportedExtensions = null,
    bool EnabledByDefault = true);

public sealed record ModuleHealth(bool Healthy, ModuleState State, string Message, DateTimeOffset CheckedAt);
public sealed record ModuleProgress(string Stage, long Current, long? Total, string? Message = null);

public interface IModuleContext
{
    string DataRoot { get; }
    string AttachmentRoot { get; }
    string TemporaryRoot { get; }
    IServiceProvider Services { get; }
    ValueTask AuditAsync(string moduleId, string operation, string status, string? detail = null, CancellationToken cancellationToken = default);
}

public interface IKnowledgeModule
{
    ModuleDescriptor Descriptor { get; }
    ValueTask InitializeAsync(IModuleContext context, CancellationToken cancellationToken);
    ValueTask StartAsync(CancellationToken cancellationToken);
    ValueTask StopAsync(CancellationToken cancellationToken);
    ValueTask<ModuleHealth> CheckHealthAsync(CancellationToken cancellationToken);
}

public sealed record MailSourceRequest(string AccountKey, IReadOnlyList<string>? FolderPaths = null, string? CheckpointJson = null);
public sealed record MailImportItem(
    string SourceModuleId,
    string SourceKey,
    string FolderPath,
    string? RawMimePath,
    string? MessageId,
    string? Subject,
    DateTimeOffset? MessageDate,
    IReadOnlyDictionary<string, string>? Metadata = null);

public interface IMailSourceModule : IKnowledgeModule
{
    IAsyncEnumerable<MailImportItem> ReadAsync(MailSourceRequest request, IProgress<ModuleProgress>? progress, CancellationToken cancellationToken);
}

public sealed record ParsedMail(
    string? MessageId,
    string Subject,
    string? FromName,
    string? FromAddress,
    DateTimeOffset MessageDate,
    string? TextBody,
    string? SanitizedHtml,
    IReadOnlyList<ParsedAttachment> Attachments);

public sealed record ParsedAttachment(string FileName, string? MimeType, string ContentPath, bool IsInline);

public interface IMailParserModule : IKnowledgeModule
{
    ValueTask<ParsedMail> ParseAsync(string rawMimePath, CancellationToken cancellationToken);
}

public enum ProcessingStatus { Completed, NoText, Unsupported, RetryLater, Cancelled, Failed }
public sealed record AttachmentDescriptor(long FileId, string Path, string FileName, string? MimeType, long SizeBytes, string Sha256);
public sealed record AttachmentProcessingResult(
    ProcessingStatus Status,
    string? Markdown,
    IReadOnlyDictionary<string, string>? Metadata = null,
    string? ErrorCode = null,
    string? ErrorSummary = null);

public interface IAttachmentProcessorModule : IKnowledgeModule
{
    bool CanProcess(AttachmentDescriptor attachment);
    ValueTask<AttachmentProcessingResult> ProcessAsync(AttachmentDescriptor attachment, IProgress<ModuleProgress>? progress, CancellationToken cancellationToken);
}

public sealed record KnowledgeSourceRequest(IReadOnlyList<string> Roots, string? CheckpointJson = null);
public sealed record KnowledgeItemDraft(
    string SourceModuleId,
    string SourceKey,
    string Title,
    string? PlainText,
    string? Markdown,
    string? MimeType,
    string? FilePath,
    string ContentSha256,
    DateTimeOffset ModifiedAt,
    IReadOnlyDictionary<string, string>? Metadata = null);

public interface IKnowledgeSourceModule : IKnowledgeModule
{
    IAsyncEnumerable<KnowledgeItemDraft> ReadAsync(KnowledgeSourceRequest request, IProgress<ModuleProgress>? progress, CancellationToken cancellationToken);
}

public enum AiMailOperation { Summarize, Translate, DraftReply }
public sealed record AiMailRequest(
    AiMailOperation Operation,
    long? EmailId,
    string Subject,
    string Body,
    string? Instruction = null,
    string? TargetLanguage = null);
public sealed record AiMailResult(bool Success, string? Output, string? ModelId, string? ErrorCode = null, string? ErrorSummary = null);

public interface IAiMailProcessorModule : IKnowledgeModule
{
    ValueTask<AiMailResult> ProcessAsync(AiMailRequest request, CancellationToken cancellationToken);
}

public enum AgentTarget { Codex, ClaudeDesktop, Cursor, VisualStudioCode, OpenAiAgent, GenericMcp, Workbuddy, DoubaoWork, QwenOffice, DeepSeekHarness }
public sealed record AgentPackageRequest(AgentTarget Target, string OutputDirectory, string ServerUrl, string BearerToken, string? DisplayName = null);
public sealed record AgentPackageResult(bool Success, IReadOnlyList<string> Files, string? Error = null);

public interface IAgentIntegrationModule : IKnowledgeModule
{
    ValueTask<AgentPackageResult> GenerateAsync(AgentPackageRequest request, CancellationToken cancellationToken);
}
