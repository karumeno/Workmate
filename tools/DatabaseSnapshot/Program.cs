using System.Diagnostics;
using Microsoft.Data.Sqlite;

// 用 SQLite 在线备份 API 复制一份一致的数据库快照。
// 源库可以在被其他进程（正在运行的主程序）以 WAL 模式读写，直接拷贝 .db 文件会得到撕裂副本。

if (args.Length < 2)
{
    Console.Error.WriteLine("用法: DatabaseSnapshot <源数据库> <目标数据库>");
    return 2;
}

var sourcePath = Path.GetFullPath(args[0]);
var targetPath = Path.GetFullPath(args[1]);

if (!File.Exists(sourcePath))
{
    Console.Error.WriteLine($"源数据库不存在：{sourcePath}");
    return 3;
}
if (string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("源和目标是同一个文件，已拒绝执行。");
    return 4;
}

var targetDirectory = Path.GetDirectoryName(targetPath)!;
Directory.CreateDirectory(targetDirectory);
foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
{
    var stale = targetPath + suffix;
    if (File.Exists(stale)) File.Delete(stale);
}

using var source = OpenSource(sourcePath);
using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
{
    DataSource = targetPath,
    Mode = SqliteOpenMode.ReadWriteCreate,
    Pooling = false
}.ToString());
destination.Open();

Console.WriteLine($"源数据库：{sourcePath}（{Megabytes(sourcePath):N1} MB）");
Console.WriteLine($"目标     ：{targetPath}");

var stopwatch = Stopwatch.StartNew();
using var reporter = new CancellationTokenSource();
var reporterTask = ReportProgressAsync(targetPath, stopwatch, reporter.Token);

source.BackupDatabase(destination);

reporter.Cancel();
try { await reporterTask; } catch (OperationCanceledException) { }
stopwatch.Stop();

var megabytes = Megabytes(targetPath);
Console.WriteLine($"完成：{megabytes:N1} MB，用时 {stopwatch.Elapsed.TotalSeconds:N1} 秒。");
return 0;

static SqliteConnection OpenSource(string path)
{
    // WAL 模式的库在别的进程持有时，只读连接通常可用；个别情况需要读写权限才能建立 -shm。
    foreach (var mode in new[] { SqliteOpenMode.ReadOnly, SqliteOpenMode.ReadWrite })
    {
        try
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = mode,
                Pooling = false
            }.ToString());
            connection.Open();
            return connection;
        }
        catch (SqliteException) when (mode == SqliteOpenMode.ReadOnly)
        {
            // 换用读写模式再试一次。
        }
    }
    throw new InvalidOperationException($"无法以只读或读写方式打开源数据库：{path}");
}

static async Task ReportProgressAsync(string path, Stopwatch stopwatch, CancellationToken token)
{
    while (!token.IsCancellationRequested)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            Console.WriteLine($"  …已写入 {Megabytes(path):N1} MB（{stopwatch.Elapsed.TotalSeconds:N0} 秒）");
        }
        catch (OperationCanceledException) { return; }
    }
}

static double Megabytes(string path)
{
    try { return new FileInfo(path).Length / 1024d / 1024d; }
    catch { return 0; }
}
