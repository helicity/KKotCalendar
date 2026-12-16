using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using KKotCalendarWidget.Models;

namespace KKotCalendarWidget.Services;

public interface IWindowPinService
{
    void Attach(Window window);
    void ApplyPinState(Window window, WidgetSettings settings);
    void SetClickThrough(IntPtr hwnd, bool clickThrough);
    Rect ClampToWorkingArea(double left, double top, double width, double height);
}
