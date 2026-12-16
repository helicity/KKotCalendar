using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KKotCalendarWidget.Models;

namespace KKotCalendarWidget.Services;

public sealed class JsonLocalCacheStore : ILocalCacheStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LocalCacheSnapshot? _snapshot;

    public event EventHandler? CacheUpdated;

    public JsonLocalCacheStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? AppPaths.CacheFilePath
            : filePath;
    }

    public async Task<LocalCacheSnapshot> LoadSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await EnsureLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            return CloneSnapshot(snap);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<CalendarEventItem>> GetEventsInRangeAsync(
        DateTime startInclusive,
        DateTime endInclusive,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await EnsureLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            var rangeStart = startInclusive.Date;
            var rangeEndExclusive = endInclusive.Date.AddDays(1);

            return snap.Events
                .Where(e => !e.IsDeleted && EventOverlapsRange(e, rangeStart, rangeEndExclusive))
                .OrderBy(e => e.StartLocal)
                .ThenBy(e => e.Summary, StringComparer.CurrentCultureIgnoreCase)
                .Select(e => e.Clone())
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<CalendarEventItem>> GetEventsForDateAsync(
        DateTime date,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await EnsureLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            return snap.Events
                .Where(e => e.OccursOnDate(date))
                .OrderByDescending(e => e.IsAllDay)
                .ThenBy(e => e.StartLocal)
                .ThenBy(e => e.Summary, StringComparer.CurrentCultureIgnoreCase)
                .Select(e => e.Clone())
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CalendarEventItem?> GetEventByLocalIdAsync(
        string localId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await EnsureLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            return snap.Events.FirstOrDefault(e => e.LocalId == localId)?.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CalendarEventItem> UpsertLocalEventAsync(
        CalendarEventItem item,
        bool enqueueSync = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        CalendarEventItem saved;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await EnsureLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            var clone = item.Clone();
            if (string.IsNullOrWhiteSpace(clone.LocalId))
            {
                clone.LocalId = Guid.NewGuid().ToString("N");
            }

            clone.LocalUpdatedUtc = DateTime.UtcNow;
            clone.IsDeleted = false;

            var existingIndex = snap.Events.FindIndex(e => e.LocalId == clone.LocalId);
            if (existingIndex < 0)
            {
                clone.SyncState = enqueueSync
                    ? (string.IsNullOrWhiteSpace(clone.RemoteId) ? EventSyncState.PendingCreate : EventSyncState.PendingUpdate)
                    : EventSyncState.Synced;
                snap.Events.Add(clone);

                if (enqueueSync)
                {
                    EnqueueOrCoalesceLocked(snap, clone, string.IsNullOrWhiteSpace(clone.RemoteId)
                        ? SyncOperationType.Create
                        : SyncOperationType.Update);
                }
            }
            else
            {
                var existing = snap.Events[existingIndex];
                if (string.IsNullOrWhiteSpace(clone.RemoteId))
                {
                    clone.RemoteId = existing.RemoteId;
                }
                if (string.IsNullOrWhiteSpace(clone.ETag))
                {
                    clone.ETag = existing.ETag;
                }
                clone.RemoteUpdatedUtc ??= existing.RemoteUpdatedUtc;

                var hasRemote = !string.IsNullOrWhiteSpace(clone.RemoteId);
                if (enqueueSync)
                {
                    clone.SyncState = hasRemote ? EventSyncState.PendingUpdate : EventSyncState.PendingCreate;
                    EnqueueOrCoalesceLocked(snap, clone, hasRemote
                        ? SyncOperationType.Update
                        : SyncOperationType.Create);
                }
                else
                {
                    clone.SyncState = EventSyncState.Synced;
                }

                snap.Events[existingIndex] = clone;
            }

            await PersistLockedAsync(snap, cancellationToken).ConfigureAwait(false);
            saved = clone.Clone();
        }
        finally
        {
            _gate.Release();
        }

        CacheUpdated?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    public async Task<bool> DeleteLocalEventAsync(
        string localId,
        bool enqueueSync = true,
        CancellationToken cancellationToken = default)
    {
        bool changed;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await EnsureLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            var existing = snap.Events.FirstOrDefault(e => e.LocalId == localId);
            if (existing is null)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(existing.RemoteId) || !enqueueSync)
            {
                snap.Events.RemoveAll(e => e.LocalId == localId);
                snap.PendingQueue.RemoveAll(q => q.LocalEventId == localId);
            }
            else
            {
                existing.IsDeleted = true;
                existing.LocalUpdatedUtc = DateTime.UtcNow;
                existing.SyncState = EventSyncState.PendingDelete;
                EnqueueOrCoalesceLocked(snap, existing, SyncOperationType.Delete);
            }

            await PersistLockedAsync(snap, cancellationToken).ConfigureAwait(false);
            changed = true;
        }
        finally
        {
            _gate.Release();
        }

        if (changed)
        {
            CacheUpdated?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    public async Task<IReadOnlyList<SyncQueueItem>> GetPendingQueueAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await EnsureLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            return snap.PendingQueue
                .OrderBy(q => q.QueuedUtc)
                .Select(CloneQueueItem)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkQueueItemSucceededAsync(
        string queueId,
        string? remoteId,
        string? eTag,
        DateTime? remoteUpdatedUtc,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await EnsureLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            var queueItem = snap.PendingQueue.FirstOrDefault(q => q.QueueId == queueId);
            if (queueItem is null)
            {
                return;
            }

            snap.PendingQueue.Remove(queueItem);

            var evt = snap.Events.FirstOrDefault(e => e.LocalId == queueItem.LocalEventId);
            if (evt is not null)
            {
                if (queueItem.Operation == SyncOperationType.Delete)
                {
                    snap.Events.Remove(evt);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(remoteId))
                    {
                        evt.RemoteId = remoteId;
                    }
                    if (!string.IsNullOrWhiteSpace(eTag))
                    {
                        evt.ETag = eTag;
                    }
                    evt.RemoteUpdatedUtc = remoteUpdatedUtc ?? DateTime.UtcNow;
                    evt.SyncState = EventSyncState.Synced;
                }
            }

            await PersistLockedAsync(snap, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        CacheUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task MarkQueueItemFailedAsync(
        string queueId,
        string errorMessage,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await EnsureLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            var queueItem = snap.PendingQueue.FirstOrDefault(q => q.QueueId == queueId);
            if (queueItem is null)
            {
                return;
            }

            queueItem.RetryCount++;
            queueItem.LastAttemptUtc = DateTime.UtcNow;
            queueItem.LastError = errorMessage;

            await PersistLockedAsync(snap, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RemoteMergeResult> ApplyRemoteChangesAsync(
        IEnumerable<CalendarEventItem> remoteUpserts,
        IEnumerable<string> deletedRemoteIds,
        string? newSyncToken,
        DateTime syncedUtc,
        string? statusMessage = null,
        CancellationToken cancellationToken = default)
    {
        int applied = 0;
        int deleted = 0;
        int conflicts = 0;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await EnsureLoadedLockedAsync(cancellationToken).ConfigureAwait(false);

            foreach (var remote in remoteUpserts)
            {
                if (string.IsNullOrWhiteSpace(remote.RemoteId))
                {
                    continue;
                }

                var existing = snap.Events.FirstOrDefault(e => e.RemoteId == remote.RemoteId);
                if (existing is null)
                {
                    var added = remote.Clone();
                    added.LocalId = string.IsNullOrWhiteSpace(added.LocalId)
                        ? Guid.NewGuid().ToString("N")
                        : added.LocalId;
                    added.IsDeleted = false;
                    added.SyncState = EventSyncState.Synced;
                    snap.Events.Add(added);
                    applied++;
                    continue;
                }

                if (existing.IsPendingSync)
                {
                    // Conflict policy: Last-Write-Wins based on UTC timestamps.
                    var remoteTime = remote.RemoteUpdatedUtc ?? DateTime.MinValue;
                    if (remoteTime <= existing.LocalUpdatedUtc)
                    {
                        // Keep local pending change; it will be pushed on next upload cycle.
                        continue;
                    }

                    // Remote is newer -> remote wins; discard pending queue entry and record conflict resolution.
                    snap.PendingQueue.RemoveAll(q => q.LocalEventId == existing.LocalId);
                    conflicts++;
                }

                existing.CalendarId = remote.CalendarId;
                existing.ETag = remote.ETag;
                existing.Summary = remote.Summary;
                existing.Description = remote.Description;
                existing.StartLocal = remote.StartLocal;
                existing.EndLocal = remote.EndLocal;
                existing.IsAllDay = remote.IsAllDay;
                existing.ColorHex = remote.ColorHex;
                existing.RemoteUpdatedUtc = remote.RemoteUpdatedUtc;
                existing.LocalUpdatedUtc = remote.RemoteUpdatedUtc ?? syncedUtc;
                existing.IsDeleted = false;
                existing.SyncState = EventSyncState.Synced;
                applied++;
            }

            foreach (var remoteId in deletedRemoteIds)
            {
                if (string.IsNullOrWhiteSpace(remoteId))
                {
                    continue;
                }

                var existing = snap.Events.FirstOrDefault(e => e.RemoteId == remoteId);
                if (existing is null)
                {
                    continue;
                }

                if (existing.IsPendingSync && existing.SyncState != EventSyncState.PendingDelete)
                {
                    // Local edit exists on a remotely deleted event -> remote deletion wins if local wasn't just created,
                    // or keep local edit as pending create without RemoteId so it isn't silently lost.
                    existing.RemoteId = null;
                    existing.ETag = null;
                    existing.SyncState = EventSyncState.PendingCreate;
                    var q = snap.PendingQueue.FirstOrDefault(x => x.LocalEventId == existing.LocalId);
                    if (q is not null)
                    {
                        q.Operation = SyncOperationType.Create;
                        q.RemoteEventId = null;
                    }
                    conflicts++;
                    continue;
                }

                snap.PendingQueue.RemoveAll(q => q.LocalEventId == existing.LocalId);
                snap.Events.Remove(existing);
                deleted++;
            }

            if (newSyncToken is not null)
            {
                snap.SyncToken = newSyncToken;
            }

            snap.LastSyncUtc = syncedUtc;
            snap.LastSyncStatusMessage = statusMessage;

            await PersistLockedAsync(snap, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        CacheUpdated?.Invoke(this, EventArgs.Empty);
        return new RemoteMergeResult(applied, deleted, conflicts);
    }

    public async Task ResetSyncStateAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await EnsureLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            snap.SyncToken = null;
            snap.LastSyncUtc = null;
            snap.LastSyncStatusMessage = null;
            await PersistLockedAsync(snap, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        CacheUpdated?.Invoke(this, EventArgs.Empty);
    }

    private static void EnqueueOrCoalesceLocked(
        LocalCacheSnapshot snap,
        CalendarEventItem evt,
        SyncOperationType operation)
    {
        var existingQueue = snap.PendingQueue.FirstOrDefault(q => q.LocalEventId == evt.LocalId);
        if (existingQueue is null)
        {
            snap.PendingQueue.Add(new SyncQueueItem
            {
                LocalEventId = evt.LocalId,
                RemoteEventId = evt.RemoteId,
                Operation = operation,
                QueuedUtc = DateTime.UtcNow
            });
            return;
        }

        if (existingQueue.Operation == SyncOperationType.Create && operation == SyncOperationType.Update)
        {
            // Keep as Create since it hasn't been created on the server yet.
            existingQueue.QueuedUtc = DateTime.UtcNow;
            existingQueue.LastError = null;
            return;
        }

        if (operation == SyncOperationType.Delete)
        {
            existingQueue.Operation = SyncOperationType.Delete;
            existingQueue.RemoteEventId = evt.RemoteId;
            existingQueue.QueuedUtc = DateTime.UtcNow;
            existingQueue.LastError = null;
            return;
        }

        existingQueue.Operation = operation;
        existingQueue.RemoteEventId = evt.RemoteId;
        existingQueue.QueuedUtc = DateTime.UtcNow;
        existingQueue.LastError = null;
    }

    private static bool EventOverlapsRange(CalendarEventItem evt, DateTime rangeStart, DateTime rangeEndExclusive)
    {
        if (evt.IsAllDay)
        {
            var startDate = evt.StartLocal.Date;
            var exclusiveEnd = evt.EndLocal.Date > startDate
                ? evt.EndLocal.Date
                : startDate.AddDays(1);
            return startDate < rangeEndExclusive && exclusiveEnd > rangeStart;
        }

        var effectiveEnd = evt.EndLocal > evt.StartLocal ? evt.EndLocal : evt.StartLocal.AddMinutes(1);
        return evt.StartLocal < rangeEndExclusive && effectiveEnd > rangeStart;
    }

    private async Task<LocalCacheSnapshot> EnsureLoadedLockedAsync(CancellationToken cancellationToken)
    {
        if (_snapshot is not null)
        {
            return _snapshot;
        }

        if (!File.Exists(_filePath))
        {
            _snapshot = new LocalCacheSnapshot();
            return _snapshot;
        }

        try
        {
            await using var stream = File.OpenRead(_filePath);
            _snapshot = await JsonSerializer.DeserializeAsync<LocalCacheSnapshot>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false) ?? new LocalCacheSnapshot();
        }
        catch (JsonException)
        {
            _snapshot = new LocalCacheSnapshot();
        }

        return _snapshot;
    }

    private async Task PersistLockedAsync(LocalCacheSnapshot snap, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = _filePath + ".tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, snap, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
        }

        File.Move(tempPath, _filePath, overwrite: true);
    }

    private static LocalCacheSnapshot CloneSnapshot(LocalCacheSnapshot snap)
    {
        return new LocalCacheSnapshot
        {
            Events = snap.Events.Select(e => e.Clone()).ToList(),
            PendingQueue = snap.PendingQueue.Select(CloneQueueItem).ToList(),
            SyncToken = snap.SyncToken,
            LastSyncUtc = snap.LastSyncUtc,
            LastSyncStatusMessage = snap.LastSyncStatusMessage
        };
    }

    private static SyncQueueItem CloneQueueItem(SyncQueueItem item)
    {
        return new SyncQueueItem
        {
            QueueId = item.QueueId,
            LocalEventId = item.LocalEventId,
            RemoteEventId = item.RemoteEventId,
            Operation = item.Operation,
            QueuedUtc = item.QueuedUtc,
            RetryCount = item.RetryCount,
            LastAttemptUtc = item.LastAttemptUtc,
            LastError = item.LastError
        };
    }
}
