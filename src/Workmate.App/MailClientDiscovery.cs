using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Workmate;

internal sealed record MailClientDiscovery(
    IReadOnlyList<string> OutlookDataFiles,
    string? FoxmailRoot,
    IReadOnlyList<string> CoremailAccounts)
{
    public static MailClientDiscovery Empty { get; } = new([], null, []);
}

internal static class MailClientDiscoveryCacheStore
{
    private const int CurrentVersion = 1;
    private static string DefaultPath => Path.Combine(LauncherSettingsStore.DefaultRoot, "mail-client-discovery.json");
    private sealed record CacheDocument(int Version, string[] OutlookDataFiles, string? FoxmailRoot,
        string[] CoremailAccounts, DateTimeOffset UpdatedAt);

    public static MailClientDiscovery? Load(string? path = null)
    {
        try
        {
            var document = JsonSerializer.Deserialize<CacheDocument>(File.ReadAllText(path ?? DefaultPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return document is { Version: CurrentVersion }
                ? new MailClientDiscovery(document.OutlookDataFiles ?? [], document.FoxmailRoot, document.CoremailAccounts ?? [])
                : null;
        }
        catch { return null; }
    }

    public static void Save(MailClientDiscovery discovery, string? path = null)
    {
        var file = path ?? DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var document = new CacheDocument(CurrentVersion, discovery.OutlookDataFiles.ToArray(), discovery.FoxmailRoot,
            discovery.CoremailAccounts.ToArray(), DateTimeOffset.UtcNow);
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, file, true);
    }

    public static async Task<MailClientDiscovery> GetOrDiscoverAsync(
        Func<Task<MailClientDiscovery>>? discover = null, string? path = null)
    {
        var cached = Load(path);
        if (cached is not null) return cached;
        var result = await (discover ?? MailClientDiscoveryService.DiscoverAsync).Invoke().ConfigureAwait(false);
        try { Save(result, path); } catch { }
        return result;
    }
}

internal static class MailClientDiscoveryService
{
    internal const long MinimumOutlookDataFileBytes = 2L * 1024 * 1024;

    public static Task<MailClientDiscovery> DiscoverAsync() => Task.Run(async () =>
    {
        var outlookTask = Task.Run(DiscoverOutlookDataFiles);
        var foxmailTask = Task.Run(DiscoverFoxmailRoot);
        var coremailTask = Task.Run(DiscoverCoremailAccounts);
        await Task.WhenAll(outlookTask, foxmailTask, coremailTask).ConfigureAwait(false);
        return new MailClientDiscovery(
            await outlookTask.ConfigureAwait(false),
            await foxmailTask.ConfigureAwait(false),
            await coremailTask.ConfigureAwait(false));
    });

    private static IReadOnlyList<string> DiscoverOutlookDataFiles()
    {
        var fallback = new List<string>();
        AddFilesInDirectory(fallback, OutlookEnvironment.DataDirectory);
        AddFilesInDirectory(fallback, Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Outlook Files"));
        return FilterUsableOutlookFiles(OutlookRegistryDiscovery.ReadStorePaths().Concat(fallback));
    }

    internal static IReadOnlyList<string> FilterUsableOutlookFiles(IEnumerable<string> paths) => paths
        .Where(path => !string.IsNullOrWhiteSpace(path))
        .Select(path => { try { return Path.GetFullPath(path); } catch { return string.Empty; } })
        .Where(path => path.Length > 0 &&
            (Path.GetExtension(path).Equals(".pst", StringComparison.OrdinalIgnoreCase) ||
             Path.GetExtension(path).Equals(".ost", StringComparison.OrdinalIgnoreCase)))
        .Where(path => { try { return new FileInfo(path) is { Exists: true, Length: >= MinimumOutlookDataFileBytes }; } catch { return false; } })
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private static string? DiscoverFoxmailRoot()
    {
        foreach (var shortcut in EnumerateShortcuts())
        {
            var target = ResolveShortcutTarget(shortcut);
            if (string.IsNullOrWhiteSpace(target) || !Path.GetFileName(target).Equals("Foxmail.exe", StringComparison.OrdinalIgnoreCase)) continue;
            var root = Path.GetDirectoryName(target);
            if (IsFoxmailRoot(root)) return Path.GetFullPath(root!);
        }
        return null;
    }

    private static IEnumerable<string> EnumerateShortcuts()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs")
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories).ToArray(); }
            catch { continue; }
            foreach (var file in files) yield return file;
        }
    }

    private static string? ResolveShortcutTarget(string shortcut)
    {
        object? shell = null;
        object? link = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell", throwOnError: false);
            if (type is null) return null;
            shell = Activator.CreateInstance(type);
            link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [shortcut]);
            return Convert.ToString(link?.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, link, null));
        }
        catch { return null; }
        finally { ReleaseComObject(link); ReleaseComObject(shell); }
    }

    internal static bool IsFoxmailRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        try
        {
            var storage = Path.Combine(root, "Storage");
            return File.Exists(Path.Combine(root, "Foxmail.exe")) && Directory.Exists(storage) &&
                   FoxmailImportService.DiscoverAccounts(storage).Count > 0;
        }
        catch { return false; }
    }

    private static IReadOnlyList<string> DiscoverCoremailAccounts()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cm", "CMClient", "mail"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cm", "CMClient", "mail")
        };
        return FindCoremailAccounts(candidates);
    }

    internal static IReadOnlyList<string> FindCoremailAccounts(IEnumerable<string> roots)
    {
        var accounts = new List<string>();
        foreach (var root in roots.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IsCoremailAccount(root)) accounts.Add(Path.GetFullPath(root));
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly).ToArray(); }
            catch { continue; }
            accounts.AddRange(children.Where(IsCoremailAccount).Select(Path.GetFullPath));
        }
        return accounts.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool IsCoremailAccount(string? directory) => !string.IsNullOrWhiteSpace(directory) &&
        File.Exists(Path.Combine(directory, "mail.edbx2")) &&
        File.Exists(Path.Combine(directory, "setting.edbx2")) &&
        Directory.Exists(Path.Combine(directory, "mails"));

    private static void AddFilesInDirectory(List<string> result, string directory)
    {
        try
        {
            if (Directory.Exists(directory)) result.AddRange(Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly));
        }
        catch { }
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is null || !Marshal.IsComObject(value)) return;
        try { Marshal.FinalReleaseComObject(value); } catch { }
    }
}
