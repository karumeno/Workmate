using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record MailAgentPolicy(long PolicyVersion, long DefaultRevision, string DefaultText,
    string UserSupplement, string Instructions);

internal sealed partial class MailStore
{
    private const long BuiltInPolicyRevision = 6;
    private static readonly Lazy<string> BuiltInPolicy = new(() =>
    {
        using var stream = typeof(MailStore).Assembly.GetManifestResourceStream("Workmate.MailAgentPolicy.md")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    });

    private static async Task InitializeMailAgentPolicyAsync(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var schema = HomeCommand(connection, transaction, """
            CREATE TABLE IF NOT EXISTS mail_agent_policy_versions(
                policy_version INTEGER PRIMARY KEY,
                default_revision INTEGER NOT NULL,
                default_text TEXT NOT NULL,
                user_supplement TEXT NOT NULL,
                instructions TEXT NOT NULL,
                published_at_ms INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS mail_agent_policy_state(
                singleton_id INTEGER PRIMARY KEY CHECK(singleton_id=1),
                active_version INTEGER NOT NULL REFERENCES mail_agent_policy_versions(policy_version));
            CREATE TABLE IF NOT EXISTS mail_agent_policy_supplements(
                version INTEGER NOT NULL REFERENCES mail_agent_policy_versions(policy_version),
                consumer TEXT NOT NULL, supplement TEXT NOT NULL, PRIMARY KEY(version,consumer));
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(21,'mail_agent_policy',unixepoch('subsec')*1000);
            """);
        await schema.ExecuteNonQueryAsync();
        using var columns = HomeCommand(connection, transaction,
            "SELECT 1 FROM pragma_table_info('mail_home_runs') WHERE name='policy_version';");
        if (await columns.ExecuteScalarAsync() is null)
        {
            using var alter = HomeCommand(connection, transaction, """
                ALTER TABLE mail_home_runs ADD COLUMN policy_version INTEGER
                    REFERENCES mail_agent_policy_versions(policy_version);
                """);
            await alter.ExecuteNonQueryAsync();
        }

        var current = await ReadMailAgentPolicyAsync(connection, transaction, default);
        if (current is null || current.DefaultRevision < BuiltInPolicyRevision)
            await PublishMailAgentPolicyAsync(connection, transaction, BuiltInPolicyRevision, BuiltInPolicy.Value,
                current?.UserSupplement ?? "", default, current?.PolicyVersion);
        await transaction.CommitAsync();
    }

    public async Task<MailAgentPolicy> ReadMailAgentPolicyAsync(CancellationToken token = default)
    {
        using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        return await ReadMailAgentPolicyAsync(connection, null, token)
            ?? throw new InvalidOperationException("邮件整理规则尚未初始化。");
    }

    public async Task<bool> SaveMailAgentPolicyAsync(long expectedVersion, string supplement,
        string? consumer = null, long? restoreVersion = null, CancellationToken token = default)
    {
        supplement = supplement.Trim();
        if (supplement.Length > 12000)
            throw new ArgumentException("个人补充要求最多 12,000 个字符。");
        if (consumer is not null) CheckFocusKey(consumer);
        using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        using var transaction = connection.BeginTransaction();
        var current = await ReadMailAgentPolicyAsync(connection, transaction, token);
        if (current is null || current.PolicyVersion != expectedVersion)
            return false;
        var source = current.PolicyVersion;
        var shared = consumer is null ? supplement : current.UserSupplement;
        if (restoreVersion is long version)
        {
            using var find = HomeCommand(connection, transaction,
                "SELECT user_supplement FROM mail_agent_policy_versions WHERE policy_version=$version;", ("$version", version));
            shared = await find.ExecuteScalarAsync(token) as string ?? throw new ArgumentException("提示词版本不存在。");
            source = version;
        }
        if (current.UserSupplement != shared || consumer is not null || restoreVersion.HasValue)
        {
            await PublishMailAgentPolicyAsync(connection, transaction, current.DefaultRevision, current.DefaultText, shared, token, source);
            if (consumer is not null)
            {
                using var change = HomeCommand(connection, transaction, """
                    DELETE FROM mail_agent_policy_supplements
                    WHERE version=(SELECT active_version FROM mail_agent_policy_state) AND consumer=$consumer;
                    INSERT INTO mail_agent_policy_supplements(version,consumer,supplement)
                    SELECT active_version,$consumer,$text FROM mail_agent_policy_state WHERE $text<>'';
                    """, ("$consumer", consumer), ("$text", supplement));
                await change.ExecuteNonQueryAsync(token);
            }
        }
        await transaction.CommitAsync(token);
        return true;
    }

    internal async Task<object> ReadWorkspacePolicyAsync(CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        var policy = await ReadMailAgentPolicyAsync(db, tx, token)
            ?? throw new InvalidOperationException("邮件整理规则尚未初始化。");
        var versions = await ReadHomeRowsAsync(db, tx, """
            SELECT policy_version,published_at_ms FROM mail_agent_policy_versions ORDER BY policy_version DESC;
            """, token, r => new { version = r.GetInt64(0), publishedAtMs = r.GetInt64(1) });
        var entries = await ReadHomeRowsAsync(db, tx, """
            SELECT consumer,supplement FROM mail_agent_policy_supplements WHERE version=$version ORDER BY consumer;
            """, token, r => new { consumer = r.GetString(0), supplement = r.GetString(1) }, ("$version", policy.PolicyVersion));
        return new { policy, versions, entries };
    }

    internal async Task<MailAgentPolicy> ReadMailAgentPolicyForConsumerAsync(string? consumer, CancellationToken token)
    {
        if (consumer is null) return await ReadMailAgentPolicyAsync(token);
        CheckFocusKey(consumer);
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        var policy = await ReadMailAgentPolicyAsync(db, tx, token)
            ?? throw new InvalidOperationException("邮件整理规则尚未初始化。");
        return policy with { Instructions = await InstructionsForConsumerAsync(db, tx, policy, consumer, token) };
    }

    private static async Task<string> InstructionsForConsumerAsync(SqliteConnection connection, SqliteTransaction transaction,
        MailAgentPolicy policy, string consumer, CancellationToken token)
    {
        using var query = HomeCommand(connection, transaction, """
            SELECT supplement FROM mail_agent_policy_supplements WHERE version=$version AND consumer=$consumer;
            """, ("$version", policy.PolicyVersion), ("$consumer", consumer));
        return await query.ExecuteScalarAsync(token) is string supplement
            ? policy.Instructions + "\n\n## 当前 Agent 补充要求\n\n" + supplement : policy.Instructions;
    }

    private static async Task<MailAgentPolicy?> ReadMailAgentPolicyAsync(SqliteConnection connection,
        SqliteTransaction? transaction, CancellationToken token)
    {
        using var command = HomeCommand(connection, transaction, """
            SELECT v.policy_version,v.default_revision,v.default_text,v.user_supplement,v.instructions
            FROM mail_agent_policy_state s JOIN mail_agent_policy_versions v ON v.policy_version=s.active_version
            WHERE s.singleton_id=1;
            """);
        using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new MailAgentPolicy(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4))
            : null;
    }

    private static async Task PublishMailAgentPolicyAsync(SqliteConnection connection, SqliteTransaction transaction,
        long revision, string defaultText, string supplement, CancellationToken token, long? copyFrom = null)
    {
        var instructions = supplement.Length == 0 ? defaultText : defaultText + "\n\n## 用户补充要求\n\n" + supplement;
        using var command = HomeCommand(connection, transaction, """
            INSERT INTO mail_agent_policy_versions(default_revision,default_text,user_supplement,instructions,published_at_ms)
            VALUES($revision,$default,$supplement,$instructions,$now);
            INSERT INTO mail_agent_policy_state(singleton_id,active_version) VALUES(1,last_insert_rowid())
            ON CONFLICT(singleton_id) DO UPDATE SET active_version=excluded.active_version;
            INSERT INTO mail_agent_policy_supplements(version,consumer,supplement)
            SELECT (SELECT active_version FROM mail_agent_policy_state),consumer,supplement
            FROM mail_agent_policy_supplements WHERE version=$source;
            """, ("$revision", revision), ("$default", defaultText), ("$supplement", supplement),
            ("$instructions", instructions), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$source", copyFrom));
        await command.ExecuteNonQueryAsync(token);
    }
}
