using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using KKotCalendarWidget.Models;
using KKotCalendarWidget.Services;

namespace KKotCalendarWidget.ViewModels;

public sealed class MainWindowViewModel : ObservableObject
{
    private readonly ISettingsService _settingsService;
    private readonly ILocalCacheStore _cacheStore;
    private readonly ICalendarSyncService _syncService;
    private readonly DispatcherTimer _pollingTimer;

    private ICalendarViewModel _currentCalendarView;
    private bool _isPinned;
    private bool _allowDragWhenPinned;
    private string _syncStatusText = "초기화 중...";
    private string? _lastSyncError;
    private string? _signedInEmail;
    private bool _isSyncing;
    private bool _isAuthenticated;
    private int _pendingSyncCount;

    public ICalendarViewModel CurrentCalendarView
    {
        get => _currentCalendarView;
        private set => SetProperty(ref _currentCalendarView, value);
    }

    public MonthGridViewModel MonthGridView { get; }

    public bool IsPinned
    {
        get => _isPinned;
        private set
        {
            if (SetProperty(ref _isPinned, value))
            {
                OnPropertyChanged(nameof(IsEditMode));
                OnPropertyChanged(nameof(CanDragWindow));
                OnPropertyChanged(nameof(PinButtonTooltip));
                OnPropertyChanged(nameof(ModeBadgeText));
            }
        }
    }

    public bool IsEditMode => !IsPinned;

    public bool AllowDragWhenPinned
    {
        get => _allowDragWhenPinned;
        private set
        {
            if (SetProperty(ref _allowDragWhenPinned, value))
            {
                OnPropertyChanged(nameof(CanDragWindow));
            }
        }
    }

    public bool CanDragWindow => !IsPinned || AllowDragWhenPinned;

    public string PinButtonTooltip => IsPinned
        ? "Pin 해제 (편집 모드로 전환, Ctrl+Alt+P)"
        : "Pin 고정 (위젯 모드로 전환, Ctrl+Alt+P)";

    public string ModeBadgeText => IsPinned
        ? "위젯 고정 · 달력 클릭 통과"
        : "편집 모드 · 크기/이동 가능";

    public string SyncStatusText
    {
        get => _syncStatusText;
        private set => SetProperty(ref _syncStatusText, value);
    }

    public string? LastSyncError
    {
        get => _lastSyncError;
        private set => SetProperty(ref _lastSyncError, value);
    }

    public string? SignedInEmail
    {
        get => _signedInEmail;
        private set => SetProperty(ref _signedInEmail, value);
    }

    public bool IsSyncing
    {
        get => _isSyncing;
        private set => SetProperty(ref _isSyncing, value);
    }

    public bool IsAuthenticated
    {
        get => _isAuthenticated;
        private set
        {
            if (SetProperty(ref _isAuthenticated, value))
            {
                ((AsyncRelayCommand)DisconnectGoogleCommand).RaiseCanExecuteChanged();
            }
        }
    }

    public int PendingSyncCount
    {
        get => _pendingSyncCount;
        private set => SetProperty(ref _pendingSyncCount, value);
    }

    public ICommand TogglePinCommand { get; }
    public ICommand SyncNowCommand { get; }
    public ICommand DisconnectGoogleCommand { get; }
    public ICommand OpenSettingsCommand { get; }
    public ICommand AddEventForSelectedDateCommand { get; }
    public ICommand PreviousPeriodCommand => CurrentCalendarView.NavigatePreviousCommand;
    public ICommand NextPeriodCommand => CurrentCalendarView.NavigateNextCommand;
    public ICommand TodayCommand => CurrentCalendarView.NavigateTodayCommand;

    public event EventHandler<WidgetSettings>? PinSettingsApplied;
    public event EventHandler<bool>? AuthStateChanged;
    public event EventHandler<(DateTime Date, CalendarEventItem? Event)>? EventEditorRequested;
    public event EventHandler? SettingsRequested;

    public MainWindowViewModel(
        ISettingsService settingsService,
        ILocalCacheStore cacheStore,
        ICalendarSyncService syncService)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _cacheStore = cacheStore ?? throw new ArgumentNullException(nameof(cacheStore));
        _syncService = syncService ?? throw new ArgumentNullException(nameof(syncService));

        MonthGridView = new MonthGridViewModel(_cacheStore, _settingsService.Current);
        _currentCalendarView = MonthGridView;

        MonthGridView.DateDoubleClicked += (_, date) => EventEditorRequested?.Invoke(this, (date, null));
        MonthGridView.EventDoubleClicked += (_, tuple) => EventEditorRequested?.Invoke(this, (tuple.Date, tuple.Event));

        TogglePinCommand = new AsyncRelayCommand(TogglePinAsync);
        SyncNowCommand = new AsyncRelayCommand(SyncNowAsync);
        DisconnectGoogleCommand = new AsyncRelayCommand(DisconnectGoogleAsync, () => IsAuthenticated);
        OpenSettingsCommand = new RelayCommand(() => SettingsRequested?.Invoke(this, EventArgs.Empty));
        AddEventForSelectedDateCommand = new RelayCommand(() =>
        {
            var date = MonthGridView.SelectedDate ?? DateTime.Today;
            EventEditorRequested?.Invoke(this, (date, null));
        });

        _settingsService.SettingsChanged += OnSettingsChanged;
        _cacheStore.CacheUpdated += OnCacheUpdated;
        _syncService.StatusChanged += OnSyncStatusChanged;

        _pollingTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(Math.Max(1, _settingsService.Current.SyncIntervalMinutes))
        };
        _pollingTimer.Tick += async (_, _) => await SyncNowAsync();
    }

    public async Task InitializeAsync()
    {
        var loaded = await _settingsService.LoadAsync().ConfigureAwait(true);
        ApplySettingsState(loaded);

        await CurrentCalendarView.RefreshAsync().ConfigureAwait(true);
        await _syncService.InitializeAsync().ConfigureAwait(true);
        OnSyncStatusChanged(this, _syncService.CurrentStatus);

        _pollingTimer.Start();

        if (_syncService.CurrentStatus.IsAuthenticated)
        {
            _ = SyncNowAsync();
        }
    }

    public async Task TogglePinAsync()
    {
        var next = _settingsService.Current.Clone();
        next.IsPinned = !next.IsPinned;
        await _settingsService.SaveAsync(next).ConfigureAwait(true);
    }

    public async Task SaveWindowBoundsAsync(double left, double top, double width, double height)
    {
        var current = _settingsService.Current;
        if (Math.Abs(current.WindowLeft - left) < 0.5 &&
            Math.Abs(current.WindowTop - top) < 0.5 &&
            Math.Abs(current.WindowWidth - width) < 0.5 &&
            Math.Abs(current.WindowHeight - height) < 0.5)
        {
            return;
        }

        var updated = current.Clone();
        updated.WindowLeft = left;
        updated.WindowTop = top;
        updated.WindowWidth = width;
        updated.WindowHeight = height;
        await _settingsService.SaveAsync(updated).ConfigureAwait(true);
    }

    public async Task SyncNowAsync()
    {
        await _syncService.SyncNowAsync().ConfigureAwait(true);
        await CurrentCalendarView.RefreshAsync().ConfigureAwait(true);
    }

    public async Task DisconnectGoogleAsync()
    {
        await _syncService.DisconnectAsync().ConfigureAwait(true);
    }

    private void OnSettingsChanged(object? sender, WidgetSettings settings)
    {
        RunOnUiThread(() => ApplySettingsState(settings));
    }

    private void ApplySettingsState(WidgetSettings settings)
    {
        IsPinned = settings.IsPinned;
        AllowDragWhenPinned = settings.AllowDragWhenPinned;

        _pollingTimer.Interval = TimeSpan.FromMinutes(Math.Clamp(settings.SyncIntervalMinutes, 1, 120));
        CurrentCalendarView.ApplySettings(settings);
        PinSettingsApplied?.Invoke(this, settings);
    }

    private void OnCacheUpdated(object? sender, EventArgs e)
    {
        _ = CurrentCalendarView.RefreshAsync();
    }

    private void OnSyncStatusChanged(object? sender, SyncStatusSnapshot snapshot)
    {
        RunOnUiThread(() =>
        {
            IsSyncing = snapshot.State == SyncStateKind.Syncing;
            IsAuthenticated = snapshot.IsAuthenticated;
            SignedInEmail = snapshot.SignedInEmail;
            SyncStatusText = snapshot.StatusText;
            PendingSyncCount = snapshot.PendingQueueCount;
            LastSyncError = snapshot.LastError;
            AuthStateChanged?.Invoke(this, snapshot.IsAuthenticated);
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
