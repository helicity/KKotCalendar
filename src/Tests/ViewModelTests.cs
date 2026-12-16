using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using KKotCalendarWidget.Models;
using KKotCalendarWidget.Services;
using KKotCalendarWidget.ViewModels;

namespace KKotCalendarWidget.Tests;

public class ViewModelTests : IDisposable
{
    private readonly string _tempDir;

    public ViewModelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DCW_VM_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(2, 14)]
    [InlineData(4, 28)]
    [InlineData(5, 35)]
    [InlineData(6, 42)]
    [InlineData(8, 56)]
    public void MonthGridViewModel_ChangingRowCount_RecalculatesCellCount(int rows, int expectedCellCount)
    {
        var store = new JsonLocalCacheStore(Path.Combine(_tempDir, $"cache_{rows}.json"));
        var vm = new MonthGridViewModel(store, new WidgetSettings { VisibleRowCount = 6 });

        vm.ApplySettings(new WidgetSettings { VisibleRowCount = rows });

        Assert.Equal(rows, vm.VisibleRowCount);
        Assert.Equal(expectedCellCount, vm.DayCells.Count);
    }

    [Fact]
    public void MonthGridViewModel_MondayFirstDay_RotatesHeadersCorrectly()
    {
        var store = new JsonLocalCacheStore(Path.Combine(_tempDir, "cache_hdr.json"));
        var vm = new MonthGridViewModel(store, new WidgetSettings
        {
            FirstDayOfWeek = DayOfWeek.Monday
        });

        Assert.Equal(["월", "화", "수", "목", "금", "토", "일"], vm.DayHeaders.Select(h => h.Title).ToArray());
    }

    [Fact]
    public async Task MonthGridViewModel_RefreshAsync_PopulatesEventsAndRaisesDoubleClickEvents()
    {
        var store = new JsonLocalCacheStore(Path.Combine(_tempDir, "cache_grid.json"));
        var today = DateTime.Today;

        await store.UpsertLocalEventAsync(new CalendarEventItem
        {
            Summary = "팀 스탠드업",
            StartLocal = today.AddHours(10),
            EndLocal = today.AddHours(10.5)
        });

        var vm = new MonthGridViewModel(store);
        await vm.RefreshAsync();

        var todayCell = vm.DayCells.First(c => c.Date == today);
        var evt = Assert.Single(todayCell.Events);
        Assert.Equal("팀 스탠드업", evt.Summary);

        DateTime? clickedDate = null;
        vm.DateDoubleClicked += (_, d) => clickedDate = d;
        vm.OpenDateEditorCommand.Execute(todayCell);
        Assert.Equal(today, clickedDate);

        (DateTime Date, CalendarEventItem Event)? clickedEvent = null;
        vm.EventDoubleClicked += (_, pair) => clickedEvent = pair;
        vm.OpenEventEditorCommand.Execute(evt);
        Assert.NotNull(clickedEvent);
        Assert.Equal("팀 스탠드업", clickedEvent.Value.Event.Summary);
    }

    [Fact]
    public async Task EventEditorViewModel_ValidatesAndPersistsEvents()
    {
        var store = new JsonLocalCacheStore(Path.Combine(_tempDir, "cache_editor.json"));
        var targetDate = new DateTime(2026, 12, 20);
        var editor = new EventEditorViewModel(store, targetDate);

        // Blank summary fails validation
        editor.Summary = "   ";
        Assert.False(await editor.SaveAsync());
        Assert.True(editor.HasValidationError);

        // End before start fails validation
        editor.Summary = "유효한 제목";
        editor.StartTimeText = "15:00";
        editor.EndTimeText = "14:00";
        Assert.False(await editor.SaveAsync());
        Assert.True(editor.HasValidationError);

        // Valid input saves and queues sync
        editor.EndTimeText = "16:30";
        editor.Description = "회의실 B";
        Assert.True(await editor.SaveAsync());
        Assert.False(editor.HasValidationError);

        var events = await store.GetEventsForDateAsync(targetDate);
        var saved = Assert.Single(events);
        Assert.Equal("유효한 제목", saved.Summary);
        Assert.Equal("회의실 B", saved.Description);
        Assert.Single(await store.GetPendingQueueAsync());
    }
}
