using System;
using System.Text.Json.Serialization;

namespace KKotCalendarWidget.Models;

public enum EventSyncState
{
    Synced,
    PendingCreate,
    PendingUpdate,
    PendingDelete,
    Conflict
}

public class CalendarEventItem
{
    public string LocalId { get; set; } = Guid.NewGuid().ToString("N");
    public string? RemoteId { get; set; }
    public string? ETag { get; set; }
    public string CalendarId { get; set; } = "primary";

    public string Summary { get; set; } = string.Empty;
    public string? Description { get; set; }

    public DateTime StartLocal { get; set; }
    public DateTime EndLocal { get; set; }
    public bool IsAllDay { get; set; }
    public string? ColorHex { get; set; }

    public DateTime LocalUpdatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? RemoteUpdatedUtc { get; set; }
    public bool IsDeleted { get; set; }
    public EventSyncState SyncState { get; set; } = EventSyncState.PendingCreate;

    [JsonIgnore]
    public string TimeLabel => IsAllDay ? "종일" : StartLocal.ToString("HH:mm");

    [JsonIgnore]
    public string DisplayText => IsAllDay ? Summary : $"{StartLocal:HH:mm} {Summary}";

    [JsonIgnore]
    public bool IsPendingSync => SyncState is EventSyncState.PendingCreate
        or EventSyncState.PendingUpdate
        or EventSyncState.PendingDelete;

    /// <summary>
    /// Determines whether this event overlaps the specified calendar date.
    /// All-day events treat EndLocal.Date as exclusive when EndLocal.Date > StartLocal.Date.
    /// </summary>
    public bool OccursOnDate(DateTime date)
    {
        if (IsDeleted)
        {
            return false;
        }

        var targetDate = date.Date;
        var startDate = StartLocal.Date;

        if (IsAllDay)
        {
            var exclusiveEndDate = EndLocal.Date > startDate
                ? EndLocal.Date
                : startDate.AddDays(1);
            return targetDate >= startDate && targetDate < exclusiveEndDate;
        }

        var dayStart = targetDate;
        var dayEnd = targetDate.AddDays(1);
        var effectiveEnd = EndLocal > StartLocal ? EndLocal : StartLocal.AddMinutes(1);
        return StartLocal < dayEnd && effectiveEnd > dayStart;
    }

    public CalendarEventItem Clone()
    {
        return new CalendarEventItem
        {
            LocalId = LocalId,
            RemoteId = RemoteId,
            ETag = ETag,
            CalendarId = CalendarId,
            Summary = Summary,
            Description = Description,
            StartLocal = StartLocal,
            EndLocal = EndLocal,
            IsAllDay = IsAllDay,
            ColorHex = ColorHex,
            LocalUpdatedUtc = LocalUpdatedUtc,
            RemoteUpdatedUtc = RemoteUpdatedUtc,
            IsDeleted = IsDeleted,
            SyncState = SyncState
        };
    }
}
