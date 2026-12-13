using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace Workmate;

internal sealed record CoremailImportResult(int Imported, int Merged, int Failed, int Missing, int Unclassified);
internal sealed class CoremailImportService(LocalPaths paths, MailStore store)
{
    private sealed record Entry(long Id, long Fid, string Token);

    public async Task<CoremailImportResult> ImportAsync(string account, IProgress<string> progress, CancellationToken token)
    {
        account = Path.GetFullPath(account);
        var temp = Path.Combine(paths.TempDirectory, "coremail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            progress.Report("正在校验 Coremail 邮件索引和文件夹信息……");
            var encrypted = ReadStable(Path.Combine(account, "mail.edbx2"));
            var key = RecoverKey(encrypted);
            var mailFile = Path.Combine(temp, "mail.sqlite");
            var settingFile = Path.Combine(temp, "setting.sqlite");
            try
            {
                await File.WriteAllBytesAsync(mailFile, DecodeDatabase(encrypted, key), token);
                await File.WriteAllBytesAsync(settingFile, DecodeDatabase(ReadStable(Path.Combine(account, "setting.edbx2")), key), token);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
            var folders = new Dictionary<long, (string Name, long Parent)>();
            var entries = new List<Entry>();
            await using (var settings = await OpenCheckedAsync(settingFile, token))
            {
                using var command = settings.CreateCommand();
                command.CommandText = "SELECT FID,Name,ParentID FROM folder";
                using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) folders.Add(reader.GetInt64(0), (reader.GetString(1), reader.GetInt64(2)));
            }
            await using (var mail = await OpenCheckedAsync(mailFile, token))
            {
                using var command = mail.CreateCommand();
                command.CommandText = "SELECT ID,FID,SavePos FROM mails";
                using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    var save = reader.IsDBNull(2) ? "" : reader.GetString(2);
                    var identifier = save.Split('-').Last().ToLowerInvariant();
                    entries.Add(new Entry(reader.GetInt64(0), reader.GetInt64(1), Regex.IsMatch(identifier, "^[0-9a-f]{16}$") ? identifier : ""));
                }
            }
            var byToken = entries.Where(e => e.Token.Length > 0).GroupBy(e => e.Token).ToDictionary(g => g.Key, g => g.ToArray());
            var files = Directory.GetFiles(Path.Combine(account, "mails"), "*.data", SearchOption.AllDirectories);
            var available = files.Select(f => Path.GetFileNameWithoutExtension(f).ToLowerInvariant()).ToHashSet();
            var missing = entries.Count(e => e.Token.Length == 0 || !available.Contains(e.Token));
            var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account.ToUpperInvariant())));
            int imported = 0, merged = 0, failed = 0, unclassified = 0;
            for (var i = 0; i < files.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var emlFile = Path.Combine(temp, "message.eml");
                try
                {
                    var fileId = Path.GetFileNameWithoutExtension(files[i]).ToLowerInvariant();
                    if (!Regex.IsMatch(fileId, "^[0-9a-f]{16}$")) throw new InvalidDataException("正文文件标识无效");
                    var expectedPath = Path.Combine(account, "mails", fileId[^2..], fileId.Substring(12, 2), fileId + ".data");
                    if (!Path.GetFullPath(files[i]).Equals(expectedPath, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("正文分桶路径不符");
                    var eml = DecodeMail(ReadStable(files[i]), ulong.Parse(fileId, NumberStyles.HexNumber));
                    await File.WriteAllBytesAsync(emlFile, eml, token);
                    var rows = byToken.TryGetValue(fileId, out var matched) ? matched : [new Entry(-1, -1, fileId)];
                    bool inserted = false;
                    foreach (var row in rows)
                    {
                        var folder = ResolveFolder(row.Fid, folders);
                        if (folder is null) unclassified++;
                        folder ??= $"Coremail/{Path.GetFileName(account)}/未分类";
                        var sourceKey = $"coremail|{identity}|{fileId}|{row.Id}";
                        if (await store.SourceExistsAsync("coremail", sourceKey))
                            await store.UpdateSourceFolderAsync("coremail", sourceKey, folder);
                        else
                        {
                            var result = await store.ImportEmlAsync(emlFile, "coremail", sourceKey, folder);
                            inserted |= result.Inserted;
                        }
                    }
                    if (inserted) imported++; else merged++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    failed++;
                    progress.Report($"文件 {Path.GetFileName(files[i])} 导入失败：{ex.Message}");
                }
                finally { if (File.Exists(emlFile)) File.Delete(emlFile); }
                progress.Report($"Coremail 导入 {i + 1}/{files.Length}：新增 {imported}，合并 {merged}，失败 {failed}；索引缺正文 {missing}，未分类 {unclassified}");
            }
            return new(imported, merged, failed, missing, unclassified);
        }
        finally { Directory.Delete(temp, recursive: true); }
    }

    internal static string? ResolveFolder(long fid, IReadOnlyDictionary<long, (string Name, long Parent)> folders)
    {
        var parts = new List<string>();
        var seen = new HashSet<long>();
        while (fid != 0)
        {
            if (!seen.Add(fid) || !folders.TryGetValue(fid, out var folder) || string.IsNullOrWhiteSpace(folder.Name)) return null;
            parts.Add(folder.Name);
            fid = folder.Parent;
        }
        parts.Reverse();
        return parts.Count == 0 ? null : MailboxFolderPath.Normalize(string.Join('/', parts));
    }

    internal static byte[] RecoverKey(byte[] input)
    {
        if (input.AsSpan().StartsWith("SQLite format 3\0"u8)) return new byte[32];
        var counts = new int[32, 256];
        for (var i = 0; i < input.Length; i++) counts[i % 32, input[i]]++;
        var key = new byte[32];
        for (var j = 0; j < 32; j++)
            for (var b = 1; b < 256; b++) if (counts[j, b] > counts[j, key[j]]) key[j] = (byte)b;
        return key;
    }

    internal static byte[] DecodeDatabase(byte[] input, byte[] key)
    {
        var output = input.ToArray();
        if (!output.AsSpan().StartsWith("SQLite format 3\0"u8))
            for (var i = 0; i < output.Length; i++) output[i] ^= key[i % 32];
        if (output.Length < 100 || !output.AsSpan().StartsWith("SQLite format 3\0"u8) ||
            BinaryPrimitives.ReadUInt16BigEndian(output.AsSpan(16, 2)) != 4096 || output.Length % 4096 != 0)
            throw new InvalidDataException("Coremail 索引编码不支持或文件不完整，请选择完整账号副本。");
        return output;
    }

    private static async Task<SqliteConnection> OpenCheckedAsync(string path, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        try
        {
            await connection.OpenAsync(token);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA integrity_check";
            using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token) || reader.GetString(0) != "ok" || await reader.ReadAsync(token)) throw new InvalidDataException("Coremail 索引完整性检查失败。");
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    private static byte[] ReadStable(string path)
    {
        var before = new FileInfo(path);
        var length = before.Length;
        var time = before.LastWriteTimeUtc;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (length > 512L * 1024 * 1024) throw new InvalidDataException("文件超过当前解析大小上限（512 MB）。");
        var bytes = new byte[checked((int)length)];
        stream.ReadExactly(bytes);
        before.Refresh();
        if (before.Length != length || before.LastWriteTimeUtc != time) throw new IOException("Coremail 文件正在变化，请关闭客户端后重试。");
        return bytes;
    }

    internal static byte[] DecodeMail(byte[] data, ulong identifier)
    {
        uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
        ulong U64(int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset, 8));
        if (data.Length < 104 || !data.AsSpan(0, 4).SequenceEqual("cmms"u8) || U32(4) != 1 || U32(8) != 4 || U32(36) != 2 || U64(24) != identifier)
            throw new InvalidDataException("Coremail 正文格式或标识不匹配。");
        var wanted = U64(16);
        if (wanted > 256 * 1024 * 1024) throw new InvalidDataException("正文超过256 MB解析上限。");
        using var output = new MemoryStream();
        using var decoder = new Decompressor();
        var offset = 64;
        while (true)
        {
            if (offset > data.Length - 32 || !data.AsSpan(offset, 4).SequenceEqual("CMCD"u8)) throw new InvalidDataException("缺少CMCD数据块。");
            var plain = U32(offset + 4);
            var stored = U32(offset + 8);
            offset += 32;
            if (plain == 0 && stored == 0) break;
            if (stored < 4 || stored > data.Length - offset || plain > wanted + 15 - (ulong)output.Length || !data.AsSpan(offset, 4).SequenceEqual(new byte[] { 0x28, 0xb5, 0x2f, 0xfd })) throw new InvalidDataException("正文块边界无效。");
            var decoded = new byte[checked((int)plain)];
            var count = decoder.Unwrap(data.AsSpan(offset, (int)stored), decoded);
            if (count != plain) throw new InvalidDataException("正文块解压长度不匹配。");
            for (var i = 0; i < decoded.Length; i++) decoded[i] ^= 0x1c;
            output.Write(decoded);
            offset += (int)stored;
        }
        var bytes = output.ToArray();
        if ((ulong)bytes.Length < wanted || (ulong)bytes.Length > wanted + 15 || bytes.AsSpan((int)wanted).IndexOfAnyExcept((byte)0) >= 0 || !data.AsSpan(data.Length - 8, 4).SequenceEqual("CMCT"u8)) throw new InvalidDataException("正文长度、填充或结束标记不符。");
        var result = bytes.AsSpan(0, (int)wanted).ToArray();
        var header = Encoding.ASCII.GetString(result.AsSpan(0, Math.Min(result.Length, 65536)));
        var boundary = Regex.Match(header, "\r?\n\r?\n");
        if (!boundary.Success || !Regex.IsMatch(header[..boundary.Index], "(?im)^(From|Received|Subject|Date|Message-ID):")) throw new InvalidDataException("解码结果缺少有效邮件头。");
        return result;
    }
}
