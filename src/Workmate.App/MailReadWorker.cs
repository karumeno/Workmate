using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Workmate;

internal sealed record MailReadResult(long[] ProcessedIds, int LocalOnlyCount, long[] FailedIds);

internal sealed class MailReadWorker(MailStore store, McpMailActions actions, ILogger<MailReadWorker> logger)
    : BackgroundService
{
    private readonly Channel<ProcessMailTarget[]> _pending = Channel.CreateUnbounded<ProcessMailTarget[]>(
        new UnboundedChannelOptions { SingleReader = true });

    internal Task<MailReadResult> MarkAsync(long[] ids, CancellationToken token) => Task.Run(async () =>
    {
        var targets = await store.ReadProcessMailTargetsAsync(ids, token, includeProcessedLocations: true);
        var processed = await store.SaveProcessedMailAsync(targets.Select(target => target.EmailId), token);
        var saved = processed.ToHashSet();
        var remote = targets.Where(target => saved.Contains(target.EmailId) && target.Locations.Length != 0).ToArray();
        if (remote.Length != 0) _pending.Writer.TryWrite(remote);
        return new MailReadResult(processed,
            targets.Count(target => !target.Processed && !target.HasImapSource && saved.Contains(target.EmailId)),
            ids.Where(id => !saved.Contains(id)).ToArray());
    }, token);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var targets in _pending.Reader.ReadAllAsync(stoppingToken))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try { await actions.MarkSeenAsync(targets, timeout.Token); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not mark mail as read on IMAP ({ErrorType}).", ex.GetType().Name);
            }
        }
    }
}
