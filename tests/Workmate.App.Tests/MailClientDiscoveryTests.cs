namespace Workmate.Tests;

using System.Net.Sockets;
using Xunit;

public sealed class MailClientDiscoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "workmate-discovery-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void OutlookDiscoveryKeepsOnlyExistingPstOrOstAtLeastTwoMegabytes()
    {
        Directory.CreateDirectory(_root);
        var small = CreateFile("small.pst", MailClientDiscoveryService.MinimumOutlookDataFileBytes - 1);
        var pst = CreateFile("archive.pst", MailClientDiscoveryService.MinimumOutlookDataFileBytes);
        var ost = CreateFile("mail.OST", MailClientDiscoveryService.MinimumOutlookDataFileBytes + 1);
        var other = CreateFile("mail.dat", MailClientDiscoveryService.MinimumOutlookDataFileBytes + 1);

        var result = MailClientDiscoveryService.FilterUsableOutlookFiles([small, pst, ost, other, pst]);

        Assert.Equal(2, result.Count);
        Assert.Contains(pst, result, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(ost, result, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void OutlookProfileValuesAreParsedWithoutStartingOutlook()
    {
        var pst = Path.Combine(_root, "archive.pst");
        var binary = System.Text.Encoding.Unicode.GetBytes("profile-data\0" + pst + "\0user@example.test\0");

        Assert.Contains(pst, OutlookRegistryDiscovery.ExtractStorePaths(binary), StringComparer.OrdinalIgnoreCase);
        Assert.Contains("user@example.test", OutlookRegistryDiscovery.ExtractEmailAddresses(binary), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void OccupiedViewerPortIsRecognizedAsNonFatalStartupCondition()
    {
        var error = new IOException("bind failed", new SocketException((int)SocketError.AddressAlreadyInUse));
        Assert.True(LocalWebsiteModule.IsAddressInUse(error));
        Assert.False(LocalWebsiteModule.IsAddressInUse(new IOException("different failure")));
    }

    [Fact]
    public void FoxmailRootRequiresExecutableStorageAndDiscoverableAccount()
    {
        var mails = Path.Combine(_root, "Storage", "user@example.test", "Mails");
        Directory.CreateDirectory(mails);
        File.WriteAllBytes(Path.Combine(_root, "Foxmail.exe"), [1]);
        File.WriteAllBytes(Path.Combine(mails, "Index.key"), [1]);

        Assert.True(MailClientDiscoveryService.IsFoxmailRoot(_root));
    }

    [Fact]
    public void CoremailDiscoveryReturnsOnlyCompleteAccountDirectories()
    {
        var complete = Path.Combine(_root, "complete");
        var incomplete = Path.Combine(_root, "incomplete");
        Directory.CreateDirectory(Path.Combine(complete, "mails"));
        Directory.CreateDirectory(Path.Combine(incomplete, "mails"));
        File.WriteAllBytes(Path.Combine(complete, "mail.edbx2"), [1]);
        File.WriteAllBytes(Path.Combine(complete, "setting.edbx2"), [1]);
        File.WriteAllBytes(Path.Combine(incomplete, "mail.edbx2"), [1]);

        var result = MailClientDiscoveryService.FindCoremailAccounts([_root]);

        Assert.Single(result);
        Assert.Equal(complete, result[0], ignoreCase: true);
    }

    [Fact]
    public async Task DiscoveryIsCachedAndSubsequentStartupDoesNotScanAgain()
    {
        Directory.CreateDirectory(_root);
        var cache = Path.Combine(_root, "mail-client-discovery.json");
        var calls = 0;
        Task<MailClientDiscovery> Discover()
        {
            calls++;
            return Task.FromResult(new MailClientDiscovery([@"D:\Mail\archive.pst"], @"D:\Foxmail", [@"D:\Coremail\account"]));
        }

        var first = await MailClientDiscoveryCacheStore.GetOrDiscoverAsync(Discover, cache);
        var second = await MailClientDiscoveryCacheStore.GetOrDiscoverAsync(Discover, cache);

        Assert.Equal(1, calls);
        Assert.Equal(first.OutlookDataFiles, second.OutlookDataFiles);
        Assert.Equal(first.FoxmailRoot, second.FoxmailRoot);
        Assert.Equal(first.CoremailAccounts, second.CoremailAccounts);
        Assert.True(File.Exists(cache));
    }

    [Fact]
    public async Task SavingWizardRefreshReplacesTheCachedPaths()
    {
        Directory.CreateDirectory(_root);
        var cache = Path.Combine(_root, "mail-client-discovery.json");
        MailClientDiscoveryCacheStore.Save(new MailClientDiscovery([], null, []), cache);
        var refreshed = new MailClientDiscovery([@"E:\new.pst"], @"E:\Foxmail", [@"E:\Coremail"]);

        MailClientDiscoveryCacheStore.Save(refreshed, cache);
        var loaded = await MailClientDiscoveryCacheStore.GetOrDiscoverAsync(
            () => throw new InvalidOperationException("Cache should be used"), cache);

        Assert.Equal(refreshed.OutlookDataFiles, loaded.OutlookDataFiles);
        Assert.Equal(refreshed.FoxmailRoot, loaded.FoxmailRoot);
        Assert.Equal(refreshed.CoremailAccounts, loaded.CoremailAccounts);
    }

    private string CreateFile(string name, long length)
    {
        var path = Path.Combine(_root, name);
        using var stream = File.Create(path);
        stream.SetLength(length);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
