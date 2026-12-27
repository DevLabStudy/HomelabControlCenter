using System;
using System.Diagnostics;
using System.Drawing;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace HomelabControlCenter;

public sealed class WindowsIntegrationService : IDisposable
{
    private const string StartupKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "HomelabControlCenter";
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _showItem;

    public static bool StartWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupKeyPath, false);
            return key?.GetValue(StartupValueName) is string;
        }
    }

    public static void SetStartWithWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(StartupKeyPath, true);
        if (enabled)
        {
            string executable = Environment.ProcessPath
                ?? Process.GetCurrentProcess().MainModule?.FileName
                ?? throw new InvalidOperationException("Nie udało się ustalić ścieżki do aplikacji.");
            key.SetValue(StartupValueName, $"\"{executable}\"");
        }
        else
        {
            key.DeleteValue(StartupValueName, false);
        }
    }

    private static Icon? LoadTrayIcon()
    {
        try
        {
            var resourceInfo = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/devlab_icon.ico"));
            if (resourceInfo?.Stream != null)
            {
                using var stream = resourceInfo.Stream;
                var smallSize = WinForms.SystemInformation.SmallIconSize;
                return new Icon(stream, smallSize);
            }
        }
        catch
        {
            // Fallback do ikony osadzonej w pliku wykonywalnym.
        }

        string? exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
        return string.IsNullOrEmpty(exePath) ? null : Icon.ExtractAssociatedIcon(exePath);
    }

    public void InitializeTray(Action showWindow, Action exitApplication)
    {
        _trayIcon?.Dispose();
        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "Homelab Control Center",
            Visible = true,
            ContextMenuStrip = new WinForms.ContextMenuStrip()
        };

        _showItem = new WinForms.ToolStripMenuItem("Otwórz Homelab Control Center", null, (_, _) => showWindow());
        _showItem.Font = new Font(_showItem.Font, FontStyle.Bold);
        _trayIcon.ContextMenuStrip.Items.Add(_showItem);
        _trayIcon.ContextMenuStrip.Items.Add(new WinForms.ToolStripSeparator());
        _trayIcon.ContextMenuStrip.Items.Add(
            new WinForms.ToolStripMenuItem("Zamknij", null, (_, _) => exitApplication()));
        _trayIcon.DoubleClick += (_, _) => showWindow();
    }

    public void ShowNotification(string title, string message)
    {
        if (_trayIcon == null)
            return;
        _trayIcon.BalloonTipTitle = title;
        _trayIcon.BalloonTipText = message;
        _trayIcon.ShowBalloonTip(3000);
    }

    public void Dispose()
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _showItem?.Dispose();
    }
}
