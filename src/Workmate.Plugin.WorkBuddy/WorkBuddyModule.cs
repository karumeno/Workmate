using System.Text.Json;
using Workmate.Plugin.Abstractions;
using Microsoft.Data.Sqlite;

namespace Workmate.Plugin.WorkBuddy;

public sealed record TaskSubmission(Guid Id, string? Owner, string? Name, string? Prompt,
    string? Schedule, DateTimeOffset? ScheduledAt);
public sealed record TaskEntry(string Id, string Name, string Status, string Schedule, string Rule,
    long? NextRunAt, long CreatedAt, long? LastRunAt, bool Running, string? LastError, bool Managed, long UpdatedAt);
public sealed record RunEntry(string ThreadId, string Status, string? Title, bool? Success,
    long CreatedAt, string? FailureCode, string? ReasonCode, IReadOnlyList<RunOutput> Outputs, long? UpdatedAt);
public sealed record RunOutput(string? ConversationId, string? Text, long? StartedAt = null, long? FinishedAt = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string[] LocalArtifacts { get; init; } = [];
}
public sealed record WorkBuddyFile(string Name, long Size);
public sealed record WorkBuddyRunSession(long? StartedAt, string? ConversationId, string? Title, long? UpdatedAt);
public sealed record WorkBuddyTaskResult(TaskEntry Task, IReadOnlyList<RunEntry> Runs, IReadOnlyList<WorkBuddyFile> Files,
    WorkBuddyRunSession? Session);

public sealed class WorkBuddyModule : IKnowledgeModule
{
    private const string Source = "workmate.workbuddy";
    private const string MailTopic = "Workmate工作任务";
    private readonly string _databasePath;
    private string? _taskRoot;
    private ModuleState _state = ModuleState.Discovered;

    public WorkBuddyModule() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".workbuddy", "workbuddy.db")) { }

    public WorkBuddyModule(string databasePath) => _databasePath = Path.GetFullPath(databasePath);

    public ModuleDescriptor Descriptor { get; } = new(
        "agent.workbuddy", "WorkBuddy 任务", "1.0.0", PluginContract.Version,
        ModuleCategory.AgentIntegration, ModuleIsolation.InProcess, ModuleResourceClass.Light,
        ["sqlite-discovery", "submit-task", "schedule-task", "read-results", "download-artifacts"]);

    public ValueTask InitializeAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _taskRoot = Path.Combine(context.DataRoot, "WorkBuddyTasks");
        _state = ModuleState.Initialized;
        return ValueTask.CompletedTask;
    }

    public ValueTask StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _state = ModuleState.Running;
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken cancellationToken)
    {
        _state = ModuleState.Stopped;
        return ValueTask.CompletedTask;
    }

    public ValueTask<ModuleHealth> CheckHealthAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_state != ModuleState.Running)
            return ValueTask.FromResult(new ModuleHealth(false, _state, "WorkBuddy 插件未运行。", DateTimeOffset.Now));
        var status = Discover();
        return ValueTask.FromResult(new ModuleHealth(status.Available, _state, status.Message, DateTimeOffset.Now));
    }

    public (string Path, bool Available, string Message, string[] Owners) Discover()
    {
        if (!File.Exists(_databasePath))
            return (_databasePath, false, "未找到 WorkBuddy 数据库。请打开 WorkBuddy 并登录一次。", []);
        try
        {
            using var db = Open();
            using var schema = db.CreateCommand();
            schema.CommandText = """
                SELECT id, name, prompt, status, schedule_type, rrule, next_run_at, scheduled_at,
                       cwds, owner_user_id, owner_status, owner_source, created_at, updated_at, deleted_at,
                       skills_json, plugin_ids_json, connector_ids_json, push_to_wechat, push_to_wecom_bot
                FROM automations LIMIT 0;
                SELECT thread_id, automation_id, status, thread_title, created_at, result_success,
                       runs_json, metadata_json, failure_code, reason_code
                FROM automation_runs LIMIT 0;
                SELECT automation_id, running, last_run_at, last_error FROM automation_runtime_state LIMIT 0;
                """;
            using (var reader = schema.ExecuteReader())
                while (reader.NextResult()) { }
            var owners = Owners(db);
            return (_databasePath, true, owners.Length == 0
                ? "数据库可读。请先在 WorkBuddy 开一个会话，以便识别账号。" : "数据库可读。", owners);
        }
        catch (SqliteException ex)
        {
            return (_databasePath, false, $"无法读取 WorkBuddy 数据库或表结构不兼容（SQLite {ex.SqliteErrorCode}）。", []);
        }
    }

    public TaskEntry Submit(TaskSubmission task, bool useMailTopic = false)
    {
        var name = task.Name?.Trim();
        var prompt = task.Prompt?.Trim();
        if (task.Id == Guid.Empty || string.IsNullOrEmpty(name) || name.Length > 120 ||
            string.IsNullOrEmpty(prompt) || prompt.Length > 20_000)
            throw new ArgumentException("请输入任务名称和指令（最多 120 和 20,000 字）。");

        using var db = Open(write: true);
        var owner = RequireOwner(db, task.Owner);
        var id = task.Id.ToString("D");
        using var tx = db.BeginTransaction();
        var existing = ReadTasks(db, owner, id, tx).FirstOrDefault();
        if (existing is not null)
            return existing.Managed ? existing : throw new ArgumentException("该任务 ID 已被占用。");

        var (due, kind, rule) = Schedule(task, DateTimeOffset.Now);
        var directory = TaskDirectory(task.Id);
        Directory.CreateDirectory(directory);
        EnsureDirectory(directory);
        var topic = useMailTopic ? EnsureMailTopic(db, tx, owner, Path.GetDirectoryName(directory)!) : null;
        prompt += $"\n\n如需交付文件，请写入此任务工作目录的顶层：{directory}\n" +
            "请在任务结果中报告执行结论和交付文件名。";
        using var command = db.CreateCommand();
        command.Transaction = tx;
        var topicColumns = topic is null ? "" : ", workspace_scope, space_id";
        var topicValues = topic is null ? "" : ", 'workspace', $space";
        command.CommandText = $"""
            INSERT INTO automations (
                id, name, prompt, status, schedule_type, rrule, next_run_at, scheduled_at,
                cwds, owner_user_id, owner_status, owner_source, skills_json, plugin_ids_json,
                connector_ids_json, push_to_wechat, push_to_wecom_bot, created_at, updated_at{topicColumns}
            ) VALUES ($id, $name, $prompt, 'ACTIVE', $type, $rule, $due, $scheduled,
                $cwds, $owner, 'confirmed', $source, '[]', '[]', '[]', 0, 0, $now, $now{topicValues})
            ON CONFLICT(id) DO NOTHING
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$prompt", prompt);
        command.Parameters.AddWithValue("$type", kind);
        command.Parameters.AddWithValue("$rule", rule);
        command.Parameters.AddWithValue("$due", due.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$scheduled", kind == "once" ? due.ToUniversalTime().ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$cwds", JsonSerializer.Serialize(new[] { directory.Replace('\\', '/') }));
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$source", Source);
        if (topic is not null) command.Parameters.AddWithValue("$space", topic);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
        var result = ReadTasks(db, owner, id, tx).FirstOrDefault();
        if (result is not { Managed: true }) throw new ArgumentException("该任务 ID 已被占用。");
        tx.Commit();
        return result;
    }

    private string EnsureMailTopic(SqliteConnection db, SqliteTransaction tx, string owner, string folder)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT s.id FROM spaces s LEFT JOIN automations a
              ON a.space_id=s.id AND a.owner_user_id=s.user_id AND a.owner_source=$source
            WHERE s.user_id=$owner AND s.transport='local' AND s.status='active' AND s.deleted_at=-1
              AND (s.name=$name OR a.id IS NOT NULL) AND ($device IS NULL OR s.device_id=$device COLLATE NOCASE)
            ORDER BY a.id IS NULL,a.created_at,s.created_at,s.id LIMIT 1;
            """;
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$name", MailTopic);
        command.Parameters.AddWithValue("$source", Source);
        var device = ReadDeviceId();
        command.Parameters.AddWithValue("$device", (object?)device ?? DBNull.Value);
        if (command.ExecuteScalar() is string existing) return existing;
        command.Parameters.RemoveAt("$source");

        if (device is null)
        {
            command.Parameters.RemoveAt("$name");
            command.Parameters.RemoveAt("$device");
            command.CommandText = """
                SELECT device_id FROM spaces WHERE transport='local' AND user_id=$owner AND device_id<>''
                ORDER BY updated_at DESC LIMIT 1;
                """;
            device = command.ExecuteScalar() as string
                ?? throw new InvalidOperationException("未找到 WorkBuddy 设备 ID，请先打开 WorkBuddy 完成初始化后重试。");
            command.Parameters.AddWithValue("$name", MailTopic);
            command.Parameters.AddWithValue("$device", device);
        }

        var id = Guid.NewGuid().ToString("D");
        command.CommandText = """
            INSERT INTO spaces(id,user_id,device_id,name,primary_folder_path,create_folder_path,source_kind,
                transport,status,deleted_at,created_at,updated_at,last_activity_at,sort_order)
            SELECT $id,$owner,$device,$name,$folder,$folder,'user',
                'local','active',-1,$now,$now,$now,COALESCE(MAX(sort_order)+1,0)
            FROM spaces WHERE user_id=$owner AND transport='local' AND deleted_at=-1;
            INSERT INTO space_folders(space_id,path,sort_order) VALUES($id,$folder,0);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$folder", folder);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
        return id;
    }

    private string? ReadDeviceId()
    {
        var path = Path.Combine(Path.GetDirectoryName(_databasePath)!, "device-id");
        if (!File.Exists(path)) return null;
        var id = File.ReadAllText(path).Trim();
        return id.Length is > 0 and <= 128 ? id.ToLowerInvariant() : null;
    }

    public string? FindMailTopicOwner()
    {
        using var db = Open();
        var owners = Owners(db);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT s.user_id FROM spaces s
            LEFT JOIN automations a ON a.space_id=s.id AND a.owner_user_id=s.user_id AND a.owner_source=$source
            WHERE s.transport='local' AND s.status='active' AND s.deleted_at=-1 AND (s.name=$name OR a.id IS NOT NULL)
              AND ($device IS NULL OR s.device_id=$device COLLATE NOCASE);
            """;
        command.Parameters.AddWithValue("$name", MailTopic);
        command.Parameters.AddWithValue("$source", Source);
        command.Parameters.AddWithValue("$device", (object?)ReadDeviceId() ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var matches = new List<string>();
        while (reader.Read())
            if (owners.Contains(reader.GetString(0), StringComparer.Ordinal)) matches.Add(reader.GetString(0));
        return matches.Count == 1 ? matches[0] : null;
    }

    private static (DateTimeOffset Due, string Kind, string Rule) Schedule(TaskSubmission task, DateTimeOffset now)
    {
        if (task.Schedule == "now") return (now, "once", "");
        if (task.ScheduledAt is not { } due || due <= now)
            throw new ArgumentException("请选择未来的运行时间。");
        if (task.Schedule == "once") return (due, "once", "");
        if (task.Schedule != "daily") throw new ArgumentException("无法识别该调度方式。");
        var local = due.ToLocalTime();
        return (due, "recurring", $"FREQ=DAILY;INTERVAL=1;BYHOUR={local.Hour};BYMINUTE={local.Minute}");
    }

    public IReadOnlyList<TaskEntry> Tasks(string? owner)
    {
        using var db = Open();
        return ReadTasks(db, RequireOwner(db, owner));
    }

    public TaskEntry? FindTask(string owner, Guid id)
    {
        using var db = Open();
        return ReadTasks(db, RequireOwner(db, owner), id.ToString("D")).FirstOrDefault();
    }

    private static List<TaskEntry> ReadTasks(SqliteConnection db, string owner, string? id = null, SqliteTransaction? tx = null)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT a.id, a.name, a.status, a.schedule_type, a.rrule, a.next_run_at, a.created_at,
                   s.last_run_at, coalesce(s.running, 0), s.last_error, coalesce(a.owner_source = $source, 0), a.updated_at
            FROM automations a LEFT JOIN automation_runtime_state s ON s.automation_id = a.id
            WHERE a.owner_user_id = $owner AND a.deleted_at IS NULL AND ($id IS NULL OR a.id = $id)
            ORDER BY a.created_at DESC LIMIT 100
            """;
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        command.Parameters.AddWithValue("$source", Source);
        using var reader = command.ExecuteReader();
        var tasks = new List<TaskEntry>();
        while (reader.Read())
            tasks.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), Number(reader, 5), reader.GetInt64(6), Number(reader, 7),
                reader.GetBoolean(8), Text(reader, 9), reader.GetBoolean(10), reader.GetInt64(11)));
        return tasks;
    }

    public bool Pause(string? owner, Guid id)
    {
        using var db = Open(write: true);
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE automations SET status = 'PAUSED', updated_at = $now
            WHERE id = $id AND owner_user_id = $owner AND owner_source = $source
              AND deleted_at IS NULL AND status = 'ACTIVE' AND next_run_at IS NOT NULL
            """;
        command.Parameters.AddWithValue("$owner", RequireOwner(db, owner));
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$source", Source);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return command.ExecuteNonQuery() == 1;
    }

    public WorkBuddyTaskResult? Result(string? owner, string id)
    {
        using var db = Open();
        var account = RequireOwner(db, owner);
        var task = ReadTasks(db, account, id).FirstOrDefault();
        if (task is null) return null;
        using var command = db.CreateCommand();
        var updatedAt = HasColumns(db, "automation_runs", "updated_at") ? "updated_at" : "NULL";
        command.CommandText = $"""
            SELECT thread_id, status, thread_title, result_success, created_at, failure_code, reason_code,
                   runs_json, metadata_json, {updatedAt} FROM automation_runs
            WHERE automation_id = $id ORDER BY created_at DESC, thread_id DESC LIMIT 30
            """;
        command.Parameters.AddWithValue("$id", id);
        var runs = new List<RunEntry>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                runs.Add(new(reader.GetString(0), reader.GetString(1), Text(reader, 2),
                    reader.IsDBNull(3) ? null : reader.GetBoolean(3), reader.GetInt64(4),
                    Text(reader, 5), Text(reader, 6), ReadOutputs(Text(reader, 7), Text(reader, 8)), Number(reader, 9)));
        IReadOnlyList<WorkBuddyFile> files = [];
        if (task.Managed && Guid.TryParseExact(task.Id, "D", out var guid))
        {
            var dir = TaskDirectory(guid);
            if (Directory.Exists(dir))
            {
                EnsureDirectory(dir);
                var candidates = runs.SelectMany(run => run.Outputs).SelectMany(output => output.LocalArtifacts)
                    .Concat(new DirectoryInfo(dir).EnumerateFiles().Select(file => file.Name));
                files = candidates.Select(path => ResolveOutputFile(dir, path))
                    .OfType<FileInfo>().DistinctBy(file => file.FullName, StringComparer.OrdinalIgnoreCase).Take(100)
                    .Select(file => new WorkBuddyFile(Path.GetRelativePath(dir, file.FullName), file.Length)).ToArray();
            }
        }
        return new(task, runs, files, task.Running ? ReadActiveSession(db, account, id) : null);
    }

    private static WorkBuddyRunSession? ReadActiveSession(SqliteConnection db, string owner, string id)
    {
        if (!HasColumns(db, "automation_runtime_state", "running_started_at", "running_conversation_id")) return null;
        using var command = db.CreateCommand();
        command.CommandText = HasColumns(db, "sessions", "id", "title", "updated_at") ? """
            SELECT r.running_started_at,r.running_conversation_id,s.title,s.updated_at
            FROM automation_runtime_state r LEFT JOIN sessions s ON s.id=r.running_conversation_id
                AND s.user_id=$owner AND s.deleted_at IS NULL WHERE r.automation_id=$id AND r.running=1;
            """ : """
            SELECT running_started_at,running_conversation_id,NULL,NULL FROM automation_runtime_state
            WHERE automation_id=$id AND running=1;
            """;
        command.Parameters.AddWithValue("$id", id);
        if (command.CommandText.Contains("$owner", StringComparison.Ordinal)) command.Parameters.AddWithValue("$owner", owner);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(Number(reader, 0), Text(reader, 1), Text(reader, 2), Number(reader, 3)) : null;
    }

    private static bool HasColumns(SqliteConnection db, string table, params string[] columns)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info($table);";
        command.Parameters.AddWithValue("$table", table);
        using var reader = command.ExecuteReader();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) names.Add(reader.GetString(0));
        return columns.All(names.Contains);
    }

    public FileStream? OpenFile(string? owner, Guid id, string name)
    {
        if (Path.IsPathRooted(name) || name.Contains(':')) return null;
        using var db = Open();
        if (ReadTasks(db, RequireOwner(db, owner), id.ToString("D")).FirstOrDefault() is not { Managed: true })
            return null;
        var directory = TaskDirectory(id);
        if (!Directory.Exists(directory)) return null;
        return ResolveOutputFile(directory, name)?.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static FileInfo? ResolveOutputFile(string directory, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        string path;
        try { path = Path.GetFullPath(name, directory); }
        catch (ArgumentException) { return null; }
        if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        var segments = Path.GetRelativePath(directory, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(segment => segment.StartsWith('.') || !segment.Equals(segment.TrimEnd(' ', '.'), StringComparison.Ordinal) ||
            segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return null;
        var file = new FileInfo(path);
        if (!IsOutputFile(file)) return null;
        for (var parent = file.Directory; parent is not null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        return file;
    }

    private static IReadOnlyList<RunOutput> ReadOutputs(string? runs, string? metadata)
    {
        var output = new List<RunOutput>();
        if (runs is not null)
        {
            try
            {
                using var json = JsonDocument.Parse(runs);
                if (json.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var item in json.RootElement.EnumerateArray())
                        output.Add(new RunOutput(Property(item, "conversationId"), Property(item, "output"),
                            Timestamp(item, "startedAt"), Timestamp(item, "finishedAt")) { LocalArtifacts = ReadLocalArtifacts(item) });
            }
            catch (JsonException) { }
        }
        if (output.Count == 0 && metadata is not null)
        {
            try
            {
                using var json = JsonDocument.Parse(metadata);
                var session = Property(json.RootElement, "sessionId") ?? Property(json.RootElement, "conversationId");
                if (session is not null) output.Add(new(session, null));
            }
            catch (JsonException) { }
        }
        return output;
    }

    private static string[] ReadLocalArtifacts(JsonElement item) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty("artifacts", out var artifacts) && artifacts.ValueKind == JsonValueKind.Array
            ? artifacts.EnumerateArray().Select(artifact => Property(artifact, "localPath")).OfType<string>().Take(100).ToArray()
            : [];

    private static string? Property(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var property)
        && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static long? Timestamp(JsonElement element, string key)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var ms) && ms is > 0 and <= 253402300799999)
            return ms;
        return value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var instant)
            ? instant.ToUnixTimeMilliseconds() : null;
    }

    private SqliteConnection Open(bool write = false)
    {
        if (_state != ModuleState.Running) throw new InvalidOperationException("WorkBuddy 插件尚未启动。");
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = write ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 3
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private static string[] Owners(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT owner_user_id FROM automations WHERE owner_status IN ('confirmed', 'inferred')
            UNION
            SELECT DISTINCT user_id FROM sessions WHERE deleted_at IS NULL
            """;
        using var reader = command.ExecuteReader();
        var owners = new List<string>();
        while (reader.Read())
            if (Text(reader, 0) is { } id && Guid.TryParseExact(id, "D", out _)) owners.Add(id);
        return owners.ToArray();
    }

    private static string RequireOwner(SqliteConnection db, string? owner) =>
        owner is not null && Owners(db).Contains(owner, StringComparer.Ordinal)
            ? owner : throw new ArgumentException("请选择数据库中识别到的 WorkBuddy 账号。");

    private string TaskDirectory(Guid id) => Path.Combine(
        _taskRoot ?? throw new InvalidOperationException("WorkBuddy 插件尚未初始化。"), id.ToString("D"));

    private static void EnsureDirectory(string path)
    {
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("交付文件目录经过链接或重定向，无法读取。");
    }

    private static bool IsOutputFile(FileInfo file) => file.Exists &&
        (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) == 0
        && !file.Name.StartsWith('.');

    private static string? Text(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static long? Number(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt64(index);
}
