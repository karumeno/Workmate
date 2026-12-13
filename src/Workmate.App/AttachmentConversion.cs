using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record PendingAttachment(long FileId, string RelativePath, string FileName, long SizeBytes, string? MimeType);

internal enum AttachmentProcessingRoute { MarkItDown, ZipArchive, Unsupported }

internal static class AttachmentFormatRouter
{
    private static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csv", ".doc", ".docx", ".epub", ".html", ".htm", ".ipynb", ".msg", ".pdf",
        ".txt", ".text", ".md", ".markdown", ".json", ".jsonl", ".pptx", ".xls", ".xlsx"
    };
    private static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase)
    { ".jpg", ".jpeg", ".jfif", ".png", ".gif", ".bmp", ".dib", ".tif", ".tiff", ".webp",
      ".svg", ".svgz", ".ico", ".heic", ".heif", ".avif", ".raw", ".dng" };

    public static AttachmentProcessingRoute Classify(string fileName, string? mimeType = null)
    {
        var extension = Path.GetExtension(fileName);
        if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mimeType, "application/zip", StringComparison.OrdinalIgnoreCase))
            return AttachmentProcessingRoute.ZipArchive;
        if (IsImage(fileName, mimeType))
            return AttachmentProcessingRoute.Unsupported;
        return Supported.Contains(extension) ? AttachmentProcessingRoute.MarkItDown : AttachmentProcessingRoute.Unsupported;
    }

    public static bool IsImage(string fileName, string? mimeType = null) =>
        Images.Contains(Path.GetExtension(fileName)) ||
        (mimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ?? false);
}

internal sealed class AttachmentConversionScheduler(LocalPaths paths, MailStore store)
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BusyDelay = TimeSpan.FromMilliseconds(500);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private Task? _worker;

    public void Start() => _worker ??= Task.Run(RunAsync);

    public void RequestCheck()
    {
        try { _wakeSignal.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async Task StopAsync()
    {
        await _shutdown.CancelAsync();
        if (_worker is not null)
        {
            try { await _worker; } catch (OperationCanceledException) { }
        }
    }

    private async Task RunAsync()
    {
        var converter = new MarkItDownConverter(paths, store);
        while (!_shutdown.IsCancellationRequested)
        {
            var settings = ProcessingSettings.Load(paths);
            var speed = settings.ResolvedLocalSpeed;
            var resources = LocalProcessingPolicy.GetResources();
            var options = LocalProcessingPolicy.GetOptions(speed, resources, Environment.ProcessorCount);
            if (settings.AttachmentMode != "local" || !ProcessingSettings.LocalAvailable(paths, false) ||
                BackgroundWorkCoordinator.IsMailImportBlocking(options) ||
                !LocalProcessingPolicy.CanStart(speed, WindowsSessionState.GetSnapshot(), resources))
            {
                await Task.Delay(IdleDelay, _shutdown.Token);
                continue;
            }

            if (!BackgroundWorkCoordinator.TryEnterHeavyWork(out var lease, options))
            {
                await Task.Delay(IdleDelay, _shutdown.Token);
                continue;
            }
            try
            {
                var checkedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                int processed;
                using (lease) processed = await converter.ConvertPendingAsync(speed, options, _shutdown.Token);
                if (processed == 0)
                {
                    var retryDelay = await store.GetAttachmentRetryDelayAsync("pending", checkedAt, _shutdown.Token);
                    await _wakeSignal.WaitAsync(retryDelay, _shutdown.Token);
                }
                else
                    await Task.Delay(BusyDelay, _shutdown.Token);
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { break; }
            catch
            {
                await Task.Delay(IdleDelay, _shutdown.Token);
            }
        }
    }
}

internal sealed class MarkItDownConverter(LocalPaths paths, MailStore store)
{
    private const long MaxBytes = 100L * 1024 * 1024;
    private const long MaxZipBytes = 250L * 1024 * 1024;
    private static readonly HashSet<string> LibreOfficeFallbackExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".doc", ".xls", ".xlsx" };

    public async Task<int> ConvertPendingAsync(string speed, FullSpeedOptions options, CancellationToken token)
    {
        var parallelism = options.ResolveMarkItDownParallelism(Environment.ProcessorCount);
        var batch = parallelism * 2;
        var attachments = await store.GetPendingAttachmentsAsync(batch, token);
        await Parallel.ForEachAsync(attachments,
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = token },
            (attachment, cancellation) =>
            {
                if (ProcessingSettings.Load(paths).ResolvedLocalSpeed != speed ||
                    !LocalProcessingPolicy.CanStart(speed, WindowsSessionState.GetSnapshot(), LocalProcessingPolicy.GetResources()))
                    return ValueTask.CompletedTask;
                return ConvertOneAsync(attachment, cancellation);
            });
        return attachments.Count;
    }

    private async ValueTask ConvertOneAsync(PendingAttachment attachment, CancellationToken token)
    {
        using var activity = AttachmentProcessingActivity.Begin(attachment.FileId, "markitdown");
        if (attachment.SizeBytes > MaxBytes)
        {
            await Save(attachment, "skipped", null, "file_too_large", "附件超过 100 MB 转换上限。", token);
            return;
        }
        var root = Path.GetFullPath(paths.AttachmentDirectory) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(paths.AttachmentDirectory, attachment.RelativePath));
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
        {
            await Save(attachment, "failed", null, "missing_attachment", "附件原始文件不存在。", token);
            return;
        }

        switch (AttachmentFormatRouter.Classify(attachment.FileName, attachment.MimeType))
        {
            case AttachmentProcessingRoute.Unsupported:
                var isImage = AttachmentFormatRouter.IsImage(attachment.FileName, attachment.MimeType);
                await Save(attachment, "unsupported", null,
                    isImage ? "image_processing_disabled" : "unsupported_format",
                    isImage ? "图片附件按配置不进行 OCR 或文字转换。" : "格式不在 MarkItDown 本地白名单中。", token);
                return;
            case AttachmentProcessingRoute.ZipArchive:
                await ConvertZipAsync(attachment, fullPath, token); return;
            default:
                await ConvertDirectAsync(attachment, fullPath, token); return;
        }
    }

    private async Task ConvertDirectAsync(PendingAttachment attachment, string path, CancellationToken token)
    {
        try
        {
            var result = await RunAsync(path, attachment.FileName, token);
            if (!result.Success && NeedsLibreOfficeFallback(attachment.FileName))
            {
                var fallback = await RunLibreOfficeFallbackAsync(path, attachment.FileName, token);
                if (fallback.Success) result = fallback;
                else result = (false, string.Empty, Trim(result.Error + "\r\nLibreOffice降级失败：" + fallback.Error));
            }
            if (!result.Success)
                await Save(attachment, "failed", null, "markitdown_failed", Trim(result.Error), token);
            else if (string.IsNullOrWhiteSpace(result.Markdown))
            {
                var pdf = Path.GetExtension(attachment.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
                await Save(attachment, pdf ? "ocr_pending" : "no_text", null,
                    pdf ? "requires_ocr" : "no_extractable_text",
                    pdf ? "PDF 未提取到文字，等待 OCR。" : "未提取到可索引文字。", token);
            }
            else await Save(attachment, "completed", result.Markdown, null, null, token);
        }
        catch (HeavyWorkPausedException) { }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            if (Path.GetExtension(attachment.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                await Save(attachment, "ocr_pending", null, "pdf_conversion_timeout_requires_ocr", "PDF文字解析超过2分钟，已转入OCR队列。", CancellationToken.None);
            else if (NeedsLibreOfficeFallback(attachment.FileName))
            {
                try
                {
                    var fallback = await RunLibreOfficeFallbackAsync(path, attachment.FileName, token);
                    if (fallback.Success && !string.IsNullOrWhiteSpace(fallback.Markdown))
                        await Save(attachment, "completed", fallback.Markdown, null, null, CancellationToken.None);
                    else
                        await Save(attachment, "failed", null, "conversion_timeout", Trim("MarkItDown处理超时；LibreOffice降级失败：" + fallback.Error), CancellationToken.None);
                }
                catch (HeavyWorkPausedException) { throw; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    await Save(attachment, "failed", null, "conversion_timeout", Trim("MarkItDown处理超时；LibreOffice降级异常：" + ex.Message), CancellationToken.None);
                }
            }
            else
                await Save(attachment, "failed", null, "conversion_timeout", "附件转换超过 2 分钟。", CancellationToken.None);
        }
        catch (Exception ex)
        { await Save(attachment, "failed", null, "converter_error", Trim(ex.Message), CancellationToken.None); }
    }

    private async Task ConvertZipAsync(PendingAttachment attachment, string path, CancellationToken token)
    {
        var temp = Path.Combine(paths.TempDirectory, "zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var archive = ZipFile.OpenRead(path);
            if (archive.Entries.Count > 200)
            { await Save(attachment, "skipped", null, "zip_too_many_entries", "ZIP 文件项数超过 200。", token); return; }
            long expanded = 0;
            var supported = 0;
            var converted = 0;
            var md = new StringBuilder().AppendLine($"# ZIP: {attachment.FileName}").AppendLine();
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Name) ||
                    AttachmentFormatRouter.Classify(entry.FullName) != AttachmentProcessingRoute.MarkItDown) continue;
                supported++;
                expanded += entry.Length;
                var ratio = entry.CompressedLength == 0 ? (entry.Length == 0 ? 1 : double.PositiveInfinity) :
                    (double)entry.Length / entry.CompressedLength;
                if (entry.Length > MaxBytes || expanded > MaxZipBytes || ratio > 200)
                { await Save(attachment, "skipped", null, "unsafe_zip", "ZIP 解压体积或压缩比超过安全限制。", token); return; }
                var extracted = Path.Combine(temp, Guid.NewGuid().ToString("N") + Path.GetExtension(entry.Name));
                await using (var input = entry.Open())
                await using (var output = new FileStream(extracted, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    await input.CopyToAsync(output, token);
                var result = await RunAsync(extracted, entry.Name, token);
                if (!result.Success || string.IsNullOrWhiteSpace(result.Markdown)) continue;
                converted++;
                md.AppendLine($"## 文件：{entry.FullName.Replace('\r', ' ').Replace('\n', ' ')}")
                  .AppendLine().AppendLine(result.Markdown.Trim()).AppendLine();
            }
            if (supported == 0)
                await Save(attachment, "unsupported", null, "zip_no_supported_files", "ZIP 中没有白名单格式文件。", token);
            else if (converted == 0)
                await Save(attachment, "no_text", null, "zip_no_extractable_text", "ZIP 中未提取到可索引文字。", token);
            else await Save(attachment, "completed", md.ToString().Trim(), null, null, token);
        }
        catch (InvalidDataException ex)
        { await Save(attachment, "failed", null, "invalid_zip", Trim(ex.Message), token); }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }

    private Task Save(PendingAttachment a, string status, string? md, string? code, string? error, CancellationToken token) =>
        store.SaveConversionAsync(a, status, md, code, error, token);

    internal static string GetExtensionHint(string fileName) => Path.GetExtension(fileName).ToLowerInvariant();

    internal static bool NeedsLibreOfficeFallback(string fileName) =>
        LibreOfficeFallbackExtensions.Contains(Path.GetExtension(fileName));

    internal static string? FindLibreOfficePath()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LibreOffice", "program", "soffice.com"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "LibreOffice", "program", "soffice.com"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LibreOffice", "program", "soffice.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "LibreOffice", "program", "soffice.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private async Task<(bool Success, string Markdown, string Error)> RunLibreOfficeFallbackAsync(string path, string fileName, CancellationToken token)
    {
        var office = AttachmentPreviewService.FindLibreOffice(paths);
        if (office is null) return (false, string.Empty, "未安装LibreOffice，无法转换旧版或不兼容的Office文件。");
        var extension = GetExtensionHint(fileName);
        var targetExtension = extension.Equals(".doc", StringComparison.OrdinalIgnoreCase) ? ".docx" : ".xlsx";
        var temp = Path.Combine(paths.TempDirectory, "libreoffice-" + Guid.NewGuid().ToString("N"));
        var inputDirectory = Path.Combine(temp, "input");
        var intermediateDirectory = Path.Combine(temp, "intermediate");
        var outputDirectory = Path.Combine(temp, "output");
        var profileDirectory = Path.Combine(temp, "profile");
        Directory.CreateDirectory(inputDirectory);
        Directory.CreateDirectory(intermediateDirectory);
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(profileDirectory);
        var stagedInput = Path.Combine(inputDirectory, "source" + extension);
        File.Copy(path, stagedInput, true);
        try
        {
            var profileUri = new Uri(profileDirectory + Path.DirectorySeparatorChar).AbsoluteUri;
            var converted = Path.Combine(outputDirectory, "source" + targetExtension);
            (bool Success, string Output, string Error) conversion;
            if (extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            {
                var normalize = await RunProcessAsync(office,
                    [$"-env:UserInstallation={profileUri}", "--headless", "--convert-to", "ods", "--outdir", intermediateDirectory, stagedInput],
                    TimeSpan.FromMinutes(2), token);
                var intermediate = Path.Combine(intermediateDirectory, "source.ods");
                if (!normalize.Success || !File.Exists(intermediate))
                    return (false, string.Empty, "LibreOffice无法把XLSX规范化为ODS：" + (string.IsNullOrWhiteSpace(normalize.Error) ? normalize.Output : normalize.Error));
                conversion = await RunProcessAsync(office,
                    [$"-env:UserInstallation={profileUri}", "--headless", "--convert-to", "xlsx", "--outdir", outputDirectory, intermediate],
                    TimeSpan.FromMinutes(2), token);
            }
            else
            {
                conversion = await RunProcessAsync(office,
                    [$"-env:UserInstallation={profileUri}", "--headless", "--convert-to", targetExtension.TrimStart('.'), "--outdir", outputDirectory, stagedInput],
                    TimeSpan.FromMinutes(2), token);
            }
            if (!conversion.Success || !File.Exists(converted))
                return (false, string.Empty, string.IsNullOrWhiteSpace(conversion.Error) ? conversion.Output : conversion.Error);
            return await RunAsync(converted, Path.GetFileName(converted), token);
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
        }
    }

    private async Task<(bool Success, string Markdown, string Error)> RunAsync(string path, string fileName, CancellationToken token)
    {
        var python = paths.PrivatePythonPath;
        if (!File.Exists(python))
            return (false, string.Empty, $"未找到私有Python运行时：{python}");
        // The redirected streams are read as UTF-8. Override the Windows Python locale for this process.
        var args = new List<string> { "-X", "utf8", "-m", "markitdown", path };
        var extension = GetExtensionHint(fileName);
        if (!string.IsNullOrWhiteSpace(extension)) { args.Add("-x"); args.Add(extension); }
        var result = await RunProcessAsync(python,
            paths.PythonComponentArguments(RuntimePackageInstaller.MarkItDown, python, args),
            TimeSpan.FromMinutes(2), token);
        return (result.Success, result.Output, result.Error);
    }

    private async Task<(bool Success, string Output, string Error)> RunProcessAsync(
        string executable, IReadOnlyList<string> arguments, TimeSpan timeoutValue, CancellationToken token)
    {
        var initialSettings = ProcessingSettings.Load(paths);
        var speed = initialSettings.ResolvedLocalSpeed;
        if (initialSettings.AttachmentMode != "local" || !LocalProcessingPolicy.CanContinue(speed))
            throw new HeavyWorkPausedException();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false, CreateNoWindow = true
        };
        startInfo.Environment["OMP_NUM_THREADS"] = "1";
        startInfo.Environment["MKL_NUM_THREADS"] = "1";
        startInfo.Environment["OPENBLAS_NUM_THREADS"] = "1";
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = WorkmateWorkerProcess.Start(startInfo);
        try { process.PriorityClass = speed == "full" ? ProcessPriorityClass.Normal : ProcessPriorityClass.BelowNormal; } catch { }
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(timeoutValue);
        try
        {
            while (!process.HasExited)
            {
                var settings = ProcessingSettings.Load(paths);
                if (settings.AttachmentMode != "local" || settings.ResolvedLocalSpeed != speed ||
                    !LocalProcessingPolicy.CanContinue(speed)) throw new HeavyWorkPausedException();
                await Task.Delay(TimeSpan.FromMilliseconds(500), timeout.Token);
            }
            await process.WaitForExitAsync(timeout.Token);
        }
        catch { if (!process.HasExited) process.Kill(true); throw; }
        return (process.ExitCode == 0, await output, await error);
    }

    private static string Trim(string text) => text.Length <= 1000 ? text : text[..1000];
}

internal sealed partial class MailStore
{
    internal event Action? OcrAttachmentQueued;
    internal event Action? FailedAttachmentsRequeued;
    internal sealed record FailedAttachmentResetResult(int Requeued, int MarkedUnsupported);

    public async Task<FailedAttachmentResetResult> ResetFailedAttachmentTextConversionsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        const string supported = "lower(original_filename) GLOB '*.csv' OR lower(original_filename) GLOB '*.doc' OR lower(original_filename) GLOB '*.docx' OR lower(original_filename) GLOB '*.epub' OR lower(original_filename) GLOB '*.html' OR lower(original_filename) GLOB '*.htm' OR lower(original_filename) GLOB '*.ipynb' OR lower(original_filename) GLOB '*.msg' OR lower(original_filename) GLOB '*.pdf' OR lower(original_filename) GLOB '*.txt' OR lower(original_filename) GLOB '*.text' OR lower(original_filename) GLOB '*.md' OR lower(original_filename) GLOB '*.markdown' OR lower(original_filename) GLOB '*.json' OR lower(original_filename) GLOB '*.jsonl' OR lower(original_filename) GLOB '*.pptx' OR lower(original_filename) GLOB '*.xls' OR lower(original_filename) GLOB '*.xlsx'";

        var requeued = await CountDistinctFailedFilesAsync(connection, transaction, supported, cancellationToken);
        // Snapshot OCR failures before resetting their attachment state. Retain
        // completed pages and their text so only unsuccessful pages are retried.
        await using (var ocr = connection.CreateCommand())
        {
            ocr.Transaction = transaction;
            ocr.CommandText = """
                CREATE TEMP TABLE retry_ocr_files(file_id INTEGER PRIMARY KEY);
                INSERT INTO retry_ocr_files
                SELECT DISTINCT attachment_file_id FROM email_attachments
                WHERE is_inline=0 AND extract_status='ocr_failed'
                UNION
                SELECT p.file_id FROM local_ocr_pages p
                WHERE p.status='failed' AND EXISTS(
                    SELECT 1 FROM email_attachments a WHERE a.attachment_file_id=p.file_id AND a.is_inline=0);
                SELECT COUNT(*) FROM retry_ocr_files;
                """;
            requeued += Convert.ToInt32(await ocr.ExecuteScalarAsync(cancellationToken));
            ocr.CommandText = """
                UPDATE email_attachments SET extract_status='ocr_pending',retry_count=0,next_attempt_at_ms=NULL
                WHERE is_inline=0 AND attachment_file_id IN (SELECT file_id FROM retry_ocr_files);
                UPDATE local_ocr_pages SET status='pending',text=NULL,error=NULL,attempts=0,next_at_ms=0
                WHERE file_id IN (SELECT file_id FROM retry_ocr_files) AND status='failed';
                UPDATE attachment_conversions SET status='ocr_pending',error_code=NULL,error_summary=NULL
                WHERE attachment_file_id IN (SELECT file_id FROM retry_ocr_files) AND conversion_type='ocr'
                  AND engine_version=$localOcrVersion;
                DROP TABLE retry_ocr_files;
                """;
            ocr.Parameters.AddWithValue("$localOcrVersion", PaddleOcrConverter.EngineVersion);
            await ocr.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var reset = connection.CreateCommand())
        {
            reset.Transaction = transaction;
            reset.CommandText = $"UPDATE email_attachments SET extract_status='pending',retry_count=0,next_attempt_at_ms=NULL WHERE is_inline=0 AND attachment_file_id IN (SELECT DISTINCT attachment_file_id FROM email_attachments WHERE is_inline=0 AND extract_status='failed' AND ({supported}));";
            await reset.ExecuteNonQueryAsync(cancellationToken);
        }

        const string rar = "lower(original_filename) GLOB '*.rar'";
        var unsupported = await CountDistinctFailedFilesAsync(connection, transaction, rar, cancellationToken);
        await using (var markUnsupported = connection.CreateCommand())
        {
            markUnsupported.Transaction = transaction;
            markUnsupported.CommandText = "UPDATE email_attachments SET extract_status='unsupported',retry_count=0,next_attempt_at_ms=NULL WHERE is_inline=0 AND attachment_file_id IN (SELECT DISTINCT attachment_file_id FROM email_attachments WHERE is_inline=0 AND extract_status='failed' AND lower(original_filename) GLOB '*.rar');";
            await markUnsupported.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        if (requeued > 0) FailedAttachmentsRequeued?.Invoke();
        return new(requeued, unsupported);
    }

    private static async Task<int> CountDistinctFailedFilesAsync(SqliteConnection connection, SqliteTransaction transaction, string condition, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT COUNT(DISTINCT attachment_file_id) FROM email_attachments WHERE is_inline=0 AND extract_status='failed' AND ({condition});";
        return Convert.ToInt32(await command.ExecuteScalarAsync(token));
    }

    internal async Task<int> GetAttachmentRetryDelayAsync(string status, long checkedAt, CancellationToken token)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT MIN(next_attempt_at_ms) FROM email_attachments
            WHERE extract_status=$status AND next_attempt_at_ms>$checkedAt;
            """;
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$checkedAt", checkedAt);
        var next = await command.ExecuteScalarAsync(token);
        return next is long due
            ? (int)Math.Clamp(due - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0, int.MaxValue)
            : Timeout.Infinite;
    }

    public async Task<IReadOnlyList<PendingAttachment>> GetPendingAttachmentsAsync(int limit, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureConversionSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.id, f.relative_path, MIN(a.original_filename), f.size_bytes, f.detected_mime_type
            FROM attachment_files AS f
            JOIN email_attachments AS a ON a.attachment_file_id=f.id
            LEFT JOIN attachment_conversions AS c
              ON c.attachment_file_id=f.id
             AND c.conversion_type='markitdown'
             AND c.engine_version='0.1.7'
            WHERE a.extract_status='pending'
              AND (a.next_attempt_at_ms IS NULL OR a.next_attempt_at_ms<=$now)
              AND (c.id IS NULL OR c.status IN ('failed','pending'))
            GROUP BY f.id, f.relative_path, f.size_bytes, f.detected_mime_type
            ORDER BY MIN(a.id)
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var results = new List<PendingAttachment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new PendingAttachment(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        return results;
    }

    public async Task SaveConversionAsync(
        PendingAttachment attachment,
        string status,
        string? markdown,
        string? errorCode,
        string? errorSummary,
        CancellationToken cancellationToken,
        string engineName = "markitdown", string engineVersion = "0.1.7")
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureConversionSchemaAsync(connection, cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await using (var conversion = connection.CreateCommand())
        {
            conversion.Transaction = transaction;
            conversion.CommandText = """
                INSERT INTO attachment_conversions(
                    attachment_file_id,conversion_type,engine_name,engine_version,status,
                    markdown_text,error_code,error_summary,completed_at_ms)
                VALUES($file,'markitdown',$engine,$version,$status,$markdown,$code,$summary,$now)
                ON CONFLICT(attachment_file_id,conversion_type,engine_version) DO UPDATE SET
                    status=excluded.status,
                    markdown_text=excluded.markdown_text,
                    error_code=excluded.error_code,
                    error_summary=excluded.error_summary,
                    completed_at_ms=excluded.completed_at_ms;
                """;
            conversion.Parameters.AddWithValue("$file", attachment.FileId);
            conversion.Parameters.AddWithValue("$engine", engineName);
            conversion.Parameters.AddWithValue("$version", engineVersion);
            conversion.Parameters.AddWithValue("$status", status);
            conversion.Parameters.AddWithValue("$markdown", (object?)markdown ?? DBNull.Value);
            conversion.Parameters.AddWithValue("$code", (object?)errorCode ?? DBNull.Value);
            conversion.Parameters.AddWithValue("$summary", (object?)errorSummary ?? DBNull.Value);
            conversion.Parameters.AddWithValue("$now", now);
            await conversion.ExecuteNonQueryAsync(cancellationToken);
        }

        var retryCount = 0;
        await using (var retryQuery = connection.CreateCommand())
        {
            retryQuery.Transaction = transaction;
            retryQuery.CommandText = "SELECT COALESCE(MAX(retry_count),0) FROM email_attachments WHERE attachment_file_id=$file;";
            retryQuery.Parameters.AddWithValue("$file", attachment.FileId);
            retryCount = Convert.ToInt32(await retryQuery.ExecuteScalarAsync(cancellationToken));
        }

        var effectiveStatus = status;
        long? nextAttemptAt = null;
        if (status == "failed")
        {
            retryCount++;
            if (retryCount < 3)
            {
                effectiveStatus = "pending";
                nextAttemptAt = now + (long)TimeSpan.FromMinutes(Math.Pow(2, retryCount)).TotalMilliseconds;
            }
        }

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE email_attachments
                SET extract_status=$status,retry_count=$retry,next_attempt_at_ms=$next
                WHERE attachment_file_id=$file;
                """;
            update.Parameters.AddWithValue("$status", effectiveStatus);
            update.Parameters.AddWithValue("$retry", retryCount);
            update.Parameters.AddWithValue("$next", (object?)nextAttemptAt ?? DBNull.Value);
            update.Parameters.AddWithValue("$file", attachment.FileId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await UpsertAttachmentFtsAsync(connection, transaction, attachment.FileId);
        await transaction.CommitAsync(cancellationToken);
        if (effectiveStatus == "ocr_pending") OcrAttachmentQueued?.Invoke();
    }

    private static async Task EnsureConversionSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var schema = connection.CreateCommand();
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS attachment_conversions(
                id INTEGER PRIMARY KEY,
                attachment_file_id INTEGER NOT NULL REFERENCES attachment_files(id) ON DELETE CASCADE,
                conversion_type TEXT NOT NULL,
                engine_name TEXT NOT NULL,
                engine_version TEXT NOT NULL,
                status TEXT NOT NULL,
                markdown_text TEXT,
                error_code TEXT,
                error_summary TEXT,
                completed_at_ms INTEGER,
                UNIQUE(attachment_file_id,conversion_type,engine_version));
            CREATE VIRTUAL TABLE IF NOT EXISTS attachments_fts
                USING fts5(file_name,mime_type,body,tokenize='trigram');
            """;
        await schema.ExecuteNonQueryAsync(cancellationToken);
    }
}
