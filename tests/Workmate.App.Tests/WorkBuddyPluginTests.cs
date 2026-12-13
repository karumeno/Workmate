using Workmate.Plugin.Abstractions;
using Microsoft.Data.Sqlite;
using Workmate.Plugin.WorkBuddy;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Workmate.Tests;

public sealed class WorkBuddyPluginTests
{
    [Fact]
    public async Task SubmitsOnceAndDailyAndReadsResultsFromSqlite()
    {
        var root = Directory.CreateTempSubdirectory();
        var owner = Guid.NewGuid().ToString("D");
        var path = Path.Combine(root.FullName, "workbuddy.db");
        var module = new WorkBuddyModule(path);
        try
        {
            await module.InitializeAsync(new TestContext(root.FullName), default);
            await module.StartAsync(default);
            Assert.False(module.Discover().Available);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            InitializeDatabase(db, owner);
            using var command = db.CreateCommand();
            Assert.Equal(owner, Assert.Single(module.Discover().Owners));

            var id = Guid.NewGuid();
            var request = new TaskSubmission(id, owner, "Readback", "Run whoami", "now", null);
            var immediate = module.Submit(request);
            Assert.Equal("once", immediate.Schedule);
            Assert.True(immediate.NextRunAt <= DateTimeOffset.Now.ToUnixTimeMilliseconds());
            Assert.Equal(immediate, module.Submit(request));
            var due = DateTimeOffset.Now.AddHours(1);
            var once = module.Submit(request with { Id = Guid.NewGuid(), Schedule = "once", ScheduledAt = due });
            var daily = module.Submit(request with { Id = Guid.NewGuid(), Schedule = "daily", ScheduledAt = due });
            Assert.Equal(due.ToUnixTimeMilliseconds(), once.NextRunAt);
            Assert.Equal(due.ToUnixTimeMilliseconds(), daily.NextRunAt);
            Assert.Equal($"FREQ=DAILY;INTERVAL=1;BYHOUR={due.Hour};BYMINUTE={due.Minute}", daily.Rule);
            Assert.True(module.Pause(owner, Guid.Parse(daily.Id)));
            Assert.Equal("PAUSED", module.Tasks(owner).Single(task => task.Id == daily.Id).Status);

            command.CommandText = """
                UPDATE automations SET next_run_at = NULL WHERE id = $id;
                INSERT INTO automation_runtime_state VALUES ($id, 1850000000000, NULL, 0);
                INSERT INTO automation_runs VALUES ('run-id', $id, 'ACCEPTED', 'Done', 1, 1850000000000,
                    NULL, NULL, '[{"conversationId":"session-id","output":"WHOAMI_OUTPUT=example-user"}]', NULL);
                """;
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            command.ExecuteNonQuery();

            File.WriteAllText(Path.Combine(root.FullName, "WorkBuddyTasks", id.ToString("D"), "result.md"), "# Result");
            var result = module.Result(owner, id.ToString("D"))!;
            Assert.Null(result.Task.NextRunAt);
            var run = Assert.Single(result.Runs);
            Assert.True(run.Success);
            Assert.Equal(new RunOutput("session-id", "WHOAMI_OUTPUT=example-user"), Assert.Single(run.Outputs));
            Assert.Equal("result.md", Assert.Single(result.Files).Name);
            Assert.Null(module.OpenFile(owner, id, "../workbuddy.db"));
            using var input = module.OpenFile(owner, id, "result.md");
            Assert.NotNull(input);
            using var reader = new StreamReader(input);
            Assert.Equal("# Result", reader.ReadToEnd());
            Assert.Throws<ArgumentException>(() => module.Tasks(Guid.NewGuid().ToString("D")));
        }
        finally
        {
            await module.StopAsync(default);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MailTaskRoutesDispatchExactlyOnceAndFollowOwnedWorkBuddyRun()
    {
        var root = Directory.CreateTempSubdirectory();
        var remotePath = Path.Combine(root.FullName, "workbuddy.db");
        var owner = Guid.NewGuid().ToString("D");
        var module = new WorkBuddyModule(remotePath);
        try
        {
            var paths = new LocalPaths(root.FullName);
            var store = new MailStore(paths);
            await store.InitializeAsync();
            var eml = Path.Combine(root.FullName, "fixture.eml");
            await File.WriteAllTextAsync(eml, "From: Sender <sender@example.test>\r\nTo: User <user@example.test>\r\n" +
                "Subject: Test mail\r\nMessage-Id: <fixture@example.test>\r\n\r\nContract details.");
            var email = await store.ImportEmlAsync(eml, "eml", "fixture", "INBOX");
            var secrets = new SecretStore(paths);
            var profiles = new ProtectedProfileStore(paths);
            await module.InitializeAsync(new TestContext(root.FullName), default);
            await module.StartAsync(default);

            var builder = WebApplication.CreateSlimBuilder();
            builder.Services.AddSingleton(store);
            builder.Services.AddSingleton(secrets);
            builder.Services.AddSingleton(new McpMailActions(paths, store, profiles));
            await using var app = builder.Build();
            app.Urls.Add("http://127.0.0.1:0");
            MailHomeEndpoints.Map(app, new(store, module));
            McpEndpoint.Map(app);
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.Add("Origin", client.BaseAddress.GetLeftPart(UriPartial.Authority));
            client.DefaultRequestHeaders.Add("X-Workmate-Task-Action", "1");
            const string route = "/api/mail-home/ai-tasks";
            var guid = Guid.NewGuid();
            var input = new AiTaskRequest([email.EmailId], null, "Summarize the contract", guid);
            var initial = await PostAsync(route, input);
            var id = initial.GetProperty("id").GetInt64();
            Assert.Equal("dispatch_failed", initial.GetProperty("status").GetString());
            Assert.Contains("数据库", initial.GetProperty("error").GetString());
            Assert.Equal(guid, (await ViewAsync(id)).GetProperty("workBuddyId").GetGuid());

            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = remotePath, Pooling = false }.ToString());
            db.Open();
            InitializeDatabase(db, owner);
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "device-id"), "fixture-device");
            Execute("ALTER TABLE automation_runs ADD COLUMN updated_at INTEGER; " +
                "ALTER TABLE automation_runtime_state ADD COLUMN running_started_at INTEGER; " +
                "ALTER TABLE automation_runtime_state ADD COLUMN running_conversation_id TEXT; " +
                "ALTER TABLE sessions ADD COLUMN id TEXT; ALTER TABLE sessions ADD COLUMN title TEXT; " +
                "ALTER TABLE sessions ADD COLUMN updated_at INTEGER;");
            Assert.Equal("scheduled", (await PostAsync($"{route}/{id}/dispatch", new { })).GetProperty("status").GetString());
            Assert.Equal(id, (await PostAsync(route, input)).GetProperty("id").GetInt64());
            Assert.Equal("scheduled", (await ViewAsync(id)).GetProperty("status").GetString());
            Assert.Single(module.Tasks(owner));
            Assert.Equal("once", module.FindTask(owner, guid)!.Schedule);
            using (var prompt = db.CreateCommand())
            {
                prompt.CommandText = "SELECT prompt FROM automations";
                var instruction = (string)prompt.ExecuteScalar()!;
                Assert.Contains($"#{id}", instruction);
                Assert.Contains(input.Instructions!, instruction);
                Assert.DoesNotContain("claim_mail_ai_task", instruction);
                Assert.DoesNotContain("finish_mail_ai_task", instruction);
                Assert.DoesNotContain(secrets.GetOrCreateMcpToken(), instruction);
            }

            using (var local = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath, Pooling = false }.ToString()))
            {
                local.Open();
                using var lost = local.CreateCommand();
                lost.CommandText = "UPDATE mail_ai_tasks SET dispatched_at=NULL;";
                lost.ExecuteNonQuery();
            }
            Assert.Equal("scheduled", (await new AiWorkBuddyDispatch(new MailStore(paths), module).DispatchAsync(id))!.Status);
            Assert.Single(module.Tasks(owner));

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secrets.GetOrCreateMcpToken());
            using (var generic = await client.PostAsJsonAsync(route + "/claim", new AiTaskClaim("legacy")))
                Assert.Equal(HttpStatusCode.NoContent, generic.StatusCode);
            Execute("""
                UPDATE sessions SET id='test-session',title='WorkBuddy 会话',updated_at=$now;
                INSERT INTO automation_runtime_state(automation_id,running,running_started_at,running_conversation_id)
                VALUES($id,1,$now,'test-session');
                """);
            var running = await ViewAsync(id);
            Assert.Equal("running", running.GetProperty("status").GetString());
            Assert.True(running.GetProperty("active").GetBoolean());
            Assert.Equal("test-session", running.GetProperty("session").GetProperty("conversationId").GetString());
            Assert.Equal("WorkBuddy 会话", running.GetProperty("session").GetProperty("title").GetString());
            var mail = await ToolAsync("read_email", new { id = email.EmailId, include_body = true });
            Assert.Contains("Contract details.", mail.GetProperty("content")[0].GetProperty("text").GetString());

            var delivery = Path.Combine(root.FullName, "WorkBuddyTasks", guid.ToString("D"), "deliverables");
            Directory.CreateDirectory(delivery);
            File.WriteAllText(Path.Combine(delivery, "contract.md"), "# Contract");
            Execute("""
                UPDATE automations SET next_run_at=NULL,updated_at=$now WHERE id=$id;
                UPDATE automation_runtime_state SET running=0,last_run_at=$now WHERE automation_id=$id;
                INSERT INTO automation_runs(thread_id,automation_id,status,thread_title,result_success,created_at,runs_json,updated_at)
                VALUES('test-run',$id,'ACCEPTED','Contract summary',1,$now,
                '[{"conversationId":"test-session","output":"Saved contract.md","artifacts":[{"localPath":"deliverables/contract.md"},{"localPath":"../../workbuddy.db"}]}]',$now);
                """);
            var ended = await ViewAsync(id);
            Assert.Equal("completed", ended.GetProperty("status").GetString());
            Assert.Equal("Saved contract.md", ended.GetProperty("summary").GetString());
            Assert.False(ended.GetProperty("active").GetBoolean());
            Assert.Equal(Path.Combine("deliverables", "contract.md"), Assert.Single(ended.GetProperty("files").EnumerateArray()).GetProperty("name").GetString());
            Assert.Equal("Saved contract.md", ended.GetProperty("runs")[0].GetProperty("outputs")[0].GetProperty("text").GetString());
            Assert.Equal("# Contract", await client.GetStringAsync($"{route}/{id}/file?name=deliverables%2Fcontract.md"));
            using (var outside = await client.GetAsync($"{route}/{id}/file?name=..%2Fworkbuddy.db"))
                Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
            Assert.Equal(id, (await PostAsync(route, input)).GetProperty("id").GetInt64());

            using (var topicName = db.CreateCommand())
            {
                topicName.CommandText = "SELECT name FROM spaces;";
                Assert.Equal("Workmate工作任务", topicName.ExecuteScalar());
            }
            Execute("UPDATE spaces SET name='Renamed fixture';");
            var legacyId = await store.EnqueueAiTaskAsync(new([email.EmailId], "reply", "Legacy"), default);
            Assert.Equal("pending", (await ViewAsync(legacyId)).GetProperty("status").GetString());
            Assert.Equal("scheduled", (await PostAsync($"{route}/{legacyId}/dispatch", new { })).GetProperty("status").GetString());
            var legacyGuid = (await ViewAsync(legacyId)).GetProperty("workBuddyId").GetGuid();
            using (var topic = db.CreateCommand())
            {
                topic.CommandText = """
                    SELECT COUNT(DISTINCT a.space_id),COUNT(*),MIN(s.name),MIN(a.workspace_scope),MIN(s.device_id)
                    FROM automations a JOIN spaces s ON s.id=a.space_id;
                    """;
                using var rows = topic.ExecuteReader();
                Assert.True(rows.Read());
                Assert.Equal(1, rows.GetInt64(0));
                Assert.Equal(2, rows.GetInt64(1));
                Assert.Equal("Renamed fixture", rows.GetString(2));
                Assert.Equal("workspace", rows.GetString(3));
                Assert.Equal("fixture-device", rows.GetString(4));
            }
            Execute("""
                UPDATE automations SET next_run_at=NULL WHERE id=$id;
                INSERT INTO automation_runtime_state(automation_id,running,last_error,last_run_at) VALUES($id,0,'fixture failure',$now);
                """, legacyGuid);
            var failed = await ViewAsync(legacyId);
            Assert.Equal("failed", failed.GetProperty("status").GetString());
            Assert.Equal("fixture failure", failed.GetProperty("error").GetString());

            async Task<JsonElement> PostAsync(string url, object body)
            {
                using var response = await client.PostAsJsonAsync(url, body);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<JsonElement>();
            }
            Task<JsonElement> ViewAsync(long taskId) => client.GetFromJsonAsync<JsonElement>($"{route}/{taskId}");
            async Task<JsonElement> ToolAsync(string name, object args) => (await PostAsync("/mcp", new
                { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments = args } })).GetProperty("result");
            void Execute(string sql, Guid? taskGuid = null)
            {
                using var command = db.CreateCommand();
                command.CommandText = sql;
                if (sql.Contains("$id", StringComparison.Ordinal)) command.Parameters.AddWithValue("$id", (taskGuid ?? guid).ToString("D"));
                if (sql.Contains("$now", StringComparison.Ordinal)) command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                command.ExecuteNonQuery();
            }
        }
        finally
        {
            await module.StopAsync(default);
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static void InitializeDatabase(SqliteConnection db, string owner)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE automations (id TEXT PRIMARY KEY, name TEXT, prompt TEXT, status TEXT,
                schedule_type TEXT, rrule TEXT, next_run_at INTEGER, scheduled_at TEXT, cwds TEXT,
                owner_user_id TEXT, owner_status TEXT, owner_source TEXT, skills_json TEXT, plugin_ids_json TEXT,
                connector_ids_json TEXT, push_to_wechat INTEGER, push_to_wecom_bot INTEGER,
                created_at INTEGER, updated_at INTEGER, deleted_at INTEGER, workspace_scope TEXT, space_id TEXT);
            CREATE TABLE automation_runs (thread_id TEXT PRIMARY KEY, automation_id TEXT, status TEXT,
                thread_title TEXT, result_success INTEGER, created_at INTEGER, failure_code TEXT,
                reason_code TEXT, runs_json TEXT, metadata_json TEXT);
            CREATE TABLE automation_runtime_state (automation_id TEXT PRIMARY KEY, last_run_at INTEGER,
                last_error TEXT, running INTEGER);
            CREATE TABLE spaces (id TEXT PRIMARY KEY,user_id TEXT NOT NULL,device_id TEXT,name TEXT,
                primary_folder_path TEXT,create_folder_path TEXT,source_kind TEXT,transport TEXT,status TEXT,
                deleted_at INTEGER,created_at INTEGER,updated_at INTEGER,last_activity_at INTEGER,sort_order INTEGER);
            CREATE TABLE space_folders (space_id TEXT,path TEXT,sort_order INTEGER,PRIMARY KEY(space_id,path));
            CREATE TABLE sessions (user_id TEXT, deleted_at INTEGER);
            INSERT INTO sessions VALUES ($owner, NULL);
            """;
        command.Parameters.AddWithValue("$owner", owner);
        command.ExecuteNonQuery();
    }

    private sealed class TestContext(string root) : IModuleContext, IServiceProvider
    {
        public string DataRoot => root;
        public string AttachmentRoot => root;
        public string TemporaryRoot => root;
        public IServiceProvider Services => this;
        public object? GetService(Type serviceType) => null;
        public ValueTask AuditAsync(string moduleId, string operation, string status, string? detail = null,
            CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
