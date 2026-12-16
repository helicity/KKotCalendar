using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using KKotCalendarWidget.Models;
using KKotCalendarWidget.Services;
using KKotCalendarWidget.ViewModels;
using Microsoft.Win32;

namespace KKotCalendarWidget.Views;

public partial class MainWindow : Window
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_TOGGLE_PIN = 9001;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint VK_P = 0x50;
    private const double ResizeHitMargin = 8.0;

    private readonly MainWindowViewModel _viewModel;
    private readonly ISettingsService _settingsService;
    private readonly ILocalCacheStore _cacheStore;
    private readonly ICalendarSyncService _syncService;
    private readonly IWindowPinService _pinService;
    private readonly DesktopMousePassThroughService _mousePassThroughService;
    private readonly TrayIconService _trayIconService;
    private readonly DispatcherTimer _boundsSaveTimer;

    private bool _isRestoringBounds;
    private bool _hotKeyRegistered;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public MainWindow(
        MainWindowViewModel viewModel,
        ISettingsService settingsService,
        ILocalCacheStore cacheStore,
        ICalendarSyncService syncService,
        IWindowPinService pinService,
        DesktopMousePassThroughService mousePassThroughService,
        TrayIconService trayIconService)
    {
        InitializeComponent();

        _viewModel = viewModel;
        _settingsService = settingsService;
        _cacheStore = cacheStore;
        _syncService = syncService;
        _pinService = pinService;
        _mousePassThroughService = mousePassThroughService;
        _trayIconService = trayIconService;

        DataContext = _viewModel;

        _boundsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _boundsSaveTimer.Tick += async (_, _) =>
        {
            _boundsSaveTimer.Stop();
            await SaveCurrentBoundsAsync();
        };

        _viewModel.PinSettingsApplied += OnPinSettingsApplied;
        _viewModel.AuthStateChanged += OnAuthStateChanged;
        _viewModel.EventEditorRequested += OnEventEditorRequested;
        _viewModel.SettingsRequested += OnSettingsRequested;

        _pinService.Attach(this);

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        LocationChanged += OnBoundsChanged;
        SizeChanged += OnBoundsChanged;
        Closing += OnClosing;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var source = HwndSource.FromHwnd(hwnd);
            source?.AddHook(HotKeyWndProc);
            _hotKeyRegistered = RegisterHotKey(hwnd, HOTKEY_TOGGLE_PIN, MOD_CONTROL | MOD_ALT, VK_P);

            _mousePassThroughService.Attach(
                this,
                IsPointInInteractiveChrome,
                TryGetButtonFallbackAction,
                TryGetDayCellDateAtScreenPoint,
                OpenDateEditorFromHook);
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeAsync();
        RestoreWindowBounds(_settingsService.Current);
        _pinService.ApplyPinState(this, _settingsService.Current);
        _mousePassThroughService.RefreshHitTestAtCursor();

        _trayIconService.Initialize(
            () => _viewModel.IsPinned,
            () => _viewModel.IsAuthenticated,
            () => Dispatcher.Invoke(async () => await _viewModel.TogglePinAsync()),
            () => Dispatcher.Invoke(OpenSettingsDialog),
            () => Dispatcher.Invoke(async () => await _viewModel.SyncNowAsync()),
            () => Dispatcher.Invoke(async () => await _viewModel.DisconnectGoogleAsync()),
            () => Dispatcher.Invoke(ActivateFromTray),
            () => Dispatcher.Invoke(Close));
    }

    private void RestoreWindowBounds(WidgetSettings settings)
    {
        _isRestoringBounds = true;
        try
        {
            var clamped = _pinService.ClampToWorkingArea(
                settings.WindowLeft,
                settings.WindowTop,
                settings.WindowWidth,
                settings.WindowHeight);

            Left = clamped.Left;
            Top = clamped.Top;
            Width = clamped.Width;
            Height = clamped.Height;
        }
        finally
        {
            _isRestoringBounds = false;
        }
    }

    private void OnPinSettingsApplied(object? sender, WidgetSettings settings)
    {
        _pinService.ApplyPinState(this, settings);
        _trayIconService.UpdatePinState(settings.IsPinned);
        // Re-evaluate after layout updates (e.g. ExitButton collapsing shifts button positions).
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, _mousePassThroughService.RefreshHitTestAtCursor);
    }

    private void OnAuthStateChanged(object? sender, bool isAuthenticated)
    {
        _trayIconService.UpdateAuthState(isAuthenticated);
    }

    private void OnBoundsChanged(object? sender, EventArgs e)
    {
        if (_isRestoringBounds || !IsLoaded || WindowState != WindowState.Normal)
        {
            return;
        }

        _boundsSaveTimer.Stop();
        _boundsSaveTimer.Start();
    }

    private Task SaveCurrentBoundsAsync()
    {
        return _viewModel.SaveWindowBoundsAsync(Left, Top, Width, Height);
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _boundsSaveTimer.Stop();
        await SaveCurrentBoundsAsync();

        _mousePassThroughService.Dispose();

        if (_hotKeyRegistered)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                UnregisterHotKey(hwnd, HOTKEY_TOGGLE_PIN);
            }
            _hotKeyRegistered = false;
        }

        _trayIconService.Dispose();
    }

    private IntPtr HotKeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_TOGGLE_PIN)
        {
            _ = _viewModel.TogglePinAsync();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private bool IsPointInInteractiveChrome(int screenX, int screenY)
    {
        if (IsPointInsideAlwaysActiveButton(screenX, screenY))
        {
            return true;
        }

        // In Pin mode, ONLY the Pin, Today, Prev, Next, Sync, and Settings buttons are interactive;
        // everything else (empty header, borders, calendar grid) passes single-clicks & drags through.
        if (_viewModel.IsPinned)
        {
            return false;
        }

        // In Edit mode (Pin OFF), also allow Exit button, dragging the header, and 8px outer resize edges.
        if (IsPointInsideElement(HeaderDragZone, screenX, screenY))
        {
            return true;
        }

        try
        {
            var local = PointFromScreen(new Point(screenX, screenY));
            if (local.X < 0 || local.Y < 0 || local.X > ActualWidth || local.Y > ActualHeight)
            {
                return false;
            }

            return local.X <= ResizeHitMargin ||
                   local.X >= ActualWidth - ResizeHitMargin ||
                   local.Y <= ResizeHitMargin ||
                   local.Y >= ActualHeight - ResizeHitMargin;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private bool IsPointInsideAlwaysActiveButton(int screenX, int screenY)
    {
        return IsPointInsideElement(PinToggleButton, screenX, screenY) ||
               IsPointInsideElement(TodayButton, screenX, screenY) ||
               IsPointInsideElement(PrevPeriodButton, screenX, screenY) ||
               IsPointInsideElement(NextPeriodButton, screenX, screenY) ||
               IsPointInsideElement(SyncButton, screenX, screenY) ||
               IsPointInsideElement(SettingsButton, screenX, screenY);
    }

    private Action? TryGetButtonFallbackAction(int screenX, int screenY)
    {
        if (IsPointInsideElement(PinToggleButton, screenX, screenY))
        {
            return () => ExecuteButtonCommand(PinToggleButton);
        }

        if (IsPointInsideElement(TodayButton, screenX, screenY))
        {
            return () => ExecuteButtonCommand(TodayButton);
        }

        if (IsPointInsideElement(PrevPeriodButton, screenX, screenY))
        {
            return () => ExecuteButtonCommand(PrevPeriodButton);
        }

        if (IsPointInsideElement(NextPeriodButton, screenX, screenY))
        {
            return () => ExecuteButtonCommand(NextPeriodButton);
        }

        if (IsPointInsideElement(SyncButton, screenX, screenY))
        {
            return () => ExecuteButtonCommand(SyncButton);
        }

        if (IsPointInsideElement(SettingsButton, screenX, screenY))
        {
            return () => ExecuteButtonCommand(SettingsButton);
        }

        if (!_viewModel.IsPinned && IsPointInsideElement(ExitButton, screenX, screenY))
        {
            return Close;
        }

        return null;
    }

    private static void ExecuteButtonCommand(Button button)
    {
        if (button.Command is { } cmd && cmd.CanExecute(button.CommandParameter))
        {
            cmd.Execute(button.CommandParameter);
        }
    }

    private static bool IsPointInsideElement(FrameworkElement element, int screenX, int screenY)
    {
        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return false;
        }

        try
        {
            var local = element.PointFromScreen(new Point(screenX, screenY));
            return local.X >= 0 && local.X <= element.ActualWidth &&
                   local.Y >= 0 && local.Y <= element.ActualHeight;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private DateTime? TryGetDayCellDateAtScreenPoint(int screenX, int screenY)
    {
        var monthView = FindVisualChild<MonthGridView>(CalendarViewHost);
        return monthView?.TryGetDateAtScreenPoint(screenX, screenY);
    }

    private void OpenDateEditorFromHook(DateTime date)
    {
        if (OwnedWindows.Count > 0)
        {
            return;
        }

        OnEventEditorRequested(this, (date, null));
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && _viewModel.CanDragWindow)
        {
            DragMove();
        }
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ActivateFromTray()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Show();
        Activate();
    }

    private void OnEventEditorRequested(object? sender, (DateTime Date, CalendarEventItem? Event) args)
    {
        var editorVm = new EventEditorViewModel(
            _cacheStore,
            args.Date,
            args.Event,
            triggerSyncCallback: () =>
            {
                if (_syncService.CurrentStatus.IsAuthenticated)
                {
                    return _viewModel.SyncNowAsync();
                }
                return Task.CompletedTask;
            });

        var dialog = new EventEditorWindow(editorVm)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OnSettingsRequested(object? sender, EventArgs e)
    {
        OpenSettingsDialog();
    }

    private void OpenSettingsDialog()
    {
        var settingsVm = new SettingsViewModel(
            _settingsService,
            _syncService,
            browseSecretsFileFunc: () =>
            {
                var picker = new OpenFileDialog
                {
                    Title = "Google OAuth credentials.json 선택",
                    Filter = "JSON 파일 (*.json)|*.json|모든 파일 (*.*)|*.*"
                };
                return picker.ShowDialog(this) == true ? picker.FileName : null;
            });

        var dialog = new SettingsWindow(settingsVm)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void ResizeLeft_DragDelta(object sender, DragDeltaEventArgs e) => ResizeHorizontal(e.HorizontalChange, fromLeft: true);
    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e) => ResizeHorizontal(e.HorizontalChange, fromLeft: false);
    private void ResizeTop_DragDelta(object sender, DragDeltaEventArgs e) => ResizeVertical(e.VerticalChange, fromTop: true);
    private void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e) => ResizeVertical(e.VerticalChange, fromTop: false);

    private void ResizeTopLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeHorizontal(e.HorizontalChange, fromLeft: true);
        ResizeVertical(e.VerticalChange, fromTop: true);
    }

    private void ResizeTopRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeHorizontal(e.HorizontalChange, fromLeft: false);
        ResizeVertical(e.VerticalChange, fromTop: true);
    }

    private void ResizeBottomLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeHorizontal(e.HorizontalChange, fromLeft: true);
        ResizeVertical(e.VerticalChange, fromTop: false);
    }

    private void ResizeBottomRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeHorizontal(e.HorizontalChange, fromLeft: false);
        ResizeVertical(e.VerticalChange, fromTop: false);
    }

    private void ResizeHorizontal(double delta, bool fromLeft)
    {
        if (!_viewModel.IsEditMode)
        {
            return;
        }

        if (fromLeft)
        {
            var newWidth = Math.Max(MinWidth, Width - delta);
            var actualDelta = Width - newWidth;
            Left += actualDelta;
            Width = newWidth;
        }
        else
        {
            Width = Math.Max(MinWidth, Width + delta);
        }
    }

    private void ResizeVertical(double delta, bool fromTop)
    {
        if (!_viewModel.IsEditMode)
        {
            return;
        }

        if (fromTop)
        {
            var newHeight = Math.Max(MinHeight, Height - delta);
            var actualDelta = Height - newHeight;
            Top += actualDelta;
            Height = newHeight;
        }
        else
        {
            Height = Math.Max(MinHeight, Height + delta);
        }
    }
}
