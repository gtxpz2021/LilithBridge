using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Two dates share a detail in today's question. A line *between*
    // them may name a different part of each date, even when it contains
    // none of today's words. Return the actual lines, never a conclusion.
    private sealed record InterveningLine(LogicalDialogueUnit End, LogicalDialogueUnit Middle, double Fit);

    private static InterveningLine? BetweenTwoMentions(LogicalDialogueCatalog catalog,
        LogicalDialogueUnit start, ISet<string> query, Func<LogicalDialogueUnit, bool> readable)
    {
        static bool Original(LogicalDialogueUnit u) => u is { Role: "user", Origin: "user", Text.Length: <= 512 }
            && !u.IsLowInfoFiller;
        if (!Original(start)) return null;
        int n = catalog.Units.Count;
        var index = catalog.TokenIndex;
        // Look up postings of individual details, never all pairs in the
        // archive. A common word alone should not open a whole day's mail.
        var ends = new Dictionary<LogicalDialogueUnit,double>();
        var interiors = new Dictionary<LogicalDialogueUnit,List<string>>();
        var weights = new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase);
        int detailLimit = Math.Max(5, n / 120);
        int linkLimit = Math.Max(12, n / 60);
        foreach (var word in start.MatchingTokens)
        {
            bool asked = query.Contains(word);
            if (word.Length < 2 || !index.TryGetValue(word, out var rows) || rows.Length < 2
                || rows.Length > (asked ? detailLimit : linkLimit)) continue;
            double weight = weights[word] = Math.Log((n + 1d) / rows.Length);
            foreach (int i in rows)
            {
                var u = catalog.Units[i];
                if (u == start || u.Timestamp == start.Timestamp || !Original(u)) continue;
                if (asked) ends[u] = Math.Max(ends.GetValueOrDefault(u), weight);
                else
                {
                    if (!interiors.TryGetValue(u, out var list)) interiors[u] = list = new();
                    list.Add(word);
                }
            }
        }
        InterveningLine? best = null;
        foreach (var pair in ends)
        {
            var end = pair.Key;
            if (!readable(end) || MemorySemantics.AreNearDuplicateUnits(start, end)) continue;
            var first = start.Timestamp < end.Timestamp ? start.Timestamp : end.Timestamp;
            var last = start.Timestamp < end.Timestamp ? end.Timestamp : start.Timestamp;
            foreach (var entry in interiors)
            {
                var u = entry.Key;
                if (u.Timestamp <= first || u.Timestamp >= last) continue;
                // The two arms must be different from the shared clue and
                // from one another. Repeating the same name cannot suffice.
                // Two independent details on at least one arm. Two
                // overlapping bigrams from one name still count as one.
                double left = 0, right = 0;
                bool second = false;
                string firstWord = "";
                void Note(string word)
                {
                    if (firstWord.Length == 0) firstWord = word;
                    else if (!word.Any(firstWord.Contains)) second = true;
                }
                foreach (var w in entry.Value)
                    if (!end.MatchingTokens.Contains(w)) { left = Math.Max(left, weights[w]); Note(w); }
                if (left == 0) continue;
                firstWord = "";
                foreach (var w in u.MatchingTokens)
                    if (w.Length >= 2 && !query.Contains(w) && !start.MatchingTokens.Contains(w)
                        && end.MatchingTokens.Contains(w) && index.TryGetValue(w, out var hits) && hits.Length <= linkLimit)
                    {
                        right = Math.Max(right, Math.Log((n + 1d) / hits.Length));
                        Note(w);
                    }
                if (!second || right == 0 || !readable(u) || MemorySemantics.AreNearDuplicateUnits(u,start)
                    || MemorySemantics.AreNearDuplicateUnits(u,end)) continue;
                double fit = (pair.Value + left + right) / (1.0 + .1 * Math.Log(1 + (last - first).TotalDays));
                if (best == null || fit > best.Fit || (fit == best.Fit && u.Timestamp < best.Middle.Timestamp))
                    best = new(end,u,fit);
            }
        }
        return best;
    }
}
