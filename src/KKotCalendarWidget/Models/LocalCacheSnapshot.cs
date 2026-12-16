using System;
using System.Collections.Generic;

namespace KKotCalendarWidget.Models;

public class LocalCacheSnapshot
{
    public List<CalendarEventItem> Events { get; set; } = new();
    public List<SyncQueueItem> PendingQueue { get; set; } = new();
    public string? SyncToken { get; set; }
    public DateTime? LastSyncUtc { get; set; }
    public string? LastSyncStatusMessage { get; set; }
}
