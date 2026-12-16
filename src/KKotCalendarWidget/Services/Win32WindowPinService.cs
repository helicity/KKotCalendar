using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using KKotCalendarWidget.Models;

namespace KKotCalendarWidget.Services;

public sealed class Win32WindowPinService : IWindowPinService
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;

    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const uint GW_HWNDPREV = 3;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    private HwndSource? _hwndSource;
    private bool _keepAtBottom;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        var helper = new WindowInteropHelper(window);
        if (helper.Handle == IntPtr.Zero)
        {
            window.SourceInitialized += (_, _) => HookWindow(window);
        }
        else
        {
            HookWindow(window);
        }
    }

    public void ApplyPinState(Window window, WidgetSettings settings)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(settings);

        // UI translucency is removed per spec: keep full window opacity (empty background pixels are 0-alpha transparent).
        window.Opacity = 1.0;
        window.WindowStyle = WindowStyle.None;
        window.ResizeMode = ResizeMode.NoResize;

        // Note: Never mutate window.ShowInTaskbar at runtime in WPF; doing so destroys and recreates the Win32 HWND,
        // breaking active hooks/hotkeys. Instead, adjust WS_EX_TOOLWINDOW directly on the existing HWND below.
        if (settings.IsPinned)
        {
            window.Topmost = settings.PinBehavior == PinBehaviorMode.AlwaysOnTop;
            _keepAtBottom = settings.PinBehavior == PinBehaviorMode.DesktopBottom;
        }
        else
        {
            window.Topmost = false;
            _keepAtBottom = false;
        }

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var exStyle = GetWindowExStyle(hwnd);
        if (settings.IsPinned)
        {
            exStyle |= WS_EX_TOOLWINDOW;
            exStyle &= ~WS_EX_APPWINDOW;
        }
        else
        {
            exStyle &= ~WS_EX_TOOLWINDOW;
            exStyle |= WS_EX_APPWINDOW;
        }
        SetWindowExStyle(hwnd, exStyle);

        var insertAfter = settings.IsPinned
            ? settings.PinBehavior switch
            {
                PinBehaviorMode.AlwaysOnTop => HWND_TOPMOST,
                PinBehaviorMode.DesktopBottom => GetDesktopInsertAfter(hwnd),
                _ => HWND_NOTOPMOST
            }
            : HWND_NOTOPMOST;

        if (settings.IsPinned && settings.PinBehavior == PinBehaviorMode.DesktopBottom)
        {
            // Ensure topmost flag is cleared before placing directly above the desktop shell window.
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        SetWindowPos(
            hwnd,
            insertAfter,
            0,
            0,
            0,
            0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    public void SetClickThrough(IntPtr hwnd, bool clickThrough)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var exStyle = GetWindowExStyle(hwnd);
        var hasTransparent = (exStyle & WS_EX_TRANSPARENT) != 0;
        if (hasTransparent == clickThrough)
        {
            return;
        }

        if (clickThrough)
        {
            exStyle |= WS_EX_TRANSPARENT;
        }
        else
        {
            exStyle &= ~WS_EX_TRANSPARENT;
        }

        SetWindowExStyle(hwnd, exStyle);
    }

    public Rect ClampToWorkingArea(double left, double top, double width, double height)
    {
        var safeWidth = Math.Max(380, double.IsFinite(width) ? width : 860);
        var safeHeight = Math.Max(300, double.IsFinite(height) ? height : 640);

        var workArea = SystemParameters.VirtualScreenWidth > 0 && SystemParameters.VirtualScreenHeight > 0
            ? new Rect(
                SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth,
                SystemParameters.VirtualScreenHeight)
            : SystemParameters.WorkArea;

        safeWidth = Math.Min(safeWidth, workArea.Width);
        safeHeight = Math.Min(safeHeight, workArea.Height);

        var safeLeft = double.IsFinite(left) ? left : SystemParameters.WorkArea.Left + 80;
        var safeTop = double.IsFinite(top) ? top : SystemParameters.WorkArea.Top + 60;

        safeLeft = Math.Clamp(safeLeft, workArea.Left, Math.Max(workArea.Left, workArea.Right - safeWidth));
        safeTop = Math.Clamp(safeTop, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - safeHeight));

        return new Rect(safeLeft, safeTop, safeWidth, safeHeight);
    }

    private void HookWindow(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && _keepAtBottom && lParam != IntPtr.Zero)
        {
            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            var desktopInsertAfter = GetDesktopInsertAfter(hwnd);
            if (desktopInsertAfter != hwnd)
            {
                pos.hwndInsertAfter = desktopInsertAfter;
                Marshal.StructureToPtr(pos, lParam, false);
            }
        }

        return IntPtr.Zero;
    }

    private static IntPtr GetDesktopInsertAfter(IntPtr selfHwnd)
    {
        var progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero)
        {
            return HWND_NOTOPMOST;
        }

        var prev = GetWindow(progman, GW_HWNDPREV);
        while (prev == selfHwnd && prev != IntPtr.Zero)
        {
            prev = GetWindow(prev, GW_HWNDPREV);
        }

        return prev != IntPtr.Zero ? prev : HWND_TOP;
    }

    private static nint GetWindowExStyle(IntPtr hwnd)
    {
        return IntPtr.Size == 8
            ? GetWindowLongPtr64(hwnd, GWL_EXSTYLE)
            : GetWindowLong32(hwnd, GWL_EXSTYLE);
    }

    private static void SetWindowExStyle(IntPtr hwnd, nint exStyle)
    {
        if (IntPtr.Size == 8)
        {
            SetWindowLongPtr64(hwnd, GWL_EXSTYLE, exStyle);
        }
        else
        {
            SetWindowLong32(hwnd, GWL_EXSTYLE, (int)exStyle);
        }
    }
}
