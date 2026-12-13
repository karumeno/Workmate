using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Workmate;

internal static class McpStdioBridge
{
    internal static async Task RunAsync(LaunchOptions launch, bool readOnly)
    {
        var paths = new LocalPaths(launch.DataRoot ?? LauncherSettingsStore.Load()?.StorageRoot);
        var secrets = new SecretStore(paths);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{launch.Port}"),
            Timeout = TimeSpan.FromSeconds(90)
        };
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var route = readOnly ? "/mcp/chatgpt" : "/mcp";
        while (await input.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var response = await ForwardAsync(client, route, secrets, line);
            if (response is not null) await output.WriteLineAsync(response);
        }
    }

    private static async Task<string?> ForwardAsync(HttpClient client, string route, SecretStore secrets, string line)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(line); }
        catch (JsonException) { return Error(default, -32700, "Invalid JSON."); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Error(default, -32600, "Invalid request.");
            var hasId = root.TryGetProperty("id", out var id);
            try
            {
                var token = secrets.ReadMcpToken();
                if (token is null) return hasId ? Error(id, -32001, "Open Workmate before using its MCP server.") : null;
                using var request = new HttpRequestMessage(HttpMethod.Post, route)
                {
                    Content = new StringContent(line, Encoding.UTF8, "application/json")
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.ParseAdd("application/json, text/event-stream");
                using var result = await client.SendAsync(request);
                if (!hasId || result.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.NoContent) return null;
                if (result.Content.Headers.ContentType?.MediaType == "application/json")
                {
                    await using var body = await result.Content.ReadAsStreamAsync();
                    using var response = await JsonDocument.ParseAsync(body);
                    // Stdio requires exactly one JSON message per line.
                    return JsonSerializer.Serialize(response.RootElement);
                }
                return Error(id, -32001, $"Workmate MCP returned HTTP {(int)result.StatusCode}.");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                return hasId ? Error(id, -32001, "Could not reach Workmate. Check that it is running locally.") : null;
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
            {
                return hasId ? Error(id, -32001, "Run this MCP client under the same Windows account as Workmate.") : null;
            }
            catch (JsonException)
            {
                return hasId ? Error(id, -32001, "Workmate did not return a valid MCP response.") : null;
            }
        }
    }

    private static string Error(JsonElement id, int code, string message) => JsonSerializer.Serialize(new
    {
        jsonrpc = "2.0", id = id.ValueKind == JsonValueKind.Undefined ? (object?)null : id, error = new { code, message }
    });
}
