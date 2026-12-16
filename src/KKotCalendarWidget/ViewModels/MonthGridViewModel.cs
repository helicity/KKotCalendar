using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using KKotCalendarWidget.Models;
using KKotCalendarWidget.Services;

namespace KKotCalendarWidget.ViewModels;

public sealed record DayHeaderItem(string Title, bool IsSunday, bool IsSaturday);

public sealed class MonthGridViewModel : ObservableObject, ICalendarViewModel
{
    private readonly ILocalCacheStore _cacheStore;
    private DateTime _anchorDate = DateTime.Today;
    private DateTime? _selectedDate = DateTime.Today;
    private int _visibleRowCount = WidgetSettings.DefaultVisibleRows;
    private DayOfWeek _firstDayOfWeek = DayOfWeek.Sunday;
    private string _periodTitle = string.Empty;
    private DateTime _gridStartDate;
    private DateTime _gridEndDate;

    public CalendarViewMode ViewMode => CalendarViewMode.Month;

    public DateTime AnchorDate
    {
        get => _anchorDate;
        private set => SetProperty(ref _anchorDate, value);
    }

    public DateTime? SelectedDate
    {
        get => _selectedDate;
        set
        {
            if (SetProperty(ref _selectedDate, value))
            {
                UpdateSelectedStates();
            }
        }
    }

    public int VisibleRowCount
    {
        get => _visibleRowCount;
        private set => SetProperty(ref _visibleRowCount, value);
    }

    public DayOfWeek FirstDayOfWeek
    {
        get => _firstDayOfWeek;
        private set => SetProperty(ref _firstDayOfWeek, value);
    }

    public string PeriodTitle
    {
        get => _periodTitle;
        private set => SetProperty(ref _periodTitle, value);
    }

    public ObservableCollection<DayHeaderItem> DayHeaders { get; } = new();
    public ObservableCollection<DayCellModel> DayCells { get; } = new();

    public ICommand NavigatePreviousCommand { get; }
    public ICommand NavigateNextCommand { get; }
    public ICommand NavigateTodayCommand { get; }
    public ICommand SelectDateCommand { get; }
    public ICommand OpenDateEditorCommand { get; }
    public ICommand OpenEventEditorCommand { get; }

    public event EventHandler<DateTime>? DateDoubleClicked;
    public event EventHandler<(DateTime Date, CalendarEventItem Event)>? EventDoubleClicked;

    public MonthGridViewModel(ILocalCacheStore cacheStore, WidgetSettings? initialSettings = null)
    {
        _cacheStore = cacheStore ?? throw new ArgumentNullException(nameof(cacheStore));

        NavigatePreviousCommand = new AsyncRelayCommand(NavigatePreviousAsync);
        NavigateNextCommand = new AsyncRelayCommand(NavigateNextAsync);
        NavigateTodayCommand = new AsyncRelayCommand(NavigateTodayAsync);
        SelectDateCommand = new RelayCommand<DayCellModel>(cell =>
        {
            if (cell is not null)
            {
                SelectedDate = cell.Date;
            }
        });
        OpenDateEditorCommand = new RelayCommand<DayCellModel>(cell =>
        {
            if (cell is not null)
            {
                SelectedDate = cell.Date;
                DateDoubleClicked?.Invoke(this, cell.Date);
            }
        });
        OpenEventEditorCommand = new RelayCommand<CalendarEventItem>(evt =>
        {
            if (evt is not null)
            {
                var date = evt.StartLocal.Date;
                SelectedDate = date;
                EventDoubleClicked?.Invoke(this, (date, evt));
            }
        });

        if (initialSettings is not null)
        {
            _visibleRowCount = Math.Clamp(initialSettings.VisibleRowCount, WidgetSettings.MinVisibleRows, WidgetSettings.MaxVisibleRows);
            _firstDayOfWeek = initialSettings.FirstDayOfWeek;
        }

        RebuildHeaders();
        RebuildCells();
    }

    public void ApplySettings(WidgetSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var clampedRows = Math.Clamp(settings.VisibleRowCount, WidgetSettings.MinVisibleRows, WidgetSettings.MaxVisibleRows);
        var rowsChanged = _visibleRowCount != clampedRows;
        var firstDayChanged = _firstDayOfWeek != settings.FirstDayOfWeek;

        VisibleRowCount = clampedRows;
        FirstDayOfWeek = settings.FirstDayOfWeek;

        if (firstDayChanged)
        {
            RebuildHeaders();
        }

        if (rowsChanged || firstDayChanged)
        {
            RebuildCells();
            _ = RefreshAsync();
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (DayCells.Count == 0)
        {
            RebuildCells();
        }

        var events = await _cacheStore
            .GetEventsInRangeAsync(_gridStartDate, _gridEndDate, cancellationToken)
            .ConfigureAwait(false);

        ApplyEventsToGrid(events);
    }

    public Task NavigatePreviousAsync()
    {
        if (VisibleRowCount < 5)
        {
            AnchorDate = AnchorDate.AddDays(-7 * VisibleRowCount);
        }
        else
        {
            AnchorDate = new DateTime(AnchorDate.Year, AnchorDate.Month, 1).AddMonths(-1);
        }

        RebuildCells();
        return RefreshAsync();
    }

    public Task NavigateNextAsync()
    {
        if (VisibleRowCount < 5)
        {
            AnchorDate = AnchorDate.AddDays(7 * VisibleRowCount);
        }
        else
        {
            AnchorDate = new DateTime(AnchorDate.Year, AnchorDate.Month, 1).AddMonths(1);
        }

        RebuildCells();
        return RefreshAsync();
    }

    public Task NavigateTodayAsync()
    {
        AnchorDate = DateTime.Today;
        SelectedDate = DateTime.Today;
        RebuildCells();
        return RefreshAsync();
    }

    private void RebuildHeaders()
    {
        var koreanNames = new Dictionary<DayOfWeek, string>
        {
            [DayOfWeek.Sunday] = "일",
            [DayOfWeek.Monday] = "월",
            [DayOfWeek.Tuesday] = "화",
            [DayOfWeek.Wednesday] = "수",
            [DayOfWeek.Thursday] = "목",
            [DayOfWeek.Friday] = "금",
            [DayOfWeek.Saturday] = "토"
        };

        RunOnUiThread(() =>
        {
            DayHeaders.Clear();
            for (int i = 0; i < 7; i++)
            {
                var dow = (DayOfWeek)(((int)_firstDayOfWeek + i) % 7);
                DayHeaders.Add(new DayHeaderItem(
                    koreanNames[dow],
                    dow == DayOfWeek.Sunday,
                    dow == DayOfWeek.Saturday));
            }
        });
    }

    private void RebuildCells()
    {
        var baseDate = VisibleRowCount < 5
            ? AnchorDate.Date
            : new DateTime(AnchorDate.Year, AnchorDate.Month, 1);

        var offset = ((int)baseDate.DayOfWeek - (int)_firstDayOfWeek + 7) % 7;
        _gridStartDate = baseDate.AddDays(-offset);
        var totalDays = _visibleRowCount * 7;
        _gridEndDate = _gridStartDate.AddDays(totalDays - 1);

        var activeMonth = VisibleRowCount < 5 ? AnchorDate.Month : baseDate.Month;
        var activeYear = VisibleRowCount < 5 ? AnchorDate.Year : baseDate.Year;
        var today = DateTime.Today;

        var title = VisibleRowCount < 5
            ? $"{_gridStartDate:yyyy년 M월 d일} ~ {_gridEndDate:M월 d일} ({VisibleRowCount}주)"
            : $"{activeYear}년 {activeMonth}월";

        var newCells = new List<DayCellModel>(totalDays);
        for (int i = 0; i < totalDays; i++)
        {
            var date = _gridStartDate.AddDays(i);
            newCells.Add(new DayCellModel
            {
                Date = date,
                IsCurrentMonth = date.Month == activeMonth && date.Year == activeYear,
                IsToday = date == today,
                IsSelected = _selectedDate.HasValue && date == _selectedDate.Value.Date
            });
        }

        RunOnUiThread(() =>
        {
            PeriodTitle = title;
            DayCells.Clear();
            foreach (var cell in newCells)
            {
                DayCells.Add(cell);
            }
        });
    }

    private void ApplyEventsToGrid(IReadOnlyList<CalendarEventItem> events)
    {
        RunOnUiThread(() =>
        {
            foreach (var cell in DayCells)
            {
                cell.Events.Clear();
                foreach (var ev in events)
                {
                    if (ev.OccursOnDate(cell.Date))
                    {
                        cell.Events.Add(ev);
                    }
                }
            }
        });
    }

    private void UpdateSelectedStates()
    {
        RunOnUiThread(() =>
        {
            foreach (var cell in DayCells)
            {
                cell.IsSelected = _selectedDate.HasValue && cell.Date == _selectedDate.Value.Date;
            }
        });
    }

    private static void RunOnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.Invoke(action);
        }
    }
}
