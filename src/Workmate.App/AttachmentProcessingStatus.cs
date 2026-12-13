namespace Workmate;

internal static class AttachmentProcessingStatus
{
    internal static string Describe(AttachmentProcessingRow row, ActiveAttachmentProcessing? active)
    {
        if (active is not null)
        {
            var duration = DateTimeOffset.UtcNow - active.Started;
            var page = active.PageNumber is int number ? $" · 第 {number} 页" : "";
            var state = active.Retrying || row.RetryCount > 0 ? "失败重试中" : "进行中";
            return $"{state}{page} · {(int)duration.TotalMinutes}:{duration.Seconds:00}";
        }
        var progress = row.Pages > 0 ? $" · {row.DonePages}/{row.Pages} 页" : "";
        if (row.FailedPages > 0) progress += $"，失败 {row.FailedPages} 页";
        if (row.NextAttempt is long next && next > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            return "失败待重试 · " + DateTimeOffset.FromUnixTimeMilliseconds(next).ToLocalTime().ToString("HH:mm:ss") + progress;
        if (row.RetryCount > 0 || row.ResultStatus is "failed" or "ocr_failed") return "等待重试" + progress;
        return "等待处理" + progress;
    }
}
