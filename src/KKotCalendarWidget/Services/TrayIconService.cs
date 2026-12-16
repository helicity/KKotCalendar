using System;
using System.Drawing;
using System.Runtime.InteropServices;
using WinForms = System.Windows.Forms;

namespace KKotCalendarWidget.Services;

public sealed class TrayIconService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private WinForms.NotifyIcon? _notifyIcon;
    private WinForms.ToolStripMenuItem? _pinMenuItem;
    private WinForms.ToolStripMenuItem? _disconnectMenuItem;
    private Icon? _generatedIcon;

    public void Initialize(
        Func<bool> isPinnedGetter,
        Func<bool> isAuthenticatedGetter,
        Action togglePinAction,
        Action openSettingsAction,
        Action syncNowAction,
        Action disconnectGoogleAction,
        Action activateWindowAction,
        Action exitAction)
    {
        if (_notifyIcon is not null)
        {
            return;
        }

        _generatedIcon = CreateCalendarIcon();

        var menu = new WinForms.ContextMenuStrip();
        var showItem = new WinForms.ToolStripMenuItem("위젯 앞으로 가져오기", null, (_, _) => activateWindowAction());
        _pinMenuItem = new WinForms.ToolStripMenuItem(
            isPinnedGetter() ? "Pin 해제 (편집 모드)" : "Pin 고정 (위젯 모드)",
            null,
            (_, _) => togglePinAction());
        var syncItem = new WinForms.ToolStripMenuItem("지금 동기화", null, (_, _) => syncNowAction());
        _disconnectMenuItem = new WinForms.ToolStripMenuItem(
            "Google 인증 해제",
            null,
            (_, _) => disconnectGoogleAction())
        {
            Enabled = isAuthenticatedGetter()
        };
        var settingsItem = new WinForms.ToolStripMenuItem("설정 열기", null, (_, _) => openSettingsAction());
        var exitItem = new WinForms.ToolStripMenuItem("종료", null, (_, _) => exitAction());

        menu.Items.Add(showItem);
        menu.Items.Add(_pinMenuItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(syncItem);
        menu.Items.Add(_disconnectMenuItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _generatedIcon,
            Text = "Desktop Calendar Widget",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => activateWindowAction();
    }

    public void UpdatePinState(bool isPinned)
    {
        if (_pinMenuItem is not null)
        {
            _pinMenuItem.Text = isPinned ? "Pin 해제 (편집 모드)" : "Pin 고정 (위젯 모드)";
        }
    }

    public void UpdateAuthState(bool isAuthenticated)
    {
        if (_disconnectMenuItem is not null)
        {
            _disconnectMenuItem.Enabled = isAuthenticated;
        }
    }

    public void Dispose()
    {
        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        _generatedIcon?.Dispose();
        _generatedIcon = null;
    }

    private static Icon CreateCalendarIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            using var bgBrush = new SolidBrush(Color.FromArgb(36, 41, 56));
            using var headerBrush = new SolidBrush(Color.FromArgb(99, 102, 241));
            using var textBrush = new SolidBrush(Color.White);
            using var font = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel);

            g.FillRectangle(bgBrush, 2, 4, 28, 26);
            g.FillRectangle(headerBrush, 2, 4, 28, 8);
            var dayText = DateTime.Today.Day.ToString();
            var size = g.MeasureString(dayText, font);
            g.DrawString(dayText, font, textBrush, (32 - size.Width) / 2f, 13);
        }

        var hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = Icon.FromHandle(hIcon);
            return (Icon)tempIcon.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }
}
