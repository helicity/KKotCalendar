using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace KKotCalendarWidget.Services;

/// <summary>
/// Enables full mouse click/drag pass-through across the calendar widget while keeping
/// interactive regions (Pin, navigation, sync, settings, and edit-mode drag/resize) clickable and
/// detecting double-clicks on date cells via a low-level mouse hook.
/// </summary>
public sealed class DesktopMousePassThroughService : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MOUSEWHEEL = 0x020A;

    private const uint GW_HWNDNEXT = 2;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int SM_CXDOUBLECLK = 36;
    private const int SM_CYDOUBLECLK = 37;
    private const int DWMWA_CLOAKED = 14;

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left;
        public int top;
        public int right;
        public int bottom;

        public bool IsEmpty => right <= left || bottom <= top;
        public bool Contains(int x, int y) => !IsEmpty && x >= left && x < right && y >= top && y < bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr GetTopWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    private readonly IWindowPinService _pinService;
    private LowLevelMouseProc? _hookDelegate;
    private IntPtr _hookHandle;
    private Window? _window;

    private Func<int, int, bool>? _isInteractivePointFunc;
    private Func<int, int, Action?>? _tryGetButtonFallbackActionFunc;
    private Func<int, int, DateTime?>? _tryGetDayCellDateFunc;
    private Action<DateTime>? _onDateDoubleClick;

    private bool _isClickThrough = true;
    private bool _hasLastClick;
    private uint _lastClickTime;
    private int _lastClickX;
    private int _lastClickY;
    private DateTime _lastClickDate;

    public DesktopMousePassThroughService(IWindowPinService pinService)
    {
        _pinService = pinService ?? throw new ArgumentNullException(nameof(pinService));
    }

    public void Attach(
        Window window,
        Func<int, int, bool> isInteractivePointFunc,
        Func<int, int, Action?> tryGetButtonFallbackActionFunc,
        Func<int, int, DateTime?> tryGetDayCellDateFunc,
        Action<DateTime> onDateDoubleClick)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _isInteractivePointFunc = isInteractivePointFunc;
        _tryGetButtonFallbackActionFunc = tryGetButtonFallbackActionFunc;
        _tryGetDayCellDateFunc = tryGetDayCellDateFunc;
        _onDateDoubleClick = onDateDoubleClick;

        var hwnd = GetWindowHandle();
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        _isClickThrough = true;
        _pinService.SetClickThrough(hwnd, true);

        if (_hookHandle == IntPtr.Zero)
        {
            _hookDelegate = HookCallback;
            _hookHandle = SetWindowsHookEx(WH_MOUSE_LL, _hookDelegate, GetModuleHandle(null), 0);
        }

        RefreshHitTestAtCursor();
    }

    public void RefreshHitTestAtCursor()
    {
        var hwnd = GetWindowHandle();
        if (hwnd == IntPtr.Zero || _window is null || !_window.IsVisible)
        {
            return;
        }

        if (_window.OwnedWindows.Count > 0 || !GetCursorPos(out var pt))
        {
            SetClickThroughCached(hwnd, true);
            return;
        }

        if (!GetWindowRect(hwnd, out var winRect) || !winRect.Contains(pt.x, pt.y))
        {
            SetClickThroughCached(hwnd, true);
            return;
        }

        var isInteractive = (_isInteractivePointFunc?.Invoke(pt.x, pt.y) ?? false) &&
                            !IsOccludedByAnotherWindow(hwnd, pt.x, pt.y);
        SetClickThroughCached(hwnd, !isInteractive);
    }

    public static bool IsDoubleClickMatch(
        bool hasPreviousClick,
        uint previousTimeMs,
        int previousX,
        int previousY,
        DateTime previousDate,
        uint currentTimeMs,
        int currentX,
        int currentY,
        DateTime currentDate,
        uint maxDoubleClickMs,
        int maxDeltaX,
        int maxDeltaY)
    {
        if (!hasPreviousClick || previousDate.Date != currentDate.Date)
        {
            return false;
        }

        var elapsed = unchecked(currentTimeMs - previousTimeMs);
        if (elapsed > maxDoubleClickMs)
        {
            return false;
        }

        return Math.Abs(currentX - previousX) <= maxDeltaX &&
               Math.Abs(currentY - previousY) <= maxDeltaY;
    }

    public void Dispose()
    {
        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }

        _hookDelegate = null;
    }

    private IntPtr GetWindowHandle()
    {
        return _window is null ? IntPtr.Zero : new WindowInteropHelper(_window).Handle;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        var hwnd = GetWindowHandle();
        if (nCode < 0 || hwnd == IntPtr.Zero || _window is null)
        {
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        var msg = wParam.ToInt32();
        if (msg is not (WM_MOUSEMOVE or WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_MOUSEWHEEL))
        {
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        if (!IsWindowVisible(hwnd) || _window.OwnedWindows.Count > 0)
        {
            _hasLastClick = false;
            SetClickThroughCached(hwnd, true);
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        var hookStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
        var pt = hookStruct.pt;

        if (!GetWindowRect(hwnd, out var winRect) || !winRect.Contains(pt.x, pt.y))
        {
            if (msg == WM_LBUTTONDOWN)
            {
                _hasLastClick = false;
            }
            SetClickThroughCached(hwnd, true);
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        if (msg == WM_MOUSEMOVE)
        {
            var isInteractive = (_isInteractivePointFunc?.Invoke(pt.x, pt.y) ?? false) &&
                                !IsOccludedByAnotherWindow(hwnd, pt.x, pt.y);
            SetClickThroughCached(hwnd, !isInteractive);
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        if (msg is WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_MOUSEWHEEL)
        {
            _hasLastClick = false;
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        // WM_LBUTTONDOWN inside window bounds:
        if (IsOccludedByAnotherWindow(hwnd, pt.x, pt.y))
        {
            _hasLastClick = false;
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        if (_isInteractivePointFunc?.Invoke(pt.x, pt.y) == true)
        {
            _hasLastClick = false;
            if (_isClickThrough)
            {
                // Click landed before a prior WM_MOUSEMOVE cleared WS_EX_TRANSPARENT:
                // dispatch the button action cleanly and clear click-through.
                var fallback = _tryGetButtonFallbackActionFunc?.Invoke(pt.x, pt.y);
                SetClickThroughCached(hwnd, false);
                if (fallback is not null)
                {
                    _window.Dispatcher.BeginInvoke(fallback);
                    return new IntPtr(1);
                }
            }

            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        // Non-interactive calendar area: pass single-click & drag through, only intercept date-cell double-click.
        SetClickThroughCached(hwnd, true);

        var clickedDate = _tryGetDayCellDateFunc?.Invoke(pt.x, pt.y);
        if (clickedDate is null)
        {
            _hasLastClick = false;
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        var maxDoubleClickMs = Math.Max(200u, GetDoubleClickTime());
        var maxDx = Math.Max(4, GetSystemMetrics(SM_CXDOUBLECLK));
        var maxDy = Math.Max(4, GetSystemMetrics(SM_CYDOUBLECLK));

        if (IsDoubleClickMatch(
                _hasLastClick,
                _lastClickTime,
                _lastClickX,
                _lastClickY,
                _lastClickDate,
                hookStruct.time,
                pt.x,
                pt.y,
                clickedDate.Value,
                maxDoubleClickMs,
                maxDx,
                maxDy))
        {
            _hasLastClick = false;
            var targetDate = clickedDate.Value;
            _window.Dispatcher.BeginInvoke(() => _onDateDoubleClick?.Invoke(targetDate));
            return new IntPtr(1);
        }

        _hasLastClick = true;
        _lastClickTime = hookStruct.time;
        _lastClickX = pt.x;
        _lastClickY = pt.y;
        _lastClickDate = clickedDate.Value;

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private void SetClickThroughCached(IntPtr hwnd, bool clickThrough)
    {
        if (_isClickThrough == clickThrough)
        {
            return;
        }

        _isClickThrough = clickThrough;
        _pinService.SetClickThrough(hwnd, clickThrough);
    }

    private static bool IsOccludedByAnotherWindow(IntPtr targetHwnd, int screenX, int screenY)
    {
        var current = GetTopWindow(IntPtr.Zero);
        var classNameBuffer = new StringBuilder(64);

        while (current != IntPtr.Zero)
        {
            if (current == targetHwnd)
            {
                return false;
            }

            if (IsWindowVisible(current) && !IsIconic(current) && !IsWindowCloaked(current))
            {
                var exStyle = GetWindowExStyle(current);
                if ((exStyle & WS_EX_TRANSPARENT) == 0 &&
                    GetWindowRect(current, out var rect) &&
                    rect.Contains(screenX, screenY))
                {
                    classNameBuffer.Clear();
                    _ = GetClassName(current, classNameBuffer, classNameBuffer.Capacity);
                    var className = classNameBuffer.ToString();

                    // Desktop shell windows sit behind desktop widgets and should never be treated as occluding.
                    if (!string.Equals(className, "Progman", StringComparison.Ordinal) &&
                        !string.Equals(className, "WorkerW", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            current = GetWindow(current, GW_HWNDNEXT);
        }

        return false;
    }

    private static bool IsWindowCloaked(IntPtr hwnd)
    {
        return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0;
    }

    private static nint GetWindowExStyle(IntPtr hwnd)
    {
        return IntPtr.Size == 8
            ? GetWindowLongPtr64(hwnd, GWL_EXSTYLE)
            : GetWindowLong32(hwnd, GWL_EXSTYLE);
    }
}
