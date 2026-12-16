using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using KKotCalendarWidget.Models;
using KKotCalendarWidget.Services;

namespace KKotCalendarWidget.ViewModels;

public sealed record PinModeOption(PinBehaviorMode Mode, string DisplayName, string Description);
public sealed record FirstDayOption(DayOfWeek Day, string DisplayName);

public sealed class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settingsService;
    private readonly ICalendarSyncService _syncService;
    private readonly Func<string?>? _browseSecretsFileFunc;

    private int _visibleRowCount;
    private DayOfWeek _firstDayOfWeek;
    private PinBehaviorMode _pinBehavior;
    private int _syncIntervalMinutes;
    private string _selectedCalendarId = "primary";
    private string _googleClientSecretsPath = string.Empty;
    private string _googleClientId = string.Empty;
    private string _googleClientSecret = string.Empty;
    private bool _isGoogleConnected;
    private string _googleStatusText = string.Empty;
    private string? _signedInEmail;
    private string? _statusBanner;

    public IReadOnlyList<int> RowCountOptions { get; } = Enumerable
        .Range(WidgetSettings.MinVisibleRows, WidgetSettings.MaxVisibleRows - WidgetSettings.MinVisibleRows + 1)
        .ToList();

    public IReadOnlyList<PinModeOption> PinBehaviorOptions { get; } =
    [
        new(PinBehaviorMode.AlwaysOnTop, "항상 위 (Topmost)", "다른 창 위에 위젯을 항상 고정합니다."),
        new(PinBehaviorMode.DesktopBottom, "바탕화면 고정 (Desktop Bottom)", "다른 창 뒤의 바탕화면 레이어에 위젯을 유지합니다."),
        new(PinBehaviorMode.Normal, "일반 창 (Normal)", "기본 창 순서를 유지하되 테두리만 1px 표시합니다.")
    ];

    public IReadOnlyList<FirstDayOption> FirstDayOptions { get; } =
    [
        new(DayOfWeek.Sunday, "일요일 시작"),
        new(DayOfWeek.Monday, "월요일 시작")
    ];

    public int VisibleRowCount
    {
        get => _visibleRowCount;
        set => SetProperty(ref _visibleRowCount, Math.Clamp(value, WidgetSettings.MinVisibleRows, WidgetSettings.MaxVisibleRows));
    }

    public DayOfWeek FirstDayOfWeek
    {
        get => _firstDayOfWeek;
        set => SetProperty(ref _firstDayOfWeek, value);
    }

    public PinBehaviorMode PinBehavior
    {
        get => _pinBehavior;
        set => SetProperty(ref _pinBehavior, value);
    }

    public int SyncIntervalMinutes
    {
        get => _syncIntervalMinutes;
        set => SetProperty(ref _syncIntervalMinutes, Math.Clamp(value, 1, 120));
    }

    public string SelectedCalendarId
    {
        get => _selectedCalendarId;
        set => SetProperty(ref _selectedCalendarId, value);
    }

    public string GoogleClientSecretsPath
    {
        get => _googleClientSecretsPath;
        set => SetProperty(ref _googleClientSecretsPath, value);
    }

    public string GoogleClientId
    {
        get => _googleClientId;
        set => SetProperty(ref _googleClientId, value);
    }

    public string GoogleClientSecret
    {
        get => _googleClientSecret;
        set => SetProperty(ref _googleClientSecret, value);
    }

    public bool IsGoogleConnected
    {
        get => _isGoogleConnected;
        private set
        {
            if (SetProperty(ref _isGoogleConnected, value))
            {
                ((AsyncRelayCommand)ConnectGoogleCommand).RaiseCanExecuteChanged();
                ((AsyncRelayCommand)DisconnectGoogleCommand).RaiseCanExecuteChanged();
            }
        }
    }

    public string GoogleStatusText
    {
        get => _googleStatusText;
        private set => SetProperty(ref _googleStatusText, value);
    }

    public string? SignedInEmail
    {
        get => _signedInEmail;
        private set => SetProperty(ref _signedInEmail, value);
    }

    public string? StatusBanner
    {
        get => _statusBanner;
        private set => SetProperty(ref _statusBanner, value);
    }

    public ICommand SaveCommand { get; }
    public ICommand BrowseSecretsCommand { get; }
    public ICommand ConnectGoogleCommand { get; }
    public ICommand DisconnectGoogleCommand { get; }

    public event EventHandler? SettingsSaved;

    public SettingsViewModel(
        ISettingsService settingsService,
        ICalendarSyncService syncService,
        Func<string?>? browseSecretsFileFunc = null)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _syncService = syncService ?? throw new ArgumentNullException(nameof(syncService));
        _browseSecretsFileFunc = browseSecretsFileFunc;

        SaveCommand = new AsyncRelayCommand(SaveAsync);
        BrowseSecretsCommand = new RelayCommand(BrowseSecrets);
        ConnectGoogleCommand = new AsyncRelayCommand(ConnectGoogleAsync);
        DisconnectGoogleCommand = new AsyncRelayCommand(DisconnectGoogleAsync, () => IsGoogleConnected);

        LoadFromCurrent();
        SyncStatusUpdated(_syncService.CurrentStatus);
        _syncService.StatusChanged += (_, s) => SyncStatusUpdated(s);
    }

    public void LoadFromCurrent()
    {
        var s = _settingsService.Current;
        VisibleRowCount = s.VisibleRowCount;
        FirstDayOfWeek = s.FirstDayOfWeek;
        PinBehavior = s.PinBehavior;
        SyncIntervalMinutes = s.SyncIntervalMinutes;
        SelectedCalendarId = s.SelectedCalendarId;
        GoogleClientSecretsPath = s.GoogleClientSecretsPath ?? string.Empty;
        GoogleClientId = s.GoogleClientId ?? string.Empty;
        GoogleClientSecret = s.GoogleClientSecret ?? string.Empty;
    }

    public async Task SaveAsync()
    {
        var updated = BuildUpdatedSettings();
        await _settingsService.SaveAsync(updated).ConfigureAwait(true);
        StatusBanner = "설정이 저장되었습니다.";
        SettingsSaved?.Invoke(this, EventArgs.Empty);
    }

    private WidgetSettings BuildUpdatedSettings()
    {
        var updated = _settingsService.Current.Clone();
        updated.VisibleRowCount = VisibleRowCount;
        updated.FirstDayOfWeek = FirstDayOfWeek;
        updated.PinBehavior = PinBehavior;
        updated.WindowOpacity = 1.0;
        updated.SyncIntervalMinutes = SyncIntervalMinutes;
        updated.SelectedCalendarId = string.IsNullOrWhiteSpace(SelectedCalendarId) ? "primary" : SelectedCalendarId.Trim();
        updated.GoogleClientSecretsPath = string.IsNullOrWhiteSpace(GoogleClientSecretsPath) ? null : GoogleClientSecretsPath.Trim();
        updated.GoogleClientId = string.IsNullOrWhiteSpace(GoogleClientId) ? null : GoogleClientId.Trim();
        updated.GoogleClientSecret = string.IsNullOrWhiteSpace(GoogleClientSecret) ? null : GoogleClientSecret.Trim();
        updated.Normalize();
        return updated;
    }

    private void BrowseSecrets()
    {
        var selected = _browseSecretsFileFunc?.Invoke();
        if (!string.IsNullOrWhiteSpace(selected))
        {
            GoogleClientSecretsPath = selected;
        }
    }

    private async Task ConnectGoogleAsync()
    {
        StatusBanner = null;
        await _settingsService.SaveAsync(BuildUpdatedSettings()).ConfigureAwait(true);
        var ok = await _syncService.ConnectAsync().ConfigureAwait(true);
        StatusBanner = ok
            ? $"OIDC + PKCE 인증 완료{(string.IsNullOrWhiteSpace(SignedInEmail) ? "" : $" ({SignedInEmail})")}"
            : _syncService.CurrentStatus.LastError ?? "Google OIDC 인증에 실패했습니다.";
    }

    private async Task DisconnectGoogleAsync()
    {
        await _syncService.DisconnectAsync().ConfigureAwait(true);
        StatusBanner = "Google 인증이 해제되고 토큰이 폐기되었습니다.";
    }

    private void SyncStatusUpdated(SyncStatusSnapshot snapshot)
    {
        IsGoogleConnected = snapshot.IsAuthenticated;
        SignedInEmail = snapshot.SignedInEmail;
        GoogleStatusText = snapshot.StatusText;
    }
}
