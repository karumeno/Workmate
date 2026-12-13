using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Workmate;

internal sealed class RuntimePackageInstaller : IAsyncDisposable
{
    internal const string MarkItDown = "markitdown";
    internal const string Ocr = "ocr";
    internal const string PythonComponent = "python";
    internal const string OfficeComponent = "libreoffice";
    private static readonly string[] Components = [Ocr, MarkItDown, OfficeComponent];
    private static readonly PackageIndex[] PackageIndexes =
    [
        new("https://mirrors.aliyun.com/pypi/simple/", "https://mirrors.aliyun.com/pypi/packages/"),
        new("https://mirrors.tencent.com/pypi/simple/", "https://mirrors.tencent.com/pypi/packages/"),
        new("https://mirrors.baidubce.com/pypi/simple/", "https://mirrors.baidubce.com/pypi/packages/"),
        new("https://pypi.org/simple/", "https://files.pythonhosted.org/packages/")
    ];
    private const string LibreOfficeFile = "LibreOffice_26.8.3_Win_x86-64.msi";
    private const string LibreOfficePath = "/libreoffice/stable/26.8.3/win/x86_64/" + LibreOfficeFile;
    private const string ModelSource = "https://paddle-model-ecology.bj.bcebos.com/paddlex/official_inference_model/paddle3.0.0/";
    private const string LegacyPythonArchive = "python-3.13.13-embed-amd64.zip";
    private static readonly Download Pip = new(
        "https://files.pythonhosted.org/packages/44/3c/d717024885424591d5376220b5e836c2d5293ce2011523c9de23ff7bf068/pip-25.3-py3-none-any.whl",
        "9655943313a94722b7774661c21049070f6bbb0a1516bf02f7c8d5d9201514cd");
    private static readonly Download LibreOffice = new(
        "https://mirrors.aliyun.com" + LibreOfficePath,
        "0e6918c273eabbdbbd800ee0dacbbf130a14c13c2e4cec861b06dd59e015bf94",
        [
            "https://mirrors.tuna.tsinghua.edu.cn/libreoffice" + LibreOfficePath,
            "https://mirrors.nju.edu.cn/tdf" + LibreOfficePath,
            "https://download.documentfoundation.org" + LibreOfficePath
        ], ProbeSources: true);
    private static readonly (string Name, string Sha256)[] Models =
    [
        ("PP-OCRv5_server_det", "22a33e0ba6a21425ea4192da03bf4395c9a0c67902bd924b7328fc859073045d"),
        ("PP-OCRv5_server_rec", "d99be2ffd348943ab52876179168be4fb5b14f5f0812f2ae4c76d89ec2ea750a"),
        ("en_PP-OCRv5_mobile_rec", "e595b4cf2ffad19fbb5a61ba345d63939577a3ab8717b6e5995642590c9101b4")
    ];

    private static readonly ConcurrentDictionary<string, string> Status = new(StringComparer.OrdinalIgnoreCase);
    private readonly LocalPaths _paths;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly ConcurrentDictionary<string, byte> _requested = new();
    private readonly ConcurrentDictionary<string, byte> _installing = new();
    private readonly ConcurrentDictionary<string, PackageProgress> _downloads = new();
    private Task? _worker;

    public RuntimePackageInstaller(LocalPaths paths, HttpMessageHandler? handler = null)
    {
        _paths = paths;
        _http = new HttpClient(handler ?? new HttpClientHandler()) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Start()
    {
        if (_worker is not null) return;
        using (var runtimeLock = TryLockRuntime())
            if (runtimeLock is not null) MaintainRuntime();
        _worker = Task.Run(RunAsync);
    }

    public async Task StopAsync()
    {
        await _shutdown.CancelAsync();
        if (_worker is not null)
            try { await _worker.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _http.Dispose();
        _wake.Dispose();
        _shutdown.Dispose();
    }

    public static string GetStatus(LocalPaths paths, bool ocr)
        => Status.TryGetValue(Key(paths, ocr ? Ocr : MarkItDown), out var value) ? value : "本地组件等待安装";

    internal object ReadPackages() => Components.Select(component => new
    {
        id = component,
        installed = Available(component),
        busy = _requested.ContainsKey(component) || _installing.ContainsKey(component),
        download = _downloads.GetValueOrDefault(component),
        status = _requested.ContainsKey(component) && !_installing.ContainsKey(component)
            ? "等待下载" : Status.GetValueOrDefault(Key(_paths, component))
    }).ToArray();

    internal void RequestInstall(string component)
    {
        if (!Components.Contains(component)) throw new ArgumentException("未知的插件。");
        if (Available(component) || _installing.ContainsKey(component) || !_requested.TryAdd(component, 0)) return;
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    internal static bool HasOfficialModels(string root)
        => Models.All(model =>
        {
            var directory = Path.Combine(root, "official_models", model.Name);
            return File.Exists(Path.Combine(directory, "inference.pdiparams")) &&
                   File.Exists(Path.Combine(directory, "inference.json")) &&
                   File.Exists(Path.Combine(directory, "inference.yml"));
        });

    private async Task RunAsync()
    {
        var retry = 0;
        var token = _shutdown.Token;
        while (!token.IsCancellationRequested)
        {
            var success = false;
            using (var runtimeLock = TryLockRuntime())
            {
                if (runtimeLock is not null)
                {
                    foreach (var component in Components)
                    {
                        if (!_requested.ContainsKey(component)) continue;
                        try { await TryInstallAsync(component, token).ConfigureAwait(false); }
                        finally { _requested.TryRemove(component, out _); }
                    }
                    success = await EnsureRequiredPackagesAsync(token).ConfigureAwait(false);
                    MaintainRuntime();
                }
            }
            retry = success ? 0 : Math.Min(retry + 1, 6);
            await _wake.WaitAsync(TimeSpan.FromSeconds(success ? 20 : 5 * (1 << (retry - 1))), token).ConfigureAwait(false);
        }
    }

    internal async Task<bool> EnsureRequiredPackagesAsync(CancellationToken token)
    {
        var repairOffice = !Available(OfficeComponent) &&
            AttachmentPreviewService.FindPrivateLibreOffice(_paths, requirePython: false) is not null;
        var success = !repairOffice || await TryInstallAsync(OfficeComponent, token).ConfigureAwait(false);
        if (!ProcessingSettings.Exists(_paths)) return success;
        var settings = ProcessingSettings.Load(_paths);
        if (success && settings.AttachmentMode == "local") success &= await TryInstallAsync(MarkItDown, token).ConfigureAwait(false);
        if (settings.OcrMode == "local") success &= await TryInstallAsync(Ocr, token).ConfigureAwait(false);
        return success;
    }

    private async Task<bool> TryInstallAsync(string component, CancellationToken token)
    {
        if (Available(component)) return true;
        _installing[component] = 0;
        SetStatus(component, "正在准备安装");

        try
        {
            var destination = _paths.OfficialComponentDirectory(component);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            // A second process using the same data root must wait for the next retry.
            using var installLock = new FileStream(destination + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            if (Available(component)) return true;

            EnsureSharedPython(token);
            if (component == MarkItDown && !await TryInstallAsync(OfficeComponent, token).ConfigureAwait(false))
                throw new InvalidOperationException("LibreOffice 安装失败，请查看 LibreOffice 的下载状态。");
            var staging = destination + ".staging";
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            try
            {
                switch (component)
                {
                    case OfficeComponent:
                        await InstallLibreOfficeAsync(_paths.SharedPythonPath, staging, token).ConfigureAwait(false);
                        break;
                    case Ocr:
                        await InstallOcrAsync(staging, token).ConfigureAwait(false);
                        break;
                    case MarkItDown:
                        await InstallMarkItDownAsync(staging, token).ConfigureAwait(false);
                        break;
                }

                token.ThrowIfCancellationRequested();
                PublishComponent(staging, destination);
                SetStatus(component, "本地组件已安装");
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            SetStatus(component, "安装失败，可重新下载。" + ex.Message[..Math.Min(ex.Message.Length, 240)]);
            return false;
        }
        finally { _installing.TryRemove(component, out _); }
    }

    private FileStream? TryLockRuntime()
    {
        try
        {
            var directory = Path.GetDirectoryName(_paths.OfficialComponentDirectory(PythonComponent))!;
            Directory.CreateDirectory(directory);
            return new FileStream(Path.Combine(directory, ".maintenance.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private void MaintainRuntime()
    {
        TryMaintenance(() => RecoverComponent(_paths.OfficialComponentDirectory(PythonComponent)));
        foreach (var component in Components)
            TryMaintenance(() => RecoverComponent(_paths.OfficialComponentDirectory(component)));
        if (!File.Exists(_paths.SharedPythonPath) && new[] { Ocr, MarkItDown }.Any(component =>
            File.Exists(Path.Combine(_paths.OfficialComponentDirectory(component), "python", "python313.dll"))))
            TryMaintenance(() => EnsureSharedPython(CancellationToken.None));
        if (File.Exists(_paths.SharedPythonPath))
        {
            TryMaintenance(() => MigrateComponentPython(Ocr));
            TryMaintenance(() => MigrateComponentPython(MarkItDown));
        }
        TryMaintenance(CleanInstalledArchives);
    }

    private static void TryMaintenance(Action action)
    {
        try { action(); }
        catch (IOException ex) { Trace.TraceWarning("Workmate runtime cleanup will retry: {0}", ex.Message); }
        catch (InvalidDataException ex) { Trace.TraceWarning("Workmate runtime cleanup will retry: {0}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Trace.TraceWarning("Workmate runtime cleanup will retry: {0}", ex.Message); }
    }

    private void MigrateComponentPython(string component)
    {
        var legacy = Path.Combine(_paths.OfficialComponentDirectory(component), "python");
        if (!Directory.Exists(legacy) || (File.GetAttributes(legacy) & FileAttributes.ReparsePoint) != 0) return;
        var sharedDirectory = Path.GetDirectoryName(_paths.SharedPythonPath)!;
        if (!Directory.EnumerateFiles(legacy, "python3??.dll").Any(library =>
            File.Exists(Path.Combine(sharedDirectory, Path.GetFileName(library))))) return;
        var packages = _paths.ComponentPackages(component);
        var oldPackages = Path.Combine(legacy, "Lib", "site-packages");
        if (Directory.Exists(oldPackages))
        {
            if (Directory.Exists(packages)) return;
            foreach (var library in Directory.EnumerateFiles(legacy, "msvcp140*.dll"))
            {
                var target = Path.Combine(oldPackages, Path.GetFileName(library));
                if (!File.Exists(target)) File.Copy(library, target);
            }
            Directory.Move(oldPackages, packages);
        }
        // Retry removal if a previous start already moved the packages.
        if (Directory.Exists(packages)) Directory.Delete(legacy, true);
    }

    private static void RecoverComponent(string destination)
    {
        var backup = destination + ".rollback";
        if (!Directory.Exists(backup)) return;
        if (Directory.Exists(destination)) Directory.Delete(backup, true);
        else Directory.Move(backup, destination);
    }

    private static void PublishComponent(string staging, string destination)
    {
        var backup = destination + ".rollback";
        RecoverComponent(destination);
        if (Directory.Exists(destination)) Directory.Move(destination, backup);
        try { Directory.Move(staging, destination); }
        catch
        {
            if (Directory.Exists(backup)) Directory.Move(backup, destination);
            throw;
        }
        TryMaintenance(() => RecoverComponent(destination));
    }

    private void CleanInstalledArchives()
    {
        var cache = Path.Combine(_paths.TempDirectory, "official-downloads");
        if (!Directory.Exists(cache)) return;
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { LegacyPythonArchive };
        if (Available(OfficeComponent)) installed.Add(DownloadName(LibreOffice));
        if (Available(Ocr))
            foreach (var (name, _) in Models) installed.Add(name + "_infer.tar");

        var distributions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in new[] { Ocr, MarkItDown })
        {
            if (!Available(component)) continue;
            installed.Add(DownloadName(Pip));
            var packages = _paths.ComponentPackages(component);
            if (!Directory.Exists(packages))
            {
                var python = component == Ocr ? _paths.OcrPythonPath : _paths.PrivatePythonPath;
                packages = Path.Combine(Path.GetDirectoryName(python)!, "Lib", "site-packages");
            }
            if (!Directory.Exists(packages)) continue;
            foreach (var directory in Directory.EnumerateDirectories(packages, "*.dist-info"))
                distributions.Add(Path.GetFileNameWithoutExtension(directory));
        }

        foreach (var path in Directory.EnumerateFiles(cache))
        {
            var name = Path.GetFileName(path);
            var archive = name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(name) : name;
            if (installed.Contains(archive) || IsInstalledWheel(archive, distributions))
                TryMaintenance(() => File.Delete(path));
        }
    }

    private static bool IsInstalledWheel(string name, HashSet<string> distributions)
    {
        if (!name.EndsWith(".whl", StringComparison.OrdinalIgnoreCase)) return false;
        var fields = name.Split('-', 3);
        return fields.Length == 3 && distributions.Contains(fields[0] + "-" + fields[1]);
    }

    private static string DownloadName(Download download) => Path.GetFileName(new Uri(download.Url).LocalPath);

    internal static string[] WithComponentPackages(string packages, IReadOnlyList<string> arguments)
    {
        const string bootstrap = """
            import os, runpy, site, sys
            packages = sys.argv[1]
            sys.path.insert(0, packages)
            site.addsitedir(packages)
            dll_directory = os.add_dll_directory(packages)
            sys.argv = sys.argv[2:]
            mode = sys.argv[0]
            if mode == '-m':
                sys.argv.pop(0)
                runpy.run_module(sys.argv[0], run_name='__main__', alter_sys=True)
            elif mode == '-c':
                code = sys.argv.pop(1)
                exec(compile(code, '<string>', 'exec'))
            else:
                sys.path.insert(0, os.path.dirname(os.path.abspath(mode)))
                runpy.run_path(mode, run_name='__main__')
            """;
        var entry = 0;
        while (entry < arguments.Count && arguments[entry] is "-B" or "-X")
            entry += arguments[entry] == "-X" ? 2 : 1;
        return [..arguments.Take(entry), "-c", bootstrap, packages, ..arguments.Skip(entry)];
    }

    private bool Available(string component) => component switch
    {
        OfficeComponent => AttachmentPreviewService.FindPrivateLibreOffice(_paths) is not null,
        Ocr => ProcessingSettings.LocalAvailable(_paths, true),
        MarkItDown => ProcessingSettings.LocalAvailable(_paths, false) && Available(OfficeComponent),
        _ => false
    };

    private void EnsureSharedPython(CancellationToken token)
    {
        if (File.Exists(_paths.SharedPythonPath)) return;
        var destination = _paths.OfficialComponentDirectory(PythonComponent);
        RecoverComponent(destination);
        if (File.Exists(_paths.SharedPythonPath)) return;
        token.ThrowIfCancellationRequested();
        using var source = typeof(RuntimePackageInstaller).Assembly.GetManifestResourceStream("Workmate.EmbeddedPython.zip")
            ?? throw new InvalidDataException("该安装包缺少内置 Python。请使用 Workmate 桌面安装包。");
        var staging = destination + ".staging";
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            var python = Path.Combine(staging, "python");
            Directory.CreateDirectory(python);
            using var archive = new ZipArchive(source);
            archive.ExtractToDirectory(python);
            var searchPath = Path.Combine(python, "python313._pth");
            // The embeddable distribution disables site initialization by default.
            var lines = File.ReadAllLines(searchPath).Where(line => line.Trim() != "#import site");
            File.WriteAllLines(searchPath, lines.Append("import site"));
            token.ThrowIfCancellationRequested();
            PublishComponent(staging, destination);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
    }

    private async Task InstallLibreOfficeAsync(string python, string staging, CancellationToken token)
    {
        var msi = await DownloadAsync(OfficeComponent, LibreOffice, token).ConfigureAwait(false);
        var office = Path.Combine(staging, "LibreOffice");
        var extractor = Path.Combine(AppContext.BaseDirectory, "Runtime", "install_libreoffice.py");
        SetStatus(OfficeComponent, "正在解包 LibreOffice");
        await RunAsync(python, ["-X", "utf8", extractor, msi, office], token).ConfigureAwait(false);
        var program = Path.Combine(office, "program");
        if (!AttachmentPreviewService.HasLibreOfficePython(program))
            throw new InvalidDataException("LibreOffice 安装包缺少自带的 Python 或 UNO 组件。");
        await RunAsync(Path.Combine(program, "soffice.com"),
            ["-env:UserInstallation=" + new Uri(Path.Combine(staging, "office-profile")).AbsoluteUri, "--headless", "--version"], token).ConfigureAwait(false);
        var profile = Path.Combine(staging, "office-profile");
        if (Directory.Exists(profile)) Directory.Delete(profile, true);
    }

    private async Task InstallMarkItDownAsync(string staging, CancellationToken token)
    {
        // ONNX Runtime is loaded by MarkItDown and may need the application-local C++ DLLs.
        var office = AttachmentPreviewService.FindPrivateLibreOffice(_paths)!;
        var packages = Directory.CreateDirectory(Path.Combine(staging, "site-packages")).FullName;
        foreach (var library in Directory.EnumerateFiles(Path.GetDirectoryName(office)!, "msvcp140*.dll"))
            File.Copy(library, Path.Combine(packages, Path.GetFileName(library)));
        await InstallWheelsAsync(MarkItDown, staging,
            ["markitdown[docx,xls,xlsx,pdf,pptx,outlook]==0.1.7"], token).ConfigureAwait(false);
        await RunAsync(_paths.SharedPythonPath, WithComponentPackages(packages, ["-X", "utf8", "-m", "markitdown", "--help"]),
            token).ConfigureAwait(false);
    }

    private async Task InstallOcrAsync(string staging, CancellationToken token)
    {
        await InstallWheelsAsync(Ocr, staging,
            ["paddlepaddle==3.3.1", "paddleocr==3.7.0", "pypdfium2==5.6.0", "Pillow==12.1.1"], token).ConfigureAwait(false);
        await RunAsync(_paths.SharedPythonPath, WithComponentPackages(Path.Combine(staging, "site-packages"), ["-B", "-c",
            "import os; os.environ['PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK']='True'; import paddle,paddleocr,pypdfium2,PIL"]),
            token).ConfigureAwait(false);

        var models = Path.Combine(staging, "models", "official_models");
        Directory.CreateDirectory(models);
        foreach (var (name, sha256) in Models)
        {
            var archive = await DownloadAsync(Ocr, new(ModelSource + name + "_infer.tar", sha256), token).ConfigureAwait(false);
            var extracted = Path.Combine(staging, name);
            Directory.CreateDirectory(extracted);
            await TarFile.ExtractToDirectoryAsync(archive, extracted, false, token).ConfigureAwait(false);
            var weights = Directory.EnumerateFiles(extracted, "inference.pdiparams", SearchOption.AllDirectories).Single();
            var source = Path.GetDirectoryName(weights)!;
            var target = Path.Combine(models, name);
            Directory.Move(source, target);
            if (Directory.Exists(extracted)) Directory.Delete(extracted, true);
        }
        if (!HasOfficialModels(Path.Combine(staging, "models")))
            throw new InvalidDataException("OCR 模型文件不完整");
    }

    private async Task InstallWheelsAsync(string component, string staging, string[] requirements, CancellationToken token)
    {
        SetStatus(component, "正在测试 Python 软件源");
        var indexes = await RankSourcesAsync(PackageIndexes, index => index.IndexUrl + "pip/", token).ConfigureAwait(false);
        var pip = await DownloadAsync(component, WithWheelSources(Pip, indexes), token).ConfigureAwait(false);
        var python = _paths.SharedPythonPath;
        var target = Path.Combine(staging, "site-packages");
        var report = Path.Combine(staging, "wheel-plan.json");
        var manifest = Path.Combine(staging, "wheel-files.txt");
        string[] install =
        [
            "-B", "-X", "utf8", "-c", "import runpy,sys; sys.path.insert(0,sys.argv.pop(1)); runpy.run_module('pip',run_name='__main__')",
            pip, "--isolated", "--disable-pip-version-check", "--no-input", "--no-cache-dir", "install", "--only-binary=:all:"
        ];
        var localWheels = await PrepareWheelsAsync(component, python, install, requirements, report, indexes, token)
            .ConfigureAwait(false);
        await File.WriteAllLinesAsync(manifest, localWheels, token).ConfigureAwait(false);
        SetStatus(component, "正在安装已下载的 Python 依赖包");
        await RunAsync(python, [..install, "--no-index", "--no-deps", "--require-hashes",
            "--target", target, "-r", manifest], token).ConfigureAwait(false);
        File.Delete(report);
        File.Delete(manifest);
    }

    private async Task<List<string>> PrepareWheelsAsync(string component, string python, string[] install,
        string[] requirements, string report, PackageIndex[] indexes, CancellationToken token)
    {
        Exception? lastFailure = null;
        foreach (var index in indexes)
        {
            token.ThrowIfCancellationRequested();
            File.Delete(report);
            var host = new Uri(index.IndexUrl).Host;
            SetStatus(component, "正在从 " + host + " 获取依赖列表");
            try
            {
                await RunAsync(python, [..install, "--dry-run", "--ignore-installed", "--report", report,
                    "--timeout", "10", "--retries", "0", "--index-url", index.IndexUrl, ..requirements],
                    token, TimeSpan.FromMinutes(3)).ConfigureAwait(false);
                using var plan = JsonDocument.Parse(await File.ReadAllTextAsync(report, token).ConfigureAwait(false));
                var wheels = plan.RootElement.GetProperty("install").EnumerateArray().Select(entry =>
                {
                    var source = entry.GetProperty("download_info");
                    return ReadWheel(source.GetProperty("url").GetString(),
                        source.GetProperty("archive_info").GetProperty("hashes").GetProperty("sha256").GetString(), indexes);
                }).ToArray();
                if (wheels.Length == 0) throw new InvalidDataException("软件源返回了空的依赖列表。");

                var localWheels = new List<string>(wheels.Length);
                for (var i = 0; i < wheels.Length; i++)
                {
                    var wheel = await DownloadAsync(component, wheels[i], token, i + 1, wheels.Length).ConfigureAwait(false);
                    localWheels.Add(new Uri(wheel).AbsoluteUri + " --hash=sha256:" + wheels[i].Sha256);
                }
                return localWheels;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                (IsSourceFailure(ex) || ex is InvalidOperationException or JsonException or KeyNotFoundException))
            {
                lastFailure = ex;
            }
        }
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Python 软件源均未完成下载。" + lastFailure?.Message, lastFailure);
    }

    internal static Download ReadWheel(string? address, string? hash, PackageIndex[] indexes)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            !url.IsDefaultPort || url.UserInfo.Length != 0 ||
            !PackageIndexes.Any(index => MatchesPackageHost(index, url.Host)) ||
            !url.AbsolutePath.EndsWith(".whl", StringComparison.Ordinal) ||
            Path.GetFileName(url.LocalPath).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("PyPI 返回了无效的安装包地址或校验值。");
        return WithWheelSources(new Download(url.AbsoluteUri, hash), indexes);
    }

    private static Download WithWheelSources(Download file, PackageIndex[] indexes)
    {
        var url = new Uri(file.Url);
        var path = url.AbsolutePath;
        const string prefix = "/packages/";
        var start = path.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0) return file;
        var relativePath = path[(start + prefix.Length)..];
        var sources = indexes.Select(index => MatchesPackageHost(index, url.Host)
            ? file.Url : index.PackageUrl + relativePath).Append(file.Url).Distinct().ToArray();
        return file with { Url = sources[0], AlternateUrls = sources[1..] };
    }

    private static bool MatchesPackageHost(PackageIndex index, string host)
    {
        var packageHost = new Uri(index.PackageUrl).Host;
        return host == packageHost || (packageHost == "mirrors.tencent.com" && host == "mirrors.cloud.tencent.com");
    }

    private async Task<T[]> RankSourcesAsync<T>(T[] candidates, Func<T, string> probeUrl, CancellationToken token)
    {
        var measurements = await Task.WhenAll(candidates.Select(async source =>
            (Source: source, Speed: await ProbeAsync(probeUrl(source), token).ConfigureAwait(false)))).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return measurements.OrderByDescending(result => result.Speed).Select(result => result.Source).ToArray();
    }

    private async Task<double> ProbeAsync(string url, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var sample = new byte[64 * 1024];
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, sample.Length - 1);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var count = await stream.ReadAtLeastAsync(sample.AsMemory(), sample.Length, false, timeout.Token).ConfigureAwait(false);
            return count / Math.Max(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && IsSourceFailure(ex)) { return 0; }
    }

    private static bool IsSourceFailure(Exception ex)
        => ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or TimeoutException;

    internal async Task<string> DownloadAsync(string component, Download file, CancellationToken token,
        int packageNumber = 1, int packageCount = 1)
    {
        var cache = Path.Combine(_paths.TempDirectory, "official-downloads");
        Directory.CreateDirectory(cache);
        var name = Path.GetFileName(new Uri(file.Url).LocalPath);
        var target = Path.Combine(cache, name);
        if (File.Exists(target) && await HasExpectedHashAsync(target, file.Sha256, token).ConfigureAwait(false)) return target;

        // The content is shared by both components. Only one writer may replace it.
        using var fileLock = new FileStream(target + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (File.Exists(target) && await HasExpectedHashAsync(target, file.Sha256, token).ConfigureAwait(false)) return target;
        var partial = target + ".part";
        string[] sources = [file.Url, ..(file.AlternateUrls ?? [])];
        if (file.ProbeSources && sources.Length > 1)
        {
            SetStatus(component, "正在测试下载源");
            sources = await RankSourcesAsync(sources, url => url, token).ConfigureAwait(false);
        }
        for (var i = 0; i < sources.Length; i++)
        {
            try
            {
                await DownloadFromSourceAsync(component, file, sources[i], partial, name, packageNumber, packageCount, token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (i + 1 < sources.Length && !token.IsCancellationRequested && IsSourceFailure(ex))
            {
                SetStatus(component, "当前下载源失败，正在切换");
                continue;
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, target, true);
            return target;
        }
        throw new InvalidOperationException("没有可用的下载源。");
    }

    private async Task DownloadFromSourceAsync(string component, Download file, string url, string partial, string name,
        int packageNumber, int packageCount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var existing = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        var progress = new PackageProgress(name, existing, null, false, packageNumber, packageCount);
        SetStatus(component, "正在连接 " + new Uri(url).Host);
        _downloads[component] = progress;
        try
        {
            var idleTimeout = TimeSpan.FromSeconds(file.AlternateUrls is { Length: > 0 } ? 20 : 120);
            await TransferAsync(component, url, partial, progress, idleTimeout, token).ConfigureAwait(false);
            SetStatus(component, "正在校验 " + name);
            _downloads.TryRemove(component, out _);
            if (!await HasExpectedHashAsync(partial, file.Sha256, token).ConfigureAwait(false))
            {
                File.Delete(partial);
                throw new InvalidDataException("下载文件校验失败：" + name);
            }
        }
        finally { _downloads.TryRemove(component, out _); }
    }

    private async Task TransferAsync(string component, string url, string partial, PackageProgress progress,
        TimeSpan idleTimeout, CancellationToken token)
    {
        var existing = progress.DownloadedBytes;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(idleTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
        {
            if (response.Content.Headers.ContentRange?.Length is long length && length != existing)
            {
                response.Dispose();
                await TransferAsync(component, url, partial, progress with { DownloadedBytes = 0 }, idleTimeout, token).ConfigureAwait(false);
            }
            return;
        }

        response.EnsureSuccessStatusCode();
        var append = response.StatusCode == HttpStatusCode.PartialContent;
        var range = response.Content.Headers.ContentRange;
        if (append && (existing == 0 || range is not { Unit: "bytes", From: not null, To: not null, Length: not null } ||
            range.From != existing || range.To < existing || range.To >= range.Length ||
            (response.Content.Headers.ContentLength is long bodyLength && bodyLength != range.To - existing + 1)))
            throw new InvalidDataException("下载服务器返回了无效的数据范围。");
        if (response.StatusCode != HttpStatusCode.OK && !append)
            throw new InvalidDataException("下载服务器没有返回文件内容。");

        var downloaded = append ? existing : 0;
        var total = append ? range!.Length : response.Content.Headers.ContentLength;
        var expectedEnd = append ? range!.To + 1 : total;
        progress = progress with { DownloadedBytes = downloaded, TotalBytes = total, Resumed = append };
        _downloads[component] = progress;
        SetStatus(component, (append ? "正在续传 · " : "正在下载 · ") + new Uri(url).Host);
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using var destination = new FileStream(partial, append ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 128 * 1024, true);
        var buffer = new byte[128 * 1024];
        var lastUpdate = Stopwatch.GetTimestamp();
        while (true)
        {
            timeout.CancelAfter(idleTimeout);
            var count = await source.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
            if (count == 0) break;
            if (expectedEnd is long end && downloaded + count > end)
                throw new InvalidDataException("下载服务器返回的数据超过了声明的文件范围。");
            await destination.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
            downloaded += count;
            if (Stopwatch.GetElapsedTime(lastUpdate) >= TimeSpan.FromMilliseconds(250))
            {
                _downloads[component] = progress with { DownloadedBytes = downloaded };
                lastUpdate = Stopwatch.GetTimestamp();
            }
        }
        if (total is long size && downloaded != size)
            throw new EndOfStreamException("下载已中断，重试时可从已下载的位置继续。");
    }

    private static async Task<bool> HasExpectedHashAsync(string path, string expected, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), expected, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task RunAsync(string executable, string[] arguments, CancellationToken token, TimeSpan? limit = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["PIP_CONFIG_FILE"] = "NUL";
        using var process = WorkmateWorkerProcess.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(limit ?? TimeSpan.FromMinutes(20));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new TimeoutException(Path.GetFileName(executable) + " 安装超时");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(executable)} ({process.ExitCode}) {(await error.ConfigureAwait(false)).Trim()}");
        await output.ConfigureAwait(false);
    }

    private static string Key(LocalPaths paths, string component) => Path.GetFullPath(paths.Root) + "|" + component;
    private void SetStatus(string component, string value) => Status[Key(_paths, component)] = value;

    internal sealed record PackageIndex(string IndexUrl, string PackageUrl);
    internal sealed record Download(string Url, string Sha256, string[]? AlternateUrls = null, bool ProbeSources = false);
    private sealed record PackageProgress(string FileName, long DownloadedBytes, long? TotalBytes, bool Resumed,
        int PackageNumber, int PackageCount);
}
