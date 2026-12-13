using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record PendingOcrAttachment(
    long FileId,
    string RelativePath,
    string FileName,
    long SizeBytes,
    string? MimeType);

internal sealed record OcrWorkerResult(
    bool Ok,
    string Markdown,
    int PageCount,
    int LineCount,
    double? MeanConfidence,
    string? Error);

internal sealed class OcrScheduler(LocalPaths paths, MailStore store)
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(15);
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
        await using var converter = new PaddleOcrConverter(paths, store);
        while (!_shutdown.IsCancellationRequested)
        {
            var settings = ProcessingSettings.Load(paths);
            var speed = settings.ResolvedLocalSpeed;
            var resources = LocalProcessingPolicy.GetResources();
            var options = LocalProcessingPolicy.GetOptions(speed, resources, Environment.ProcessorCount);
            if (settings.OcrMode != "local" || !ProcessingSettings.LocalAvailable(paths, true) ||
                !Directory.Exists(paths.OcrModelDirectory) || BackgroundWorkCoordinator.IsMailImportBlocking(options) ||
                !LocalProcessingPolicy.CanStart(speed, WindowsSessionState.GetSnapshot(), resources))
            {
                if (settings.OcrMode != "local" || speed != "full" ||
                    !LocalProcessingPolicy.HasStartMemory(resources))
                    converter.ReleaseResources();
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
                    converter.ReleaseResources();
                    var retryDelay = await store.GetAttachmentRetryDelayAsync("ocr_pending", checkedAt, _shutdown.Token);
                    await _wakeSignal.WaitAsync(retryDelay, _shutdown.Token);
                }
                else
                    await Task.Delay(TimeSpan.FromMilliseconds(250), _shutdown.Token);
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { break; }
            catch
            {
                await Task.Delay(IdleDelay, _shutdown.Token);
            }
        }
    }
}

internal sealed class PaddleOcrConverter(LocalPaths paths, MailStore store) : IAsyncDisposable
{
    internal const string EngineVersion = "3.7.1-PP-OCRv5-utf8";
    private const long MaxImageBytes = 100L * 1024 * 1024;
    private readonly PaddleOcrWorker _worker = new(paths);
    private long _lastTimedOutFile;

    public async Task<int> ConvertPendingAsync(string speed, FullSpeedOptions options, CancellationToken cancellationToken)
    {
        if (!_worker.IsRuntimeAvailable) return 0;
        var batch = speed == "full" ? options.ResolveOcrBatchSize() : 1;
        var attachments = await store.GetPendingOcrAttachmentsAsync(batch, cancellationToken, _lastTimedOutFile);
        _lastTimedOutFile = 0;
        foreach (var attachment in attachments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ProcessingSettings.Load(paths).ResolvedLocalSpeed != speed ||
                !LocalProcessingPolicy.CanStart(speed, WindowsSessionState.GetSnapshot(), LocalProcessingPolicy.GetResources()))
                break;
            await ConvertOneAsync(attachment, cancellationToken);
        }
        return attachments.Count;
    }

    private async Task ConvertOneAsync(PendingOcrAttachment attachment, CancellationToken cancellationToken)
    {
        using var activity = AttachmentProcessingActivity.Begin(attachment.FileId, "ocr");
        if (attachment.SizeBytes > MaxImageBytes)
        {
            await store.SaveOcrConversionAsync(attachment, "skipped", null, "file_too_large", "附件超过100 MB OCR上限。", cancellationToken);
            return;
        }

        var root = Path.GetFullPath(paths.AttachmentDirectory) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(paths.AttachmentDirectory, attachment.RelativePath));
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
        {
            await store.SaveOcrConversionAsync(attachment, "failed", null, "missing_attachment", "OCR原始附件不存在。", cancellationToken);
            return;
        }

        try
        {
            var kind = Path.GetExtension(attachment.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(attachment.MimeType, "application/pdf", StringComparison.OrdinalIgnoreCase)
                ? "pdf" : "image";
            if (kind == "pdf")
            {
                await ConvertPdfPageAsync(attachment, fullPath, cancellationToken);
                return;
            }
            var result = await _worker.RecognizeAsync(fullPath, kind, cancellationToken);
            if (!result.Ok)
            {
                await store.SaveOcrConversionAsync(attachment, "failed", null, "paddleocr_failed", Trim(result.Error), cancellationToken);
                return;
            }
            if (string.IsNullOrWhiteSpace(result.Markdown))
            {
                await store.SaveOcrConversionAsync(attachment, "no_text", null, "no_ocr_text", "PaddleOCR未识别到文字。", cancellationToken);
                return;
            }

            var metadata = $"<!-- PaddleOCR pages={result.PageCount}; lines={result.LineCount}; mean_confidence={result.MeanConfidence?.ToString("0.000") ?? "n/a"} -->";
            await store.SaveOcrConversionAsync(attachment, "completed", metadata + Environment.NewLine + result.Markdown, null, null, cancellationToken);
        }
        catch (HeavyWorkPausedException) { }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (TimeoutException ex)
        {
            _lastTimedOutFile = attachment.FileId;
            await store.SaveOcrConversionAsync(attachment, "ocr_failed", null, "ocr_timeout", Trim(ex.Message), cancellationToken);
        }
        catch (Exception ex)
        {
            await store.SaveOcrConversionAsync(attachment, "failed", null, "ocr_worker_error", Trim(ex.Message), CancellationToken.None);
        }
    }

    private async Task ConvertPdfPageAsync(PendingOcrAttachment attachment, string path, CancellationToken token)
    {
        var pages = await store.GetLocalOcrPagesAsync(attachment.FileId, token);
        if (pages.Count == 0)
            pages = await store.InitializeLocalOcrPagesAsync(attachment.FileId, PdfPageSplitter.CountPages(path), token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var page = pages.FirstOrDefault(x => x.Status == "pending" && x.NextAt <= now);
        if (page is not null)
        {
            AttachmentProcessingActivity.SetPage(attachment.FileId, page.Number, pages.Count, page.Attempts > 0);
            var status = "completed";
            string? text = null;
            string? error = null;
            try
            {
                var result = await _worker.RecognizeAsync(path, "pdf", token, page.Number);
                if (!result.Ok || result.PageCount != 1)
                    throw new InvalidDataException(Trim(result.Error));
                text = result.Markdown;
            }
            catch (TimeoutException ex)
            {
                _lastTimedOutFile = attachment.FileId;
                status = "failed";
                error = Trim(ex.Message);
            }
            catch (Exception ex) when (ex is not (HeavyWorkPausedException or OperationCanceledException))
            {
                status = page.Attempts + 1 >= 3 ? "failed" : "pending";
                error = Trim(ex.Message);
            }
            var nextAt = status == "pending" ? DateTimeOffset.UtcNow.AddMinutes(Math.Pow(2, page.Attempts + 1)).ToUnixTimeMilliseconds() : 0;
            await store.SaveLocalOcrPageAsync(attachment.FileId, page.Number, status, text, error, nextAt, token);
            pages = await store.GetLocalOcrPagesAsync(attachment.FileId, token);
        }
        var pending = pages.Where(x => x.Status == "pending").ToArray();
        if (pending.Length > 0)
        {
            await store.DeferLocalOcrAsync(attachment.FileId, pending.Min(x => x.NextAt), token);
            return;
        }

        var (markdown, failed) = await store.ReadLocalOcrResultAsync(attachment.FileId, token);
        // A normal empty page is successful. Unreadable pages remain available for manual retry.
        var hasText = !string.IsNullOrWhiteSpace(markdown);
        var summary = failed == 0 ? null : $"共有 {failed} / {pages.Count} 页识别失败，可重新排队失败页。";
        await store.SaveOcrConversionAsync(attachment,
            hasText ? "completed" : failed > 0 ? "ocr_failed" : "no_text",
            markdown, failed > 0 ? "partial_page_failure" : null, summary, token);
    }

    public void ReleaseResources() => _worker.Recycle();

    public ValueTask DisposeAsync() => _worker.DisposeAsync();
    private static string Trim(string? value) => string.IsNullOrWhiteSpace(value) ? "PaddleOCR未返回错误信息。" : value.Length <= 1000 ? value : value[..1000];
}

internal sealed class PaddleOcrWorker(LocalPaths paths) : IAsyncDisposable
{
    private const string ReadyPrefix = "WORKMATE_OCR_READY";
    private const string ResultPrefix = "WORKMATE_OCR_RESULT ";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private Process? _process;
    private int _imageRequestsSinceRestart;
    private int _workerThreadCount;
    private bool _workerHighThroughput;
    private bool _workerKeepAlive;
    private string? _workerRecognitionModel;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool IsRuntimeAvailable => File.Exists(paths.OcrPythonPath) && File.Exists(paths.OcrScriptPath);

    public async Task<OcrWorkerResult> RecognizeAsync(string path, string kind, CancellationToken cancellationToken, int? pageNumber = null)
    {
        await _gate.WaitAsync(cancellationToken);
        var timeoutSeconds = 180;
        try
        {
            var settings = ProcessingSettings.Load(paths);
            var speed = settings.ResolvedLocalSpeed;
            var resources = LocalProcessingPolicy.GetResources();
            var options = LocalProcessingPolicy.GetOptions(speed, resources, Environment.ProcessorCount);
            if (settings.OcrMode != "local" || !LocalProcessingPolicy.CanContinue(speed, WindowsSessionState.GetSnapshot(), resources))
                throw new HeavyWorkPausedException();

            var desiredThreadCount = options.ResolveOcrThreads(Environment.ProcessorCount);
            var highThroughput = speed == "full";
            var desiredKeepAlive = options.ResolveKeepOcrWorkerAlive();
            var recognitionModel = settings.OcrLanguage == "en" && ProcessingSettings.HasEnglishOcrModel(paths)
                ? ProcessingSettings.EnglishOcrModel(paths) : null;
            timeoutSeconds = Math.Clamp(settings.OcrTimeoutSeconds, 30, 180);
            if (_process is { HasExited: false } &&
                (_workerThreadCount != desiredThreadCount || _workerHighThroughput != highThroughput ||
                 _workerKeepAlive != desiredKeepAlive || _workerRecognitionModel != recognitionModel))
                StopProcess();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            await EnsureStartedAsync(desiredThreadCount, speed, desiredKeepAlive, recognitionModel, timeout.Token);
            var request = JsonSerializer.Serialize(new { path, kind, page_number = pageNumber });
            await _process!.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token);
            await _process.StandardInput.FlushAsync(timeout.Token);
            while (true)
            {
                var line = await ReadWorkerLineAsync(speed, timeout.Token);
                if (line is null) throw new InvalidOperationException("PaddleOCR工作进程意外退出。");
                if (!line.StartsWith(ResultPrefix, StringComparison.Ordinal)) continue;
                timeout.Token.ThrowIfCancellationRequested();
                var result = JsonSerializer.Deserialize<OcrWorkerResult>(NormalizeWorkerJson(line[ResultPrefix.Length..]), JsonOptions)
                             ?? throw new InvalidDataException("PaddleOCR返回了空结果。");
                if (!_workerKeepAlive && ++_imageRequestsSinceRestart >= 5)
                {
                    StopProcess();
                }
                return result;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            StopProcess();
            throw new TimeoutException(pageNumber is null ? $"单个附件 OCR 超过 {timeoutSeconds} 秒。" : $"第 {pageNumber} 页 OCR 超过 {timeoutSeconds} 秒。");
        }
        catch
        {
            StopProcess();
            throw;
        }
        finally { _gate.Release(); }
    }

    internal static string NormalizeWorkerJson(string payload) => payload.TrimStart('\uFEFF');

    private async Task EnsureStartedAsync(int threadCount, string speed, bool keepAlive, string? recognitionModel, CancellationToken cancellationToken)
    {
        if (_process is { HasExited: false }) return;
        if (!IsRuntimeAvailable)
            throw new FileNotFoundException("未配置PaddleOCR私有Python运行环境。", paths.OcrPythonPath);

        StopProcess();
        var info = new ProcessStartInfo
        {
            FileName = paths.OcrPythonPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(paths.OcrScriptPath)!,
        };
        foreach (var argument in paths.PythonComponentArguments(RuntimePackageInstaller.Ocr, info.FileName,
                     ["-X", "utf8", paths.OcrScriptPath, "--worker"]))
            info.ArgumentList.Add(argument);
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True";
        info.Environment["PADDLE_PDX_CACHE_HOME"] = paths.OcrModelDirectory;
        info.Environment["WORKMATE_OCR_OFFICIAL_MODELS"] = paths.OcrModelDirectory == paths.OfficialOcrModels
            ? Path.Combine(paths.OfficialOcrModels, "official_models") : "";
        info.Environment["FLAGS_enable_pir_api"] = "0";
        info.Environment["FLAGS_enable_pir_in_executor"] = "0";
        info.Environment["OMP_NUM_THREADS"] = threadCount.ToString();
        info.Environment["MKL_NUM_THREADS"] = threadCount.ToString();
        info.Environment["WORKMATE_OCR_CPU_THREADS"] = threadCount.ToString();
        info.Environment["WORKMATE_OCR_RECOGNITION_MODEL"] = recognitionModel ?? "";
        var highThroughput = speed == "full";
        info.Environment["WORKMATE_OCR_HIGH_THROUGHPUT"] = highThroughput ? "1" : "0";
        _process = WorkmateWorkerProcess.Start(info);
        _workerThreadCount = threadCount;
        _workerHighThroughput = highThroughput;
        _workerKeepAlive = keepAlive;
        _workerRecognitionModel = recognitionModel;
        try
        {
            _process.PriorityClass = highThroughput ? ProcessPriorityClass.Normal : ProcessPriorityClass.BelowNormal;
        }
        catch { }
        _process.BeginErrorReadLine();

        while (true)
        {
            var line = await ReadWorkerLineAsync(speed, cancellationToken);
            if (line is null) throw new InvalidOperationException("PaddleOCR模型加载失败，工作进程已退出。");
            if (line.StartsWith(ReadyPrefix, StringComparison.Ordinal)) return;
        }
    }

    private async Task<string?> ReadWorkerLineAsync(string speed, CancellationToken cancellationToken)
    {
        var readTask = _process!.StandardOutput.ReadLineAsync(cancellationToken).AsTask();
        while (!readTask.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var settings = ProcessingSettings.Load(paths);
            if (settings.OcrMode != "local" || settings.ResolvedLocalSpeed != speed ||
                !LocalProcessingPolicy.CanContinue(speed))
            {
                StopProcess();
                throw new HeavyWorkPausedException();
            }

            await Task.WhenAny(
                readTask,
                Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken));
        }

        return await readTask;
    }

    public void Recycle() => StopProcess();

    private void StopProcess()
    {
        _imageRequestsSinceRestart = 0;
        _workerThreadCount = 0;
        _workerHighThroughput = false;
        _workerKeepAlive = false;
        if (_process is null) return;
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
        }
        catch { }
        _process.Dispose();
        _process = null;
    }

    public ValueTask DisposeAsync()
    {
        StopProcess();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed partial class MailStore
{
    public async Task<IReadOnlyList<PendingOcrAttachment>> GetPendingOcrAttachmentsAsync(int limit, CancellationToken cancellationToken, long deprioritizedFile = 0)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.id,f.relative_path,MIN(a.original_filename),f.size_bytes,f.detected_mime_type
            FROM attachment_files f
            JOIN email_attachments a ON a.attachment_file_id=f.id
            LEFT JOIN attachment_conversions c
              ON c.attachment_file_id=f.id AND c.conversion_type='ocr' AND c.engine_version=$version
            WHERE a.extract_status='ocr_pending'
              AND lower(COALESCE(f.detected_mime_type,'')) NOT LIKE 'image/%'
              AND NOT EXISTS (
                    SELECT 1 FROM email_attachments image_a
                    WHERE image_a.attachment_file_id=f.id
                      AND (lower(image_a.original_filename) GLOB '*.jpg'
                          OR lower(image_a.original_filename) GLOB '*.jpeg'
                          OR lower(image_a.original_filename) GLOB '*.png'
                          OR lower(image_a.original_filename) GLOB '*.gif'
                          OR lower(image_a.original_filename) GLOB '*.bmp'
                          OR lower(image_a.original_filename) GLOB '*.tif'
                          OR lower(image_a.original_filename) GLOB '*.tiff'
                          OR lower(image_a.original_filename) GLOB '*.webp'
                          OR lower(image_a.original_filename) GLOB '*.jfif'
                          OR lower(image_a.original_filename) GLOB '*.svg'
                          OR lower(image_a.original_filename) GLOB '*.svgz'
                          OR lower(image_a.original_filename) GLOB '*.ico'
                          OR lower(image_a.original_filename) GLOB '*.heic'
                          OR lower(image_a.original_filename) GLOB '*.heif'
                          OR lower(image_a.original_filename) GLOB '*.avif'
                          OR lower(image_a.original_filename) GLOB '*.raw'
                          OR lower(image_a.original_filename) GLOB '*.dng'))
              AND (lower(a.original_filename) GLOB '*.pdf'
                   OR lower(COALESCE(f.detected_mime_type,''))='application/pdf')
              AND (a.next_attempt_at_ms IS NULL OR a.next_attempt_at_ms<=$now)
              AND (c.id IS NULL OR c.status IN ('failed','ocr_pending'))
            GROUP BY f.id,f.relative_path,f.size_bytes,f.detected_mime_type
            ORDER BY CASE WHEN f.id=$deprioritized THEN 1 ELSE 0 END,MIN(a.id)
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$version", PaddleOcrConverter.EngineVersion);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$deprioritized", deprioritizedFile);
        var rows = new List<PendingOcrAttachment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new PendingOcrAttachment(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        return rows;
    }

    public async Task SaveOcrConversionAsync(
        PendingOcrAttachment attachment,
        string status,
        string? markdown,
        string? errorCode,
        string? errorSummary,
        CancellationToken cancellationToken,
        string engineName = "PaddleOCR", string engineVersion = PaddleOcrConverter.EngineVersion)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using (var conversion = connection.CreateCommand())
        {
            conversion.Transaction = transaction;
            conversion.CommandText = """
                INSERT INTO attachment_conversions(
                    attachment_file_id,conversion_type,engine_name,engine_version,status,
                    markdown_text,error_code,error_summary,completed_at_ms)
                VALUES($file,'ocr',$engine,$version,$status,$markdown,$code,$summary,$now)
                ON CONFLICT(attachment_file_id,conversion_type,engine_version) DO UPDATE SET
                    status=excluded.status,markdown_text=excluded.markdown_text,
                    error_code=excluded.error_code,error_summary=excluded.error_summary,
                    completed_at_ms=excluded.completed_at_ms;
                """;
            conversion.Parameters.AddWithValue("$file", attachment.FileId);
            conversion.Parameters.AddWithValue("$version", engineVersion);
            conversion.Parameters.AddWithValue("$engine", engineName);
            conversion.Parameters.AddWithValue("$status", status);
            conversion.Parameters.AddWithValue("$markdown", (object?)markdown ?? DBNull.Value);
            conversion.Parameters.AddWithValue("$code", (object?)errorCode ?? DBNull.Value);
            conversion.Parameters.AddWithValue("$summary", (object?)errorSummary ?? DBNull.Value);
            conversion.Parameters.AddWithValue("$now", now);
            await conversion.ExecuteNonQueryAsync(cancellationToken);
        }

        var retries = 0;
        await using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = "SELECT COALESCE(MAX(retry_count),0) FROM email_attachments WHERE attachment_file_id=$file;";
            query.Parameters.AddWithValue("$file", attachment.FileId);
            retries = Convert.ToInt32(await query.ExecuteScalarAsync(cancellationToken));
        }
        var effectiveStatus = status;
        long? nextAttempt = null;
        if (status == "failed")
        {
            retries++;
            effectiveStatus = retries < 3 ? "ocr_pending" : "ocr_failed";
            if (retries < 3) nextAttempt = now + (long)TimeSpan.FromMinutes(Math.Pow(2, retries)).TotalMilliseconds;
        }
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE email_attachments SET extract_status=$status,retry_count=$retry,next_attempt_at_ms=$next WHERE attachment_file_id=$file;";
            update.Parameters.AddWithValue("$status", effectiveStatus);
            update.Parameters.AddWithValue("$retry", retries);
            update.Parameters.AddWithValue("$next", (object?)nextAttempt ?? DBNull.Value);
            update.Parameters.AddWithValue("$file", attachment.FileId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await UpsertAttachmentFtsAsync(connection, transaction, attachment.FileId);
        await transaction.CommitAsync(cancellationToken);
    }
}
