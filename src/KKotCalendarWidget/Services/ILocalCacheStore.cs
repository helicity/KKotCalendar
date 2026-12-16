using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KKotCalendarWidget.Models;

namespace KKotCalendarWidget.Services;

public sealed record RemoteMergeResult(int AppliedCount, int DeletedCount, int ConflictCount);

public interface ILocalCacheStore
{
    event EventHandler? CacheUpdated;

    Task<LocalCacheSnapshot> LoadSnapshotAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CalendarEventItem>> GetEventsInRangeAsync(
        DateTime startInclusive,
        DateTime endInclusive,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CalendarEventItem>> GetEventsForDateAsync(
        DateTime date,
        CancellationToken cancellationToken = default);

    Task<CalendarEventItem?> GetEventByLocalIdAsync(
        string localId,
        CancellationToken cancellationToken = default);

    Task<CalendarEventItem> UpsertLocalEventAsync(
        CalendarEventItem item,
        bool enqueueSync = true,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteLocalEventAsync(
        string localId,
        bool enqueueSync = true,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SyncQueueItem>> GetPendingQueueAsync(CancellationToken cancellationToken = default);

    Task MarkQueueItemSucceededAsync(
        string queueId,
        string? remoteId,
        string? eTag,
        DateTime? remoteUpdatedUtc,
        CancellationToken cancellationToken = default);

    Task MarkQueueItemFailedAsync(
        string queueId,
        string errorMessage,
        CancellationToken cancellationToken = default);

    Task<RemoteMergeResult> ApplyRemoteChangesAsync(
        IEnumerable<CalendarEventItem> remoteUpserts,
        IEnumerable<string> deletedRemoteIds,
        string? newSyncToken,
        DateTime syncedUtc,
        string? statusMessage = null,
        CancellationToken cancellationToken = default);

    Task ResetSyncStateAsync(CancellationToken cancellationToken = default);
}
