using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Workmate;

internal sealed record ManualEmlImportProgress(
    string Stage,
    int Processed,
    int Total,
    int Imported,
    int Merged,
    int Failed,
    string Detail)
{
    public int Percent => Total <= 0 ? 0 : Math.Clamp((int)Math.Round(Processed * 100.0 / Total), 0, 100);
}

internal sealed record ManualEmlImportResult(
    int Total,
    int Imported,
    int Merged,
    int Failed,
    long ExportDirectoryBytes,
    bool Cancelled,
    IReadOnlyList<string> SuccessfulFiles,
    IReadOnlyList<string> FailedFiles);

internal sealed class ManualEmlImportService(LocalPaths paths, MailStore store)
{
    private const string SourceType = "eml";

    public string GetImportDirectory(ImapProfile profile)
    {
        var identity = string.Join("_", new[] { profile.Username, profile.Host, profile.ServerType }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToLowerInvariant())))[..8];
        return Path.Combine(paths.ManualImportDirectory, MakeSafeFolderName(identity) + "_" + hash);
    }

    public bool IsInManualImportRoot(string directory)
    {
        var root = Path.GetFullPath(paths.ManualImportDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full.Equals(root, StringComparison.OrdinalIgnoreCase) ||
               full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               full.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<ManualEmlImportResult> ImportAsync(
        ImapProfile profile,
        IProgress<ManualEmlImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        var importDirectory = GetImportDirectory(profile);
        Directory.CreateDirectory(importDirectory);
        if (!IsInManualImportRoot(importDirectory))
            throw new InvalidOperationException("Manual import directory is outside application data.");

        var files = Directory.EnumerateFiles(importDirectory, "*.eml", SearchOption.AllDirectories)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var total = files.Length;
        var imported = 0;
        var merged = 0;
        var failed = 0;
        var successfulFiles = new List<string>();
        var failedFiles = new List<string>();
        var sizeBytes = GetDirectorySize(importDirectory);
        var clock = Stopwatch.StartNew();

        progress?.Report(new ManualEmlImportProgress("Scanning exported EML files", 0, total, 0, 0, 0, importDirectory));

        try
        {
            for (var index = 0; index < total; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = files[index];
                try
                {
                    var relative = Path.GetRelativePath(importDirectory, file).Replace('\\', '/');
                    var folderPath = MailboxFolderPath.FromClientExportRelativePath(relative);
                    var sourceKey = await BuildSourceKeyAsync(profile, relative, file, cancellationToken).ConfigureAwait(false);
                    var result = await store.ImportEmlAsync(file, SourceType, sourceKey, folderPath).ConfigureAwait(false);
                    if (result.Inserted) imported++; else merged++;
                    successfulFiles.Add(file);
                }
                catch
                {
                    failed++;
                    failedFiles.Add(file);
                }

                if (index + 1 == total || clock.ElapsedMilliseconds >= 100)
                {
                    progress?.Report(new ManualEmlImportProgress(
                        "Importing exported EML files",
                        index + 1,
                        total,
                        imported,
                        merged,
                        failed,
                        Path.GetFileName(file)));
                    clock.Restart();
                }
            }

            progress?.Report(new ManualEmlImportProgress("Manual EML import completed", total, total, imported, merged, failed, importDirectory));
            return new ManualEmlImportResult(total, imported, merged, failed, sizeBytes, false, successfulFiles, failedFiles);
        }
        catch (OperationCanceledException)
        {
            progress?.Report(new ManualEmlImportProgress("Manual EML import cancelled", 0, total, imported, merged, failed, importDirectory));
            return new ManualEmlImportResult(total, imported, merged, failed, sizeBytes, true, successfulFiles, failedFiles);
        }
    }

    public int DeleteImportedFiles(string importDirectory, IEnumerable<string> successfulFiles)
    {
        if (!IsInManualImportRoot(importDirectory))
            throw new InvalidOperationException("Manual import directory is outside application data.");

        var deleted = 0;
        foreach (var file in successfulFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsInManualImportRoot(file)) continue;
            try
            {
                if (!File.Exists(file)) continue;
                File.Delete(file);
                deleted++;
            }
            catch
            {
                // Keep files that cannot be removed; failed cleanup is safer than broad deletion.
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(importDirectory, "*", SearchOption.AllDirectories)
                     .OrderByDescending(x => x.Length))
        {
            try
            {
                if (IsInManualImportRoot(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            catch
            {
            }
        }

        return deleted;
    }

    public static long GetDirectorySize(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; }
            catch { }
        }
        return total;
    }

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.##} {units[unit]}";
    }

    private static async Task<string> BuildSourceKeyAsync(ImapProfile profile, string relativePath, string file, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, useAsync: true);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        return $"manual-eml|{profile.Username}|{profile.Host}|{MailboxFolderPath.Normalize(relativePath)}|{hash}";
    }

    private static string MakeSafeFolderName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var chars = value.Trim().Select(ch => invalid.Contains(ch) || char.IsWhiteSpace(ch) ? '_' : ch).ToArray();
        var safe = new string(chars).Trim('_');
        return string.IsNullOrWhiteSpace(safe) ? "mail_account" : safe;
    }
}
