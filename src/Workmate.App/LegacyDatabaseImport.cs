using Microsoft.Data.Sqlite;

namespace Workmate;

internal static class LegacyDatabaseImport
{
    private static readonly string[] SettingsFiles =
    [
        "mail-client-discovery.json", "processing-settings.json", "processing-service.json",
        @"Runtime\imap-profile.bin", @"Runtime\mcp-token.bin", @"Runtime\workmate-sync.json"
    ];

    internal static IReadOnlyList<string> FindSettings(string root)
    {
        var runtime = Path.Combine(root, "Runtime");
        var files = SettingsFiles.Where(file => File.Exists(Path.Combine(root, file))).ToList();
        if (Directory.Exists(runtime))
            files.AddRange(Directory.EnumerateFiles(runtime, "cloud-device-*.bin")
                .Select(file => Path.Combine("Runtime", Path.GetFileName(file))));
        return files;
    }

    internal static int RestoreMissingSettings(string settingsRoot, string dataRoot)
    {
        if (!Directory.Exists(settingsRoot)) throw new DirectoryNotFoundException("找不到旧设置文件夹。");
        var files = FindSettings(settingsRoot);
        if (files.Count == 0) throw new InvalidDataException("所选文件夹没有找到可识别的 Workmate 或 EmailKnowledge 设置。");
        var restored = 0;
        foreach (var relative in files)
        {
            var target = Path.Combine(dataRoot, relative);
            if (File.Exists(target)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(Path.Combine(settingsRoot, relative), temporary);
                File.Move(temporary, target);
                restored++;
            }
            finally { File.Delete(temporary); }
        }
        return restored;
    }

    internal static string GetExistingDataRoot(string database)
    {
        if (Directory.Exists(database)) database = new LocalPaths(database).DatabasePath;
        var source = Path.GetFullPath(database);
        if (!File.Exists(source)) throw new FileNotFoundException("找不到旧版数据库。", source);
        var root = Path.GetDirectoryName(Path.GetDirectoryName(source))
            ?? throw new IOException("请选择 EmailKnowledge 数据目录中的数据库。");
        var paths = new LocalPaths(root);
        if (!string.Equals(source, paths.DatabasePath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(@"请选择旧版目录下的 Data\mail_knowledge.db。");
        if (!Directory.Exists(paths.AttachmentDirectory))
            throw new DirectoryNotFoundException("找不到旧版 Attachment 目录：" + paths.AttachmentDirectory);

        try { CheckSchema(source); }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 8 or 14)
        {
            // Validate a checkpointed WAL database without creating a shared-memory sidecar.
            using var readLock = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (new[] { "-wal", "-journal" }.Any(suffix =>
                File.Exists(source + suffix) && new FileInfo(source + suffix).Length > 0))
                throw new IOException("请先退出旧版 EmailKnowledge，让它保存尚未合并的数据库日志。", ex);
            CheckSchema(new Uri(source).AbsoluteUri + "?mode=ro&immutable=1");
        }
        return paths.Root;
    }

    private static void CheckSchema(string source)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type='table' AND name IN ('emails','email_sources','attachment_files','email_attachments','schema_migrations')
            """;
        if (Convert.ToInt32(command.ExecuteScalar()) != 5)
            throw new InvalidDataException("无法识别旧库的邮件表结构。");
        command.CommandText = "SELECT COALESCE(MAX(version),0) FROM schema_migrations";
        var version = Convert.ToInt32(command.ExecuteScalar());
        if (version < 32 || version > MailStore.LatestSchemaVersion)
            throw new InvalidDataException($"当前 Workmate 不能直接接入数据库版本 {version}，请先确认适用的版本。");
    }
}
