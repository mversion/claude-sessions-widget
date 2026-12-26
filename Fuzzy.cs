using System;
using System.Linq;

namespace ClaudeSessions;

/// <summary>
/// Small fuzzy matcher: every word of the query must match the session's title, project, folder or
/// first prompt, either as a substring or as letters in order ("hmasst" finds "Home Assistant").
/// Title matches, word starts and tight matches score higher.
/// </summary>
public static class Fuzzy
{
    public static int Score(string query, SessionInfo s)
    {
        var words = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return 0;
        var title = s.Title.ToLowerInvariant();
        var other = $"{s.Project} {s.Cwd} {s.Label}".ToLowerInvariant();
        int total = 0;
        foreach (var w in words)
        {
            int best = Math.Max(Match(w, title) * 2, Match(w, other));
            if (best <= 0) return -1;
            total += best;
        }
        return total;
    }

    /// <summary>0 when the word doesn't match the text at all.</summary>
    static int Match(string word, string text)
    {
        if (text.Length == 0) return 0;
        int i = text.IndexOf(word, StringComparison.Ordinal);
        if (i >= 0)
        {
            bool wordStart = i == 0 || !char.IsLetterOrDigit(text[i - 1]);
            return 60 + (wordStart ? 30 : 0) + Math.Max(0, 10 - i / 4);
        }

        // Letters in order, close together ("wtchfce" → "watch face"). Try each place the first
        // letter occurs and keep the tightest match; letters spread over a long text don't count.
        if (word.Length < 3) return 0;
        int bestScore = 0;
        for (int first = text.IndexOf(word[0]); first >= 0; first = text.IndexOf(word[0], first + 1))
        {
            int score = 0, prev = first - 2, pos = first;
            bool ok = true;
            foreach (var ch in word)
            {
                int found = text.IndexOf(ch, pos);
                if (found < 0) { ok = false; break; }
                bool start = found == 0 || !char.IsLetterOrDigit(text[found - 1]);
                score += start ? 6 : found == prev + 1 ? 4 : 1;
                prev = found;
                pos = found + 1;
            }
            if (!ok) break;
            int span = prev - first + 1;
            if (span > word.Length * 2 + 2) continue;
            bestScore = Math.Max(bestScore, score * 3 - (span - word.Length) * 2);
        }
        return Math.Max(0, bestScore);
    }
}
