using System.Text.Json;
using Workmate.Plugin.Abstractions;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed partial class MailStore
{
    public async Task<IReadOnlyList<RegisteredModule>> GetRegisteredModulesAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<RegisteredModule>();
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT plugin_id,name,version,contract_version,category,isolation,resource_class,enabled,
                   capabilities_json,supported_extensions_json,last_seen_at_ms
            FROM plugin_registry ORDER BY category,name;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new RegisteredModule(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetInt64(7) != 0,
                JsonSerializer.Deserialize<string[]>(reader.GetString(8)) ?? [],
                reader.IsDBNull(9) ? [] : JsonSerializer.Deserialize<string[]>(reader.GetString(9)) ?? [],
                reader.GetInt64(10)));
        }
        return result;
    }

    public async Task RegisterModulesAsync(IReadOnlyList<ModuleDescriptor> modules, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var module in modules)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO plugin_registry(plugin_id,name,version,contract_version,category,isolation,resource_class,enabled,capabilities_json,supported_extensions_json,last_seen_at_ms)
                VALUES($id,$name,$version,$contract,$category,$isolation,$resource,$enabled,$capabilities,$extensions,$now)
                ON CONFLICT(plugin_id) DO UPDATE SET
                    name=excluded.name,version=excluded.version,contract_version=excluded.contract_version,
                    category=excluded.category,isolation=excluded.isolation,resource_class=excluded.resource_class,
                    enabled=excluded.enabled,capabilities_json=excluded.capabilities_json,
                    supported_extensions_json=excluded.supported_extensions_json,last_seen_at_ms=excluded.last_seen_at_ms;
                """;
            command.Parameters.AddWithValue("$id", module.Id);
            command.Parameters.AddWithValue("$name", module.Name);
            command.Parameters.AddWithValue("$version", module.Version);
            command.Parameters.AddWithValue("$contract", module.ContractVersion);
            command.Parameters.AddWithValue("$category", module.Category.ToString());
            command.Parameters.AddWithValue("$isolation", module.Isolation.ToString());
            command.Parameters.AddWithValue("$resource", module.ResourceClass.ToString());
            command.Parameters.AddWithValue("$enabled", module.EnabledByDefault ? 1 : 0);
            command.Parameters.AddWithValue("$capabilities", JsonSerializer.Serialize(module.Capabilities));
            command.Parameters.AddWithValue("$extensions", module.SupportedExtensions is null ? DBNull.Value : JsonSerializer.Serialize(module.SupportedExtensions));
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RecordModuleAuditAsync(string moduleId, string operation, string status, string? detail, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO plugin_audit_log(plugin_id,operation,status,detail,created_at_ms) VALUES($id,$operation,$status,$detail,$now);";
        command.Parameters.AddWithValue("$id", moduleId);
        command.Parameters.AddWithValue("$operation", operation);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

internal sealed record RegisteredModule(
    string Id,
    string Name,
    string Version,
    string ContractVersion,
    string Category,
    string Isolation,
    string ResourceClass,
    bool Enabled,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> SupportedExtensions,
    long LastSeenAtMs);
