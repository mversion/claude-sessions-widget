using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ClaudeSessions;

/// <summary>
/// Docks a window to the left or right edge of a monitor as a Windows "app bar", the way the taskbar docks:
/// the space is reserved, so maximised windows fit beside it. All sizes in here are real pixels.
/// </summary>
sealed class DockBar
{
    readonly Window _window;
    IntPtr _hwnd;
    uint _callback, _taskbarCreated;
    bool _registered, _fullscreen, _placing;
    Rect _reserved;

    /// <summary>Width reserved, in WPF units; the monitor's scaling is applied here.</summary>
    public double Width { get; set; } = 320;
    /// <summary>Width shown. Wider than what is reserved, the rest lies over the windows beside it.</summary>
    public double ShownWidth { get; set; } = 320;
    /// <summary>Device name such as \\.\DISPLAY2. Null, or one that is gone: the monitor the window is on.</summary>
    public string? Monitor { get; set; }
    public bool Right { get; set; }
    public bool Active => _registered;

    public DockBar(Window window) => _window = window;

    /// <summary>Call once the window has a handle.</summary>
    public void Attach()
    {
        _hwnd = new WindowInteropHelper(_window).Handle;
        _callback = RegisterWindowMessage("ClaudeSessionsAppBar");
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        HwndSource.FromHwnd(_hwnd)?.AddHook(Hook);
        _window.DpiChanged += (_, _) => Later();
    }

    public void Dock()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (!_registered)
        {
            var d = Data();
            d.uCallbackMessage = _callback;
            _registered = SHAppBarMessage(ABM_NEW, ref d) != IntPtr.Zero;
            _reserved = default;
            _fullscreen = false;
        }
        Place();
    }

    /// <summary>Gives the space back to the other windows.</summary>
    public void Undock()
    {
        if (!_registered) return;
        _registered = false;
        var d = Data();
        SHAppBarMessage(ABM_REMOVE, ref d);
    }

    /// <summary>The next monitor from left to right, wrapping round.</summary>
    public string? NextMonitor()
    {
        var all = Monitors().OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top).ToList();
        if (all.Count == 0) return null;
        return all[(all.FindIndex(m => m.Name == Current().Name) + 1) % all.Count].Name;
    }

    public static int MonitorCount => Monitors().Count;

    /// <summary>True when the pointer is on this window, and nothing (a full-screen game, say) covers it there.</summary>
    public bool HasCursor() => GetCursorPos(out var c) && GetAncestor(WindowFromPoint(c), GA_ROOT) == _hwnd;

    /// <summary>True when no other window covers the middle of this one.</summary>
    public bool IsInFront()
    {
        if (!GetWindowRect(_hwnd, out var r)) return false;
        var at = WindowFromPoint(new Point { X = (r.Left + r.Right) / 2, Y = (r.Top + r.Bottom) / 2 });
        return at == _hwnd || GetAncestor(at, GA_ROOT) == _hwnd;
    }

    void Place()
    {
        if (!_registered || _placing) return;
        _placing = true;
        try
        {
            var m = Current();
            // Kept when the chosen monitor is only away (asleep, unplugged), so the bar returns with it.
            Monitor ??= m.Name;
            int width = (int)Math.Round(Width * m.Dpi / 96.0);
            var d = Data();
            d.uEdge = Right ? ABE_RIGHT : ABE_LEFT;
            d.rc = m.Bounds;
            FitWidth(ref d.rc, width);
            // Windows moves the rectangle clear of the taskbar and other bars; the width stays ours.
            SHAppBarMessage(ABM_QUERYPOS, ref d);
            FitWidth(ref d.rc, width);
            if (!d.rc.Equals(_reserved))
            {
                SHAppBarMessage(ABM_SETPOS, ref d);
                _reserved = d.rc;
            }
            var shown = _reserved;
            FitWidth(ref shown, (int)Math.Round(ShownWidth * m.Dpi / 96.0));
            SetWindowPos(_hwnd, _fullscreen ? HWND_BOTTOM : HWND_TOPMOST, shown.Left, shown.Top,
                shown.Right - shown.Left, _reserved.Bottom - _reserved.Top, SWP_NOACTIVATE);
        }
        finally
        {
            _placing = false;
        }
    }

    void FitWidth(ref Rect r, int width)
    {
        if (Right) r.Left = r.Right - width;
        else r.Right = r.Left + width;
    }

    void Later() => _window.Dispatcher.BeginInvoke(Place);

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (!_registered) return IntPtr.Zero;
        if ((uint)msg == _callback)
        {
            if ((int)wParam == ABN_POSCHANGED) Later();
            else if ((int)wParam == ABN_FULLSCREENAPP)
            {
                // Step behind a full-screen video or game, and come back after it.
                _fullscreen = lParam != IntPtr.Zero;
                SetWindowPos(_hwnd, _fullscreen ? HWND_BOTTOM : HWND_TOPMOST, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
            }
            handled = true;
        }
        else if ((uint)msg == _taskbarCreated)
        {
            // Explorer restarted and forgot every bar.
            _registered = false;
            _window.Dispatcher.BeginInvoke(Dock);
        }
        else if (msg == WM_DISPLAYCHANGE)
        {
            _reserved = default;
            Later();
        }
        else if (msg == WM_WINDOWPOSCHANGING && !_placing && _reserved.Bottom > _reserved.Top)
        {
            // When space is reserved, Windows slides the windows there aside, and can take this one for one of them.
            // Hold the spot; the width stays free for the resize drag.
            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            bool sizes = (pos.flags & SWP_NOSIZE) == 0;
            if (sizes) pos.cy = _reserved.Bottom - _reserved.Top;
            // On the right, a new width moves the left edge.
            if (Right && sizes) pos.flags &= ~SWP_NOMOVE;
            if ((pos.flags & SWP_NOMOVE) == 0)
            {
                int width = sizes ? pos.cx : GetWindowRect(_hwnd, out var now) ? now.Right - now.Left : _reserved.Right - _reserved.Left;
                (pos.x, pos.y) = (Right ? _reserved.Right - width : _reserved.Left, _reserved.Top);
            }
            Marshal.StructureToPtr(pos, lParam, false);
        }
        else if (msg == WM_ACTIVATE || msg == WM_WINDOWPOSCHANGED)
        {
            var d = Data();
            SHAppBarMessage(msg == WM_ACTIVATE ? ABM_ACTIVATE : ABM_WINDOWPOSCHANGED, ref d);
        }
        return IntPtr.Zero;
    }

    APPBARDATA Data() => new() { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = _hwnd };

    // ---------- monitors ----------

    readonly record struct Screen(string Name, Rect Bounds, uint Dpi, bool Primary);

    /// <summary>A monitor as the settings window draws it.</summary>
    public readonly record struct ScreenInfo(string Name, int Left, int Top, int Width, int Height, bool Primary, bool Chosen);

    public List<ScreenInfo> Screens()
    {
        var chosen = Current().Name;
        return Monitors().Select(m => new ScreenInfo(m.Name, m.Bounds.Left, m.Bounds.Top, m.Bounds.Right - m.Bounds.Left,
            m.Bounds.Bottom - m.Bounds.Top, m.Primary, m.Name == chosen)).ToList();
    }

    Screen Current()
    {
        var named = Monitors().FirstOrDefault(m => m.Name == Monitor);
        return named.Name != null ? named : Describe(MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST));
    }

    static List<Screen> Monitors()
    {
        var list = new List<Screen>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Rect _, IntPtr _) =>
        {
            list.Add(Describe(h));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    static Screen Describe(IntPtr monitor)
    {
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>(), szDevice = "" };
        GetMonitorInfo(monitor, ref info);
        if (GetDpiForMonitor(monitor, 0, out uint dpi, out _) != 0) dpi = 96;
        return new Screen(info.szDevice, info.rcMonitor, dpi, (info.dwFlags & MONITORINFOF_PRIMARY) != 0);
    }

    // ---------- Win32 ----------

    const uint ABM_NEW = 0, ABM_REMOVE = 1, ABM_QUERYPOS = 2, ABM_SETPOS = 3, ABM_ACTIVATE = 6, ABM_WINDOWPOSCHANGED = 9;
    const uint ABE_LEFT = 0, ABE_RIGHT = 2, MONITORINFOF_PRIMARY = 1;
    const int ABN_POSCHANGED = 1, ABN_FULLSCREENAPP = 2;
    const int WM_ACTIVATE = 0x0006, WM_WINDOWPOSCHANGING = 0x0046, WM_WINDOWPOSCHANGED = 0x0047, WM_DISPLAYCHANGE = 0x007E;
    const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10;
    const uint MONITOR_DEFAULTTONEAREST = 2, GA_ROOT = 2;
    static readonly IntPtr HWND_BOTTOM = 1, HWND_TOPMOST = -1;

    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPOS { public IntPtr hwnd, after; public int x, y, cx, cy; public uint flags; }

    [StructLayout(LayoutKind.Sequential)]
    struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public Rect rc;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public Rect rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    delegate bool MonitorProc(IntPtr monitor, IntPtr dc, ref Rect rect, IntPtr data);

    [DllImport("shell32.dll")] static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFOEX info);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr h, int type, out uint x, out uint y);
}
