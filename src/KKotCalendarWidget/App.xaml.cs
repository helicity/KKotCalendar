using System.Windows;
using KKotCalendarWidget.Services;
using KKotCalendarWidget.ViewModels;
using KKotCalendarWidget.Views;

namespace KKotCalendarWidget;

public partial class App : Application
{
    private TrayIconService? _trayIconService;
    private DesktopMousePassThroughService? _mousePassThroughService;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ISettingsService settingsService = new JsonSettingsService();
        ILocalCacheStore cacheStore = new JsonLocalCacheStore();
        ICalendarSyncService syncService = new GoogleCalendarSyncService(cacheStore, settingsService);
        IWindowPinService pinService = new Win32WindowPinService();
        _mousePassThroughService = new DesktopMousePassThroughService(pinService);
        _trayIconService = new TrayIconService();

        var mainViewModel = new MainWindowViewModel(settingsService, cacheStore, syncService);
        var mainWindow = new MainWindow(
            mainViewModel,
            settingsService,
            cacheStore,
            syncService,
            pinService,
            _mousePassThroughService,
            _trayIconService);

        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mousePassThroughService?.Dispose();
        _trayIconService?.Dispose();
        base.OnExit(e);
    }
}
