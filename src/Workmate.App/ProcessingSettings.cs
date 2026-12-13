using System.Text.Json;

namespace Workmate;

internal sealed record ProcessingSettings(string AttachmentMode = "local", string OcrMode = "local", string? LocalSpeed = null,
    string OcrLanguage = "ch", int OcrTimeoutSeconds = 180)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string ResolvedLocalSpeed => LocalSpeed is "idle" or "half" or "full"
        ? LocalSpeed : FullSpeedOptions.Current.Enabled ? "full" : "idle";
    private static string PathFor(LocalPaths paths) => Path.Combine(paths.Root, "processing-settings.json");
    public static bool Exists(LocalPaths paths) => File.Exists(PathFor(paths));
    public static ProcessingSettings Load(LocalPaths paths)
    {
        if (!File.Exists(PathFor(paths))) return new();
        try
        {
            var saved = JsonSerializer.Deserialize<ProcessingSettings>(File.ReadAllText(PathFor(paths)));
            return saved?.LocalModes() ?? new("disabled", "disabled");
        }
        catch { return new("disabled", "disabled"); }
    }
    private ProcessingSettings LocalModes() => this with
    {
        AttachmentMode = AttachmentMode is "online" or "local" ? "local" : "disabled",
        OcrMode = OcrMode is "online" or "local" ? "local" : "disabled"
    };
    public void Save(LocalPaths paths)
    {
        Directory.CreateDirectory(paths.Root);
        var file = PathFor(paths);
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(LocalModes()));
            File.Move(temporary, file, true);
        }
        finally { File.Delete(temporary); }
    }
    public static bool LocalAvailable(LocalPaths paths, bool ocr)
    {
        var component = ocr ? RuntimePackageInstaller.Ocr : RuntimePackageInstaller.MarkItDown;
        var official = paths.OfficialComponentDirectory(component);
        var officialPython = Path.Combine(official, "python");
        var module = ocr ? "paddleocr" : "markitdown";
        if (File.Exists(paths.SharedPythonPath) && Directory.Exists(paths.ComponentPackages(component)))
            return Directory.Exists(Path.Combine(paths.ComponentPackages(component), module)) &&
                (!ocr || RuntimePackageInstaller.HasOfficialModels(paths.OfficialOcrModels));
        if (File.Exists(Path.Combine(officialPython, "python.exe")))
            return Directory.Exists(Path.Combine(officialPython, "Lib", "site-packages", module)) &&
                (!ocr || RuntimePackageInstaller.HasOfficialModels(paths.OfficialOcrModels));

        var packages = Path.Combine(paths.Root, "Runtime", ".packages");
        if (File.Exists(Path.Combine(packages, "python-base.installing")) ||
            File.Exists(Path.Combine(packages, (ocr ? "ocr" : "markitdown-libreoffice") + ".installing"))) return false;
        return File.Exists(ocr ? paths.OcrPythonPath : paths.PrivatePythonPath) &&
            Directory.Exists(Path.Combine(paths.Root, "Runtime", "python", "Lib", "site-packages", module)) &&
            (!ocr || Directory.Exists(paths.OcrModelDirectory));
    }
    public static string EnglishOcrModel(LocalPaths paths) =>
        Path.Combine(paths.OcrModelDirectory, "official_models", "en_PP-OCRv5_mobile_rec");

    public static bool HasEnglishOcrModel(LocalPaths paths) =>
        File.Exists(Path.Combine(EnglishOcrModel(paths), "inference.pdiparams"));
    public static string Describe(string mode, LocalPaths paths, bool ocr) => mode switch
    {
        "local" when !LocalAvailable(paths, ocr) => RuntimePackageInstaller.GetStatus(paths, ocr),
        "local" => LocalProcessingPolicy.Describe(Load(paths).ResolvedLocalSpeed),
        _ => "未启用"
    };
}
