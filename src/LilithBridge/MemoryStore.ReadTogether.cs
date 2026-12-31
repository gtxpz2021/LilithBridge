using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // A follow-up may repeat just part of a name in the last displayed
    // answer. Look for the longer wording in ONE independently eligible
    // player original. The answer cannot supply the event or its speaker.
    private LogicalDialogueUnit? RepeatedDetail(IReadOnlyList<MemoryTurn> history, LogicalDialogueCatalog catalog,
        ISet<string> query, IReadOnlyList<LogicalDialogueUnit> qualified)
    {
        if (history.Count == 0 || query.Count == 0) return null;
        // Resolve the last reply to its owner before looking at any text.
        // A missing or unverifiable owner must not select an older answer.
        var latest = history.Reverse().Where(t => t.SessionId == _sessionId && t.Role == "assistant")
            .Select(t => catalog.FindByEvent(t.EventId)).FirstOrDefault();
        if (latest is not { IsMessage: true, HeadKnown: true, HasGaps: false,
                Role: "assistant", Origin: "model", Text.Length: <= 2048 } answer
            || !IsMentionTextAllowed(answer.Text) || SuppressedTextMatches(answer.Text, answer.Timestamp)
            || GetExperienceValidationView().GetOwnerReplyEvents(answer.SessionId, answer.SourceEventId,
                answer.Origin, answer.RequestId).Count != answer.SourceSpans.Count
            || !answer.Members.All(t => t.DeliveryState == "delivered" && t.SessionId == _sessionId
                && history.Any(h => h.EventId == t.EventId && h.Role == t.Role && h.Origin == t.Origin
                    && h.SessionId == t.SessionId && h.DeliveryState == t.DeliveryState && h.Text == t.Text))) return null;
        var phrases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in answer.MatchingTokens)
        {
            for (int i = 0; i + 4 <= part.Length; i++)
            {
                var span = part.Substring(i, 4);
                if (!query.Contains(span.Substring(0,2)) && !query.Contains(span.Substring(1,2))
                    && !query.Contains(span.Substring(2,2))) continue;
                if (!query.Any(t => t.Contains(span, StringComparison.OrdinalIgnoreCase))) phrases.Add(span);
                if (phrases.Count > 24) return null;
            }
        }
        if (phrases.Count == 0) return null;
        var candidates = new HashSet<LogicalDialogueUnit>();
        foreach (string phrase in phrases)
            if (catalog.TokenIndex.TryGetValue(phrase.Substring(0, 2), out var rows))
                foreach (int index in rows) candidates.Add(catalog.Units[index]);
        LogicalDialogueUnit? found = null;
        foreach (var u in qualified.Where(candidates.Contains))
        {
            if (u is not { Role: "user", Origin: "user", HasGaps: false, Text.Length: <= 512 }
                || !phrases.Any(p => u.Text.Contains(p, StringComparison.OrdinalIgnoreCase))
                || !OriginalSpeech(u)) continue;
            if (found != null) return null;
            found = u;
        }
        return found;
    }

    private static bool OriginalSpeech(LogicalDialogueUnit u) => !u.IsLowInfoFiller &&
        u.Members.All(m => m.DeliveryState == "received" && m.RequestKind != "choice:clicked"
            && UtteranceAttribution.GestureKind(m) == null);

    // A suggestion for this reading only. Neither a stored edge nor evidence
    // of a correction. A repeated question, a generated answer and a second
    // projection of the same text cannot reinforce the first hit.
    private sealed record ReadingPair(LogicalDialogueUnit First, LogicalDialogueUnit Second, double Fit);

    private static ReadingPair? ReadTogether(LogicalDialogueCatalog catalog, ISet<string> question,
        IEnumerable<LogicalDialogueUnit> qualified, IReadOnlyDictionary<string,double>? semantic = null,
        LogicalDialogueUnit? focus = null)
    {
        if (question.Count == 0) return null;
        var index = catalog.TokenIndex;
        var pool = qualified.Where(u => u is { Role: "user", Origin: "user", HasGaps: false, Text.Length: <= 512 }
            && u.SessionId.Length != 0 && u.SourceSpans.Count == 1).ToHashSet();
        if (pool.Count < 2) return null;
        int total = pool.Count;
        var cached = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        int[] Positions(string word)
        {
            if (!cached.TryGetValue(word, out var found))
            {
                index.TryGetValue(word, out found);
                // Counts as well as votes belong to this reading. In
                // particular the current input cannot tip a tie.
                found = found.Where(i => pool.Contains(catalog.Units[i])).ToArray();
                cached.Add(word, found);
            }
            return found;
        }
        int Frequency(string token) => Positions(token).Length;
        double Weight(string token) => Math.Log(1d + (total + 1d) / (1 + Frequency(token)));
        // Do not let a ubiquitous word open unrelated passages. Work only
        // with the caller's qualified view, including its input exclusions.
        var clues = question.Where(w => w.Length > 1 && Frequency(w) > 0)
            .OrderBy(Frequency).ThenBy(w => w, StringComparer.Ordinal).Take(24).ToArray();
        if (clues.Length == 0) return null;
        var unique = new Dictionary<string, LogicalDialogueUnit>(StringComparer.OrdinalIgnoreCase);
        var leads = new Dictionary<LogicalDialogueUnit,double>();
        foreach (string clue in clues)
        {
            var rows = Positions(clue);
            if (clue.Length == 2 && rows.Length == 1) unique[clue] = catalog.Units[rows[0]];
            foreach (int row in rows)
            {
                var u = catalog.Units[row];
                leads[u] = leads.GetValueOrDefault(u) + Weight(clue);
            }
        }
        double Meaning(LogicalDialogueUnit u) => Math.Max(0, semantic?.GetValueOrDefault(u.Key) ?? 0);
        // If a single different passage carries two separate, exclusive
        // clues (e.g. a named activity), a topic sharing only the day must
        // not take the pair slots. It can still rank normally.
        var specific = unique.GroupBy(x => x.Value)
            .Where(g => g.Any(x => g.Any(y => !x.Key.Any(y.Key.Contains)))
                && g.Key.MatchingTokens.Any(w => w.Length > 1 && !question.Contains(w)) && OriginalSpeech(g.Key))
            .Select(g => g.Key).ToArray();
        // Sequence numbers order the source records. Only distinct
        // utterances count toward distance, regardless of display layout.
        Dictionary<LogicalDialogueUnit, int>? positions = null;
        bool Nearby(LogicalDialogueUnit a, LogicalDialogueUnit b)
        {
            if (a.SessionId != b.SessionId || Math.Abs((a.Timestamp - b.Timestamp).TotalMinutes) > 30) return false;
            positions ??= catalog.Units.GroupBy(u => u.SessionId)
                .SelectMany(g => g.OrderBy(u => u.FirstSequence).Select((u, i) => (Unit: u, Position: i)))
                .ToDictionary(p => p.Unit, p => p.Position);
            return Math.Abs(positions[a] - positions[b]) <= 4;
        }
        ReadingPair? best = null;
        // Inverted lists, not a quadratic graph. A single hop from original
        // hits only. Track the strongest pair, never sum votes from copies.
        int rare = Math.Clamp(total / 25, 6, 32);
        foreach (var (a, weight) in leads.Select(p => (Unit: p.Key, Weight: p.Value))
                     .OrderByDescending(p => p.Weight + Meaning(p.Unit))
                     .ThenByDescending(p => p.Unit.Timestamp).ThenBy(p => p.Unit.Key, StringComparer.Ordinal).Take(96))
        {
            if (focus != null && focus != a || !OriginalSpeech(a)) continue;
            var residual = a.MatchingTokens.Where(w => w.Length >= 2 && !question.Contains(w)
                    && Frequency(w) is >= 2 && Frequency(w) <= rare)
                .OrderBy(Frequency).ThenByDescending(w => w.Length).ThenBy(w => w, StringComparer.Ordinal)
                .Take(24).ToArray();
            if (residual.Length < 2) continue;
            var counts = new Dictionary<int, int>();
            foreach (var detail in residual)
                foreach (int i in Positions(detail))
                    if (catalog.Units[i] != a) counts[i] = counts.GetValueOrDefault(i) + 1;
            foreach (var hitCount in counts)
            {
                if (hitCount.Value < 2) continue;
                var b = catalog.Units[hitCount.Key];
                if (a.ComparableText == b.ComparableText) continue;
                // One repeated phrase contributes once, not once for
                // every overlapping bigram (or for its whole word).
                var details = residual.Where(b.MatchingTokens.Contains)
                    .Select(w => (Word: w, A: a.Text.IndexOf(w, StringComparison.OrdinalIgnoreCase),
                        B: b.Text.IndexOf(w, StringComparison.OrdinalIgnoreCase)))
                    .Where(hit => hit.A >= 0 && hit.B >= 0)
                    .OrderBy(hit => hit.A).ThenByDescending(hit => hit.Word.Length);
                int extras = 0, endA = -1, endB = -1;
                double shared = 0;
                foreach (var hit in details)
                {
                    if (hit.A > endA || hit.A - endA != hit.B - endB)
                    {
                        shared += Weight(hit.Word);
                        if (++extras == 3) break;
                    }
                    if (hit.A + hit.Word.Length <= endA) continue;
                    endA = hit.A + hit.Word.Length;
                    endB = hit.B + hit.Word.Length;
                }
                if (extras < 2) continue;
                bool near = Nearby(a, b);
                double other = leads.GetValueOrDefault(b);
                if (other == 0 && focus == null)
                {
                    // A later line may omit the date or name. With only
                    // one direct hit, require three independent details,
                    // plus either a close query fit or a clue in the same
                    // clause as a shared detail. A stock opening alone
                    // cannot pull the rest of a conversation into view.
                    if (extras < 3) continue;
                    if (MemorySemantics.CompareMatchingTokens(question, a.MatchingTokens).Similarity < .5
                        && !(near && a.MatchingTokens.Any(part => part.Length >= 4
                            && clues.Any(w => part.Contains(w, StringComparison.OrdinalIgnoreCase))
                            && residual.Any(w => b.MatchingTokens.Contains(w)
                                && part.Contains(w, StringComparison.OrdinalIgnoreCase))))) continue;
                }
                if (focus == null && specific.Length != 0 && !specific.Contains(a) && !specific.Contains(b)) continue;
                if (!OriginalSpeech(b)) continue;
                double fit = shared + Math.Log(1 + Math.Min(weight, other))
                    + (near ? 1 : 0) + Meaning(a) + Meaning(b);
                if (best == null || fit > best.Fit)
                    best = a.Timestamp < b.Timestamp || a.Timestamp == b.Timestamp && a.FirstSequence < b.FirstSequence
                        ? new(a,b,fit) : new(b,a,fit);
            }
        }
        return best;
    }
}
