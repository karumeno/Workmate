using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

Console.OutputEncoding = Encoding.UTF8;
if (args.Length < 3) throw new ArgumentException("Usage: database foxmail-root report-directory [--apply]");
var database = Path.GetFullPath(args[0]);
var foxmail = Path.GetFullPath(args[1]).TrimEnd('\\', '/');
var reportDirectory = Path.GetFullPath(args[2]);
var apply = args.Contains("--apply");
Directory.CreateDirectory(reportDirectory);
var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(foxmail.ToUpperInvariant())))[..16];
var assembly = Assembly.Load("Workmate");
var accountType = assembly.GetType("Workmate.FoxmailAccount", true)!;
var mapType = assembly.GetType("Workmate.FoxmailFolderMap", true)!;
var pathType = assembly.GetType("Workmate.MailboxFolderPath", true)!;
var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
var normalize = pathType.GetMethod("Normalize", flags)!;
var maps = new Dictionary<string, object>();
using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = apply ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
db.Open();
var proposals = new List<Change>();
var skipped = new Dictionary<string, int>();
void Skip(string reason) => skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
using (var command = db.CreateCommand())
{
    command.CommandText = "SELECT id,email_id,source_key,folder_name FROM email_sources WHERE source_type='foxmail'";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
        var key = reader.GetString(2); var parts = key.Split('|');
        if (parts.Length != 6 || parts[0] != "foxmail" || parts[1] != identity) { Skip("来源安装目录不匹配"); continue; }
        var accountPath = Path.GetFullPath(Path.Combine(foxmail, "Storage", parts[2]));
        var storageRoot = Path.Combine(foxmail, "Storage") + Path.DirectorySeparatorChar;
        if (!accountPath.StartsWith(storageRoot, StringComparison.OrdinalIgnoreCase) || parts[2] != Path.GetFileName(accountPath)) { Skip("账号路径不合法"); continue; }
        var mails = Path.Combine(accountPath, "Mails");
        var original = Path.GetFullPath(Path.Combine(mails, parts[3].Replace('/', Path.DirectorySeparatorChar)));
        if (!original.StartsWith(mails + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !uint.TryParse(Path.GetFileName(original), out var mailId)) { Skip("邮件路径不合法"); continue; }
        var info = new FileInfo(original);
        if (!info.Exists || !long.TryParse(parts[4], out var length) || !long.TryParse(parts[5], out var ticks) || info.Length != length || info.LastWriteTimeUtc.Ticks != ticks) { Skip("原始邮件缺失或已变化"); continue; }
        if (!maps.TryGetValue(accountPath, out var map))
        {
            var account = Activator.CreateInstance(accountType, parts[2], accountPath, mails)!;
            map = mapType.GetMethod("Load", flags)!.Invoke(null, [account])!;
            maps.Add(accountPath, map);
        }
        var folder = (string?)mapType.GetMethod("GetFolderPath")!.Invoke(map, [mailId]);
        if (string.IsNullOrWhiteSpace(folder)) { Skip("原始索引未能确认文件夹"); continue; }
        folder = (string)normalize.Invoke(null, [folder, '/'])!;
        var old = reader.IsDBNull(3) ? null : reader.GetString(3);
        if (old == folder) { Skip("目录已经正确"); continue; }
        proposals.Add(new(reader.GetInt64(0), reader.GetInt64(1), key, old, folder));
    }
}
var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
var manifest = Path.Combine(reportDirectory, $"foxmail-folders-{stamp}-{(apply ? "apply" : "preview")}.json");
File.WriteAllText(manifest, JsonSerializer.Serialize(proposals, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
string? backup = null;
if (apply && proposals.Count > 0)
{
    backup = Path.Combine(reportDirectory, $"mail_knowledge-before-{stamp}.db");
    using (var copy = new SqliteConnection($"Data Source={backup};Pooling=False")) { copy.Open(); db.BackupDatabase(copy); }
    using var transaction = db.BeginTransaction(deferred: false);
    foreach (var change in proposals)
    {
        using var command = db.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "UPDATE email_sources SET folder_name=$new WHERE id=$id AND email_id=$email AND source_type='foxmail' AND source_key=$key AND folder_name IS $old";
        command.Parameters.AddWithValue("$new", change.NewFolder); command.Parameters.AddWithValue("$id", change.SourceId);
        command.Parameters.AddWithValue("$email", change.EmailId); command.Parameters.AddWithValue("$key", change.SourceKey);
        command.Parameters.AddWithValue("$old", (object?)change.OldFolder ?? DBNull.Value);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("来源记录已发生变化，取消整批修改。");
    }
    transaction.Commit();
    using var check = db.CreateCommand(); check.CommandText = "PRAGMA quick_check";
    if (!Equals(check.ExecuteScalar(), "ok")) throw new InvalidDataException("数据库检查失败，请保留备份并停止操作。");
}
Console.WriteLine(JsonSerializer.Serialize(new { Applied = apply, Count = proposals.Count, UniqueEmails = proposals.Select(p => p.EmailId).Distinct().Count(), Folders = proposals.GroupBy(p => p.NewFolder).Select(g => new { Folder = g.Key, Count = g.Count() }), Skipped = skipped, Manifest = manifest, Backup = backup }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
record Change(long SourceId, long EmailId, string SourceKey, string? OldFolder, string NewFolder);
