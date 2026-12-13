using System.Diagnostics;
using Microsoft.Win32;

namespace Workmate;

internal static class OutlookEnvironment
{
    public static bool IsInstalled()
    {
        if (RunningProcesses().Length > 0) return true;
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\OUTLOOK.EXE");
                if (key is not null) return true;
            }
            catch { }
        }

        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft Office", "root", "Office16", "OUTLOOK.EXE"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Office", "root", "Office16", "OUTLOOK.EXE"),
        };
        return candidates.Any(File.Exists);
    }

    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft", "Outlook");

    public static IReadOnlyList<string> FindDataFiles(string? directory = null)
    {
        var root = directory ?? DataDirectory;
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
            .Where(path => Path.GetExtension(path).Equals(".pst", StringComparison.OrdinalIgnoreCase) ||
                           Path.GetExtension(path).Equals(".ost", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static Process[] RunningProcesses() => Process.GetProcessesByName("OUTLOOK");

    public static async Task<IReadOnlyList<string>> GetAccountEmailAddressesAsync(TimeSpan timeout)
    {
        var readTask = Task.Run(OutlookRegistryDiscovery.ReadAccountEmailAddresses);
        var finished = await Task.WhenAny(readTask, Task.Delay(timeout));
        return finished == readTask ? await readTask : [];
    }

    internal static string? SelectDefaultEmailAddress(IEnumerable<string> addresses)
    {
        var distinct = addresses.Where(address => !string.IsNullOrWhiteSpace(address))
            .Select(address => address.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return distinct.Length == 1 ? distinct[0] : null;
    }

    public static async Task<bool> RequestCloseAsync(IReadOnlyList<Process> processes, TimeSpan timeout)
    {
        foreach (var process in processes)
        {
            try { if (!process.HasExited) process.CloseMainWindow(); }
            catch { }
        }

        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (processes.All(IsExited)) return true;
            await Task.Delay(250);
        }
        return processes.All(IsExited);
    }

    private static bool IsExited(Process process)
    {
        try { return process.HasExited; } catch { return true; }
    }
}
