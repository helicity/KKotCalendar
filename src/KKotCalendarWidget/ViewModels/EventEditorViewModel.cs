using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using KKotCalendarWidget.Models;
using KKotCalendarWidget.Services;

namespace KKotCalendarWidget.ViewModels;

public sealed class EventEditorViewModel : ObservableObject
{
    private readonly ILocalCacheStore _cacheStore;
    private readonly Func<Task>? _triggerSyncCallback;

    private DateTime _targetDate;
    private string? _editingLocalId;
    private string? _editingRemoteId;
    private string _summary = string.Empty;
    private string _description = string.Empty;
    private DateTime _startDate;
    private DateTime _endDate;
    private string _startTimeText = "09:00";
    private string _endTimeText = "10:00";
    private bool _isAllDay;
    private string? _validationError;
    private CalendarEventItem? _selectedEvent;
    private bool _isBusy;

    public DateTime TargetDate
    {
        get => _targetDate;
        private set
        {
            if (SetProperty(ref _targetDate, value))
            {
                OnPropertyChanged(nameof(HeaderDateText));
            }
        }
    }

    public string HeaderDateText => TargetDate.ToString("yyyy년 M월 d일 (dddd)", CultureInfo.GetCultureInfo("ko-KR"));

    public ObservableCollection<CalendarEventItem> EventsOnDate { get; } = new();

    public CalendarEventItem? SelectedEvent
    {
        get => _selectedEvent;
        set
        {
            if (SetProperty(ref _selectedEvent, value) && value is not null)
            {
                LoadEventForEditing(value);
            }
        }
    }

    public bool IsEditingExisting => !string.IsNullOrWhiteSpace(_editingLocalId);

    public string EditorTitle => IsEditingExisting ? "일정 수정" : "새 일정 추가";

    public string Summary
    {
        get => _summary;
        set => SetProperty(ref _summary, value);
    }

    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value);
    }

    public DateTime StartDate
    {
        get => _startDate;
        set => SetProperty(ref _startDate, value);
    }

    public DateTime EndDate
    {
        get => _endDate;
        set => SetProperty(ref _endDate, value);
    }

    public string StartTimeText
    {
        get => _startTimeText;
        set => SetProperty(ref _startTimeText, value);
    }

    public string EndTimeText
    {
        get => _endTimeText;
        set => SetProperty(ref _endTimeText, value);
    }

    public bool IsAllDay
    {
        get => _isAllDay;
        set => SetProperty(ref _isAllDay, value);
    }

    public string? ValidationError
    {
        get => _validationError;
        private set
        {
            if (SetProperty(ref _validationError, value))
            {
                OnPropertyChanged(nameof(HasValidationError));
            }
        }
    }

    public bool HasValidationError => !string.IsNullOrWhiteSpace(ValidationError);

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public ICommand NewEventCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand DeleteCommand { get; }

    public event EventHandler? SavedAndShouldClose;

    public EventEditorViewModel(
        ILocalCacheStore cacheStore,
        DateTime targetDate,
        CalendarEventItem? initialEvent = null,
        Func<Task>? triggerSyncCallback = null)
    {
        _cacheStore = cacheStore ?? throw new ArgumentNullException(nameof(cacheStore));
        _triggerSyncCallback = triggerSyncCallback;
        _targetDate = targetDate.Date;

        NewEventCommand = new RelayCommand(PrepareNewEvent);
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => !IsBusy);
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => !IsBusy && IsEditingExisting);

        if (initialEvent is not null)
        {
            LoadEventForEditing(initialEvent);
        }
        else
        {
            PrepareNewEvent();
        }
    }

    public async Task LoadEventsAsync()
    {
        var items = await _cacheStore.GetEventsForDateAsync(TargetDate).ConfigureAwait(true);
        EventsOnDate.Clear();
        foreach (var item in items)
        {
            EventsOnDate.Add(item);
        }

        if (!string.IsNullOrWhiteSpace(_editingLocalId))
        {
            var match = EventsOnDate.FirstOrDefault(e => e.LocalId == _editingLocalId);
            if (match is not null)
            {
                _selectedEvent = match;
                OnPropertyChanged(nameof(SelectedEvent));
            }
        }
    }

    public void PrepareNewEvent()
    {
        _editingLocalId = null;
        _editingRemoteId = null;
        _selectedEvent = null;
        Summary = string.Empty;
        Description = string.Empty;
        StartDate = TargetDate;
        EndDate = TargetDate;
        StartTimeText = "09:00";
        EndTimeText = "10:00";
        IsAllDay = false;
        ValidationError = null;

        OnPropertyChanged(nameof(SelectedEvent));
        OnPropertyChanged(nameof(IsEditingExisting));
        OnPropertyChanged(nameof(EditorTitle));
        ((AsyncRelayCommand)DeleteCommand).RaiseCanExecuteChanged();
    }

    public void LoadEventForEditing(CalendarEventItem item)
    {
        _editingLocalId = item.LocalId;
        _editingRemoteId = item.RemoteId;
        Summary = item.Summary;
        Description = item.Description ?? string.Empty;
        IsAllDay = item.IsAllDay;
        StartDate = item.StartLocal.Date;

        if (item.IsAllDay)
        {
            // All-day EndLocal is stored as exclusive date; display inclusive end date in editor.
            var inclusiveEnd = item.EndLocal.Date > item.StartLocal.Date
                ? item.EndLocal.Date.AddDays(-1)
                : item.StartLocal.Date;
            EndDate = inclusiveEnd;
            StartTimeText = "00:00";
            EndTimeText = "23:59";
        }
        else
        {
            EndDate = item.EndLocal.Date;
            StartTimeText = item.StartLocal.ToString("HH:mm");
            EndTimeText = item.EndLocal.ToString("HH:mm");
        }

        ValidationError = null;
        OnPropertyChanged(nameof(IsEditingExisting));
        OnPropertyChanged(nameof(EditorTitle));
        ((AsyncRelayCommand)DeleteCommand).RaiseCanExecuteChanged();
    }

    public async Task<bool> SaveAsync()
    {
        ValidationError = null;
        if (string.IsNullOrWhiteSpace(Summary))
        {
            ValidationError = "일정 제목을 입력하세요.";
            return false;
        }

        DateTime startLocal;
        DateTime endLocal;

        if (IsAllDay)
        {
            if (EndDate.Date < StartDate.Date)
            {
                ValidationError = "종료 날짜는 시작 날짜보다 빠를 수 없습니다.";
                return false;
            }

            startLocal = StartDate.Date;
            // Store exclusive end date for Google Calendar all-day convention.
            endLocal = EndDate.Date.AddDays(1);
        }
        else
        {
            if (!TryParseTime(StartTimeText, out var startTime))
            {
                ValidationError = "시작 시간 형식이 올바르지 않습니다 (예: 09:30).";
                return false;
            }

            if (!TryParseTime(EndTimeText, out var endTime))
            {
                ValidationError = "종료 시간 형식이 올바르지 않습니다 (예: 10:30).";
                return false;
            }

            startLocal = StartDate.Date.Add(startTime);
            endLocal = EndDate.Date.Add(endTime);

            if (endLocal < startLocal)
            {
                ValidationError = "종료 일시는 시작 일시보다 빠를 수 없습니다.";
                return false;
            }
        }

        IsBusy = true;
        try
        {
            var item = new CalendarEventItem
            {
                LocalId = _editingLocalId ?? Guid.NewGuid().ToString("N"),
                RemoteId = _editingRemoteId,
                Summary = Summary.Trim(),
                Description = string.IsNullOrWhiteSpace(Description) ? null : Description.Trim(),
                StartLocal = startLocal,
                EndLocal = endLocal,
                IsAllDay = IsAllDay
            };

            var saved = await _cacheStore.UpsertLocalEventAsync(item, enqueueSync: true).ConfigureAwait(true);
            _editingLocalId = saved.LocalId;
            _editingRemoteId = saved.RemoteId;

            await LoadEventsAsync().ConfigureAwait(true);
            OnPropertyChanged(nameof(IsEditingExisting));
            OnPropertyChanged(nameof(EditorTitle));
            ((AsyncRelayCommand)DeleteCommand).RaiseCanExecuteChanged();

            if (_triggerSyncCallback is not null)
            {
                _ = _triggerSyncCallback();
            }

            SavedAndShouldClose?.Invoke(this, EventArgs.Empty);
            return true;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<bool> DeleteAsync()
    {
        if (string.IsNullOrWhiteSpace(_editingLocalId))
        {
            return false;
        }

        IsBusy = true;
        try
        {
            var deleted = await _cacheStore.DeleteLocalEventAsync(_editingLocalId, enqueueSync: true).ConfigureAwait(true);
            if (!deleted)
            {
                return false;
            }

            PrepareNewEvent();
            await LoadEventsAsync().ConfigureAwait(true);

            if (_triggerSyncCallback is not null)
            {
                _ = _triggerSyncCallback();
            }

            return true;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static bool TryParseTime(string text, out TimeSpan result)
    {
        return TimeSpan.TryParseExact(
            text.Trim(),
            [@"h\:mm", @"hh\:mm"],
            CultureInfo.InvariantCulture,
            out result);
    }
}
