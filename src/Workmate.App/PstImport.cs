using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record PstImportProgress(string Stage, int Current, int Total, int Imported, int Merged, int Failed, string Detail)
{
    public int Percent => Total <= 0 ? 0 : Math.Clamp((int)Math.Round(Current * 100d / Total), 0, 100);
}

internal sealed record PstImportResult(int Total, int Imported, int Merged, int Failed, bool Cancelled, string? Error);
internal sealed record PstManifestItem(uint Nid, uint FolderNid, string Signature);

internal sealed class PstImportService(LocalPaths paths, MailStore store)
{
    private string ExecutablePath
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable("WORKMATE_PSTFREE_PATH");
            return string.IsNullOrWhiteSpace(overridden)
                ? Path.Combine(AppContext.BaseDirectory, "Runtime", "pstfree", "pstfree.exe")
                : overridden;
        }
    }

    public async Task<PstImportResult> ImportAsync(string sourceFile, IProgress<PstImportProgress> progress, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(sourceFile).ToLowerInvariant();
        if (extension is not ".pst" and not ".ost")
            return new PstImportResult(0, 0, 0, 1, false, "请选择PST或OST文件。");
        if (!File.Exists(sourceFile))
            return new PstImportResult(0, 0, 0, 1, false, "选择的邮件文件不存在。");
        if (!File.Exists(ExecutablePath))
            return new PstImportResult(0, 0, 0, 1, false, $"未找到pstfree.exe，请将它放入：{ExecutablePath}");

        using var backgroundActivity = BackgroundWorkCoordinator.EnterMailImport();
        var source = new FileInfo(sourceFile);
        var fullPath = Path.GetFullPath(sourceFile);
        var sourceIdentity = BuildSourceIdentity(source);
        var legacyFingerprint = $"{fullPath}|{source.Length}|{source.LastWriteTimeUtc.Ticks}";
        var workRoot = Path.Combine(paths.TempDirectory, "pst-import", Guid.NewGuid().ToString("N"));
        var exportDirectory = Path.Combine(workRoot, "eml");
        Directory.CreateDirectory(exportDirectory);
        var total = 0;
        var imported = 0;
        var merged = 0;
        var failed = 0;
        try
        {
            progress.Report(new PstImportProgress("正在扫描邮件节点", 0, 0, 0, 0, 0, "以只读方式检查PST/OST"));
            var manifest = await TryReadManifestAsync(sourceFile, cancellationToken).ConfigureAwait(false);
            IReadOnlyDictionary<uint, string> previous = new Dictionary<uint, string>();
            PstManifestItem[] selected = [];
            string? nidFile = null;

            if (manifest is not null)
            {
                previous = await LoadCheckpointAsync(sourceIdentity, cancellationToken).ConfigureAwait(false);
                selected = manifest.Where(item => !previous.TryGetValue(item.Nid, out var signature) || signature != item.Signature).ToArray();
                total = selected.Length;
                progress.Report(new PstImportProgress("准备增量导出", 0, Math.Max(1, total), 0, 0, 0,
                    $"全库 {manifest.Count:N0} 封，新增或变更 {selected.Length:N0} 封"));

                if (selected.Length == 0)
                {
                    await SaveCheckpointAsync(sourceIdentity, fullPath, manifest, new HashSet<uint>(), previous, cancellationToken).ConfigureAwait(false);
                    progress.Report(new PstImportProgress("检查完成", 1, 1, 0, 0, 0, $"全库 {manifest.Count:N0} 封，没有新增或变更邮件"));
                    return new PstImportResult(0, 0, 0, 0, false, null);
                }

                nidFile = Path.Combine(workRoot, "selected-nids.txt");
                await File.WriteAllLinesAsync(nidFile, selected.Select(x => $"0x{x.Nid:X}"), Encoding.ASCII, cancellationToken).ConfigureAwait(false);
                await ExportAsync(sourceFile, exportDirectory, selected.Length, progress, cancellationToken, nidFile).ConfigureAwait(false);
            }
            else
            {
                var expectedTotal = await CountMessagesAsync(sourceFile, cancellationToken).ConfigureAwait(false);
                progress.Report(new PstImportProgress("正在使用兼容模式导出邮件", 0, expectedTotal, 0, 0, 0,
                    expectedTotal > 0 ? $"旧版pstfree不支持增量，预计导出 {expectedTotal:N0} 封" : "旧版pstfree不支持增量"));
                await ExportAsync(sourceFile, exportDirectory, expectedTotal, progress, cancellationToken, null).ConfigureAwait(false);
            }

            var files = Directory.EnumerateFiles(exportDirectory, "*.eml", SearchOption.AllDirectories)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            total = files.Length;
            var successfulNids = new HashSet<uint>();
            var progressClock = Stopwatch.StartNew();
            for (var index = 0; index < total; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = files[index];
                try
                {
                    var relative = Path.GetRelativePath(exportDirectory, file).Replace('\\', '/');
                    var folderPath = MailboxFolderPath.FromPstExportRelativePath(relative);
                    var nid = ParseExportedNid(file);
                    var sourceKey = nid is uint stableNid ? $"{sourceIdentity}|0x{stableNid:X}" : $"{legacyFingerprint}|{relative}";
                    var result = await store.ImportEmlAsync(file, extension[1..], sourceKey, folderPath).ConfigureAwait(false);
                    if (result.Inserted) imported++; else merged++;
                    if (nid is uint value) successfulNids.Add(value);
                }
                catch
                {
                    failed++;
                }
                if (index + 1 == total || progressClock.ElapsedMilliseconds >= 100)
                {
                    progress.Report(new PstImportProgress("正在导入邮件和附件", index + 1, total, imported, merged, failed, Path.GetFileName(file)));
                    progressClock.Restart();
                }
            }

            if (manifest is not null)
                await SaveCheckpointAsync(sourceIdentity, fullPath, manifest, successfulNids, previous, cancellationToken).ConfigureAwait(false);

            progress.Report(new PstImportProgress("导入完成", total, total, imported, merged, failed, Path.GetFileName(sourceFile)));
            return new PstImportResult(total, imported, merged, failed, false, null);
        }
        catch (OperationCanceledException)
        {
            progress.Report(new PstImportProgress("导入已取消", 0, 0, 0, 0, 0, "已提交的邮件已经保留，下次可继续增量导入。"));
            return new PstImportResult(total, imported, merged, failed, true, null);
        }
        catch (Exception ex)
        {
            progress.Report(new PstImportProgress("导入失败", 0, 0, 0, 0, 1, ex.Message));
            return new PstImportResult(0, 0, 0, 1, false, ex.Message);
        }
        finally
        {
            var safeRoot = Path.GetFullPath(Path.Combine(paths.TempDirectory, "pst-import")) + Path.DirectorySeparatorChar;
            var fullWorkRoot = Path.GetFullPath(workRoot);
            if (fullWorkRoot.StartsWith(safeRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(fullWorkRoot))
                await DeleteWorkDirectoryAsync(fullWorkRoot);
        }
    }

    private static string BuildSourceIdentity(FileInfo source)
    {
        var identity = $"{source.FullName.ToUpperInvariant()}|{source.CreationTimeUtc.Ticks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private async Task<IReadOnlyList<PstManifestItem>?> TryReadManifestAsync(string sourceFile, CancellationToken cancellationToken)
    {
        var result = await RunAsync([sourceFile, "--manifest"], cancellationToken, captureOutput: true).ConfigureAwait(false);
        if (result.ExitCode != 0) return null;
        var items = new List<PstManifestItem>();
        foreach (var line in result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var fields = line.Split('\t');
            if (fields.Length < 4 || !TryParseHex(fields[0], out var nid) || !TryParseHex(fields[1], out var parent)) continue;
            items.Add(new PstManifestItem(nid, parent, $"{parent:X8}|{fields[2]}|{fields[3]}"));
        }
        return items;
    }

    private async Task<IReadOnlyDictionary<uint, string>> LoadCheckpointAsync(string sourceIdentity, CancellationToken cancellationToken)
    {
        var result = new Dictionary<uint, string>();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString());
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT nid,item_signature FROM pst_item_states WHERE source_identity=$source;";
        command.Parameters.AddWithValue("$source", sourceIdentity);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result[checked((uint)reader.GetInt64(0))] = reader.GetString(1);
        return result;
    }

    private async Task SaveCheckpointAsync(
        string sourceIdentity,
        string sourcePath,
        IReadOnlyList<PstManifestItem> manifest,
        IReadOnlySet<uint> successfulNids,
        IReadOnlyDictionary<uint, string> previous,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString());
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM pst_item_states WHERE source_identity=$source;";
            delete.Parameters.AddWithValue("$source", sourceIdentity);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var item in manifest)
        {
            var unchanged = previous.TryGetValue(item.Nid, out var oldSignature) && oldSignature == item.Signature;
            if (!unchanged && !successfulNids.Contains(item.Nid)) continue;
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO pst_item_states(source_identity,source_path,nid,item_signature,folder_nid,last_seen_at_ms)
                VALUES($source,$path,$nid,$signature,$folder,$now);
                """;
            insert.Parameters.AddWithValue("$source", sourceIdentity);
            insert.Parameters.AddWithValue("$path", sourcePath);
            insert.Parameters.AddWithValue("$nid", item.Nid);
            insert.Parameters.AddWithValue("$signature", item.Signature);
            insert.Parameters.AddWithValue("$folder", item.FolderNid);
            insert.Parameters.AddWithValue("$now", now);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<int> CountMessagesAsync(string sourceFile, CancellationToken cancellationToken)
    {
        var result = await RunAsync([sourceFile, "--tree"], cancellationToken, captureOutput: true).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new InvalidOperationException(Trim(result.StandardError));
        return ParseTreeMessageCount(result.StandardOutput);
    }

    internal static int ParseTreeMessageCount(string output)
    {
        long total = 0;
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(line, @"\((\d+)(?:,[^)]*)?\)\s*$", RegexOptions.CultureInvariant);
            if (match.Success && long.TryParse(match.Groups[1].Value, out var count)) total += count;
        }
        return (int)Math.Min(int.MaxValue, total);
    }

    private async Task ExportAsync(string sourceFile, string outputDirectory, int expectedTotal, IProgress<PstImportProgress> progress, CancellationToken cancellationToken, string? nidFile)
    {
        var exportedPaths = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        using var watcher = new FileSystemWatcher(outputDirectory, "*.eml")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName,
            EnableRaisingEvents = true,
        };
        watcher.Created += (_, e) => exportedPaths.TryAdd(e.FullPath, 0);
        watcher.Renamed += (_, e) => exportedPaths.TryAdd(e.FullPath, 0);

        var arguments = nidFile is null
            ? new[] { sourceFile, "--export", outputDirectory, "--format", "eml" }
            : new[] { sourceFile, "--export-selected", outputDirectory, "--nids", nidFile, "--format", "eml" };
        using var process = WorkmateWorkerProcess.Start(CreateStartInfo(arguments, redirect: true));
        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdoutTask = DrainAsync(process.StandardOutput);
        try
        {
            while (!process.HasExited)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = exportedPaths.Count;
                progress.Report(new PstImportProgress(
                    nidFile is null ? "正在使用pstfree导出邮件" : "正在增量导出邮件",
                    current, expectedTotal, 0, 0, 0,
                    expectedTotal > 0 ? $"已导出 {current:N0} / {expectedTotal:N0} 封邮件" : $"已导出 {current:N0} 封邮件"));
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await StopProcessAsync(process).ConfigureAwait(false);
            throw;
        }
        var stderr = await stderrTask.ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException(Trim(stderr));
        var finalCount = Directory.EnumerateFiles(outputDirectory, "*.eml", SearchOption.AllDirectories).Count();
        progress.Report(new PstImportProgress("邮件导出完成", finalCount, Math.Max(1, expectedTotal), 0, 0, 0, $"实际导出 {finalCount:N0} 封邮件"));
    }

    private static uint? ParseExportedNid(string file)
    {
        var match = Regex.Match(Path.GetFileName(file), @"^0x([0-9A-F]+)\.eml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success && uint.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out var nid) ? nid : null;
    }

    private static bool TryParseHex(string value, out uint result) =>
        uint.TryParse(value.Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase),
            System.Globalization.NumberStyles.HexNumber, null, out result);

    private static async Task DrainAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is not null) { }
    }

    private async Task<(int ExitCode, string StandardOutput, string StandardError)> RunAsync(IEnumerable<string> arguments, CancellationToken cancellationToken, bool captureOutput)
    {
        using var process = WorkmateWorkerProcess.Start(CreateStartInfo(arguments, captureOutput));
        var stdout = captureOutput ? process.StandardOutput.ReadToEndAsync() : Task.FromResult(string.Empty);
        var stderr = captureOutput ? process.StandardError.ReadToEndAsync() : Task.FromResult(string.Empty);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await StopProcessAsync(process);
            throw;
        }
        return (process.ExitCode, await stdout, await stderr);
    }

    private static async Task StopProcessAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    private static async Task DeleteWorkDirectoryAsync(string directory)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { Directory.Delete(directory, true); return; }
            catch (IOException) when (attempt < 2) { await Task.Delay(300); }
            catch (UnauthorizedAccessException) when (attempt < 2) { await Task.Delay(300); }
        }
    }

    private ProcessStartInfo CreateStartInfo(IEnumerable<string> arguments, bool redirect)
    {
        var info = new ProcessStartInfo
        {
            FileName = ExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            WorkingDirectory = Path.GetDirectoryName(ExecutablePath)!,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    private static string Trim(string text) => string.IsNullOrWhiteSpace(text) ? "pstfree未返回可用错误信息。" : text.Length > 1200 ? text[..1200] : text.Trim();
}
