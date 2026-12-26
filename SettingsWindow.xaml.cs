using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ClaudeSessions;

public sealed class SectionRow
{
    public string Key { get; init; } = "";
    public string Title => Settings.SectionTitle(Key);
    public bool Visible { get; set; }
    public bool CanMoveUp { get; init; }
    public bool CanMoveDown { get; init; }
}

/// <summary>Every change applies to the widget at once and is saved.</summary>
public partial class SettingsWindow : Window
{
    readonly Settings _settings;
    readonly MainWindow _widget;

    public SettingsWindow(Settings settings, MainWindow widget)
    {
        _settings = settings;
        _widget = widget;
        InitializeComponent();
        SyncFromSettings();
    }

    public void SyncFromSettings()
    {
        var order = _settings.SectionOrder;
        SectionRows.ItemsSource = order.Select((k, i) => new SectionRow
        {
            Key = k,
            Visible = !_settings.HiddenSections.Contains(k),
            CanMoveUp = i > 0,
            CanMoveDown = i < order.Count - 1,
        }).ToList();
        CountValue.Text = _settings.RecentCount.ToString();
        DaysValue.Text = _settings.RecentDays.ToString();
        RowsValue.Text = _settings.RecentVisibleRows.ToString();
        DockCheck.IsChecked = _settings.Docked;
        DockOptions.Visibility = _settings.Docked ? Visibility.Visible : Visibility.Collapsed;
        SideLeft.IsChecked = !_settings.DockRight;
        SideRight.IsChecked = _settings.DockRight;
        DrawScreens();
        // Neither applies to a docked widget: it is always in front, and never moves other windows by itself.
        TopmostCheck.Visibility = PopUpCheck.Visibility = _settings.Docked ? Visibility.Collapsed : Visibility.Visible;
        TopmostCheck.IsChecked = _settings.Topmost;
        PopUpCheck.IsChecked = _settings.PopUpWhenNeeded;
        SearchCheck.IsChecked = _settings.ShowSearch;
        bool startup = false;
        try { startup = Settings.StartsWithWindows; } catch { }
        StartupCheck.IsChecked = startup;
        SyncSize();
    }

    public void SyncSize()
    {
        StripRow.Visibility = _settings.Docked ? Visibility.Visible : Visibility.Collapsed;
        StripValue.Text = $"{_settings.StripWidth:0}";
        StripNarrower.IsEnabled = _settings.StripWidth > Settings.MinStripWidth;
        StripWider.IsEnabled = _settings.StripWidth < Settings.MaxStripWidth;
        FitHeightButton.Visibility = _settings.Docked ? Visibility.Collapsed : Visibility.Visible;
        SizeHint.Text = _settings.Docked
            ? $"Drag the widget's {(_settings.DockRight ? "left" : "right")} edge to resize it."
            : "Drag the widget's left, right or bottom edge to resize it.";
        if (_settings.Docked)
        {
            SizeText.Text = $"{_settings.DockWidth:0} wide";
            return;
        }
        SizeText.Text = _settings.Height is double h
            ? $"{_settings.Width:0} × {h:0}"
            : $"{_settings.Width:0} wide, height fits sessions";
    }

    /// <summary>The monitors to scale, as Windows has them arranged, with the bar drawn on the chosen one.</summary>
    void DrawScreens()
    {
        const double mapWidth = 340, mapHeight = 170;
        var screens = _widget.DockScreens();
        ScreenMap.Children.Clear();
        ScreenPicker.Visibility = screens.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (screens.Count == 0) return;
        double left = screens.Min(s => s.Left), top = screens.Min(s => s.Top);
        double width = screens.Max(s => s.Left + s.Width) - left, height = screens.Max(s => s.Top + s.Height) - top;
        double scale = Math.Min(mapWidth / width, mapHeight / height);
        ScreenMap.Width = width * scale;
        ScreenMap.Height = height * scale;
        var amber = new SolidColorBrush(Color.FromRgb(0xF2, 0xB3, 0x3D));
        foreach (var s in screens)
        {
            var text = $"{s.Width} × {s.Height}";
            var face = new Grid();
            face.Children.Add(new TextBlock
            {
                Text = s.Primary ? $"Main\n{text}" : text,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (s.Chosen)
                face.Children.Add(new Border
                {
                    Width = 8, Margin = new Thickness(3), CornerRadius = new CornerRadius(2), Background = amber,
                    HorizontalAlignment = _settings.DockRight ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                });
            var button = new Button
            {
                Style = (Style)FindResource("ScreenButton"),
                Width = Math.Max(24, s.Width * scale - 3),
                Height = Math.Max(20, s.Height * scale - 3),
                Content = face,
                Tag = s.Name,
            };
            if (s.Chosen)
            {
                button.BorderBrush = amber;
                button.Foreground = (Brush)FindResource("Text");
            }
            System.Windows.Automation.AutomationProperties.SetName(button, $"Monitor {text}{(s.Primary ? ", main" : "")}{(s.Chosen ? ", chosen" : "")}");
            System.Windows.Automation.AutomationProperties.SetAutomationId(button, s.Name);
            button.Click += Screen_Click;
            Canvas.SetLeft(button, (s.Left - left) * scale);
            Canvas.SetTop(button, (s.Top - top) * scale);
            ScreenMap.Children.Add(button);
        }
    }

    void Screen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string name) return;
        _widget.DockOn(name);
        SyncFromSettings();
    }

    void Side_Checked(object sender, RoutedEventArgs e)
    {
        bool right = sender == SideRight;
        if (_settings.DockRight == right) return;
        _settings.DockRight = right;
        Apply();
    }

    void Apply()
    {
        _settings.Save();
        _widget.ApplySettings();
        SyncFromSettings();
    }

    void SectionVisible_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SectionRow row) return;
        var cb = (CheckBox)sender;
        _settings.HiddenSections.Remove(row.Key);
        if (cb.IsChecked != true) _settings.HiddenSections.Add(row.Key);
        Apply();
    }

    void MoveUp_Click(object sender, RoutedEventArgs e) => Move((sender as FrameworkElement)?.Tag as string, -1);
    void MoveDown_Click(object sender, RoutedEventArgs e) => Move((sender as FrameworkElement)?.Tag as string, 1);

    void Move(string? key, int by)
    {
        if (key == null) return;
        var order = _settings.SectionOrder;
        int i = order.IndexOf(key), j = i + by;
        if (i < 0 || j < 0 || j >= order.Count) return;
        (order[i], order[j]) = (order[j], order[i]);
        Apply();
    }

    void Step_Click(object sender, RoutedEventArgs e)
    {
        var parts = ((sender as FrameworkElement)?.Tag as string ?? "").Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[1], out int by)) return;
        switch (parts[0])
        {
            case "count": _settings.RecentCount = Math.Clamp(_settings.RecentCount + by, 5, 200); break;
            case "days": _settings.RecentDays = Math.Clamp(_settings.RecentDays + by, 1, 60); break;
            case "strip": _settings.StripWidth = Math.Clamp(_settings.StripWidth + by, Settings.MinStripWidth, Settings.MaxStripWidth); break;
            case "rows": _settings.RecentVisibleRows = Math.Clamp(_settings.RecentVisibleRows + by, 2, 30); break;
        }
        Apply();
    }

    void Behaviour_Click(object sender, RoutedEventArgs e)
    {
        _settings.Docked = DockCheck.IsChecked == true;
        _settings.Topmost = TopmostCheck.IsChecked == true;
        _settings.PopUpWhenNeeded = PopUpCheck.IsChecked == true;
        _settings.ShowSearch = SearchCheck.IsChecked == true;
        Apply();
    }

    void Startup_Click(object sender, RoutedEventArgs e)
    {
        try { Settings.StartsWithWindows = StartupCheck.IsChecked == true; }
        catch (Exception ex) { MessageBox.Show(this, $"Couldn't change the startup setting: {ex.Message}", "Claude sessions"); }
        SyncFromSettings();
    }

    void FitHeight_Click(object sender, RoutedEventArgs e)
    {
        _widget.FitHeight();
        SyncSize();
    }

    void ResetWidth_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.Docked) _settings.DockWidth = 320;
        else _settings.Width = 352;
        Apply();
    }

    void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        try { DragMove(); } catch (InvalidOperationException) { }
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();

    void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }
}
