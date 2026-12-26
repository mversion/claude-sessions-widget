using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ClaudeSessions;

public partial class MainWindow : Window
{
    /// <summary>Approximate height of one session row, for "scroll after N rows".</summary>
    const double RowHeight = 46;
    const int MaxResults = 60;
    /// <summary>Width of the strip a docked widget collapses to.</summary>
    /// <summary>Search reaches this far back, whatever Recent is set to.</summary>
    static readonly TimeSpan SearchWindow = TimeSpan.FromDays(60);

    readonly Settings _settings;
    readonly SessionStore _store = new();
    readonly DockBar _dock;
    readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(200) };
    readonly DispatcherTimer _notice = new() { Interval = TimeSpan.FromSeconds(2.5) };
    FileSystemWatcher? _watcher;
    string _snapshot = "";
    string _summary = "";
    HashSet<string> _needsYou = new();
    bool _firstLoad = true;
    bool _started;

    /// <summary>The collapsed strip is open because the mouse is on it.</summary>
    bool _peek;
    /// <summary>Just collapsed with the mouse still on it: stay a strip until the mouse has left.</summary>
    bool _mustLeave;
    DateTime? _changing;
    readonly DispatcherTimer _peekWatch = new() { Interval = TimeSpan.FromMilliseconds(60) };
    int _openMenus;
    bool _searchOpen;
    List<SessionItem> _items = new();
    SettingsWindow? _settingsWindow;

    /// <summary>Raised after each refresh: (sessions needing input, sessions working).</summary>
    public event Action<int, int>? CountsChanged;

    public MainWindow(Settings settings)
    {
        _settings = settings;
        InitializeComponent();
        _dock = new DockBar(this) { Monitor = settings.DockMonitor };

        _poll.Tick += (_, _) => Refresh();
        _tick.Tick += (_, _) => { foreach (var i in _items) i.Tick(); };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Refresh(); };
        _notice.Tick += (_, _) => { _notice.Stop(); Summary.Text = _summary; };

        SourceInitialized += (_, _) =>
        {
            _dock.Attach();
            PlaceWindow();
            ApplySettings();
        };
        _peekWatch.Tick += (_, _) => WatchPeek();
        AddHandler(ContextMenu.OpenedEvent, new RoutedEventHandler((_, _) => _openMenus++));
        AddHandler(ContextMenu.ClosedEvent, new RoutedEventHandler((_, _) => _openMenus = Math.Max(0, _openMenus - 1)));
        // Alt+F4 hides it, like the tray icon does. Exit is in the menus.
        Closing += (_, e) => { e.Cancel = true; HideWidget(); };
        Loaded += (_, _) =>
        {
            Refresh();
            StartWatcher();
            _poll.Start();
            _tick.Start();
        };
    }

    /// <summary>Re-reads everything the settings control. Called at start and by the settings window.</summary>
    public void ApplySettings()
    {
        if (!_settings.Docked) EndPeek();
        UpdatePinButton();
        if (_settings.ShowSearch) _searchOpen = true;
        UpdateSearchRow();
        ApplyLayout();
        _snapshot = "";
        if (IsLoaded) Refresh();
    }

    // ---------- data ----------

    void StartWatcher()
    {
        try
        {
            Directory.CreateDirectory(SessionStore.StateDir);
            _watcher = new FileSystemWatcher(SessionStore.StateDir, "*.json")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
            };
            void Kick() => Dispatcher.BeginInvoke(() => { _debounce.Stop(); _debounce.Start(); });
            _watcher.Changed += (_, _) => Kick();
            _watcher.Created += (_, _) => Kick();
            _watcher.Deleted += (_, _) => Kick();
            _watcher.Renamed += (_, _) => Kick();
            _watcher.EnableRaisingEvents = true;
        }
        catch
        {
            // The 3 s poll keeps us current anyway.
        }
    }

    public void Refresh()
    {
        var all = _store.Load(SearchWindow);
        var recentCutoff = DateTimeOffset.Now - TimeSpan.FromDays(_settings.RecentDays);
        var sessions = all.Where(s => s.Kind != Kind.Recent || s.Since >= recentCutoff).ToList();
        var query = SearchBox.Text.Trim();

        var snapshot = string.Join("\n", all
            .OrderBy(s => s.Id)
            .Select(s => $"{s.Id}|{s.Kind}|{s.Title}|{s.Project}|{s.Detail}|{s.Since.ToUnixTimeSeconds()}|{s.Ended}|{s.Archived}|{s.LocalId}"));
        snapshot += $"\n{query}\n{_store.DesktopSessions.Count}";
        if (snapshot == _snapshot) return;
        _snapshot = snapshot;

        var sections = query.Length > 0 ? SearchSections(query, all) : NormalSections(sessions);

        _items = sections.SelectMany(s => s.Items).ToList();
        SectionList.ItemsSource = sections;
        EmptyText.Text = query.Length > 0 ? "No sessions match." : $"No Claude sessions in the last {_settings.RecentDays} days.";
        EmptyText.Visibility = sections.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        int needs = sessions.Count(s => s.Kind is Kind.Attention or Kind.Waiting);
        int attention = sessions.Count(s => s.Kind == Kind.Attention);
        int working = sessions.Count(s => s.Kind == Kind.Working);
        UpdateHeader(needs, attention, working, sessions.Count(s => s.Kind == Kind.Stalled));
        CountsChanged?.Invoke(needs, working);

        // Pop up when a session newly needs input.
        var nowNeeds = sessions.Where(s => s.Kind is Kind.Attention or Kind.Waiting).Select(s => s.Id).ToHashSet();
        bool newOne = nowNeeds.Except(_needsYou).Any();
        _needsYou = nowNeeds;
        if (newOne && !_firstLoad && _settings.PopUpWhenNeeded) PopUp();
        _firstLoad = false;
    }

    List<Section> NormalSections(List<SessionInfo> sessions)
    {
        var sections = new List<Section>();
        foreach (var key in _settings.SectionOrder)
        {
            if (_settings.HiddenSections.Contains(key)) continue;
            IEnumerable<SessionInfo> items = key switch
            {
                "NeedsYou" => sessions.Where(s => s.Kind is Kind.Attention or Kind.Waiting)
                    .OrderBy(s => s.Kind).ThenByDescending(s => s.Since),
                "Working" => sessions.Where(s => s.Kind is Kind.Working or Kind.Stalled)
                    .OrderBy(s => s.Kind).ThenByDescending(s => s.Since),
                "Open" => sessions.Where(s => s.Kind == Kind.Idle).OrderByDescending(s => s.Since),
                _ => sessions.Where(s => s.Kind == Kind.Recent).OrderByDescending(s => s.Since).Take(_settings.RecentCount),
            };
            var list = items.Select(s => new SessionItem(s)).ToList();
            if (list.Count == 0) continue;
            bool recent = key == "Recent";
            sections.Add(new Section
            {
                Name = Settings.SectionTitle(key).ToUpperInvariant(),
                Items = list,
                Collapsible = recent,
                Expanded = !recent || _settings.RecentExpanded,
                MaxListHeight = recent && !_settings.Docked ? _settings.RecentVisibleRows * RowHeight : double.PositiveInfinity,
            });
        }
        return sections;
    }

    List<Section> SearchSections(string query, List<SessionInfo> all)
    {
        var known = all.Select(s => s.Id).ToHashSet();
        var candidates = all.Concat(_store.DesktopOnly(known));
        var hits = candidates
            .Select(s => (s, score: Fuzzy.Score(query, s)))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score)
            .ThenBy(x => x.s.Kind == Kind.Recent ? 1 : 0)
            .ThenByDescending(x => x.s.Since)
            .Take(MaxResults)
            .Select(x => new SessionItem(x.s))
            .ToList();
        return hits.Count == 0 ? new List<Section>() : new List<Section> { new() { Name = "RESULTS", Items = hits } };
    }

    void UpdateHeader(int needs, int attention, int working, int stalled)
    {
        var parts = new List<string>();
        if (needs > 0) parts.Add($"{needs} need{(needs == 1 ? "s" : "")} you");
        if (working > 0) parts.Add($"{working} working");
        if (parts.Count == 0) parts.Add(stalled > 0 ? $"{stalled} quiet" : "all quiet");
        _summary = string.Join(" · ", parts);
        if (!_notice.IsEnabled) Summary.Text = _summary;

        Brush color = attention > 0 ? Palette.Attention
            : needs > 0 ? Palette.Waiting
            : working > 0 ? Palette.Working
            : new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x57));
        HeaderDot.Fill = color;
        HeaderHalo.Fill = color;
        HeaderHalo.Opacity = needs > 0 ? 0.3 : 0.15;
        StripDot.Fill = color;
        StripHalo.Fill = color;
        StripHalo.Opacity = HeaderHalo.Opacity;
        StripNeeds.Text = needs.ToString();
        StripNeeds.Foreground = attention > 0 ? Palette.Attention : Palette.Waiting;
        StripNeeds.Visibility = needs > 0 ? Visibility.Visible : Visibility.Collapsed;
        StripWorking.Text = working.ToString();
        StripWorking.Visibility = working > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void Notice(string text)
    {
        Summary.Text = text;
        _notice.Stop();
        _notice.Start();
    }

    // ---------- window placement and size ----------

    void PlaceWindow()
    {
        var area = SystemParameters.WorkArea;
        double left = _settings.Left ?? area.Right - Width - 8;
        double top = _settings.Top ?? area.Top + 8;
        // Keep it on a screen that still exists.
        var vLeft = SystemParameters.VirtualScreenLeft;
        var vTop = SystemParameters.VirtualScreenTop;
        var vRight = vLeft + SystemParameters.VirtualScreenWidth;
        var vBottom = vTop + SystemParameters.VirtualScreenHeight;
        if (left < vLeft - 40 || left > vRight - 120 || top < vTop - 20 || top > vBottom - 60)
        {
            left = area.Right - Width - 8;
            top = area.Top + 8;
        }
        Left = left;
        Top = top;
    }

    /// <summary>Scales what the strip shows to its width; the narrowest ones show the dot alone.</summary>
    void FitStrip(double width)
    {
        ExpandButton.Visibility = width >= 18 ? Visibility.Visible : Visibility.Collapsed;
        ExpandButton.Width = Math.Min(26, Math.Max(0, width - 4));
        StripHalo.Width = StripHalo.Height = Math.Min(18, width - 3);
        StripDot.Width = StripDot.Height = width >= 18 ? 9 : 5;
        StripCounts.Visibility = width >= 16 ? Visibility.Visible : Visibility.Collapsed;
        StripNeeds.FontSize = StripWorking.FontSize = width >= 32 ? 14 : width >= 22 ? 12 : 10;
    }

    void ApplyLayout()
    {
        bool docked = _settings.Docked, strip = docked && _settings.Collapsed && !_peek;
        Card.Margin = new Thickness(docked ? 0 : 12);
        Card.CornerRadius = new CornerRadius(docked ? 0 : 12);
        var inner = _settings.DockRight ? new Thickness(1, 0, 0, 0) : new Thickness(0, 0, 1, 0);
        Card.BorderThickness = docked ? inner : new Thickness(1);
        Card.Background = (Brush)FindResource(docked ? "DockedCard" : "FloatingCard");
        Card.Effect = docked ? null : (System.Windows.Media.Effects.Effect)FindResource("CardShadow");
        Card.Visibility = strip ? Visibility.Collapsed : Visibility.Visible;
        Strip.Visibility = strip ? Visibility.Visible : Visibility.Collapsed;
        FloatEdges.Visibility = docked ? Visibility.Collapsed : Visibility.Visible;
        DockEdge.Visibility = docked && !strip ? Visibility.Visible : Visibility.Collapsed;
        PinButton.Visibility = docked ? Visibility.Collapsed : Visibility.Visible;
        HideButton.Visibility = docked ? Visibility.Visible : Visibility.Collapsed;

        if (docked)
        {
            Body.Visibility = Visibility.Visible;
            bool right = _settings.DockRight;
            string expand = right ? "\uE76B" : "\uE76C", collapse = right ? "\uE76C" : "\uE76B";
            ExpandButton.Content = expand;
            // While the mouse holds it open, the same button offers to keep it open.
            CollapseButton.Content = _peek ? expand : collapse;
            Strip.BorderThickness = inner;
            DockEdge.HorizontalAlignment = right ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            CollapseButton.ToolTip = _peek ? "Keep open" : "Collapse to a thin strip";
            SizeToContent = SizeToContent.Manual;
            MinWidth = 0;
            Scroller.MaxHeight = double.PositiveInfinity;
            _dock.Right = right;
            FitStrip(_settings.StripWidth);
            _dock.Width = _settings.Collapsed ? _settings.StripWidth : _settings.DockWidth;
            _dock.ShownWidth = strip ? _settings.StripWidth : _settings.DockWidth;
            if (!IsVisible || !_started) return;
            Topmost = true;
            _dock.Dock();
            RememberMonitor();
            if (_settings.Collapsed) _peekWatch.Start();
            else _peekWatch.Stop();
            return;
        }

        if (_dock.Active)
        {
            _dock.Undock();
            PlaceWindow();
        }
        _peekWatch.Stop();
        Topmost = _settings.Topmost;
        MinWidth = 260;
        Width = _settings.Width;
        Body.Visibility = _settings.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapseButton.Content = _settings.Collapsed ? "\uE70D" : "\uE70E";
        CollapseButton.ToolTip = _settings.Collapsed ? "Expand" : "Collapse";

        if (_settings.Height is double h && !_settings.Collapsed)
        {
            SizeToContent = SizeToContent.Manual;
            Height = h;
            Scroller.MaxHeight = double.PositiveInfinity;
        }
        else
        {
            SizeToContent = SizeToContent.Height;
            Scroller.MaxHeight = Math.Max(200, SystemParameters.WorkArea.Height * 0.7);
        }
    }

    internal List<DockBar.ScreenInfo> DockScreens() => _dock.Screens();

    public void DockOn(string monitor)
    {
        _dock.Monitor = _settings.DockMonitor = monitor;
        _settings.Save();
        ApplyLayout();
    }

    void RememberMonitor()
    {
        if (_settings.DockMonitor == _dock.Monitor) return;
        _settings.DockMonitor = _dock.Monitor;
        _settings.Save();
    }

    /// <summary>Only the bar itself follows the drag; the other windows make room once it is let go.</summary>
    void ResizeDock(object sender, DragDeltaEventArgs e) =>
        Width = Math.Clamp(Width + (_settings.DockRight ? -e.HorizontalChange : e.HorizontalChange),
            Settings.MinDockWidth, Settings.MaxDockWidth);

    void ResizeDockDone(object sender, DragCompletedEventArgs e)
    {
        _settings.DockWidth = Math.Round(Width);
        _settings.Save();
        ApplyLayout();
        _settingsWindow?.SyncSize();
    }

    void ResizeLeft(object sender, DragDeltaEventArgs e)
    {
        var w = Math.Max(MinWidth, Width - e.HorizontalChange);
        Left += Width - w;
        Width = w;
    }

    void ResizeRight(object sender, DragDeltaEventArgs e) => Width = Math.Max(MinWidth, Width + e.HorizontalChange);

    void ResizeBottom(object sender, DragDeltaEventArgs e)
    {
        if (_settings.Collapsed) return;
        if (SizeToContent != SizeToContent.Manual)
        {
            // First height drag: stop following the content and take over the height.
            Height = ActualHeight;
            SizeToContent = SizeToContent.Manual;
            Scroller.MaxHeight = double.PositiveInfinity;
        }
        Height = Math.Max(MinHeight, Height + e.VerticalChange);
    }

    void ResizeBottomRight(object sender, DragDeltaEventArgs e)
    {
        ResizeRight(sender, e);
        ResizeBottom(sender, e);
    }

    void ResizeBottomLeft(object sender, DragDeltaEventArgs e)
    {
        ResizeLeft(sender, e);
        ResizeBottom(sender, e);
    }

    void ResizeDone(object sender, DragCompletedEventArgs e)
    {
        _settings.Width = Math.Round(Width);
        if (SizeToContent == SizeToContent.Manual && !_settings.Collapsed) _settings.Height = Math.Round(Height);
        _settings.Left = Left;
        _settings.Top = Top;
        _settings.Save();
        _settingsWindow?.SyncSize();
    }

    /// <summary>Back to growing with the content (from the settings window).</summary>
    public void FitHeight()
    {
        _settings.Height = null;
        _settings.Save();
        ApplyLayout();
    }

    void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            Collapse_Click(sender, e);
            return;
        }
        if (_settings.Docked) return;
        try { DragMove(); } catch (InvalidOperationException) { return; }
        _settings.Left = Left;
        _settings.Top = Top;
        _settings.Save();
    }

    void Pin_Click(object sender, RoutedEventArgs e)
    {
        _settings.Topmost = !_settings.Topmost;
        Topmost = _settings.Topmost;
        _settings.Save();
        UpdatePinButton();
        _settingsWindow?.SyncFromSettings();
    }

    void UpdatePinButton()
    {
        PinButton.Content = _settings.Topmost ? "\uE841" : "\uE718";
        PinButton.ToolTip = _settings.Topmost ? "Unpin (stop staying on top)" : "Keep on top";
        PinButton.Foreground = _settings.Topmost ? Palette.Waiting : (Brush)FindResource("TextDim");
    }

    void Collapse_Click(object sender, RoutedEventArgs e)
    {
        _settings.Collapsed = !_settings.Collapsed;
        _settings.Save();
        _mustLeave = _settings.Collapsed;
        EndPeek();
        ApplyLayout();
    }

    /// <summary>
    /// Opens the strip once the mouse has rested on it, and folds it away once the mouse has been off it for a moment.
    /// Asks where the pointer is: enter and leave events get lost when it crosses the thin strip quickly.
    /// </summary>
    void WatchPeek()
    {
        if (!_dock.Active || !_settings.Collapsed) return;
        bool on = _dock.HasCursor();
        if (_peek)
        {
            on = on || _openMenus > 0 || Mouse.Captured != null
                || (IsActive && SearchBox.IsKeyboardFocused && SearchBox.Text.Length > 0);
        }
        else if (_mustLeave)
        {
            _mustLeave = on;
            return;
        }
        if (on == _peek)
        {
            _changing = null;
            return;
        }
        // A short wait either way, so a mouse only passing by changes nothing.
        _changing ??= DateTime.Now;
        if (DateTime.Now - _changing < TimeSpan.FromMilliseconds(on ? 150 : 300)) return;
        _changing = null;
        _peek = on;
        ApplyLayout();
    }

    void EndPeek()
    {
        _peek = false;
        _changing = null;
    }

    void PopUp()
    {
        // Docked, it would push every other window aside; the dot and the tray icon change colour instead.
        if (_settings.Docked) return;
        if (!IsVisible) ShowWidget();
        if (_settings.Collapsed) { _settings.Collapsed = false; ApplyLayout(); }
        Raise();
    }

    /// <summary>Above other windows, without taking focus.</summary>
    void Raise()
    {
        if (Topmost) return;
        Topmost = true;
        Topmost = false;
    }

    /// <summary>First showing: back the way it was left.</summary>
    public void Start(bool stayHidden)
    {
        if (stayHidden && _settings.Hidden)
        {
            // Shown unseen for a moment: that starts the refresh behind the tray icon.
            Opacity = 0;
            Show();
            Hide();
            Opacity = 1;
            _started = true;
            return;
        }
        _started = true;
        Show();
        ApplyLayout();
        SetHidden(false);
    }

    public void ShowWidget()
    {
        if (!IsVisible)
        {
            Show();
            ApplyLayout();
            Refresh();
        }
        Raise();
        SetHidden(false);
    }

    public void HideWidget()
    {
        EndPeek();
        _dock.Undock();
        Hide();
        SetHidden(true);
    }

    void SetHidden(bool hidden)
    {
        if (_settings.Hidden == hidden) return;
        _settings.Hidden = hidden;
        _settings.Save();
    }

    /// <summary>A click on the tray icon. When other windows cover the widget, it comes forward rather than hides.</summary>
    public void ToggleVisible()
    {
        if (IsVisible && (_dock.Active || _dock.IsInFront())) HideWidget();
        else ShowWidget();
    }

    public void ReleaseDock() => _dock.Undock();

    // ---------- search ----------

    void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_searchOpen && SearchBox.Text.Length == 0 && !_settings.ShowSearch) CloseSearch();
        else OpenSearch();
    }

    void OpenSearch()
    {
        _searchOpen = true;
        if (_settings.Collapsed && !_peek) { _settings.Collapsed = false; _settings.Save(); ApplyLayout(); }
        UpdateSearchRow();
        Activate();
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
    }

    void CloseSearch()
    {
        SearchBox.Text = "";
        if (!_settings.ShowSearch) _searchOpen = false;
        UpdateSearchRow();
        Keyboard.ClearFocus();
    }

    void UpdateSearchRow()
    {
        SearchRow.Visibility = _searchOpen ? Visibility.Visible : Visibility.Collapsed;
        SearchButton.Foreground = _searchOpen && !_settings.ShowSearch ? Palette.Waiting : (Brush)FindResource("TextDim");
    }

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool has = SearchBox.Text.Length > 0;
        SearchHint.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        SearchClear.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        Scroller.ScrollToTop();
        Refresh();
    }

    void SearchClear_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OpenSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _searchOpen)
        {
            if (SearchBox.Text.Length > 0) SearchBox.Text = "";
            else CloseSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && SearchBox.IsKeyboardFocused && _items.Count > 0)
        {
            OpenSession(_items[0].Info);
            e.Handled = true;
        }
    }

    // ---------- options menu ----------

    void Menu_Click(object sender, RoutedEventArgs e)
    {
        MenuTopmost.IsChecked = _settings.Topmost;
        MenuTopmost.Visibility = _settings.Docked ? Visibility.Collapsed : Visibility.Visible;
        MenuDock.IsChecked = _settings.Docked;
        MenuNextMonitor.Visibility = _settings.Docked && DockBar.MonitorCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        OptionsMenu.PlacementTarget = MenuButton;
        OptionsMenu.Placement = PlacementMode.Bottom;
        OptionsMenu.IsOpen = true;
    }

    void MenuSettings_Click(object sender, RoutedEventArgs e) => OpenSettings();
    void MenuTopmost_Click(object sender, RoutedEventArgs e) => Pin_Click(sender, e);
    void MenuOpenClaude_Click(object sender, RoutedEventArgs e) => ClaudeApp.Activate();
    void MenuHide_Click(object sender, RoutedEventArgs e) => HideWidget();
    void Strip_Click(object sender, MouseButtonEventArgs e) => Collapse_Click(sender, e);

    void MenuDock_Click(object sender, RoutedEventArgs e)
    {
        _settings.Docked = !_settings.Docked;
        _settings.Save();
        ApplySettings();
        _settingsWindow?.SyncFromSettings();
    }

    void MenuNextMonitor_Click(object sender, RoutedEventArgs e)
    {
        if (_dock.NextMonitor() is string next) DockOn(next);
        _settingsWindow?.SyncFromSettings();
    }
    void MenuExit_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    public void OpenSettings()
    {
        if (!IsVisible && !_settings.Docked) ShowWidget();
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow(_settings, this);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }
        _settingsWindow.Activate();
    }

    // ---------- sections and rows ----------

    void SectionHeader_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Section { Collapsible: true } s) return;
        s.Expanded = !s.Expanded;
        _settings.RecentExpanded = s.Expanded;
        _settings.Save();
    }

    /// <summary>Recent scrolls on its own; at its ends the wheel goes on to the whole list.</summary>
    void InnerScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        bool up = e.Delta > 0;
        bool stuck = sv.ScrollableHeight <= 0
            || (up && sv.VerticalOffset <= 0)
            || (!up && sv.VerticalOffset >= sv.ScrollableHeight - 0.5);
        if (!stuck) return;
        e.Handled = true;
        Scroller.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender,
        });
    }

    void Row_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SessionItem item) OpenSession(item.Info);
    }

    void OpenSession(SessionInfo s)
    {
        if (ClaudeApp.OpenSession(s)) return;
        CopyResume(s);
        Notice("Not in the desktop app · resume command copied");
    }

    static void CopyResume(SessionInfo s)
    {
        var cmd = string.IsNullOrEmpty(s.Cwd)
            ? $"claude --resume {s.Id}"
            : $"cd \"{s.Cwd}\"; claude --resume {s.Id}";
        try { Clipboard.SetText(cmd); } catch { }
    }

    void Row_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not SessionItem item || fe.ContextMenu == null) return;
        var s = item.Info;
        var menu = fe.ContextMenu;
        menu.Items.Clear();

        void Item(string header, Action action, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }

        Item("Open session", () => OpenSession(s), s.Link != null);
        Item("Copy resume command", () => { CopyResume(s); Notice("Resume command copied"); });
        Item("Copy session link", () => { try { Clipboard.SetText(s.Link!); } catch { } Notice("Link copied"); }, s.Link != null);
        Item("Open folder", () =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{s.Cwd}\"") { UseShellExecute = true }); } catch { }
        }, Directory.Exists(s.Cwd));
        if (s.FilePath != null)
        {
            menu.Items.Add(new Separator());
            if (s.Kind is Kind.Attention or Kind.Waiting)
                Item("Mark as seen", () => { SessionStore.MarkSeen(s); Refresh(); });
            Item("Remove from list", () => { SessionStore.Remove(s); Refresh(); });
        }
    }
}

/// <summary>Opens sessions in, or brings forward, the Claude desktop app.</summary>
static class ClaudeApp
{
    const string AppId = "Claude_pzs8sxrjxfjjc!Claude";

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int dwProcessId);

    /// <summary>Opens the session through its claude:// link. False when the app has no record of it.</summary>
    public static bool OpenSession(SessionInfo s)
    {
        if (s.Link == null) return false;
        try
        {
            // Our click made us the foreground app; pass that on so the app's window can come forward.
            AllowSetForegroundWindow(-1 /* ASFW_ANY */);
            Process.Start(new ProcessStartInfo(s.Link) { UseShellExecute = true });
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            t.Tick += (_, _) => { t.Stop(); Activate(launchIfMissing: false); };
            t.Start();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Activate() => Activate(launchIfMissing: true);

    static void Activate(bool launchIfMissing)
    {
        try
        {
            var proc = Process.GetProcessesByName("claude")
                .Where(p => { try { return p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle.Length > 0; } catch { return false; } })
                .FirstOrDefault();
            if (proc != null)
            {
                var h = proc.MainWindowHandle;
                if (IsIconic(h)) ShowWindow(h, 9 /* SW_RESTORE */);
                SetForegroundWindow(h);
                return;
            }
            if (launchIfMissing)
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{AppId}") { UseShellExecute = true });
        }
        catch
        {
            // Nothing sensible to show here.
        }
    }
}
