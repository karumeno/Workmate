using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MimeKit;

namespace Workmate;

internal sealed record FoxmailAccount(string Name, string Directory, string MailsDirectory);

internal sealed record FoxmailImportProgress(
    string Stage,
    int Processed,
    int Total,
    int Imported,
    int Merged,
    int Failed,
    string Detail)
{
    public int Percent => Total <= 0 ? 0 : Math.Clamp((int)Math.Round(Processed * 100.0 / Total), 0, 100);
}

internal sealed record FoxmailImportResult(
    int Total,
    int Imported,
    int Merged,
    int Failed,
    int Unclassified,
    bool Cancelled,
    IReadOnlyList<string> FailedFiles);

internal sealed class FoxmailImportService(LocalPaths paths, MailStore store)
{
    internal const string ExpectedExeSha256 = "54DA7A968AD8A12BF80978269EDFC57F520AF9F19A18E5B78BF48742983DD4DF";
    private const string SourceType = "foxmail";

    public FoxmailInstallation OpenInstallation(string mainDirectory)
    {
        var root = Path.GetFullPath(mainDirectory);
        var exe = Path.Combine(root, "Foxmail.exe");
        var storage = Path.Combine(root, "Storage");
        if (!File.Exists(exe) || !Directory.Exists(storage))
            throw new InvalidDataException("所选目录不是 Foxmail 主目录：应同时包含 Foxmail.exe 和 Storage 文件夹。");

        var tables = FoxmailCipherTables.Compatible;
        var accounts = DiscoverAccounts(storage);
        if (accounts.Count == 0)
            throw new InvalidDataException("Storage 中没有找到可导入的 Foxmail 账号。账号目录内应包含 Mails 和 Index.key（或有效的 Index）。");
        return new FoxmailInstallation(root, exe, tables, accounts);
    }

    internal static IReadOnlyList<FoxmailAccount> DiscoverAccounts(string storageDirectory)
    {
        var result = new List<FoxmailAccount>();
        foreach (var accountDirectory in Directory.EnumerateDirectories(storageDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var mails = Path.Combine(accountDirectory, "Mails");
            if (!Directory.Exists(mails)) continue;
            if (!File.Exists(Path.Combine(mails, "Index.key")) && !File.Exists(Path.Combine(mails, "Index")) &&
                !EnumerateMailFiles(new FoxmailAccount(Path.GetFileName(accountDirectory), accountDirectory, mails)).Any(IsPlainEml)) continue;
            result.Add(new FoxmailAccount(Path.GetFileName(accountDirectory), accountDirectory, mails));
        }
        return result.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public async Task<FoxmailImportResult> ImportAsync(
        FoxmailInstallation installation,
        IReadOnlyList<FoxmailAccount> selectedAccounts,
        IProgress<FoxmailImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        var files = selectedAccounts.SelectMany(account => EnumerateMailFiles(account)
                .Select(file => (Account: account, File: file)))
            .OrderBy(x => x.Account.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(x => x.File, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var imported = 0;
        var merged = 0;
        var failed = 0;
        var unclassified = 0;
        var failedFiles = new List<string>();
        var clock = Stopwatch.StartNew();
        Directory.CreateDirectory(paths.TempDirectory);
        progress?.Report(new FoxmailImportProgress("扫描 Foxmail 邮件", 0, files.Length, 0, 0, 0, installation.MainDirectory));

        try
        {
            progress?.Report(new FoxmailImportProgress("读取已导入记录", 0, files.Length, 0, 0, 0, installation.MainDirectory));
            var existingSourceKeys = await store.GetSourceKeysAsync(SourceType, cancellationToken).ConfigureAwait(false);
            var installationIdentity = BuildInstallationIdentity(installation.MainDirectory);
            var accountKeys = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var folderMaps = selectedAccounts.ToDictionary(
                account => account.Directory,
                FoxmailFolderMap.TryLoad,
                StringComparer.OrdinalIgnoreCase);
            try
            {
                for (var index = 0; index < files.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (account, encryptedFile) = files[index];
                    var relative = Path.GetRelativePath(account.MailsDirectory, encryptedFile).Replace('\\', '/');
                    var hasMailId = uint.TryParse(Path.GetFileName(encryptedFile), out var mailId);
                    var folderMap = folderMaps[account.Directory];
                    var mappedFolder = hasMailId ? folderMap.GetFolderPath(mailId) : null;
                    var folder = string.IsNullOrWhiteSpace(mappedFolder)
                        ? MailboxFolderPath.Normalize($"Foxmail/{account.Name}/未分类")
                        : MailboxFolderPath.Normalize(mappedFolder);
                    if (mappedFolder is null) unclassified++;
                    var display = $"{account.Name} / {relative} → {MailboxFolderPath.ToViewerPath(folder)}";
                    string? tempFile = null;
                    try
                    {
                        var sourceKey = BuildSourceKey(installationIdentity, account, encryptedFile, relative);
                        if (existingSourceKeys.Contains(sourceKey))
                        {
                            merged++;
                        }
                        else
                        {
                            tempFile = Path.Combine(paths.TempDirectory, $"foxmail-{Guid.NewGuid():N}.eml");
                            var eml = await ReadMailAsync(installation, account, encryptedFile, tempFile, accountKeys, cancellationToken).ConfigureAwait(false);
                            var result = await store.ImportEmlAsync(eml, SourceType, sourceKey, folder).ConfigureAwait(false);
                            existingSourceKeys.Add(sourceKey);
                            if (result.Inserted) imported++; else merged++;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        failedFiles.Add(ex is NotSupportedException ? $"{display}：{ex.Message}" : display);
                    }
                    finally
                    {
                        try { if (tempFile is not null && File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                    }

                    if (index + 1 == files.Length || clock.ElapsedMilliseconds >= 100)
                    {
                        progress?.Report(new FoxmailImportProgress(
                            "解密并导入 Foxmail 邮件", index + 1, files.Length, imported, merged, failed, display));
                        clock.Restart();
                    }
                }
            }
            finally
            {
                foreach (var key in accountKeys.Values) CryptographicOperations.ZeroMemory(key);
            }

            progress?.Report(new FoxmailImportProgress("Foxmail 导入完成", files.Length, files.Length, imported, merged, failed, installation.MainDirectory));
            return new FoxmailImportResult(files.Length, imported, merged, failed, unclassified, false, failedFiles);
        }
        catch (OperationCanceledException)
        {
            return new FoxmailImportResult(files.Length, imported, merged, failed, unclassified, true, failedFiles);
        }
    }

    private static IEnumerable<string> EnumerateMailFiles(FoxmailAccount account)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var file in Directory.EnumerateFiles(account.MailsDirectory, "*", options))
        {
            var name = Path.GetFileName(file);
            if (name.Length == 0 || (!name.All(char.IsAsciiDigit) && !name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))) continue;
            long length;
            try { length = new FileInfo(file).Length; }
            catch { continue; }
            if (length > 0) yield return file;
        }
    }

    private static async Task<string> ReadMailAsync(FoxmailInstallation installation, FoxmailAccount account,
        string source, string output, Dictionary<string, byte[]> keys, CancellationToken token)
    {
        if (IsPlainEml(source)) return source;
        try
        {
            if (!keys.TryGetValue(account.MailsDirectory, out var key))
            {
                key = FoxmailDecryptor.RecoverStorageKey(account.MailsDirectory, installation.Tables);
                keys.Add(account.MailsDirectory, key);
            }
            await FoxmailDecryptor.DecryptMailToFileAsync(source, output, key, installation.Tables, token).ConfigureAwait(false);
            if (!IsPlainEml(output)) throw new InvalidDataException("解密结果不是有效的 EML 邮件。");
            return output;
        }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or CryptographicException)
        {
            throw new NotSupportedException($"不支持本版本号的Foxmail邮件读取（版本：{installation.Version}）。该文件解密校验失败，也可能已损坏。", ex);
        }
    }

    internal static bool IsPlainEml(string file)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var header = new byte[Math.Min(input.Length, 256 * 1024)];
        var count = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        var text = Encoding.UTF8.GetString(header, 0, count).TrimStart('\uFEFF');
        var boundary = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (boundary < 0) boundary = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (boundary <= 0) return false;
        var lines = text[..boundary].Replace("\r", "").Split('\n');
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            if (line.StartsWith(' ') || line.StartsWith('\t')) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0 || !line[..colon].All(c => c > 32 && c < 127 && c != ':')) return false;
            known.Add(line[..colon]);
        }
        if (!known.Overlaps(["From", "To", "Subject", "Date", "Message-ID"]) || known.Count < 2) return false;
        try
        {
            input.Position = 0;
            using var message = MimeMessage.Load(input);
            return message.Headers.Count >= 2 && message.Body is not null;
        }
        catch (FormatException) { return false; }
    }

    private static string BuildInstallationIdentity(string mainDirectory)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.GetFullPath(mainDirectory).TrimEnd('\\', '/').ToUpperInvariant())))[..16];
    }

    private static string BuildSourceKey(string installationIdentity, FoxmailAccount account, string file, string relative)
    {
        var info = new FileInfo(file);
        return $"foxmail|{installationIdentity}|{account.Name}|{relative}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }
}

internal sealed class FoxmailFolderMap
{
    private static readonly IReadOnlyDictionary<uint, string> StandardFolders = new Dictionary<uint, string>
    {
        [2] = "日历",
        [3] = "INBOX",
        [4] = "Drafts",
        [5] = "Sent Items",
        [6] = "Trash",
        [7] = "Junk E-mail"
    };

    private readonly IReadOnlyDictionary<uint, string> _mailFolders;
    private FoxmailFolderMap(IReadOnlyDictionary<uint, string> mailFolders) => _mailFolders = mailFolders;

    public string? GetFolderPath(uint mailId) => _mailFolders.TryGetValue(mailId, out var folder) ? folder : null;

    public static FoxmailFolderMap TryLoad(FoxmailAccount account)
    {
        try { return Load(account); }
        catch { return new FoxmailFolderMap(new Dictionary<uint, string>()); }
    }

    internal static FoxmailFolderMap Load(FoxmailAccount account)
    {
        var mapPath = Path.Combine(account.Directory, "Boxes", "mId_bId.map");
        var configPath = Path.Combine(account.Directory, "Accounts", "Account.cfg");
        var recordsPath = Path.Combine(account.Directory, "Accounts", "Account.rec0");
        if (!File.Exists(mapPath) || !File.Exists(configPath) || !File.Exists(recordsPath))
            throw new FileNotFoundException("Foxmail 文件夹映射文件不完整。");

        var mapBytes = ReadShared(mapPath);
        var configBytes = ReadShared(configPath);
        var recordBytes = ReadShared(recordsPath);
        if (mapBytes.Length < 32 || !mapBytes.AsSpan(0, 4).SequenceEqual("KVLS"u8))
            throw new InvalidDataException("mId_bId.map 格式无效。");
        if (configBytes.Length < 32 || !configBytes.AsSpan(0, 4).SequenceEqual("FXIS"u8))
            throw new InvalidDataException("Account.cfg 格式无效。");

        var boxNames = new Dictionary<uint, string>();
        var mailFolders = new Dictionary<uint, string>();
        for (var offset = 32; offset + 12 <= mapBytes.Length; offset += 12)
        {
            if (!mapBytes.AsSpan(offset, 4).SequenceEqual(new byte[] { 0xA1, 0xC2, 0x3F, 0xAE })) continue;
            var mailId = BinaryPrimitives.ReadUInt32BigEndian(mapBytes.AsSpan(offset + 4, 4));
            var boxId = BinaryPrimitives.ReadUInt32BigEndian(mapBytes.AsSpan(offset + 8, 4));
            if (!boxNames.TryGetValue(boxId, out var folder))
            {
                folder = ReadBoxName(boxId, configBytes, recordBytes)
                    ?? (StandardFolders.TryGetValue(boxId, out var standard) ? standard : string.Empty);
                boxNames[boxId] = folder;
            }
            if (!string.IsNullOrWhiteSpace(folder)) mailFolders[mailId] = folder;
        }
        return new FoxmailFolderMap(mailFolders);
    }

    private static string? ReadBoxName(uint boxId, byte[] config, byte[] records)
    {
        var slot = checked((long)boxId * 256 + 13);
        if (slot < 0 || slot + 4 > config.Length) return null;
        var recordOffset = BinaryPrimitives.ReadInt32LittleEndian(config.AsSpan((int)slot, 4));
        if (recordOffset < 0 || recordOffset + 24 > records.Length) return null;
        var declaredLength = BinaryPrimitives.ReadInt32LittleEndian(records.AsSpan(recordOffset + 12, 4));
        if (declaredLength < 0) return null;
        var available = Math.Min(records.Length - recordOffset, Math.Max(80, declaredLength + 16));
        var record = records.AsSpan(recordOffset, available);

        var originalName = ReadUnicodeProperty(record, "OriginalName")
            ?? ReadUnicodeProperty(record, "ASSvrBoxName");
        var serverName = ReadAsciiProperty(record, "ServerBoxName");
        if (!string.IsNullOrWhiteSpace(serverName))
        {
            var decoded = DecodeModifiedUtf7(serverName);
            if (!string.IsNullOrWhiteSpace(decoded)) return decoded;
        }
        return string.IsNullOrWhiteSpace(originalName) ? null : originalName;
    }

    private static string? ReadUnicodeProperty(ReadOnlySpan<byte> record, string property)
    {
        var value = FindPropertyValue(record, property, bytesPerCharacter: 2);
        return value.IsEmpty ? null : Encoding.Unicode.GetString(value);
    }

    private static string? ReadAsciiProperty(ReadOnlySpan<byte> record, string property)
    {
        var value = FindPropertyValue(record, property, bytesPerCharacter: 1);
        return value.IsEmpty ? null : Encoding.ASCII.GetString(value);
    }

    private static ReadOnlySpan<byte> FindPropertyValue(ReadOnlySpan<byte> record, string property, int bytesPerCharacter)
    {
        var marker = Encoding.ASCII.GetBytes(property);
        var index = record.IndexOf(marker);
        if (index < 0) return [];
        var lengthOffset = index + marker.Length + 4;
        if (lengthOffset + 4 > record.Length) return [];
        var characters = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(lengthOffset, 4));
        if (characters <= 0 || characters > 1024) return [];
        var byteLength = checked(characters * bytesPerCharacter);
        var valueOffset = lengthOffset + 4;
        return valueOffset + byteLength <= record.Length ? record.Slice(valueOffset, byteLength) : [];
    }

    internal static string DecodeModifiedUtf7(string value)
    {
        var result = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length;)
        {
            if (value[index] != '&')
            {
                result.Append(value[index++]);
                continue;
            }
            var end = value.IndexOf('-', index + 1);
            if (end < 0) return value;
            if (end == index + 1)
            {
                result.Append('&');
                index = end + 1;
                continue;
            }
            try
            {
                var encoded = value[(index + 1)..end].Replace(',', '/');
                encoded += new string('=', (4 - encoded.Length % 4) % 4);
                result.Append(Encoding.BigEndianUnicode.GetString(Convert.FromBase64String(encoded)));
            }
            catch (FormatException)
            {
                return value;
            }
            index = end + 1;
        }
        return result.ToString();
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > int.MaxValue) throw new InvalidDataException("Foxmail 映射文件过大。");
        var result = new byte[checked((int)stream.Length)];
        stream.ReadExactly(result);
        return result;
    }
}

internal sealed record FoxmailInstallation(
    string MainDirectory,
    string ExePath,
    FoxmailCipherTables Tables,
    IReadOnlyList<FoxmailAccount> Accounts)
{
    public string Version
    {
        get { try { return FileVersionInfo.GetVersionInfo(ExePath).FileVersion ?? "未知"; } catch { return "未知"; } }
    }
}

internal sealed class FoxmailCipherTables
{
    // Fixed algorithm constants from the verified format; never read offsets
    // from an unverified executable on a customer's computer.
    internal static FoxmailCipherTables Compatible { get; } = new(new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["ROT"] = Convert.FromHexString("01010202020202020102020202020201"),
        ["P"] = Convert.FromHexString("100714151D0C1C11010F171A05121F0A0208180E201B0309130D1E06160B0419"),
        ["IP"] = Convert.FromHexString("3A322A221A120A023C342C241C140C043E362E261E160E06403830282018100839312921191109013B332B231B130B033D352D251D150D053F372F271F170F07"),
        ["PC1"] = Convert.FromHexString("39312921191109013A322A221A120A023B332B231B130B033C342C243F372F271F170F073E362E261E160E063D352D251D150D051C140C04"),
        ["PC2"] = Convert.FromHexString("0E110B180105031C0F06150A17130C041A0810071B140D0229341F252F371E28332D21302C31273822352E2A32241D20"),
        ["FP"] = Convert.FromHexString("280830103818402027072F0F37173F1F26062E0E36163E1E25052D0D35153D1D24042C0C34143C1C23032B0B33133B1B22022A0A32123A1A2101290931113919"),
        ["E"] = Convert.FromHexString("20010203040504050607080908090A0B0C0D0C0D0E0F101110111213141514151617181918191A1B1C1D1C1D1E1F2001"),
        ["S"] = Convert.FromHexString("0E040D01020F0B08030A060C05090007000F07040E020D010A060C0B0905030804010E080D06020B0F0C0907030A05000F0C080204090107050B030E0A00060D0F01080E060B03040907020D0C00050A030D04070F02080E0C00010A06090B05000E070B0A040D0105080C060903020F0D080A01030F04020B06070C00050E090A00090E06030F05010D0C070B0402080D0700090304060A0208050E0C0B0F010D060409080F03000B01020C050A0E07010A0D0006090807040F0E030B05020C070D0E030006090A010208050B0C040F0D080B05060F00030407020C010A0E090A0609000C0B070D0F01030E05020804030F00060A010D080904050B0C07020E020C0401070A0B060805030F0D000E090E0B020C04070D0105000F0A030908060402010B0A0D07080F090C050603000E0B080C07010E020D060F00090A0405030C010A0F09020608000D03040E07050B0A0F0402070C090506010D0E000B0308090E0F0502080C030700040A010D0B060403020C09050F0A0B0E01070600080D040B020E0F00080D030C0907050A06010D000B070409010A0E03050C020F080601040B0D0C03070E0A0F060800050902060B0D0801040A070905000F0E02030C0D020804060F0B010A09030E05000C07010F0D080A0307040C05060B000E0902070B0401090C0E0200060A0D0F03050802010E07040A080D0F0C09000305060B"),
    });
    private static readonly (string Name, uint Address, int Size)[] Locations =
    [
        ("IP", 0x012CD3F8, 64), ("FP", 0x012CD438, 64), ("E", 0x012CD478, 48),
        ("P", 0x012CD4A8, 32), ("S", 0x012CD4C8, 512), ("PC1", 0x012CD6C8, 56),
        ("PC2", 0x012CD700, 48), ("ROT", 0x012CD730, 16)
    ];

    private readonly Dictionary<string, byte[]> _values;
    private FoxmailCipherTables(Dictionary<string, byte[]> values) => _values = values;
    public byte[] this[string name] => _values[name];

    public static FoxmailCipherTables Load(string exePath)
    {
        var raw = File.ReadAllBytes(exePath);
        var hash = Convert.ToHexString(SHA256.HashData(raw));
        if (!hash.Equals(FoxmailImportService.ExpectedExeSha256, StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"当前 Foxmail.exe 不是已验证的 7.2.25.563（32 位）版本，已停止导入以防止邮件损坏。\r\n\r\n检测到的 SHA-256：{hash}");
        if (raw.Length < 0x40 || raw[0] != (byte)'M' || raw[1] != (byte)'Z')
            throw new InvalidDataException("Foxmail.exe 不是有效的 PE 文件。");

        var peOffset = ReadInt32(raw, 0x3c);
        if (peOffset < 0 || peOffset + 24 > raw.Length || raw[peOffset] != (byte)'P' || raw[peOffset + 1] != (byte)'E')
            throw new InvalidDataException("Foxmail.exe 的 PE 文件头无效。");
        var sectionCount = ReadUInt16(raw, peOffset + 6);
        var optionalSize = ReadUInt16(raw, peOffset + 20);
        var optionalOffset = peOffset + 24;
        if (optionalOffset + optionalSize > raw.Length || ReadUInt16(raw, optionalOffset) != 0x10b)
            throw new InvalidDataException("Foxmail.exe 不是已验证的 32 位 PE 格式。");
        var imageBase = ReadUInt32(raw, optionalOffset + 28);
        var sectionOffset = optionalOffset + optionalSize;
        if (sectionOffset + sectionCount * 40 > raw.Length)
            throw new InvalidDataException("Foxmail.exe 的节表不完整。");

        var values = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (name, address, size) in Locations)
        {
            var rva = checked(address - imageBase);
            var fileOffset = MapRva(raw, sectionOffset, sectionCount, rva, size);
            values[name] = raw.AsSpan(fileOffset, size).ToArray();
        }
        return new FoxmailCipherTables(values);
    }

    private static int MapRva(byte[] raw, int sectionOffset, int sectionCount, uint rva, int size)
    {
        for (var i = 0; i < sectionCount; i++)
        {
            var offset = sectionOffset + i * 40;
            var virtualSize = ReadUInt32(raw, offset + 8);
            var virtualAddress = ReadUInt32(raw, offset + 12);
            var rawSize = ReadUInt32(raw, offset + 16);
            var rawPointer = ReadUInt32(raw, offset + 20);
            var span = Math.Max(virtualSize, rawSize);
            if (rva < virtualAddress || (ulong)rva + (uint)size > (ulong)virtualAddress + span) continue;
            var mapped = (ulong)rawPointer + (rva - virtualAddress);
            if (mapped + (uint)size > (ulong)raw.Length) break;
            return checked((int)mapped);
        }
        throw new InvalidDataException("无法从 Foxmail.exe 读取解密常量表。");
    }

    private static ushort ReadUInt16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
    private static uint ReadUInt32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    private static int ReadInt32(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
}

internal sealed class FoxmailHeaderCipher
{
    private readonly FoxmailCipherTables _tables;
    private readonly byte[][] _roundKeys;

    public FoxmailHeaderCipher(ReadOnlySpan<byte> key, FoxmailCipherTables tables)
    {
        _tables = tables;
        Span<byte> normalized = stackalloc byte[8];
        key[..Math.Min(key.Length, 8)].CopyTo(normalized);
        var state = Permute(ToBits(normalized), tables["PC1"]);
        _roundKeys = new byte[16][];
        for (var round = 0; round < 16; round++)
        {
            var shift = tables["ROT"][round];
            state = RotateHalves(state, shift);
            _roundKeys[round] = Permute(state, tables["PC2"]);
        }
    }

    public byte[] Decrypt(ReadOnlySpan<byte> data)
    {
        if (data.Length % 8 != 0) throw new InvalidDataException("Foxmail 加密数据长度不是 8 的整数倍，文件可能已截断。");
        var output = new byte[data.Length];
        for (var offset = 0; offset < data.Length; offset += 8)
            DecryptBlock(data.Slice(offset, 8), output.AsSpan(offset, 8));
        return output;
    }

    private void DecryptBlock(ReadOnlySpan<byte> block, Span<byte> output)
    {
        var state = Permute(ToBits(block), _tables["IP"]);
        var left = state[..32];
        var right = state[32..];
        for (var round = 15; round >= 0; round--)
        {
            var nextLeft = Xor(right, RoundFunction(left, _roundKeys[round]));
            right = left;
            left = nextLeft;
        }
        FromBits(Permute([.. left, .. right], _tables["FP"])).CopyTo(output);
    }

    private byte[] RoundFunction(byte[] right, byte[] key)
    {
        var expanded = Xor(Permute(right, _tables["E"]), key);
        var substituted = new byte[32];
        for (var box = 0; box < 8; box++)
        {
            var start = box * 6;
            var row = expanded[start] * 2 + expanded[start + 5];
            var column = expanded[start + 1] * 8 + expanded[start + 2] * 4 + expanded[start + 3] * 2 + expanded[start + 4];
            var value = _tables["S"][box * 64 + row * 16 + column];
            for (var bit = 0; bit < 4; bit++) substituted[box * 4 + bit] = (byte)((value >> bit) & 1);
        }
        return Permute(substituted, _tables["P"]);
    }

    private static byte[] ToBits(ReadOnlySpan<byte> data)
    {
        var result = new byte[data.Length * 8];
        for (var i = 0; i < data.Length; i++)
            for (var bit = 0; bit < 8; bit++) result[i * 8 + bit] = (byte)((data[i] >> bit) & 1);
        return result;
    }

    private static byte[] FromBits(byte[] bits)
    {
        var result = new byte[bits.Length / 8];
        for (var i = 0; i < result.Length; i++)
            for (var bit = 0; bit < 8; bit++) result[i] |= (byte)(bits[i * 8 + bit] << bit);
        return result;
    }

    private static byte[] Permute(byte[] data, byte[] table)
    {
        var result = new byte[table.Length];
        for (var i = 0; i < table.Length; i++) result[i] = data[table[i] - 1];
        return result;
    }

    private static byte[] Xor(byte[] first, byte[] second)
    {
        var result = new byte[Math.Min(first.Length, second.Length)];
        for (var i = 0; i < result.Length; i++) result[i] = (byte)(first[i] ^ second[i]);
        return result;
    }

    private static byte[] RotateHalves(byte[] state, int shift)
    {
        var result = new byte[56];
        for (var i = 0; i < 28; i++)
        {
            result[i] = state[(i + shift) % 28];
            result[28 + i] = state[28 + (i + shift) % 28];
        }
        return result;
    }
}

internal static class FoxmailDecryptor
{
    public static byte[] RecoverStorageKey(string mailsDirectory, FoxmailCipherTables tables)
    {
        var keyPath = Path.Combine(mailsDirectory, "Index.key");
        var indexPath = Path.Combine(mailsDirectory, "Index");
        byte[]? wrapped = null;
        byte[]? indexRecord = null;
        if (File.Exists(keyPath))
        {
            wrapped = File.ReadAllBytes(keyPath);
            if (wrapped.Length != 16) throw new InvalidDataException("Index.key 应恰好为 16 字节。");
        }
        if (File.Exists(indexPath))
        {
            using var stream = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[53];
            var read = 0;
            while (read < header.Length)
            {
                var count = stream.Read(header, read, header.Length - read);
                if (count == 0) break;
                read += count;
            }
            if (read < 53 || !header.AsSpan(0, 4).SequenceEqual("FXIS"u8))
                throw new InvalidDataException("Index 头部与已验证的 Foxmail 格式不一致。");
            indexRecord = header.AsSpan(37, 16).ToArray();
        }
        if (wrapped is not null && indexRecord is not null && !wrapped.AsSpan().SequenceEqual(indexRecord))
            throw new InvalidDataException("Index.key 与 Index 中的密钥记录不一致。");
        wrapped ??= indexRecord;
        if (wrapped is null) throw new FileNotFoundException("未找到 Index.key 或有效的 Index 密钥记录。");

        var unwrapped = new FoxmailHeaderCipher(new byte[8], tables).Decrypt(wrapped);
        var storageKey = unwrapped.AsSpan(8, 8).ToArray();
        CryptographicOperations.ZeroMemory(unwrapped);
        CryptographicOperations.ZeroMemory(wrapped);
        if (indexRecord is not null) CryptographicOperations.ZeroMemory(indexRecord);
        return storageKey;
    }

    public static async Task DecryptMailToFileAsync(
        string encryptedPath,
        string outputPath,
        byte[] storageKey,
        FoxmailCipherTables tables,
        CancellationToken cancellationToken)
    {
        await using var input = new FileStream(encryptedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, true);
        if (input.Length < 512) throw new InvalidDataException("加密邮件不足 512 字节。");
        var header = new byte[512];
        await input.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var mask = new FoxmailHeaderCipher(storageKey, tables).Decrypt(header.AsSpan(0, 256));
        var seen = new bool[256];
        var inverse = new byte[256];
        for (var original = 0; original < 256; original++)
        {
            var substituted = (byte)(header[256 + original] ^ mask[original]);
            if (seen[substituted]) throw new InvalidDataException("Foxmail 替换表无效：账号密钥、邮件格式或文件完整性不匹配。");
            seen[substituted] = true;
            inverse[substituted] = (byte)original;
        }

        await using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true);
        var buffer = new byte[1024 * 1024];
        long bodyOffset = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            for (var i = 0; i < read; i++) buffer[i] = inverse[buffer[i] ^ mask[(bodyOffset + i) & 255]];
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            bodyOffset += read;
        }
        CryptographicOperations.ZeroMemory(mask);
        CryptographicOperations.ZeroMemory(inverse);
        if (bodyOffset != input.Length - 512) throw new InvalidDataException("解密后的 EML 长度校验失败。");
    }
}

