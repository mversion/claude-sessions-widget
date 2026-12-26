using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ClaudeSessions;

public enum Kind { Attention, Waiting, Working, Stalled, Idle, Recent }

/// <summary>One state file written by the Stream Deck session hook (hook/session-hook.mjs).</summary>
public sealed class SessionFile
{
    public string Id { get; set; } = "";
    public long Started { get; set; }
    public long Updated { get; set; }
    public string State { get; set; } = "idle";
    public long StateSince { get; set; }
    public string Cwd { get; set; } = "";
    public string Project { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Detail { get; set; }
    public string Transcript { get; set; } = "";
    public string? EndReason { get; set; }
}

/// <summary>The desktop app's own record of a Code session (local_*.json).</summary>
public sealed class DesktopRecord
{
    public string SessionId { get; set; } = "";
    public string? CliSessionId { get; set; }
    public string? Title { get; set; }
    public string? Cwd { get; set; }
    public bool IsArchived { get; set; }
    public long LastActivityAt { get; set; }
    public long CreatedAt { get; set; }
}

public sealed record SessionInfo(
    string Id,
    string? LocalId,
    string Title,
    string Label,
    string Project,
    string Cwd,
    string Detail,
    Kind Kind,
    DateTimeOffset Since,
    bool Ended,
    bool Archived,
    string? FilePath)
{
    /// <summary>The desktop app link that opens this session, when the app knows it.</summary>
    public string? Link => LocalId == null ? null : $"claude://claude.ai/epitaxy/{LocalId}";
}

/// <summary>
/// Reads ~/.claude/streamdeck-sessions (live sessions, from the hook), its ended/ folder (sessions
/// that sent SessionEnd) and the desktop app's session records (titles, archive flag, the local id
/// that a claude:// link needs).
/// </summary>
public sealed class SessionStore
{
    public static readonly string StateDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "streamdeck-sessions");
    public static readonly string EndedDir = Path.Combine(StateDir, "ended");
    static readonly string DesktopDataRoot =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data");

    /// <summary>A live session with no hook event for this long is shown under Recent.</summary>
    static readonly TimeSpan InactiveAfter = TimeSpan.FromHours(24);
    /// <summary>"working" with no activity for this long probably crashed or was closed.</summary>
    static readonly TimeSpan StalledAfter = TimeSpan.FromMinutes(20);
    static readonly TimeSpan PruneEndedAfter = TimeSpan.FromDays(60);
    static readonly TimeSpan TitleRecheck = TimeSpan.FromSeconds(20);
    static readonly TimeSpan DesktopRescan = TimeSpan.FromSeconds(8);

    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    sealed class TitleCache
    {
        public DateTime TranscriptWrite;
        public DateTime Checked;
        public string? Title;
    }

    readonly Dictionary<string, TitleCache> _titles = new();
    readonly Dictionary<string, (DateTime Write, DesktopRecord? Rec)> _desktopFiles = new();
    Dictionary<string, DesktopRecord> _byCli = new();
    List<DesktopRecord> _desktop = new();
    DateTime _desktopScanned;

    /// <summary>Every session the desktop app knows, for search.</summary>
    public IReadOnlyList<DesktopRecord> DesktopSessions => _desktop;

    /// <param name="recentWindow">How far back Recent reaches.</param>
    public List<SessionInfo> Load(TimeSpan recentWindow)
    {
        ScanDesktop();
        var now = DateTimeOffset.Now;
        var list = new List<SessionInfo>();
        var seen = new HashSet<string>();

        foreach (var file in SafeFiles(StateDir))
        {
            var s = Read<SessionFile>(file);
            if (s == null || string.IsNullOrEmpty(s.Id)) continue;
            _byCli.TryGetValue(s.Id, out var rec);

            // The desktop app rewrites transcripts (titles) without any real activity, so only hook
            // events count for "inactive". The transcript write time only keeps a long turn from
            // looking stalled.
            var lastEvent = FromMs(s.Updated);
            var lastActivity = Max(lastEvent, TranscriptWrite(s.Transcript));
            Kind kind;
            DateTimeOffset since = FromMs(s.StateSince == 0 ? s.Updated : s.StateSince);
            bool archived = rec?.IsArchived == true;

            if (archived || now - lastEvent > InactiveAfter)
            {
                if (now - lastEvent > recentWindow) continue;
                kind = Kind.Recent;
                since = lastEvent;
            }
            else
            {
                kind = s.State switch
                {
                    "attention" => Kind.Attention,
                    "waiting" => Kind.Waiting,
                    "working" => now - lastActivity > StalledAfter ? Kind.Stalled : Kind.Working,
                    _ => Kind.Idle,
                };
                if (kind == Kind.Stalled) since = lastActivity;
            }

            seen.Add(s.Id);
            list.Add(Make(s, rec, kind, since, ended: false, archived, file));
        }

        foreach (var file in SafeFiles(EndedDir))
        {
            var s = Read<SessionFile>(file);
            if (s == null || string.IsNullOrEmpty(s.Id) || seen.Contains(s.Id)) continue;
            var endedAt = FromMs(s.Updated);
            if (now - endedAt > PruneEndedAfter)
            {
                TryDelete(file);
                continue;
            }
            if (now - endedAt > recentWindow) continue;
            _byCli.TryGetValue(s.Id, out var rec);
            seen.Add(s.Id);
            list.Add(Make(s, rec, Kind.Recent, endedAt, ended: true, rec?.IsArchived == true, file));
        }

        foreach (var id in _titles.Keys.Where(id => !seen.Contains(id)).ToList()) _titles.Remove(id);
        return list;
    }

    /// <summary>Desktop sessions the hook files don't cover, shaped for search results.</summary>
    public IEnumerable<SessionInfo> DesktopOnly(ISet<string> knownCliIds)
    {
        foreach (var r in _desktop)
        {
            if (r.CliSessionId != null && knownCliIds.Contains(r.CliSessionId)) continue;
            var cwd = r.Cwd ?? "";
            var project = Path.GetFileName(cwd.TrimEnd('\\', '/'));
            var last = FromMs(r.LastActivityAt != 0 ? r.LastActivityAt : r.CreatedAt);
            yield return new SessionInfo(r.CliSessionId ?? r.SessionId, r.SessionId,
                string.IsNullOrWhiteSpace(r.Title) ? (project.Length > 0 ? project : "Untitled session") : r.Title!.Trim(),
                "", project, cwd, "", Kind.Recent, last, Ended: false, r.IsArchived, FilePath: null);
        }
    }

    SessionInfo Make(SessionFile s, DesktopRecord? rec, Kind kind, DateTimeOffset since, bool ended, bool archived, string file)
    {
        var title = rec?.Title;
        if (string.IsNullOrWhiteSpace(title)) title = TitleFor(s);
        if (string.IsNullOrWhiteSpace(title)) title = s.Label;
        if (string.IsNullOrWhiteSpace(title)) title = string.IsNullOrEmpty(s.Project) ? "Untitled session" : s.Project;
        var project = string.IsNullOrEmpty(s.Project) ? Path.GetFileName(s.Cwd.TrimEnd('\\', '/')) : s.Project;
        return new SessionInfo(s.Id, rec?.SessionId, title.Trim(), s.Label ?? "", project, s.Cwd, s.Detail ?? "",
            kind, since, ended, archived, file);
    }

    // ---------- desktop app records ----------

    void ScanDesktop()
    {
        var now = DateTime.UtcNow;
        if (now - _desktopScanned < DesktopRescan) return;
        _desktopScanned = now;

        var files = new List<string>();
        try
        {
            foreach (var profile in Directory.GetDirectories(DesktopDataRoot))
            {
                var root = Path.Combine(profile, "claude-code-sessions");
                if (!Directory.Exists(root)) continue;
                files.AddRange(Directory.EnumerateFiles(root, "local_*.json", SearchOption.AllDirectories)
                    .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}deleted_", StringComparison.Ordinal)));
            }
        }
        catch
        {
            // App not installed here, or the folder moved; the hook data still works on its own.
        }

        var live = new HashSet<string>(files);
        foreach (var gone in _desktopFiles.Keys.Where(k => !live.Contains(k)).ToList()) _desktopFiles.Remove(gone);
        foreach (var f in files)
        {
            DateTime write;
            try { write = File.GetLastWriteTimeUtc(f); } catch { continue; }
            if (_desktopFiles.TryGetValue(f, out var c) && c.Write == write) continue;
            _desktopFiles[f] = (write, Read<DesktopRecord>(f));
        }

        _desktop = _desktopFiles.Values.Select(v => v.Rec).Where(r => r != null && r.SessionId.Length > 0).Select(r => r!)
            .GroupBy(r => r.SessionId).Select(g => g.First()).ToList();
        _byCli = new Dictionary<string, DesktopRecord>();
        foreach (var r in _desktop.OrderBy(r => r.LastActivityAt))
            if (!string.IsNullOrEmpty(r.CliSessionId)) _byCli[r.CliSessionId!] = r;
    }

    // ---------- transcript titles (CLI sessions the desktop app doesn't know) ----------

    /// <summary>
    /// Claude Code writes the session title into the transcript as {"type":"custom-title"}.
    /// The latest one wins; it is usually near the end, so read the tail first.
    /// </summary>
    string? TitleFor(SessionFile s)
    {
        if (string.IsNullOrEmpty(s.Transcript)) return null;
        if (!_titles.TryGetValue(s.Id, out var c)) _titles[s.Id] = c = new TitleCache();
        var now = DateTime.UtcNow;
        if (c.Title != null && now - c.Checked < TitleRecheck) return c.Title;
        DateTime write;
        try { write = File.GetLastWriteTimeUtc(s.Transcript); } catch { return c.Title; }
        if (write == c.TranscriptWrite && c.Checked != default) return c.Title;
        c.Checked = now;
        c.TranscriptWrite = write;
        try
        {
            using var fs = new FileStream(s.Transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int tail = 512 * 1024;
            var found = FindTitle(fs, Math.Max(0, fs.Length - tail));
            if (found == null && c.Title == null && fs.Length > tail && fs.Length < 64L * 1024 * 1024)
                found = FindTitle(fs, 0);
            if (found != null) c.Title = found;
        }
        catch
        {
            // Transcript locked or gone; keep whatever we had.
        }
        return c.Title;
    }

    static string? FindTitle(FileStream fs, long from)
    {
        fs.Position = from;
        using var reader = new StreamReader(fs, Encoding.UTF8, false, 64 * 1024, leaveOpen: true);
        string? title = null;
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (!line.Contains("\"custom-title\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("customTitle", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    var v = t.GetString();
                    if (!string.IsNullOrWhiteSpace(v)) title = v;
                }
            }
            catch
            {
                // Partial first line of the tail, or an unrelated match.
            }
        }
        return title;
    }

    // ---------- actions ----------

    /// <summary>Same as the Stream Deck plugin's acknowledge: waiting/attention becomes idle until the next turn ends.</summary>
    public static void MarkSeen(SessionInfo s)
    {
        if (s.Ended || s.FilePath == null) return;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(s.FilePath));
            if (node == null) return;
            var state = (string?)node["state"];
            if (state != "waiting" && state != "attention") return;
            node["state"] = "idle";
            node["stateSince"] = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            node["detail"] = "";
            var tmp = $"{s.FilePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, s.FilePath, overwrite: true);
        }
        catch
        {
            // The hook may have rewritten it meanwhile; nothing to do.
        }
    }

    public static void Remove(SessionInfo s)
    {
        if (s.FilePath != null) TryDelete(s.FilePath);
    }

    // ---------- helpers ----------

    static IEnumerable<string> SafeFiles(string dir)
    {
        try { return Directory.GetFiles(dir, "*.json"); }
        catch { return Array.Empty<string>(); }
    }

    static T? Read<T>(string file) where T : class
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(fs, Json);
        }
        catch { return null; }
    }

    static DateTimeOffset TranscriptWrite(string path)
    {
        if (string.IsNullOrEmpty(path)) return DateTimeOffset.MinValue;
        try { return File.Exists(path) ? new DateTimeOffset(File.GetLastWriteTime(path)) : DateTimeOffset.MinValue; }
        catch { return DateTimeOffset.MinValue; }
    }

    static void TryDelete(string file)
    {
        try { File.Delete(file); } catch { }
    }

    static DateTimeOffset FromMs(long ms) => ms <= 0 ? DateTimeOffset.MinValue : DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}
