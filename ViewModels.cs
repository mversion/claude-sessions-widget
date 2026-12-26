using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows.Media;

namespace ClaudeSessions;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class Palette
{
    public static readonly Brush Attention = Freeze("#FF6B5E");
    public static readonly Brush Waiting = Freeze("#F2B33D");
    public static readonly Brush Working = Freeze("#5AA9FF");
    public static readonly Brush Stalled = Freeze("#A08A6A");
    public static readonly Brush Idle = Freeze("#7D838D");
    public static readonly Brush Recent = Freeze("#545A63");

    public static Brush For(Kind k) => k switch
    {
        Kind.Attention => Attention,
        Kind.Waiting => Waiting,
        Kind.Working => Working,
        Kind.Stalled => Stalled,
        Kind.Idle => Idle,
        _ => Recent,
    };

    static Brush Freeze(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}

public sealed class SessionItem : Observable
{
    public SessionInfo Info { get; }
    public SessionItem(SessionInfo info) { Info = info; }

    public string Title => Info.Title;
    public Kind Kind => Info.Kind;
    public Brush Dot => Palette.For(Info.Kind);
    public bool IsWorking => Info.Kind == Kind.Working;
    public bool IsRecent => Info.Kind == Kind.Recent;
    public bool NeedsYou => Info.Kind is Kind.Attention or Kind.Waiting;
    public string Detail => Info.Kind == Kind.Attention ? Info.Detail : "";
    public bool HasDetail => Detail.Length > 0;
    public string Tooltip => Info.Link != null
        ? $"{Info.Title}\n{Info.Cwd}\nClick to open in Claude"
        : $"{Info.Title}\n{Info.Cwd}\nNot a desktop app session: right-click to copy its resume command";

    public string Status
    {
        get
        {
            var age = Ago(DateTimeOffset.Now - Info.Since);
            return Info.Kind switch
            {
                Kind.Attention => $"needs you · {age}",
                Kind.Waiting => $"your turn · {age}",
                Kind.Working => $"working · {age}",
                Kind.Stalled => $"quiet · {age}",
                Kind.Idle => $"idle · {age}",
                _ when Info.Archived => $"archived · {age} ago",
                _ when Info.FilePath == null => $"last active {age} ago",
                _ => Info.Ended ? $"ended {age} ago" : $"inactive {age}",
            };
        }
    }

    public string Meta => $"{Info.Project} · {Status}";

    public void Tick() => Raise(nameof(Meta));

    static string Ago(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalSeconds < 60) return $"{(int)t.TotalSeconds}s";
        if (t.TotalMinutes < 60) return $"{(int)t.TotalMinutes}m";
        if (t.TotalHours < 24) return t.Minutes == 0 ? $"{(int)t.TotalHours}h" : $"{(int)t.TotalHours}h {t.Minutes}m";
        return $"{(int)t.TotalDays}d";
    }
}

public sealed class Section : Observable
{
    public string Name { get; init; } = "";
    public List<SessionItem> Items { get; init; } = new();
    public string Count => Items.Count.ToString();
    public bool Collapsible { get; init; }
    /// <summary>Above this height the section's list scrolls on its own.</summary>
    public double MaxListHeight { get; init; } = double.PositiveInfinity;
    bool _expanded = true;
    public bool Expanded
    {
        get => _expanded;
        set { _expanded = value; Raise(nameof(Expanded)); Raise(nameof(Chevron)); }
    }
    public string Chevron => !Collapsible ? "" : Expanded ? "\uE70D" : "\uE76C";
}
