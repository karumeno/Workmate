using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Workmate;

/// <summary>
/// Reads Outlook profile metadata without creating or attaching to Outlook.Application.
/// This keeps application startup independent from the Outlook COM process.
/// </summary>
internal static partial class OutlookRegistryDiscovery
{
    private static readonly string[] ProfileRoots =
    [
        @"Software\Microsoft\Office\16.0\Outlook\Profiles",
        @"Software\Microsoft\Office\15.0\Outlook\Profiles",
        @"Software\Microsoft\Office\14.0\Outlook\Profiles",
        @"Software\Microsoft\Windows NT\CurrentVersion\Windows Messaging Subsystem\Profiles"
    ];

    public static IReadOnlyList<string> ReadStorePaths()
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        VisitProfileValues(value =>
        {
            foreach (var path in ExtractStorePaths(value)) results.Add(path);
        });
        return results.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static IReadOnlyList<string> ReadAccountEmailAddresses()
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        VisitProfileValues(value =>
        {
            foreach (var text in DecodeRegistryValue(value))
            foreach (Match match in EmailPattern().Matches(text))
                results.Add(match.Value.Trim());
        });
        return results.OrderBy(address => address, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static IReadOnlyList<string> ExtractStorePaths(object? value)
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in DecodeRegistryValue(value))
        foreach (Match match in StorePathPattern().Matches(text))
        {
            var path = Environment.ExpandEnvironmentVariables(match.Value.Trim().Trim('"'));
            try { results.Add(Path.GetFullPath(path)); } catch { }
        }
        return results.ToArray();
    }

    internal static IReadOnlyList<string> ExtractEmailAddresses(object? value)
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in DecodeRegistryValue(value))
        foreach (Match match in EmailPattern().Matches(text))
            results.Add(match.Value.Trim());
        return results.ToArray();
    }

    private static IEnumerable<string> DecodeRegistryValue(object? value)
    {
        switch (value)
        {
            case string text:
                yield return text;
                break;
            case string[] texts:
                foreach (var item in texts) yield return item;
                break;
            case byte[] bytes when bytes.Length > 0:
                yield return Encoding.Unicode.GetString(bytes);
                yield return Encoding.UTF8.GetString(bytes);
                yield return Encoding.Default.GetString(bytes);
                break;
        }
    }

    private static void VisitProfileValues(Action<object?> visitor)
    {
        foreach (var rootPath in ProfileRoots)
        {
            try
            {
                using var root = Registry.CurrentUser.OpenSubKey(rootPath);
                if (root is not null) VisitKey(root, visitor);
            }
            catch { }
        }
    }

    private static void VisitKey(RegistryKey key, Action<object?> visitor)
    {
        string[] valueNames;
        try { valueNames = key.GetValueNames(); }
        catch { valueNames = []; }
        foreach (var name in valueNames)
        {
            try { visitor(key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)); }
            catch { }
        }

        string[] childNames;
        try { childNames = key.GetSubKeyNames(); }
        catch { return; }
        foreach (var childName in childNames)
        {
            try
            {
                using var child = key.OpenSubKey(childName);
                if (child is not null) VisitKey(child, visitor);
            }
            catch { }
        }
    }

    [GeneratedRegex(@"(?i)(?:[a-z]:\\|\\\\)[^\0\r\n\""<>|*?]+?\.(?:pst|ost)", RegexOptions.CultureInvariant)]
    private static partial Regex StorePathPattern();

    [GeneratedRegex(@"(?i)(?<![a-z0-9._%+\-])[a-z0-9._%+\-]+@[a-z0-9.\-]+\.[a-z]{2,}(?![a-z0-9.\-])", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();
}
