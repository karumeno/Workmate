using System.IO.Compression;

namespace Workmate;

internal static class AttachmentFileValidation
{
    private static readonly HashSet<string> OpenXmlExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".docm", ".dotx", ".dotm",
        ".xlsx", ".xlsm", ".xltx", ".xltm",
        ".pptx", ".pptm", ".ppsx", ".ppsm", ".potx", ".potm"
    };

    private static readonly HashSet<string> OpenDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".odt", ".ods", ".odp"
    };

    public static bool IsCorruptOrEmpty(string path, string? fileName)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length == 0) return true;

        var extension = Path.GetExtension(fileName ?? path);
        if (!OpenXmlExtensions.Contains(extension) && !OpenDocumentExtensions.Contains(extension)) return false;
        if (HasOleCompoundFileHeader(path)) return false;
        // Only reject archives that claim to be ZIP/Office containers but are structurally
        // broken. A mismatched extension is left to the processing service, which reports
        // FILE_MAGIC_MISMATCH and is handled by the same permanent-invalid cleanup path.
        if (!HasZipHeader(path)) return false;

        try
        {
            using var archive = ZipFile.OpenRead(path);
            if (archive.Entries.Count == 0) return true;

            if (OpenXmlExtensions.Contains(extension))
                return archive.GetEntry("[Content_Types].xml") is null || !HasOpenXmlMainPart(archive, extension);

            return archive.GetEntry("mimetype") is null || archive.GetEntry("content.xml") is null;
        }
        catch (InvalidDataException)
        {
            return true;
        }
        catch (IOException)
        {
            return true;
        }
    }

    public static bool IsPermanentInvalidFileError(string? code) => code is
        "FILE_MAGIC_MISMATCH" or "FILE_CORRUPTED" or "FILE_TOO_SMALL" or "FILE_DANGEROUS_CONTENT";

    private static bool HasOpenXmlMainPart(ZipArchive archive, string extension)
    {
        if (extension.StartsWith(".doc", StringComparison.OrdinalIgnoreCase) || extension.StartsWith(".dot", StringComparison.OrdinalIgnoreCase))
            return archive.GetEntry("word/document.xml") is not null;
        if (extension.StartsWith(".xls", StringComparison.OrdinalIgnoreCase) || extension.StartsWith(".xlt", StringComparison.OrdinalIgnoreCase))
            return archive.GetEntry("xl/workbook.xml") is not null;
        return archive.GetEntry("ppt/presentation.xml") is not null;
    }

    private static bool HasOleCompoundFileHeader(string path)
    {
        Span<byte> header = stackalloc byte[8];
        using var stream = File.OpenRead(path);
        return stream.Read(header) == header.Length &&
               header.SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 });
    }

    private static bool HasZipHeader(string path)
    {
        Span<byte> header = stackalloc byte[4];
        using var stream = File.OpenRead(path);
        return stream.Read(header) == header.Length && header[0] == 0x50 && header[1] == 0x4B &&
               ((header[2] == 0x03 && header[3] == 0x04) ||
                (header[2] == 0x05 && header[3] == 0x06) ||
                (header[2] == 0x07 && header[3] == 0x08));
    }
}
