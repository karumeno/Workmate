using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;
using ZstdSharp;

namespace Workmate;

public sealed class CoremailTests
{
    private static byte[] Container(ulong id, byte[] message)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("cmms"u8); writer.Write(1u); writer.Write(4u); writer.Write(0u);
        writer.Write((ulong)message.Length); writer.Write(id); writer.Write(0u); writer.Write(2u);
        writer.Write(new byte[24]);
        using var compressor = new Compressor();
        foreach (var part in message.Chunk(40))
        {
            var encoded = part.Select(b => (byte)(b ^ 0x1c)).ToArray();
            var compressed = compressor.Wrap(encoded).ToArray();
            writer.Write("CMCD"u8); writer.Write((uint)encoded.Length); writer.Write((uint)compressed.Length);
            writer.Write(new byte[20]); writer.Write(compressed);
        }
        writer.Write("CMCD"u8); writer.Write(new byte[28]); writer.Write("CMCT"u8); writer.Write(0u);
        return stream.ToArray();
    }

    [Fact]
    public void MultiBlockAndInvalidContainers()
    {
        var message = Encoding.UTF8.GetBytes("From: a@example.com\r\nSubject: hello\r\n\r\n" + new string('x', 120));
        var data = Container(123, message);
        Assert.Equal(message, CoremailImportService.DecodeMail(data, 123));
        Assert.Throws<InvalidDataException>(() => CoremailImportService.DecodeMail(data, 124));
        Assert.Throws<InvalidDataException>(() => CoremailImportService.DecodeMail(data[..^8], 123));
        data[72] = 255;
        Assert.ThrowsAny<Exception>(() => CoremailImportService.DecodeMail(data, 123));
    }

    [Fact]
    public void FolderHierarchyRejectsMissingAndCycles()
    {
        var folders = new Dictionary<long, (string, long)> { [1] = ("Projects", 0), [2] = ("Shipping", 1), [3] = ("Cycle", 3) };
        Assert.Equal("Projects/Shipping", CoremailImportService.ResolveFolder(2, folders));
        Assert.Null(CoremailImportService.ResolveFolder(3, folders));
        Assert.Null(CoremailImportService.ResolveFolder(4, folders));
    }

    private static async Task MakeIndex(string path, string sql)
    {
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand(); command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
        var bytes = await File.ReadAllBytesAsync(path);
        var key = Enumerable.Range(0, 32).Select(i => (byte)(i + 33)).ToArray();
        for (var i = 0; i < bytes.Length; i++) bytes[i] ^= key[i % 32];
        Assert.Equal(key, CoremailImportService.RecoverKey(bytes));
        await File.WriteAllBytesAsync(path, bytes);
    }

    [Fact]
    public async Task EncryptedAccountImportsAllSourceFoldersAndRepeatsSafely()
    {
        var root = Path.Combine(Path.GetTempPath(), "coremail-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var account = Path.Combine(root, "account");
            var bucket = Path.Combine(account, "mails", "7b", "00"); Directory.CreateDirectory(bucket);
            await MakeIndex(Path.Combine(account, "mail.edbx2"), "CREATE TABLE mails(ID INTEGER,FID INTEGER,SavePos TEXT); INSERT INTO mails VALUES(1,2,'prefix-000000000000007b'),(2,1,'prefix-000000000000007b'),(3,1,NULL);");
            await MakeIndex(Path.Combine(account, "setting.edbx2"), "CREATE TABLE folder(FID INTEGER,Name TEXT,ParentID INTEGER); INSERT INTO folder VALUES(1,'Projects',0),(2,'Shipping',1);");
            await File.WriteAllBytesAsync(Path.Combine(bucket, "000000000000007b.data"), Container(123, Encoding.UTF8.GetBytes("From: a@example.com\r\nSubject: Test\r\nMessage-ID: <coremail-test@example.com>\r\n\r\nHello")));
            var paths = new LocalPaths(Path.Combine(root, "destination")); var store = new MailStore(paths); await store.InitializeAsync();
            var service = new CoremailImportService(paths, store);
            var result = await service.ImportAsync(account, new Progress<string>(), default);
            Assert.Equal(new CoremailImportResult(1, 0, 0, 1, 0), result);
            result = await service.ImportAsync(account, new Progress<string>(), default);
            Assert.Equal(new CoremailImportResult(0, 1, 0, 1, 0), result);
            using var db = new SqliteConnection($"Data Source={paths.DatabasePath};Pooling=False"); await db.OpenAsync();
            using var command = db.CreateCommand(); command.CommandText = "SELECT folder_name FROM email_sources WHERE source_type='coremail' ORDER BY folder_name";
            using var reader = await command.ExecuteReaderAsync(); var names = new List<string>();
            while (await reader.ReadAsync()) names.Add(reader.GetString(0));
            Assert.Equal(new[] { "Projects", "Projects/Shipping" }, names);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }
}
