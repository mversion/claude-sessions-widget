using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using Forms = System.Windows.Forms;

namespace ClaudeSessions;

public partial class App : Application
{
    Mutex? _single;
    Forms.NotifyIcon? _tray;
    MainWindow? _window;
    EventWaitHandle? _launched;
    RegisteredWaitHandle? _launchedWait;
    IntPtr _iconHandle;
    string _iconKey = "";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _single = new Mutex(true, @"Local\ClaudeSessionsWidget", out bool first);
        _launched = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClaudeSessionsWidgetShow");
        if (!first)
        {
            // Started again, from a shortcut or a pinned icon: have the running one come forward.
            _launched.Set();
            Shutdown();
            return;
        }

        var settings = Settings.Load();
        _window = new MainWindow(settings);
        _window.CountsChanged += UpdateTray;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show / hide", null, (_, _) => _window.ToggleVisible());
        menu.Items.Add("Open Claude", null, (_, _) => ClaudeApp.Activate());
        menu.Items.Add("Settings…", null, (_, _) => _window.OpenSettings());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());
        _tray = new Forms.NotifyIcon { Text = "Claude sessions", ContextMenuStrip = menu, Visible = true };
        _tray.MouseClick += (_, a) => { if (a.Button == Forms.MouseButtons.Left) _window.ToggleVisible(); };
        UpdateTray(0, 0);

        _launchedWait = ThreadPool.RegisterWaitForSingleObject(_launched,
            (_, _) => Dispatcher.BeginInvoke(() => _window.ShowWidget()), null, Timeout.Infinite, false);

        // Only at sign-in does it stay hidden; opened by hand, it shows.
        _window.Start(stayHidden: Array.IndexOf(e.Args, Settings.StartupArgument) >= 0);
    }

    void UpdateTray(int needs, int working)
    {
        if (_tray == null) return;
        var text = needs > 0 ? $"Claude: {needs} need{(needs == 1 ? "s" : "")} you" : "Claude sessions";
        if (working > 0) text += $", {working} working";
        _tray.Text = text.Length > 63 ? text[..63] : text;

        var color = needs > 0 ? Color.FromArgb(0xF2, 0xB3, 0x3D)
            : working > 0 ? Color.FromArgb(0x5A, 0xA9, 0xFF)
            : Color.FromArgb(0xD9, 0x77, 0x57);
        var key = color.ToArgb().ToString();
        if (key == _iconKey) return;
        _iconKey = key;

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var halo = new SolidBrush(Color.FromArgb(90, color));
            using var dot = new SolidBrush(color);
            g.FillEllipse(halo, 1, 1, 30, 30);
            g.FillEllipse(dot, 7, 7, 18, 18);
        }
        var h = bmp.GetHicon();
        var old = _iconHandle;
        _tray.Icon = Icon.FromHandle(h);
        _iconHandle = h;
        if (old != IntPtr.Zero) DestroyIcon(old);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _window?.ReleaseDock();
        _launchedWait?.Unregister(null);
        _launched?.Dispose();
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        if (_iconHandle != IntPtr.Zero) DestroyIcon(_iconHandle);
        _single?.Dispose();
        base.OnExit(e);
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
}
