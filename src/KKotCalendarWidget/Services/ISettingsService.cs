using System;
using System.Threading;
using System.Threading.Tasks;
using KKotCalendarWidget.Models;

namespace KKotCalendarWidget.Services;

public interface ISettingsService
{
    WidgetSettings Current { get; }
    event EventHandler<WidgetSettings>? SettingsChanged;

    Task<WidgetSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(WidgetSettings settings, CancellationToken cancellationToken = default);
}
