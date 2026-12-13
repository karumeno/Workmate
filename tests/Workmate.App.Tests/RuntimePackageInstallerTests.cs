using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Workmate;

public sealed class RuntimePackageInstallerTests
{
    [Fact]
    public async Task PythonIsNotAStandaloneDownload()
    {
        var paths = CreatePaths();
        try
        {
            new ProcessingSettings("disabled", "disabled").Save(paths);
            var handler = new DownloadHandler();
            await using var installer = new RuntimePackageInstaller(paths, handler);
            Assert.Throws<ArgumentException>(() => installer.RequestInstall("unknown"));
            Assert.Throws<ArgumentException>(() => installer.RequestInstall(RuntimePackageInstaller.PythonComponent));
            var packages = JsonSerializer.SerializeToElement(installer.ReadPackages());
            Assert.DoesNotContain(packages.EnumerateArray(), package =>
                package.GetProperty("id").GetString() == RuntimePackageInstaller.PythonComponent);
            Assert.True(await installer.EnsureRequiredPackagesAsync(default));
            Assert.Empty(handler.Requests);
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public async Task SkipsDownloadsUntilAPackageIsSelected()
    {
        var paths = CreatePaths();
        try
        {
            var handler = new DownloadHandler();
            await using var installer = new RuntimePackageInstaller(paths, handler);
            Assert.True(await installer.EnsureRequiredPackagesAsync(default));

            new ProcessingSettings("disabled", "disabled").Save(paths);
            Assert.True(await installer.EnsureRequiredPackagesAsync(default));
            Assert.Empty(handler.Requests);
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public async Task ExistingPortablePythonCanRunNewlyInstalledComponentPackages()
    {
        var paths = CreatePaths();
        try
        {
            var portable = Path.Combine(paths.Root, "Runtime", "python", "python.exe");
            SaveFile(portable);
            string[] arguments = ["-m", "markitdown", "--help"];
            Assert.Equal(arguments, paths.PythonComponentArguments(RuntimePackageInstaller.MarkItDown, portable, arguments));

            var packages = paths.ComponentPackages(RuntimePackageInstaller.MarkItDown);
            SaveFile(Path.Combine(packages, "markitdown", "__init__.py"));
            Assert.Equal(portable, paths.SharedPythonPath);
            Assert.Equal(portable, paths.PrivatePythonPath);
            Assert.True(ProcessingSettings.LocalAvailable(paths, ocr: false));
            Assert.Contains(packages, paths.PythonComponentArguments(RuntimePackageInstaller.MarkItDown, portable, arguments));
            await using var installer = new RuntimePackageInstaller(paths);
            new ProcessingSettings("disabled", "disabled").Save(paths);
            installer.Start();
            await installer.StopAsync();
            Assert.False(Directory.Exists(paths.OfficialComponentDirectory(RuntimePackageInstaller.PythonComponent)));
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public async Task ReusesExistingComponentsWithoutDownloading()
    {
        var paths = CreatePaths();
        try
        {
            new ProcessingSettings("local", "local").Save(paths);
            SaveFile(Path.Combine(paths.Root, "Runtime", "python", "python.exe"));
            SaveFile(Path.Combine(paths.Root, "Runtime", "python", "Lib", "site-packages", "markitdown", "__init__.py"));
            SaveFile(Path.Combine(paths.Root, "Runtime", "python", "Lib", "site-packages", "paddleocr", "__init__.py"));
            SaveCompleteOffice(Path.Combine(paths.Root, "Runtime", "LibreOffice", "program"));
            Directory.CreateDirectory(paths.OcrModelDirectory);
            var handler = new DownloadHandler();
            await using var installer = new RuntimePackageInstaller(paths, handler);

            Assert.True(await installer.EnsureRequiredPackagesAsync(default));
            Assert.Empty(handler.Requests);
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedTransferReportsSizeAndContinuesAfterRestart(bool serverSupportsRanges)
    {
        var paths = CreatePaths();
        try
        {
            byte[] archive = [1, 2, 3, 4];
            var package = new RuntimePackageInstaller.Download("https://example.test/sample.whl",
                Convert.ToHexString(SHA256.HashData(archive)));
            var interrupted = new ResponseHandler(request =>
            {
                Assert.Null(request.Headers.Range);
                var content = new ByteArrayContent(archive[..2]);
                content.Headers.ContentLength = archive.Length;
                return new(HttpStatusCode.OK) { Content = content };
            });
            var component = RuntimePackageInstaller.Ocr;
            await using (var installer = new RuntimePackageInstaller(paths, interrupted))
                await Assert.ThrowsAsync<EndOfStreamException>(() => installer.DownloadAsync(component, package, default));

            var stream = new GatedStream(serverSupportsRanges ? archive[2..] : archive);
            var resumed = new ResponseHandler(request =>
            {
                Assert.Equal(2, request.Headers.Range?.Ranges.Single().From);
                var content = new StreamContent(stream);
                content.Headers.ContentLength = stream.Length;
                if (serverSupportsRanges)
                    content.Headers.ContentRange = new ContentRangeHeaderValue(2, 3, archive.Length);
                return new(serverSupportsRanges ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = content };
            });
            await using var retry = new RuntimePackageInstaller(paths, resumed);
            var download = retry.DownloadAsync(component, package, default);
            try
            {
                await stream.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var state = JsonSerializer.SerializeToElement(retry.ReadPackages(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                var progress = state.EnumerateArray().First().GetProperty("download");
                Assert.Equal("sample.whl", progress.GetProperty("fileName").GetString());
                Assert.Equal(archive.Length, progress.GetProperty("totalBytes").GetInt64());
                Assert.Equal(serverSupportsRanges ? 2 : 0, progress.GetProperty("downloadedBytes").GetInt64());
                Assert.Equal(serverSupportsRanges, progress.GetProperty("resumed").GetBoolean());
            }
            finally { stream.Continue.TrySetResult(); }

            var path = await download;
            Assert.Equal(archive, await File.ReadAllBytesAsync(path));
            Assert.False(File.Exists(path + ".part"));
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public async Task FastestMirrorIsTriedFirstAndFallbackResumesWithTheSameHash()
    {
        var paths = CreatePaths();
        try
        {
            byte[] data = [1, 2, 3, 4];
            var hash = Convert.ToHexString(SHA256.HashData(data));
            var package = new RuntimePackageInstaller.Download("https://slow.test/sample.msi", hash,
                ["https://fast.test/sample.msi"], ProbeSources: true);
            var transfers = new List<string>();
            var handler = new ResponseHandler(request =>
            {
                var host = request.RequestUri!.Host;
                var range = request.Headers.Range?.Ranges.Single();
                if (range?.To == 65535)
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[host == "fast.test" ? 65536 : 1]) };

                transfers.Add(host);
                if (host == "fast.test")
                {
                    Assert.Null(range);
                    var shortBody = new ByteArrayContent(data[..2]);
                    shortBody.Headers.ContentLength = data.Length;
                    return new(HttpStatusCode.OK) { Content = shortBody };
                }
                Assert.Equal(2, range?.From);
                var remaining = new ByteArrayContent(data[2..]);
                remaining.Headers.ContentRange = new ContentRangeHeaderValue(2, 3, data.Length);
                return new(HttpStatusCode.PartialContent) { Content = remaining };
            });
            await using var installer = new RuntimePackageInstaller(paths, handler);
            var path = await installer.DownloadAsync(RuntimePackageInstaller.OfficeComponent, package, default);
            Assert.Equal(new[] { "fast.test", "slow.test" }, transfers);
            Assert.Equal(data, await File.ReadAllBytesAsync(path));
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public void WheelSourcesPreserveTheHashAndRequireTrustedHttps()
    {
        const string relative = "44/3c/package/sample-1.0-py3-none-any.whl";
        var hash = new string('a', 64);
        RuntimePackageInstaller.PackageIndex[] indexes =
        [
            new("https://mirrors.aliyun.com/pypi/simple/", "https://mirrors.aliyun.com/pypi/packages/"),
            new("https://pypi.org/simple/", "https://files.pythonhosted.org/packages/")
        ];
        var official = indexes[1].PackageUrl + relative;
        var file = RuntimePackageInstaller.ReadWheel(official, hash, indexes);
        Assert.Equal(indexes[0].PackageUrl + relative, file.Url);
        Assert.Equal(official, Assert.Single(file.AlternateUrls!));
        Assert.Equal(hash, file.Sha256);
        Assert.Throws<InvalidDataException>(() => RuntimePackageInstaller.ReadWheel(
            "http://mirrors.aliyun.com/pypi/packages/" + relative, hash, indexes));
        Assert.Throws<InvalidDataException>(() => RuntimePackageInstaller.ReadWheel(
            "https://untrusted.test/packages/" + relative, hash, indexes));
        Assert.Throws<InvalidDataException>(() => RuntimePackageInstaller.ReadWheel(official, "bad", indexes));
    }

    private static LocalPaths CreatePaths()
        => new(Directory.CreateTempSubdirectory("workmate-packages-").FullName);

    [Fact]
    public async Task StartupMigratesInstalledComponentsAndRemovesOnlyInstalledArchives()
    {
        var paths = CreatePaths();
        try
        {
            new ProcessingSettings("disabled", "disabled").Save(paths);
            SaveFile(paths.SharedPythonPath);
            SaveFile(Path.Combine(Path.GetDirectoryName(paths.SharedPythonPath)!, "python313.dll"));
            var ocr = paths.OfficialComponentDirectory(RuntimePackageInstaller.Ocr);
            var mark = paths.OfficialComponentDirectory(RuntimePackageInstaller.MarkItDown);
            SaveFile(Path.Combine(ocr, "python", "python.exe"));
            SaveFile(Path.Combine(ocr, "python", "python313.dll"));
            SaveFile(Path.Combine(ocr, "python", "Lib", "site-packages", "paddleocr", "__init__.py"));
            SaveFile(Path.Combine(ocr, "python", "Lib", "site-packages", "paddleocr-3.7.0.dist-info", "METADATA"));
            SaveFile(Path.Combine(mark, "python", "python.exe"));
            SaveFile(Path.Combine(mark, "python", "python313.dll"));
            SaveFile(Path.Combine(mark, "python", "msvcp140.dll"));
            SaveFile(Path.Combine(mark, "python", "Lib", "site-packages", "markitdown", "__init__.py"));
            foreach (var model in new[] { "PP-OCRv5_server_det", "PP-OCRv5_server_rec", "en_PP-OCRv5_mobile_rec" })
                foreach (var name in new[] { "inference.pdiparams", "inference.json", "inference.yml" })
                    SaveFile(Path.Combine(paths.OfficialOcrModels, "official_models", model, name));
            var office = Path.Combine(paths.OfficialComponentDirectory(RuntimePackageInstaller.OfficeComponent), "LibreOffice", "program");
            SaveCompleteOffice(office);
            SaveFile(Path.Combine(office, "python-core-3.13.18", "bin", "python.exe"));
            var cache = Path.Combine(paths.TempDirectory, "official-downloads");
            string[] completed =
            [
                "python-3.13.13-embed-amd64.zip", "python-3.13.13-embed-amd64.zip.part", "LibreOffice_26.8.3_Win_x86-64.msi",
                "pip-25.3-py3-none-any.whl", "paddleocr-3.7.0-py3-none-any.whl",
                "paddleocr-3.7.0-py3-none-any.whl.lock", "PP-OCRv5_server_det_infer.tar"
            ];
            foreach (var name in completed) SaveFile(Path.Combine(cache, name));
            var pending = Path.Combine(cache, "paddleocr-3.8.0-py3-none-any.whl.part");
            SaveFile(pending);

            var handler = new DownloadHandler();
            await using var installer = new RuntimePackageInstaller(paths, handler);
            installer.Start();
            await installer.StopAsync();

            Assert.Equal(paths.SharedPythonPath, paths.PrivatePythonPath);
            Assert.Equal(paths.SharedPythonPath, paths.OcrPythonPath);
            Assert.True(ProcessingSettings.LocalAvailable(paths, ocr: true));
            Assert.True(ProcessingSettings.LocalAvailable(paths, ocr: false));
            Assert.False(Directory.Exists(Path.Combine(ocr, "python")));
            Assert.False(Directory.Exists(Path.Combine(mark, "python")));
            Assert.True(File.Exists(Path.Combine(paths.ComponentPackages(RuntimePackageInstaller.MarkItDown), "msvcp140.dll")));
            Assert.True(File.Exists(Path.Combine(office, "python-core-3.13.18", "bin", "python.exe")));
            Assert.True(File.Exists(Path.Combine(office, "services", "pyuno.rdb")));
            Assert.True(File.Exists(Path.Combine(office, "soffice.com")));
            Assert.All(completed, name => Assert.False(File.Exists(Path.Combine(cache, name))));
            Assert.True(File.Exists(pending));
            Assert.Empty(handler.Requests);
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public async Task IncompleteOfficeIsRepairedEvenWhenOptionalProcessingIsDisabled()
    {
        var paths = CreatePaths();
        try
        {
            new ProcessingSettings("disabled", "disabled").Save(paths);
            SaveFile(paths.SharedPythonPath);
            var office = Path.Combine(paths.OfficialComponentDirectory(RuntimePackageInstaller.OfficeComponent),
                "LibreOffice", "program", "soffice.com");
            SaveFile(office);
            var attemptedDownloads = new List<Uri>();
            var handler = new ResponseHandler(request =>
            {
                if (request.Headers.Range is null) attemptedDownloads.Add(request.RequestUri!);
                return new(HttpStatusCode.NotFound);
            });
            await using var installer = new RuntimePackageInstaller(paths, handler);

            Assert.Null(AttachmentPreviewService.FindPrivateLibreOffice(paths));
            Assert.Equal(office, AttachmentPreviewService.FindPrivateLibreOffice(paths, requirePython: false));
            Assert.False(await installer.EnsureRequiredPackagesAsync(default));
            Assert.Equal(4, attemptedDownloads.Count);
            Assert.All(attemptedDownloads, uri => Assert.EndsWith("LibreOffice_26.8.3_Win_x86-64.msi", uri.AbsolutePath));
            Assert.True(File.Exists(office));
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    private static void SaveCompleteOffice(string program)
    {
        foreach (var file in new[] { "soffice.com", "python.exe", "pythonloaderlo.dll", "pyuno.pyd",
                     Path.Combine("services", "pyuno.rdb"), Path.Combine("services", "scriptproviderforpython.rdb") })
            SaveFile(Path.Combine(program, file));
    }

    private static void SaveFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    private sealed class DownloadHandler : HttpMessageHandler
    {
        public List<(string Url, long? Offset)> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var offset = request.Headers.Range?.Ranges.Single().From;
            Requests.Add((request.RequestUri!.AbsoluteUri, offset));
            var response = new HttpResponseMessage(offset is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent([3])
            };
            if (offset is long from)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from, from + 1);
            return Task.FromResult(response);
        }
    }

    private sealed class ResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response(request));
    }

    private sealed class GatedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            await Continue.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
