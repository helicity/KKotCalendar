using System;

namespace KKotCalendarWidget.Models;

public enum SyncOperationType
{
    Create,
    Update,
    Delete
}

public class SyncQueueItem
{
    public string QueueId { get; set; } = Guid.NewGuid().ToString("N");
    public string LocalEventId { get; set; } = string.Empty;
    public string? RemoteEventId { get; set; }
    public SyncOperationType Operation { get; set; }
    public DateTime QueuedUtc { get; set; } = DateTime.UtcNow;
    public int RetryCount { get; set; }
    public DateTime? LastAttemptUtc { get; set; }
    public string? LastError { get; set; }
}
