using Microsoft.Data.Sqlite;
using MimeKit;

namespace Workmate;

internal sealed partial class MailStore
{
    private static string? SafeAttachmentExtension(string? name)
    {
        var extension = Path.GetExtension(name);
        return extension is { Length: >= 2 and <= 17 } && extension.Skip(1).All(char.IsAsciiLetterOrDigit)
            ? extension.ToLowerInvariant() : null;
    }

    private static string AttachmentExtension(string? name, string? mime)
        => SafeAttachmentExtension(name) ?? (mime is not null && MimeTypes.TryGetExtension(mime, out var extension)
            ? SafeAttachmentExtension("file." + extension.TrimStart('.')) : null) ?? ".bin";

    private static string AttachmentStoragePath(string hash, string extension)
        => $"{hash[..2]}/{hash[2..4]}/{hash}{extension}";

    private string? ManagedAttachmentPath(string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':')) return null;
        var root = Path.GetFullPath(paths.AttachmentDirectory).TrimEnd(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(relative, root);
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        var current = full;
        while (!current.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
            current = Path.GetDirectoryName(current)!;
        }
        return full;
    }

    private async Task<long> StoreAttachmentFileAsync(SqliteConnection db, SqliteTransaction tx, string hash,
        long size, string mime, string originalName, string temp, long now)
    {
        long? id = null;
        string? oldPath = null;
        using (var lookup = HomeCommand(db, tx,
            "SELECT id,relative_path FROM attachment_files WHERE sha256=$hash;", ("$hash", hash)))
        using (var reader = await lookup.ExecuteReaderAsync())
            if (await reader.ReadAsync()) (id, oldPath) = (reader.GetInt64(0), reader.GetString(1));

        if (oldPath is not null && ManagedAttachmentPath(oldPath) is { } oldFile && File.Exists(oldFile)) return id!.Value;
        var relative = AttachmentStoragePath(hash, SafeAttachmentExtension(oldPath) ?? AttachmentExtension(originalName, mime));
        var destination = ManagedAttachmentPath(relative) ?? throw new IOException("附件存储路径无效。");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (!File.Exists(destination)) File.Move(temp, destination);
        else if (!string.Equals(await HashFileAsync(destination), hash, StringComparison.OrdinalIgnoreCase))
            throw new IOException("附件路径已被不同内容占用。");

        using var command = HomeCommand(db, tx, """
            INSERT INTO attachment_files(sha256,size_bytes,detected_mime_type,relative_path,storage_status,created_at_ms)
            VALUES($hash,$size,$mime,$path,'ready',$now)
            ON CONFLICT(sha256) DO UPDATE SET relative_path=excluded.relative_path,storage_status='ready' RETURNING id;
            """, ("$hash", hash), ("$size", size), ("$mime", mime), ("$path", relative), ("$now", now));
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task MigrateAttachmentExtensionsAsync(SqliteConnection db)
    {
        long after = 0;
        var retry = false;
        while (true)
        {
            using var tx = db.BeginTransaction();
            var files = await ReadHomeRowsAsync(db, tx, """
                SELECT f.id,f.sha256,f.relative_path,f.detected_mime_type,
                    (SELECT a.original_filename FROM email_attachments a WHERE a.attachment_file_id=f.id
                     ORDER BY instr(a.original_filename,'.')=0,a.id LIMIT 1)
                FROM attachment_files f WHERE f.id>$after ORDER BY f.id LIMIT 256;
                """, CancellationToken.None, row => (Id: row.GetInt64(0), Hash: row.GetString(1),
                    Relative: row.GetString(2), Mime: NullableText(row, 3), Name: NullableText(row, 4)), ("$after", after));
            if (files.Count == 0) break;
            var duplicates = new List<string>();
            foreach (var file in files)
            {
                after = file.Id;
                if (file.Hash.Length != 64 || !file.Hash.All(Uri.IsHexDigit)) continue;
                var extension = SafeAttachmentExtension(file.Relative) ?? AttachmentExtension(file.Name, file.Mime);
                var relative = AttachmentStoragePath(file.Hash, extension);
                if (file.Relative.Replace('\\', '/').Equals(relative, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var source = ManagedAttachmentPath(file.Relative);
                    var target = ManagedAttachmentPath(relative);
                    if (source is null || target is null) continue;
                    if (File.Exists(target))
                    {
                        // A prior startup might have moved the file before committing its database path.
                        if (!string.Equals(await HashFileAsync(target), file.Hash, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("目标路径已被不同内容占用。");
                        if (File.Exists(source) && string.Equals(await HashFileAsync(source), file.Hash, StringComparison.OrdinalIgnoreCase))
                            duplicates.Add(source);
                    }
                    else
                    {
                        if (!File.Exists(source)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Move(source, target);
                    }
                    using var update = HomeCommand(db, tx, "UPDATE attachment_files SET relative_path=$path WHERE id=$id;",
                        ("$path", relative), ("$id", file.Id));
                    await update.ExecuteNonQueryAsync();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    retry = true;
                    System.Diagnostics.Trace.TraceWarning("Workmate attachment extension migration will retry file {0}: {1}", file.Id, ex.GetType().Name);
                }
            }
            await tx.CommitAsync();
            foreach (var path in duplicates)
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { System.Diagnostics.Trace.TraceWarning("Workmate could not clean up a duplicate legacy attachment: {0}", ex.GetType().Name); }
            }
        }
        if (retry) return;
        using var done = HomeCommand(db, null, """
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
            VALUES(37,'attachment_filename_extensions',unixepoch('subsec')*1000);
            """);
        await done.ExecuteNonQueryAsync();
    }
}
