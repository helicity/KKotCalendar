using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using KKotCalendarWidget.Models;

namespace KKotCalendarWidget.ViewModels;

/// <summary>
/// Abstraction for calendar views (Month, Week, Year) so additional view modes can plug into MainWindowViewModel.
/// </summary>
public interface ICalendarViewModel : INotifyPropertyChanged
{
    CalendarViewMode ViewMode { get; }
    DateTime AnchorDate { get; }
    string PeriodTitle { get; }

    ICommand NavigatePreviousCommand { get; }
    ICommand NavigateNextCommand { get; }
    ICommand NavigateTodayCommand { get; }

    event EventHandler<DateTime>? DateDoubleClicked;
    event EventHandler<(DateTime Date, CalendarEventItem Event)>? EventDoubleClicked;

    void ApplySettings(WidgetSettings settings);
    Task RefreshAsync(CancellationToken cancellationToken = default);
}
