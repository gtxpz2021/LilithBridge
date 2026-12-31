using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Read a passage, never infer a fact. A player line, its displayed
    // answer and the next player line can jointly match today's question
    // even when the later line would lose as a stand-alone search result.
    // This is a final fill of unused space; it cannot evict any prior choice.
    private LogicalDialogueUnit[] ReadThroughReply(LogicalDialogueCatalog catalog,
        ISet<string> query, ISet<string> anchors, ISet<string> present, ISet<string> excluded,
        Func<int, bool> eligible, int room, ISet<string>? leading = null,
        Func<LogicalDialogueUnit, bool>? replyRetrieved = null, bool closePair = false)
    {
        var none = Array.Empty<LogicalDialogueUnit>();
        bool discover = anchors.Count == 0 && !closePair;
        if (room <= 0 || query.Count == 0 || discover && (present.Count > 0 || room < 3 || leading != null))
            return none;
        var items = catalog.Units;
        var clues = query.Where(w => w.Length == 2).ToArray();
        if (discover && clues.Length < 2) return none;

        // In an otherwise empty lexical reading, find two separate clues
        // that converge on just these two originals. Do not pick one of
        // many exchanges sharing the same stock phrase.
        var postings = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        var uniquePairs = new Dictionary<(string, string), bool>();
        var starts = new HashSet<int>();
        if (discover)
        {
            var seen = new HashSet<int>();
            foreach (var clue in clues)
            {
                if (!catalog.TokenIndex.TryGetValue(clue, out var rows)) continue;
                var people = rows.Where(i => items[i].Role == "user" && eligible(i)).ToArray();
                if (people.Length < 2) continue;
                postings.Add(clue, people);
                foreach (int pos in people) if (!seen.Add(pos)) starts.Add(pos);
            }
            if (postings.Count < 2) return none;
        }
        else
        {
            for (int i = 0; i < items.Count; i++)
                if (items[i].Role == "user" && (present.Contains(items[i].Key)
                    || leading?.Contains(items[i].Key) == true)) starts.Add(i);
        }

        bool Supported(int first, int last, LogicalDialogueUnit reply)
        {
            var a = items[first];
            var b = items[last];
            var common = clues.Where(w => a.MatchingTokens.Contains(w) && b.MatchingTokens.Contains(w)).ToArray();
            // When the same two player lines independently lead the
            // semantic retrieval, a shared query clue suffices.
            if (leading != null && leading.Contains(a.Key) && leading.Contains(b.Key)
                && (common.Length > 0 || replyRetrieved?.Invoke(reply) == true)) return true;
            foreach (var x in common)
            foreach (var y in common)
            {
                if (string.CompareOrdinal(x, y) >= 0) continue;
                // Overlapping or touching bigrams of a single shared name
                // must not count twice, even if that name spans UI chunks.
                if (!Separate(a, x, y) || !Separate(b, x, y)) continue;
                if (!discover) return true;
                if (!uniquePairs.TryGetValue((x, y), out bool unique))
                    uniquePairs[(x, y)] = unique = postings.TryGetValue(x, out var left)
                        && postings.TryGetValue(y, out var right) && left.Intersect(right).Take(3).Count() == 2;
                if (unique) return true;
            }
            return false;
        }
        static bool Separate(LogicalDialogueUnit u, string x, string y)
        {
            int p = u.Text.IndexOf(x, StringComparison.OrdinalIgnoreCase);
            int q = u.Text.IndexOf(y, StringComparison.OrdinalIgnoreCase);
            return p >= 0 && q >= 0 && Math.Abs(p - q) > 2;
        }

        LogicalDialogueUnit[]? choice = null;
        bool closingGap = false, tied = false;
        foreach (int i in starts)
        {
            var a = items[i];
            if (!IsPassagePlayer(a)) continue;
            int j = i + 1;
            while (j < items.Count && items[j].SessionId != a.SessionId) j++;
            if (j >= items.Count || !IsPassageReply(a, items[j])) continue;
            var middle = items[j];
            int k = j + 1;
            while (k < items.Count && items[k].SessionId != a.SessionId) k++;
            if (k >= items.Count || !IsPassagePlayer(items[k])) continue;
            var b = items[k];
            if (b.FirstSequence != middle.LastSequence + 1 || (b.Timestamp - a.Timestamp).TotalMinutes > 30
                || !eligible(i) || !eligible(j) || !eligible(k)) continue;
            // A reply sandwiched between two already selected player
            // originals has stronger support than an unselected next turn.
            // An unanchored pair may only fill the inside of its own span.
            bool inside = present.Contains(a.Key) && present.Contains(b.Key);
            if (closePair ? !inside : !discover && !anchors.Contains(a.Key) && !anchors.Contains(b.Key)) continue;
            if (inside ? present.Contains(middle.Key) : closingGap || !Supported(i, k, middle)) continue;
            if (a.ComparableText == b.ComparableText) continue;
            var span = new[] { a, middle, b };
            var extra = span.Where(u => !present.Contains(u.Key)).ToArray();
            if (extra.Length > room || extra.Sum(u => u.Text.Length) > 768
                || span.Any(u => u.SourceSpans.Any(s => excluded.Contains(s.EventId)))
                || !PassageAllowed(a, middle, b)) continue;
            // Competing readings stay in their original rank. Adjacent
            // evidence alone does not decide which one is intended.
            if (choice != null && inside == closingGap) { tied = true; continue; }
            closingGap = inside;
            tied = false;
            choice = extra;
        }
        return tied ? none : choice ?? none;
    }

    // The per-session cap protects variety. When *every* player line in
    // one short uninterrupted run qualified on its own, a cap should not
    // punch holes in the story. Borrow only remaining companion slots.
    private LogicalDialogueUnit[] ContinuousHits(LogicalDialogueCatalog catalog,
        ISet<string> anchors, IReadOnlyList<LogicalDialogueUnit> overflow,
        IReadOnlyDictionary<string, LogicalDialogueUnit> selected, ISet<string> excluded,
        Func<LogicalDialogueUnit, bool> eligible, int room)
    {
        var none = Array.Empty<LogicalDialogueUnit>();
        if (room <= 0 || overflow.Count == 0 || anchors.Count < 2) return none;
        LogicalDialogueUnit[]? choice = null;
        foreach (var group in overflow.GroupBy(u => u.SessionId))
        {
            var missing = group.Where(u => !selected.ContainsKey(u.Key)).ToArray();
            if (missing.Length == 0 || missing.Length > room || missing.Sum(u => u.Text.Length) > 768) continue;
            var direct = anchors.Select(catalog.FindByKey).OfType<LogicalDialogueUnit>()
                .Where(u => u.SessionId == group.Key).ToArray();
            if (direct.Length < 2 || group.Key.Length == 0) continue;
            var players = direct.Concat(group).OrderBy(u => u.FirstSequence).ToArray();
            if (players.Length > 4 || players.Any(u => !IsPassagePlayer(u))
                || (players[^1].Timestamp - players[0].Timestamp).TotalMinutes > 30) continue;
            var span = catalog.Units.Where(u => u.SessionId == group.Key
                && u.FirstSequence >= players[0].FirstSequence && u.FirstSequence <= players[^1].FirstSequence).ToArray();
            if (span.Length != 2 * players.Length - 1 || span.Any(u => !eligible(u)
                || u.SourceSpans.Any(s => excluded.Contains(s.EventId)))) continue;
            bool intact = true;
            for (int i = 1; i < players.Length; i++)
            {
                var middle = span[i * 2 - 1];
                if (span[i * 2 - 2] != players[i - 1] || span[i * 2] != players[i]
                    || !IsPassageReply(players[i - 1], middle)
                    || !PassageAllowed(players[i - 1], middle, players[i]))
                {
                    intact = false;
                    break;
                }
            }
            if (!intact) continue;
            if (choice != null) return none;
            choice = missing;
        }
        return choice ?? none;
    }

    // Restore at most one short exchange before a player line already in
    // view. The two ends may enclose a whole missing turn, or the later
    // line may follow a displayed question. No inference of agreement or
    // cause. Missing words never choose another anchor.
    private LogicalDialogueUnit[] ExchangeBefore(LogicalDialogueCatalog catalog,
        IReadOnlyDictionary<string, LogicalDialogueUnit> shown, ISet<string> excluded,
        Func<LogicalDialogueUnit, bool> eligible, int room)
    {
        var none = Array.Empty<LogicalDialogueUnit>();
        if (room <= 0 || shown.Count == 0) return none;
        var items = catalog.Units;
        int Previous(int i)
        {
            if (i < 0) return -1;
            string session = items[i].SessionId;
            do { --i; } while (i >= 0 && items[i].SessionId != session);
            return i;
        }
        bool Allowed(LogicalDialogueUnit u) =>
            !u.SourceSpans.Any(s => excluded.Contains(s.EventId)) && eligible(u);
        var ends = shown.Values.Where(IsPassagePlayer).Select(u => u.Key).ToHashSet(StringComparer.Ordinal);
        var choice = none;
        int priority = 0;
        for (int k = items.Count - 1; k >= 2 && ends.Count > 0; k--)
        {
            var end = items[k];
            if (!ends.Remove(end.Key)) continue;
            int j = Previous(k), i = Previous(j);
            if (i < 0) continue;
            var start = items[i]; var answer = items[j];
            if (!IsPassagePlayer(start) || !IsPassageReply(start, answer)
                || end.FirstSequence != answer.LastSequence + 1
                || (end.Timestamp - start.Timestamp).TotalMinutes > 30) continue;
            var missing = new[] { start, answer }.Where(u => !shown.ContainsKey(u.Key)).ToArray();
            if (missing.Length == 0 || missing.Length > room || missing.Sum(u => u.Text.Length) > 768) continue;

            // Prefer the inside of an existing passage over an open end.
            // Both the visible pair and the optional earlier pair are
            // verified against the unfiltered sequence before use.
            int weight = shown.ContainsKey(start.Key) || IsQuestionExchange(start, answer, end) ? 1 : 0;
            if (!shown.ContainsKey(start.Key))
            {
                int a = Previous(i), p = Previous(a);
                if (p >= 0 && shown.ContainsKey(items[p].Key) && IsPassagePlayer(items[p])
                    && IsPassageReply(items[p], items[a]) && start.FirstSequence == items[a].LastSequence + 1
                    && (end.Timestamp - items[p].Timestamp).TotalMinutes <= 30 && Allowed(items[p])
                    && Allowed(items[a]) && PassageAllowed(items[p], items[a], start)) weight = 2;
            }
            if (weight <= priority || !Allowed(start) || !Allowed(answer) || !Allowed(end)
                || !PassageAllowed(start, answer, end)) continue;
            choice = missing;
            priority = weight;
            if (priority == 2) break;
        }
        return choice;
    }

    // "What did you call Grandpa's tune?" may match only the question
    // that elicited the title. Use the earlier input as a private search
    // key, never as speech by the requested speaker or as a second hit.
    private LogicalDialogueUnit[] RepliesByQuestion(LogicalDialogueCatalog catalog, string query,
        ISet<string> excluded, Func<int, bool> eligible, int room, Dictionary<string, string> cues)
    {
        var topic = MemorySemantics.CleanRecallSubject(query);
        var clues = CueTokens(topic);
        if (room <= 0 || clues.Count < 2) return Array.Empty<LogicalDialogueUnit>();
        var items = catalog.Units;
        var weights = new Dictionary<int, double>();
        foreach (var token in clues)
        {
            if (!catalog.TokenIndex.TryGetValue(token, out var positions)) continue;
            double weight = Math.Log(1d + (items.Count + 1d) / (positions.Length + 1d));
            foreach (int pos in positions)
                if (items[pos].Role == "user") weights[pos] = weights.GetValueOrDefault(pos) + weight;
        }

        var matches = new List<LogicalDialogueUnit>();
        foreach (var row in weights.OrderByDescending(p => p.Value)
            .ThenByDescending(p => items[p.Key].Timestamp).ThenByDescending(p => p.Key))
        {
            var input = items[row.Key];
            if (excluded.Contains(input.AnchorEventId)) continue;
            var hit = MemorySemantics.CompareMatchingTokens(clues, input.MatchingTokens);
            if (hit.Overlap < MemorySemantics.MinRecallOverlap || !hit.Relevant || !IsPassagePlayer(input)) continue;
            int j = row.Key + 1;
            while (j < items.Count && items[j].SessionId != input.SessionId) j++;
            if (j == items.Count || !eligible(j)) continue;
            var reply = items[j];
            if (!IsPassageReply(input, reply) || (reply.Timestamp - input.Timestamp).TotalMinutes > 30
                || reply.SourceSpans.Any(t => excluded.Contains(t.EventId)) || !PassageAllowed(input, reply)) continue;
            // Copy terms only from the present question. Join overlapping
            // bigrams only if the full phrase really occurs in both texts.
            var terms = new List<string>();
            for (int pos = 0; pos + 1 < topic.Length && terms.Count < 4; pos++)
            {
                int n = 1;
                while (pos + n < topic.Length && n < 12 && clues.Contains(topic.Substring(pos + n - 1, 2))
                    && input.Text.IndexOf(topic.Substring(pos, n + 1), StringComparison.OrdinalIgnoreCase) >= 0) n++;
                if (n <= 1) continue;
                string term = topic.Substring(pos, n);
                if (!terms.Contains(term)) terms.Add(term);
                pos += n - 1;
            }
            if (terms.Count > 0) cues[reply.VersionFingerprint] = "「" + string.Join("」「", terms) + "」";
            matches.Add(reply);
            if (matches.Count >= Math.Min(room, 2)) break;
        }
        return matches.ToArray();
    }

    private static bool IsPassagePlayer(LogicalDialogueUnit unit) =>
        unit is { Role: "user", Origin: "user", Coverage: "single_user_record", Text.Length: <= 512,
            SessionId.Length: > 0, FirstSequence: > 0 } && OriginalSpeech(unit);

    private static bool IsPassageReply(LogicalDialogueUnit player, LogicalDialogueUnit reply) =>
        reply is { Role: "assistant", Origin: "model", IsMessage: true,
            HeadKnown: true, HasGaps: false, Text.Length: <= 512 }
        && reply.SourceEventId == player.AnchorEventId && reply.FirstSequence == player.LastSequence + 1;

    // Negative filter only. A missing or outdated locator falls through to
    // the live reader. A positive lookup never replaces its byte, delivery,
    // version, permission and exact displayed-owner checks.
    private bool MayMatchDisplayedAnswer(LogicalDialogueCatalog catalog, SemanticRecallCandidate hit,
        Func<LogicalDialogueUnit, bool> eligible, ISet<string> excluded, ISet<string> seen)
    {
        if (!hit.EventId.StartsWith("generated/", StringComparison.Ordinal)) return false;
        string? key = IndexedDisplayOwner(hit.EventId["generated/".Length..], hit.Version);
        if (key == null) return true;
        return !seen.Contains(key) && catalog.FindByKey(key) is { IsMessage: true, Origin: "model",
                HeadKnown: true, HasGaps: false } reply && reply.TextHash == hit.TextHash
            && !reply.SourceSpans.Any(s => excluded.Contains(s.EventId)) && eligible(reply);
    }

    // The worker stores a fully displayed answer once, under its generated
    // owner. Resolve only an identical, completed display. No draft text
    // or generated ID travels into the conversation as historical speech.
    private LogicalDialogueUnit? DisplayedAnswer(LogicalDialogueCatalog catalog,
        SemanticRecallCandidate hit, string query, int maxLength = 512)
    {
        if (hit.Kind != "generated_reply" || !hit.EventId.StartsWith("generated/", StringComparison.Ordinal)
            || GetExactGeneratedReply(hit.EventId["generated/".Length..], query) is not { } source
            || source.VersionFingerprint != hit.Version || source.ReadMetadata.DeliveryOutcome != "completed"
            || catalog.FindByKey(source.LogicalOwnerKey) is not { IsMessage: true, Origin: "model",
                HeadKnown: true, HasGaps: false } reply
            || reply.Text.Length > maxLength || source.BodyText != reply.Text || reply.TextHash != hit.TextHash
            || !TrailAnswerAllowed(reply)
            || !new ContextRelevanceAnswerOwner(source, GeneratedMappedOriginals(source)).Covers(reply))
            return null;
        return reply;
    }

    private bool ReplyWasRetrieved(LogicalDialogueCatalog catalog, LogicalDialogueUnit reply,
        SemanticRecallResult result, string query) => result.Candidates.Any(hit =>
            hit.Score >= .33 && hit.TextHash == reply.TextHash
            && (catalog.ResolveCandidate(hit) ?? DisplayedAnswer(catalog, hit, query))?.Key == reply.Key);

    // Keep one unambiguous leading answer and its own question if room
    // remains. Skip the current input and other already-covered sources.
    // Never let a newly supplied line change the ranking or seed a hop.
    private LogicalDialogueUnit[] LeadingAnswer(LogicalDialogueCatalog catalog,
        SemanticRecallResult result, string query, ISet<string> excluded,
        IReadOnlyDictionary<string, LogicalDialogueUnit> selected, Func<LogicalDialogueUnit, bool> eligible)
    {
        var none = Array.Empty<LogicalDialogueUnit>();
        var best = result.Candidates.Where(h => h.Score >= .45 && !excluded.Contains(h.EventId)
                && h.Kind is "utterance" or "message" or "generated_reply")
            .OrderByDescending(h => h.Score).Take(2).ToArray();
        if (best.Length == 0 || best.Length == 2 && best[0].Score == best[1].Score
            || DisplayedAnswer(catalog, best[0], query) is not { } reply || selected.ContainsKey(reply.Key)
            || PassageInput(catalog, reply, excluded, eligible) is not { } question) return none;
        return selected.ContainsKey(question.Key) || excluded.Contains(question.AnchorEventId)
            ? new[] { reply } : new[] { question, reply };
    }

    // Follow the displayed answer's owner, never a neighbouring topic.
    // Both the semantic answer and the lexical spark use the same checks.
    private LogicalDialogueUnit? PassageInput(LogicalDialogueCatalog catalog, LogicalDialogueUnit reply,
        ISet<string> excluded, Func<LogicalDialogueUnit, bool> eligible) =>
        reply.Role == "assistant" && !reply.IsLowInfoFiller && !reply.SourceSpans.Any(s => excluded.Contains(s.EventId))
        && catalog.FindByEvent(reply.SourceEventId) is { } input && IsPassagePlayer(input)
        && input.SessionId == reply.SessionId && IsPassageReply(input, reply)
        && eligible(input) && eligible(reply) && PassageAllowed(input, reply) ? input : null;

    private bool PassageAllowed(LogicalDialogueUnit first, LogicalDialogueUnit middle, LogicalDialogueUnit? last = null)
    {
        // A filtered view can hide the second copy of a sequence or the
        // tail of an answer. Verify membership against the full archive.
        lock (_experienceLock)
        {
            var raw = GetExperienceValidationView();
            if (raw.GetOwnerReplyEvents(middle.SessionId, middle.SourceEventId, middle.Origin, middle.RequestId).Count
                != middle.SourceSpans.Count || !TrailAnswerAllowed(middle)) return false;
            var denied = SuppressedExperienceIds();
            var rows = first.Members.Concat(middle.Members).Concat(last?.Members ?? Array.Empty<MemoryTurn>()).ToArray();
            long end = last?.FirstSequence ?? middle.LastSequence;
            for (int i = 1; i < rows.Length; i++)
                if (rows[i].Timestamp < rows[i - 1].Timestamp) return false;
            if (end - first.FirstSequence != rows.Length - 1
                || !rows.All(t => raw.TryGetUnique(t.EventId, out var current)
                    && raw.GetRawFingerprint(current) == LogicalDialogueCatalog.RawFingerprint(t)
                    && IsConversationRecord(t) && IsRequestHistoryRecordAllowed(t, denied)
                    && NaturalMemoryContext(t).Length == 0)) return false;
            return raw.Turns.Count(t => t.SessionId == first.SessionId && t.Sequence >= first.FirstSequence
                && t.Sequence <= end) == rows.Length;
        }
    }
}
