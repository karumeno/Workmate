using Xunit;

namespace Workmate;

public sealed class ProcessingSettingsTests
{
    [Fact]
    public void LegacyOnlineSettingsUseLocalAndKeepDisabledMode()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new LocalPaths(root);
            Assert.Equal("local", ProcessingSettings.Load(paths).AttachmentMode);
            Assert.Equal("local", ProcessingSettings.Load(paths).OcrMode);
            var file = Path.Combine(root, "processing-settings.json");
            File.WriteAllText(file, """{"AttachmentMode":"disabled","OcrMode":"online","LocalSpeed":"half","OcrTimeoutSeconds":90}""");
            var settings = ProcessingSettings.Load(paths);
            Assert.Equal("disabled", settings.AttachmentMode);
            Assert.Equal("local", settings.OcrMode);
            Assert.Equal("half", settings.ResolvedLocalSpeed);
            Assert.Equal(90, settings.OcrTimeoutSeconds);
            File.WriteAllText(file, """{"AttachmentMode":"online","OcrMode":"disabled"}""");
            settings = ProcessingSettings.Load(paths);
            Assert.Equal("local", settings.AttachmentMode);
            Assert.Equal("disabled", settings.OcrMode);
        }
        finally { Directory.Delete(root, true); }
    }
}
