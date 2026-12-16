using System;
using System.IO;
using System.Threading.Tasks;
using KKotCalendarWidget.Models;
using KKotCalendarWidget.Services;

namespace KKotCalendarWidget.Tests;

public class SettingsAndCacheTests : IDisposable
{
    private readonly string _tempDir;

    public SettingsAndCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DCW_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SettingsService_SaveAndLoad_PreservesAndClampsValues()
    {
        var path = Path.Combine(_tempDir, "settings.json");
        var service = new JsonSettingsService(path);

        var settings = new WidgetSettings
        {
            IsPinned = true,
            PinBehavior = PinBehaviorMode.DesktopBottom,
            AllowDragWhenPinned = true,
            ClickThroughWhenPinned = true,
            WindowLeft = 240,
            WindowTop = 160,
            WindowWidth = 900,
            WindowHeight = 700,
            WindowOpacity = 1.5,       // clamps to 1.0
            VisibleRowCount = 99,      // clamps to MaxVisibleRows (8)
            FirstDayOfWeek = DayOfWeek.Monday,
            SyncIntervalMinutes = 0    // clamps to 1
        };

        await service.SaveAsync(settings);

        var reloadedService = new JsonSettingsService(path);
        var loaded = await reloadedService.LoadAsync();

        Assert.True(loaded.IsPinned);
        Assert.Equal(PinBehaviorMode.DesktopBottom, loaded.PinBehavior);
        Assert.True(loaded.AllowDragWhenPinned);
        Assert.True(loaded.ClickThroughWhenPinned);
        Assert.Equal(240, loaded.WindowLeft);
        Assert.Equal(160, loaded.WindowTop);
        Assert.Equal(900, loaded.WindowWidth);
        Assert.Equal(700, loaded.WindowHeight);
        Assert.Equal(1.0, loaded.WindowOpacity);
        Assert.Equal(WidgetSettings.MaxVisibleRows, loaded.VisibleRowCount);
        Assert.Equal(DayOfWeek.Monday, loaded.FirstDayOfWeek);
        Assert.Equal(1, loaded.SyncIntervalMinutes);
    }

    [Fact]
    public async Task CacheStore_CoalescesLocalCreateUpdateDeleteBeforeSync()
    {
        var cachePath = Path.Combine(_tempDir, "cache.json");
        var store = new JsonLocalCacheStore(cachePath);

        var created = await store.UpsertLocalEventAsync(new CalendarEventItem
        {
            Summary = "초안 일정",
            StartLocal = new DateTime(2026, 12, 16, 10, 0, 0),
            EndLocal = new DateTime(2026, 12, 16, 11, 0, 0)
        });

        created.Summary = "수정된 초안";
        await store.UpsertLocalEventAsync(created);

        var queue = await store.GetPendingQueueAsync();
        var queueItem = Assert.Single(queue);
        Assert.Equal(SyncOperationType.Create, queueItem.Operation);

        // Deleting an unsynced local event removes both the event and queue entry.
        var deleted = await store.DeleteLocalEventAsync(created.LocalId);
        Assert.True(deleted);
        Assert.Empty(await store.GetPendingQueueAsync());
        Assert.Empty(await store.GetEventsForDateAsync(new DateTime(2026, 12, 16)));
    }

    [Fact]
    public async Task CacheStore_ApplyRemoteChanges_ResolvesConflictWithLastWriteWins()
    {
        var cachePath = Path.Combine(_tempDir, "cache_lww.json");
        var store = new JsonLocalCacheStore(cachePath);

        var synced = await store.UpsertLocalEventAsync(new CalendarEventItem
        {
            RemoteId = "remote-1",
            Summary = "초기 제목",
            StartLocal = new DateTime(2026, 12, 16, 9, 0, 0),
            EndLocal = new DateTime(2026, 12, 16, 10, 0, 0)
        }, enqueueSync: false);

        // User edits locally -> PendingUpdate with LocalUpdatedUtc = now
        synced.Summary = "로컬 수정";
        await store.UpsertLocalEventAsync(synced, enqueueSync: true);

        // Case 1: Remote change is OLDER than local edit -> local wins
        var olderRemote = new CalendarEventItem
        {
            RemoteId = "remote-1",
            Summary = "오래된 원격 수정",
            StartLocal = synced.StartLocal,
            EndLocal = synced.EndLocal,
            RemoteUpdatedUtc = DateTime.UtcNow.AddMinutes(-10)
        };
        var merge1 = await store.ApplyRemoteChangesAsync(
            [olderRemote],
            [],
            "sync-token-1",
            DateTime.UtcNow);

        Assert.Equal(0, merge1.ConflictCount);
        var after1 = await store.GetEventByLocalIdAsync(synced.LocalId);
        Assert.Equal("로컬 수정", after1?.Summary);
        Assert.Single(await store.GetPendingQueueAsync());

        // Case 2: Remote change is NEWER than local edit -> remote wins and clears queue
        var newerRemote = new CalendarEventItem
        {
            RemoteId = "remote-1",
            Summary = "최신 원격 수정",
            StartLocal = synced.StartLocal,
            EndLocal = synced.EndLocal,
            RemoteUpdatedUtc = DateTime.UtcNow.AddMinutes(5)
        };
        var merge2 = await store.ApplyRemoteChangesAsync(
            [newerRemote],
            [],
            "sync-token-2",
            DateTime.UtcNow);

        Assert.Equal(1, merge2.ConflictCount);
        var after2 = await store.GetEventByLocalIdAsync(synced.LocalId);
        Assert.Equal("최신 원격 수정", after2?.Summary);
        Assert.Equal(EventSyncState.Synced, after2?.SyncState);
        Assert.Empty(await store.GetPendingQueueAsync());
    }

    [Fact]
    public void CalendarEventItem_AllDayExclusiveEndDate_MatchesCorrectDates()
    {
        var allDay = new CalendarEventItem
        {
            Summary = "종일 행사",
            IsAllDay = true,
            StartLocal = new DateTime(2026, 12, 16),
            EndLocal = new DateTime(2026, 12, 18) // Exclusive: covers Dec 16 & Dec 17
        };

        Assert.True(allDay.OccursOnDate(new DateTime(2026, 12, 16)));
        Assert.True(allDay.OccursOnDate(new DateTime(2026, 12, 17)));
        Assert.False(allDay.OccursOnDate(new DateTime(2026, 12, 18)));
    }
}
