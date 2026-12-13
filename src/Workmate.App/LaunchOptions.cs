using System.Security.Cryptography;
using System.Text;

namespace Workmate;

/// <summary>
/// 启动参数。用于在同一台机器上并行运行一个与现有安装完全隔离的实例：
///
///   Workmate.exe --data-root D:\Workmate-Test --port 9393
///
/// --data-root  指定数据根目录（Data / Attachment / Temp / Runtime 位置），
///              不传则沿用 launcher-settings.json 里记录的 StorageRoot。
/// --port       指定本地网站与 MCP 的监听端口，默认 9292。
///
/// 也可用环境变量 WORKMATE_DATA_ROOT / WORKMATE_HTTP_PORT 指定，命令行优先。
/// 旧的 WORKMATE_MIGRATION_ROOT 仍然作为 --data-root 的等价写法生效。
/// </summary>
internal sealed record LaunchOptions(string? DataRoot, int Port)
{
    public const int DefaultPort = 9292;

    public static LaunchOptions Parse(IReadOnlyList<string> args)
    {
        string? dataRoot = null;
        int? port = null;
        for (var index = 0; index < args.Count; index++)
        {
            if (TryReadValue(args, ref index, "--data-root", out var value)) { dataRoot = value; continue; }
            if (TryReadValue(args, ref index, "--port", out value) && int.TryParse(value, out var parsed)) port = parsed;
        }

        dataRoot = FirstNonEmpty(dataRoot,
            Environment.GetEnvironmentVariable("WORKMATE_DATA_ROOT"),
            Environment.GetEnvironmentVariable("WORKMATE_MIGRATION_ROOT"));
        if (port is null && int.TryParse(Environment.GetEnvironmentVariable("WORKMATE_HTTP_PORT"), out var envPort)) port = envPort;

        var resolvedPort = port is > 0 and <= 65535 ? port.Value : DefaultPort;
        return new(string.IsNullOrWhiteSpace(dataRoot) ? null : Path.GetFullPath(dataRoot), resolvedPort);
    }

    /// <summary>数据根目录的稳定标识，用于给单实例互斥量分作用域。</summary>
    public static string ScopeKey(string? dataRoot) => string.IsNullOrWhiteSpace(dataRoot)
        ? "default"
        : Path.GetFullPath(dataRoot).TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant();

    private static bool TryReadValue(IReadOnlyList<string> args, ref int index, string name, out string? value)
    {
        value = null;
        var current = args[index];
        if (current.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Count) return false;
            value = args[++index];
            return true;
        }
        if (!current.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return false;
        value = current[(name.Length + 1)..];
        return true;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

/// <summary>本地 HTTP 端点（邮件阅读页与 MCP），端口可被 --port 改写。</summary>
internal static class LocalEndpoints
{
    public static int Port { get; set; } = LaunchOptions.DefaultPort;

    public static string Authority => $"127.0.0.1:{Port}";

    public static string BaseUrl => $"http://{Authority}";

    /// <summary>单实例互斥量名称后缀；数据目录不同则互不影响。</summary>
    public static string InstanceSuffix(string? dataRoot)
    {
        var scope = LaunchOptions.ScopeKey(dataRoot);
        if (scope == "default") return string.Empty;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(scope));
        return "." + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }
}
