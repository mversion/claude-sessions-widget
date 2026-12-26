using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Win32;

namespace ClaudeSessions;

/// <summary>Kept in ~/.claude/sessions-widget so it lives outside AppData (and any app-package virtualization).</summary>
public sealed class Settings
{
    public static readonly string[] AllSections = { "NeedsYou", "Working", "Open", "Recent" };

    public const double MinDockWidth = 240, MaxDockWidth = 700, MinStripWidth = 8, MaxStripWidth = 60, DefaultStripWidth = 24;

    public static string SectionTitle(string key) => key switch
    {
        "NeedsYou" => "Needs you",
        "Working" => "Working",
        "Open" => "Open",
        _ => "Recent",
    };

    /// <summary>Docked to an edge of a monitor, with the space reserved. Off: a floating widget.</summary>
    public bool Docked { get; set; } = true;
    public bool DockRight { get; set; }
    public double DockWidth { get; set; } = 320;
    /// <summary>Width of the strip the docked widget collapses to.</summary>
    public double StripWidth { get; set; } = DefaultStripWidth;
    /// <summary>Device name such as \\.\DISPLAY2. Null: the monitor the widget was last on.</summary>
    public string? DockMonitor { get; set; }
    /// <summary>Hidden to the tray when it last closed.</summary>
    public bool Hidden { get; set; }

    public double? Left { get; set; }
    public double? Top { get; set; }
    public double Width { get; set; } = 352;
    /// <summary>Null: the widget grows with its content.</summary>
    public double? Height { get; set; }
    public bool Topmost { get; set; }
    public bool Collapsed { get; set; }
    public bool PopUpWhenNeeded { get; set; }
    public bool ShowSearch { get; set; } = true;

    public List<string> SectionOrder { get; set; } = AllSections.ToList();
    public List<string> HiddenSections { get; set; } = new();
    public bool RecentExpanded { get; set; } = true;
    public int RecentCount { get; set; } = 40;
    public int RecentDays { get; set; } = 14;
    /// <summary>Rows Recent shows before it scrolls on its own.</summary>
    public int RecentVisibleRows { get; set; } = 6;

    /// <summary>Older settings files had a ShowRecent flag; fold it into HiddenSections.</summary>
    public bool? ShowRecent { get; set; }

    public static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "sessions-widget");
    static readonly string FilePath = Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        Settings s;
        try { s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings(); }
        catch { s = new Settings(); }
        s.Normalize();
        return s;
    }

    void Normalize()
    {
        if (ShowRecent == false && !HiddenSections.Contains("Recent")) HiddenSections.Add("Recent");
        ShowRecent = null;
        SectionOrder = SectionOrder.Where(AllSections.Contains).Distinct().ToList();
        foreach (var k in AllSections) if (!SectionOrder.Contains(k)) SectionOrder.Add(k);
        HiddenSections = HiddenSections.Where(AllSections.Contains).Distinct().ToList();
        RecentCount = Math.Clamp(RecentCount, 5, 200);
        RecentDays = Math.Clamp(RecentDays, 1, 60);
        RecentVisibleRows = Math.Clamp(RecentVisibleRows, 2, 30);
        Width = Math.Clamp(Width, 260, 1200);
        DockWidth = Math.Clamp(DockWidth, MinDockWidth, MaxDockWidth);
        StripWidth = Math.Clamp(StripWidth, MinStripWidth, MaxStripWidth);
        if (Height is < 120) Height = null;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            }));
        }
        catch
        {
            // Not worth bothering the user about.
        }
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "ClaudeSessionsWidget";
    /// <summary>Tells a start at sign-in from one by hand.</summary>
    public const string StartupArgument = "--startup";

    public static bool StartsWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" {StartupArgument}");
            else key.DeleteValue(RunName, false);
        }
    }
}
