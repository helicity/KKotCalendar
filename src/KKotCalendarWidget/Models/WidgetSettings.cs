using System;

namespace KKotCalendarWidget.Models;

public enum PinBehaviorMode
{
    AlwaysOnTop,
    DesktopBottom,
    Normal
}

public enum CalendarViewMode
{
    Month,
    Week,
    Year
}

public class WidgetSettings
{
    public const int MinVisibleRows = 2;
    public const int MaxVisibleRows = 8;
    public const int DefaultVisibleRows = 6;

    public bool IsPinned { get; set; }
    public PinBehaviorMode PinBehavior { get; set; } = PinBehaviorMode.AlwaysOnTop;
    public bool AllowDragWhenPinned { get; set; }
    public bool ClickThroughWhenPinned { get; set; }

    public double WindowLeft { get; set; } = 120;
    public double WindowTop { get; set; } = 80;
    public double WindowWidth { get; set; } = 860;
    public double WindowHeight { get; set; } = 640;
    public double WindowOpacity { get; set; } = 1.0;

    public int VisibleRowCount { get; set; } = DefaultVisibleRows;
    public DayOfWeek FirstDayOfWeek { get; set; } = DayOfWeek.Sunday;
    public CalendarViewMode ActiveViewMode { get; set; } = CalendarViewMode.Month;

    public int SyncIntervalMinutes { get; set; } = 5;
    public string SelectedCalendarId { get; set; } = "primary";
    public string? GoogleClientSecretsPath { get; set; }
    public string? GoogleClientId { get; set; }
    public string? GoogleClientSecret { get; set; }

    public void Normalize()
    {
        VisibleRowCount = Math.Clamp(VisibleRowCount, MinVisibleRows, MaxVisibleRows);
        WindowOpacity = 1.0;
        WindowWidth = Math.Max(380, double.IsFinite(WindowWidth) ? WindowWidth : 860);
        WindowHeight = Math.Max(300, double.IsFinite(WindowHeight) ? WindowHeight : 640);
        if (!double.IsFinite(WindowLeft)) WindowLeft = 120;
        if (!double.IsFinite(WindowTop)) WindowTop = 80;
        SyncIntervalMinutes = Math.Clamp(SyncIntervalMinutes, 1, 120);
        if (string.IsNullOrWhiteSpace(SelectedCalendarId))
        {
            SelectedCalendarId = "primary";
        }
    }

    public WidgetSettings Clone()
    {
        return new WidgetSettings
        {
            IsPinned = IsPinned,
            PinBehavior = PinBehavior,
            AllowDragWhenPinned = AllowDragWhenPinned,
            ClickThroughWhenPinned = ClickThroughWhenPinned,
            WindowLeft = WindowLeft,
            WindowTop = WindowTop,
            WindowWidth = WindowWidth,
            WindowHeight = WindowHeight,
            WindowOpacity = WindowOpacity,
            VisibleRowCount = VisibleRowCount,
            FirstDayOfWeek = FirstDayOfWeek,
            ActiveViewMode = ActiveViewMode,
            SyncIntervalMinutes = SyncIntervalMinutes,
            SelectedCalendarId = SelectedCalendarId,
            GoogleClientSecretsPath = GoogleClientSecretsPath,
            GoogleClientId = GoogleClientId,
            GoogleClientSecret = GoogleClientSecret
        };
    }
}
