using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

Console.OutputEncoding = Encoding.UTF8;
var root = Path.GetFullPath(args[0]);
var assembly = Assembly.Load("Workmate");
var paths = Activator.CreateInstance(assembly.GetType("Workmate.LocalPaths")!, root)!;
var storeType = assembly.GetType("Workmate.MailStore")!;
var store = Activator.CreateInstance(storeType, paths)!;
async Task GenerateSkill()
{
    var integration = assembly.GetType("Workmate.AgentIntegrationModule")!;
    var module = (Workmate.Plugin.Abstractions.IAgentIntegrationModule)Activator.CreateInstance(integration)!;
    await module.GenerateAsync(new(Workmate.Plugin.Abstractions.AgentTarget.GenericMcp, Path.Combine(root, "test-agent-package"), "http://127.0.0.1:9292/mcp", Guid.NewGuid().ToString("N"), "测试邮件知识库"), default);
}
async Task RefreshAllSkills()
{
    var integration = assembly.GetType("Workmate.AgentIntegrationModule")!;
    var module = (Workmate.Plugin.Abstractions.IAgentIntegrationModule)Activator.CreateInstance(integration)!;
    var temporary = Path.Combine(Path.GetTempPath(), "Workmate-SkillRefresh-" + Guid.NewGuid().ToString("N"));
    try
    {
        var generated = await module.GenerateAsync(new(Workmate.Plugin.Abstractions.AgentTarget.GenericMcp, temporary, "http://127.0.0.1:9292/mcp", Guid.NewGuid().ToString("N"), "Workmate"), default);
        if (!generated.Success) throw new InvalidOperationException(generated.Error);
        var source = generated.Files.Single(path => string.Equals(Path.GetFileName(path), "SKILL.md", StringComparison.OrdinalIgnoreCase));
        foreach (var target in Enum.GetValues<Workmate.Plugin.Abstractions.AgentTarget>())
        {
            var targetDirectory = Path.Combine(root, "AgentPackages", target.ToString());
            Directory.CreateDirectory(targetDirectory);
            File.Copy(source, Path.Combine(targetDirectory, "SKILL.md"), true);
        }
    }
    finally
    {
        if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
    }
}
async Task RefreshAllAgentPackages()
{
    var integration = assembly.GetType("Workmate.AgentIntegrationModule")!;
    var module = (Workmate.Plugin.Abstractions.IAgentIntegrationModule)Activator.CreateInstance(integration)!;
    var secretStoreType = assembly.GetType("Workmate.SecretStore")!;
    var secretStore = Activator.CreateInstance(secretStoreType, paths)!;
    var token = (string)secretStoreType.GetMethod("GetOrCreateMcpToken")!.Invoke(secretStore, null)!;
    foreach (var target in Enum.GetValues<Workmate.Plugin.Abstractions.AgentTarget>())
    {
        var targetDirectory = Path.Combine(root, "AgentPackages", target.ToString());
        var generated = await module.GenerateAsync(new(target, targetDirectory, "http://127.0.0.1:9292/mcp", token, "本地个人知识库"), default);
        if (!generated.Success) throw new InvalidOperationException($"{target}: {generated.Error}");
    }
}
if (args.Contains("--refresh-agent-packages")) { await RefreshAllAgentPackages(); return; }
if (args.Contains("--refresh-skills")) { await RefreshAllSkills(); return; }
if (args.Contains("--skill-only")) { await GenerateSkill(); return; }
async Task<object?> Call(string method, params object?[] arguments)
{
    var task = (Task)storeType.GetMethod(method)!.Invoke(store, arguments)!; await task;
    return task.GetType().GetProperty("Result")?.GetValue(task);
}
async Task<(long Emails,long Sources,long Attachments)> Counts()
{
    using var db = new SqliteConnection($"Data Source={Path.Combine(root, "Data", "mail_knowledge.db")};Mode=ReadOnly;Pooling=False"); await db.OpenAsync();
    using var c = db.CreateCommand(); c.CommandText = "SELECT (SELECT COUNT(*) FROM emails),(SELECT COUNT(*) FROM email_sources),(SELECT COUNT(*) FROM email_attachments)";
    using var r = await c.ExecuteReaderAsync(); await r.ReadAsync(); return (r.GetInt64(0),r.GetInt64(1),r.GetInt64(2));
}
var before = await Counts(); var clock = Stopwatch.StartNew();
await Call("InitializeAsync"); Console.WriteLine($"Upgrade: {clock.ElapsedMilliseconds} ms");
var after = await Counts(); if (before != after) throw new Exception("Migration changed entity counts");
var queryType = assembly.GetType("Workmate.MailQuery")!;
foreach (var query in new[] { "{\"Query\":\"BAIC\"}", "{\"Query\":\"陆运\"}", "{\"Query\":\"YHK008TACJED056\"}", "{\"Folder\":\"收件箱\",\"PageSize\":10}" })
{
    clock.Restart(); var result = JsonSerializer.SerializeToElement(await Call("SearchEmailsPageAsync", JsonSerializer.Deserialize(query, queryType)));
    Console.WriteLine($"Search {query}: total={result.GetProperty("Total")}, items={result.GetProperty("Items").GetArrayLength()}, elapsed={clock.ElapsedMilliseconds} ms");
}
clock.Restart(); var attachmentResult = JsonSerializer.SerializeToElement(await Call("SearchAttachmentPassagesAsync", JsonSerializer.Deserialize("{\"Query\":\"BAIC\"}", queryType)));
Console.WriteLine($"Attachment search: total={attachmentResult.GetProperty("Total")}, elapsed={clock.ElapsedMilliseconds} ms");
using var check = new SqliteConnection($"Data Source={Path.Combine(root, "Data", "mail_knowledge.db")};Mode=ReadOnly;Pooling=False"); check.Open();
using var command = check.CreateCommand(); command.CommandText = "PRAGMA quick_check";
if (!Equals(command.ExecuteScalar(), "ok")) throw new Exception("Integrity failure");
Console.WriteLine($"Verified: emails={after.Emails}, sources={after.Sources}, attachments={after.Attachments}; quick_check=ok");
await GenerateSkill();
