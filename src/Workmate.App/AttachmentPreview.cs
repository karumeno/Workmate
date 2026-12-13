using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.CSharp.RuntimeBinder;

namespace Workmate;

internal enum AttachmentPreviewKind { Browser, Office, Explorer }

internal static class AttachmentPreviewService
{
    private static readonly HashSet<string> BrowserExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico", ".txt", ".csv", ".json", ".md", ".mp3", ".wav", ".ogg", ".mp4", ".webm" };

    private static readonly HashSet<string> OfficeExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".doc", ".docx", ".docm", ".xls", ".xlsx", ".xlsm", ".ppt", ".pptx", ".pptm", ".odt", ".ods", ".odp", ".rtf" };

    private static readonly SemaphoreSlim ConversionLock = new(1, 1);
    private static readonly SemaphoreSlim ExplorerPresentationGate = new(1, 1);
    private static int _explorerRequest;

    internal static AttachmentPreviewKind Classify(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        if (BrowserExtensions.Contains(extension)) return AttachmentPreviewKind.Browser;
        return OfficeExtensions.Contains(extension) ? AttachmentPreviewKind.Office : AttachmentPreviewKind.Explorer;
    }

    internal static string? FindLibreOffice(LocalPaths paths)
        => FindPrivateLibreOffice(paths) ?? MarkItDownConverter.FindLibreOfficePath();

    internal static string? FindPrivateLibreOffice(LocalPaths paths, bool requirePython = true)
    {
        foreach (var directory in new[]
        {
            Path.Combine(paths.OfficialComponentDirectory(RuntimePackageInstaller.OfficeComponent), "LibreOffice"),
            Path.Combine(paths.OfficialComponentDirectory(RuntimePackageInstaller.MarkItDown), "LibreOffice"),
            Path.Combine(paths.Root, "Runtime", "LibreOffice")
        })
        {
            var program = Path.Combine(directory, "program");
            if (requirePython && !HasLibreOfficePython(program)) continue;
            foreach (var executable in new[] { "soffice.com", "soffice.exe" })
            {
                var bundled = Path.Combine(program, executable);
                if (File.Exists(bundled)) return bundled;
            }
        }
        return null;
    }

    internal static bool HasLibreOfficePython(string program)
        => File.Exists(Path.Combine(program, "python.exe")) &&
            File.Exists(Path.Combine(program, "pythonloaderlo.dll")) &&
            File.Exists(Path.Combine(program, "pyuno.pyd")) &&
            File.Exists(Path.Combine(program, "services", "pyuno.rdb")) &&
            File.Exists(Path.Combine(program, "services", "scriptproviderforpython.rdb"));

    internal static string? ResolveAttachmentPath(LocalPaths paths, EmailAttachmentRow attachment)
        => ResolveAttachmentPath(paths, attachment.RelativePath);

    internal static string? ResolveAttachmentPath(LocalPaths paths, string relativePath)
    {
        var root = Path.GetFullPath(paths.AttachmentDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(paths.AttachmentDirectory,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath) ? fullPath : null;
    }

    internal static string BrowserMimeType(string fileName, string? storedMimeType)
    {
        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif", ".webp" => "image/webp", ".bmp" => "image/bmp", ".ico" => "image/x-icon",
            ".txt" or ".md" => "text/plain; charset=utf-8", ".csv" => "text/csv; charset=utf-8",
            ".json" => "application/json; charset=utf-8", ".mp3" => "audio/mpeg", ".wav" => "audio/wav",
            ".ogg" => "audio/ogg", ".mp4" => "video/mp4", ".webm" => "video/webm",
            _ when !string.IsNullOrWhiteSpace(storedMimeType) => storedMimeType!,
            _ => "application/octet-stream"
        };
    }

    internal static async Task<string> ConvertOfficeToPdfAsync(
        LocalPaths paths, EmailAttachmentRow attachment, string sourcePath, CancellationToken token)
    {
        var office = FindLibreOffice(paths) ?? throw new InvalidOperationException("未安装LibreOffice。");
        var cache = Path.Combine(paths.Root, "Cache", "AttachmentPreview");
        Directory.CreateDirectory(cache);
        var safeHash = attachment.Sha256.All(Uri.IsHexDigit) ? attachment.Sha256 : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(attachment.Sha256)));
        var cachedPdf = Path.Combine(cache, safeHash + ".pdf");
        if (File.Exists(cachedPdf) && File.GetLastWriteTimeUtc(cachedPdf) >= File.GetLastWriteTimeUtc(sourcePath)) return cachedPdf;

        await ConversionLock.WaitAsync(token);
        try
        {
            if (File.Exists(cachedPdf) && File.GetLastWriteTimeUtc(cachedPdf) >= File.GetLastWriteTimeUtc(sourcePath)) return cachedPdf;
            var work = Path.Combine(paths.TempDirectory, "preview-" + Guid.NewGuid().ToString("N"));
            var input = Path.Combine(work, "input");
            var output = Path.Combine(work, "output");
            var profile = Path.Combine(work, "profile");
            Directory.CreateDirectory(input); Directory.CreateDirectory(output); Directory.CreateDirectory(profile);
            var staged = Path.Combine(input, "source" + Path.GetExtension(attachment.EffectiveFilename));
            File.Copy(sourcePath, staged, true);
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = office, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                startInfo.ArgumentList.Add("-env:UserInstallation=" + new Uri(profile + Path.DirectorySeparatorChar).AbsoluteUri);
                startInfo.ArgumentList.Add("--headless"); startInfo.ArgumentList.Add("--convert-to"); startInfo.ArgumentList.Add("pdf");
                startInfo.ArgumentList.Add("--outdir"); startInfo.ArgumentList.Add(output); startInfo.ArgumentList.Add(staged);
                using var process = WorkmateWorkerProcess.Start(startInfo);
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                var stdout = process.StandardOutput.ReadToEndAsync(token);
                var stderr = process.StandardError.ReadToEndAsync(token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                try { await process.WaitForExitAsync(timeout.Token); }
                catch { if (!process.HasExited) process.Kill(true); throw; }
                var generated = Path.Combine(output, "source.pdf");
                if (process.ExitCode != 0 || !File.Exists(generated))
                    throw new InvalidOperationException("LibreOffice转换失败：" + (await stderr) + (await stdout));
                File.Move(generated, cachedPdf, true);
                return cachedPdf;
            }
            finally { try { Directory.Delete(work, true); } catch { } }
        }
        finally { ConversionLock.Release(); }
    }

    internal static void RevealInExplorer(string fullPath)
    {
        var previousWindows = GetExplorerWindows();
        using var process = Process.Start(ExplorerSelection(fullPath));
        var request = Interlocked.Increment(ref _explorerRequest);
        _ = Task.Run(() => PresentExplorerSelectionAsync(fullPath, previousWindows, request));
    }

    internal static ProcessStartInfo ExplorerSelection(string fullPath) => new()
    {
        FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
        Arguments = $"/select,\"{fullPath}\"",
        UseShellExecute = false
    };

    private static async Task PresentExplorerSelectionAsync(string fullPath, HashSet<IntPtr> previousWindows, int request)
    {
        await ExplorerPresentationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var elapsed = Stopwatch.StartNew();
            var folder = Path.GetDirectoryName(fullPath)!;
            while (elapsed.ElapsedMilliseconds < 2000 && request == Volatile.Read(ref _explorerRequest))
            {
                var window = FindExplorerWindow(fullPath, elapsed.ElapsedMilliseconds >= 700 ? folder : null);
                if (window == IntPtr.Zero && elapsed.ElapsedMilliseconds >= 1000)
                    window = FindExplorerWindowByTitle(folder, previousWindows);
                if (window != IntPtr.Zero && request == Volatile.Read(ref _explorerRequest))
                {
                    await PresentExplorerWindowAsync(window).ConfigureAwait(false);
                    return;
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
        finally { ExplorerPresentationGate.Release(); }
    }

    private static HashSet<IntPtr> GetExplorerWindows()
    {
        var result = new HashSet<IntPtr>();
        var name = new StringBuilder(32);
        EnumWindows((window, _) =>
        {
            name.Clear();
            if (GetClassName(window, name, name.Capacity) > 0 && name.ToString() is "CabinetWClass" or "ExploreWClass")
                result.Add(window);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static IntPtr FindExplorerWindowByTitle(string folder, HashSet<IntPtr> previousWindows)
    {
        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        var title = new StringBuilder(32768);
        var match = IntPtr.Zero;
        foreach (var window in GetExplorerWindows())
        {
            title.Clear();
            if (GetWindowText(window, title, title.Capacity) == 0) continue;
            var text = title.ToString();
            if (!string.Equals(text, folder, StringComparison.OrdinalIgnoreCase) &&
                (previousWindows.Contains(window) || !string.Equals(text, folderName, StringComparison.OrdinalIgnoreCase))) continue;
            if (match != IntPtr.Zero) return IntPtr.Zero;
            match = window;
        }
        return match;
    }

    private static async Task PresentExplorerWindowAsync(IntPtr window)
    {
        const int restore = 9;
        if (IsIconic(window))
        {
            ShowWindowAsync(window, restore);
            await Task.Delay(100).ConfigureAwait(false);
        }
        if (GetForegroundWindow() == window || SetForegroundWindow(window)) return;

        const int extendedStyle = -20;
        const int topmostStyle = 0x00000008;
        if ((GetWindowLong(window, extendedStyle) & topmostStyle) != 0) return;

        // Show the selected Explorer window even if Windows declines keyboard focus.
        const uint noSize = 0x0001, noMove = 0x0002, noActivate = 0x0010, show = 0x0040, asyncPosition = 0x4000;
        const uint flags = noSize | noMove | noActivate | asyncPosition;
        if (!SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, flags | show)) return;
        try { await Task.Delay(180).ConfigureAwait(false); }
        finally { SetWindowPos(window, new IntPtr(-2), 0, 0, 0, 0, flags); }
    }

    private static IntPtr FindExplorerWindow(string fullPath, string? fallbackFolder)
    {
        object? shell = null;
        object? windows = null;
        var folderWindow = IntPtr.Zero;
        var ambiguousFolder = false;
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type is null || (shell = Activator.CreateInstance(type)) is null) return IntPtr.Zero;
            windows = ((dynamic)shell).Windows();
            if (windows is null) return IntPtr.Zero;
            var count = (int)((dynamic)windows).Count;
            for (var index = 0; index < count; index++)
            {
                object? window = null;
                object? document = null;
                object? selection = null;
                try
                {
                    window = ((dynamic)windows).Item(index);
                    if (window is null || !string.Equals(Path.GetFileName((string)((dynamic)window).FullName),
                            "explorer.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    var handle = new IntPtr((int)((dynamic)window).HWND);
                    if (fallbackFolder is not null && Uri.TryCreate((string)((dynamic)window).LocationURL, UriKind.Absolute, out var location)
                        && location.IsFile && string.Equals(Path.TrimEndingDirectorySeparator(location.LocalPath),
                            Path.TrimEndingDirectorySeparator(fallbackFolder), StringComparison.OrdinalIgnoreCase))
                    {
                        ambiguousFolder |= folderWindow != IntPtr.Zero && folderWindow != handle;
                        folderWindow = handle;
                    }
                    document = ((dynamic)window).Document;
                    if (document is null) continue;
                    selection = ((dynamic)document).SelectedItems();
                    if (selection is null || (int)((dynamic)selection).Count != 1) continue;
                    object? item = null;
                    try
                    {
                        item = ((dynamic)selection).Item(0);
                        if (item is not null && string.Equals((string)((dynamic)item).Path, fullPath, StringComparison.OrdinalIgnoreCase))
                            return handle;
                    }
                    finally { ReleaseShellObject(item); }
                }
                catch (Exception ex) when (ex is COMException or RuntimeBinderException or InvalidCastException)
                { /* A Shell window may close or be loading. Continue looking for the selection. */ }
                finally
                {
                    ReleaseShellObject(selection);
                    ReleaseShellObject(document);
                    ReleaseShellObject(window);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or RuntimeBinderException or InvalidCastException)
        { /* The Explorer command has already been dispatched. */ }
        finally
        {
            ReleaseShellObject(windows);
            ReleaseShellObject(shell);
        }
        return ambiguousFolder ? IntPtr.Zero : folderWindow;
    }

    private static void ReleaseShellObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder title, int capacity);
}
