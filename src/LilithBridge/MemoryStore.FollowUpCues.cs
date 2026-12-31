using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Request-local only. A player's question and a later hint can each
    // describe a different part of one archived exchange. No assistant
    // conjecture, search hit or permission is inherited from a prior turn.
    private LogicalDialogueUnit[] FollowUpCues(IReadOnlyList<MemoryTurn> history, string? query,
        LogicalDialogueCatalog catalog, Func<int, bool> available, ISet<string> excluded,
        ISet<string> present, int room)
    {
        var none = Array.Empty<LogicalDialogueUnit>();
        if (room <= 0 || history.Count < 3 || string.IsNullOrWhiteSpace(query)
            || history[^1].Text != query || history[^1].SessionId != _sessionId
            || !AllowsCueContinuation(query!) || !OrdinaryCue(query!)) return none;
        bool questionNow = Regex.IsMatch(query!, @"[?？]");
        bool statements = false;
        LogicalDialogueUnit? currentAnswer = null;
        bool hint = !questionNow && StartsLikeHint(query!);

        // Resolve the exact represented suffix, not "the last question we
        // can still find". A dropped management input, intervening event,
        // missing display span or filtered turn breaks succession.
        int cursor = history.Count;
        LogicalDialogueUnit? Previous()
        {
            if (cursor == 0 || catalog.FindByEvent(history[cursor - 1].EventId) is not { } unit
                || unit.SessionId != _sessionId || unit.SourceSpans.Count > cursor) return null;
            var members = unit.Members;
            cursor -= members.Count;
            for (int i = 0; i < members.Count; i++)
                if (LogicalDialogueCatalog.RawFingerprint(history[cursor + i])
                    != LogicalDialogueCatalog.RawFingerprint(members[i])) return null;
            return unit;
        }

        var current = Previous();
        if (current == null || !IsCuePlayer(current)) return none;
        var newer = current;
        var earlier = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A question followed by at most two hints. Recompute from visible
        // originals each time, including after deletion or a policy change.
        int depth = 0;
        for (;; depth++)
        {
            var answer = Previous();
            var prior = Previous();
            if (prior == null || answer == null) return none;
            bool question = IsCueQuestion(prior.Text);
            // For two plain statements, only consider a missing player line
            // when the ordinary reading is empty. Validate costly archive
            // ownership only after both ends have independent lexical support.
            if (!question && !hint && !IsCueQuestion(query!) && depth == 0 && present.Count == 0
                && AllowsCueContinuation(prior.Text))
            {
                statements = true;
                currentAnswer = answer;
            }
            if (!question && !statements && (!hint || depth > 0 || !AllowsCueContinuation(prior.Text)
                    || !StartsLikeHint(prior.Text))) return none;
            if (!IsCuePlayer(prior) || !IsPassageReply(prior, answer)
                || newer.FirstSequence != answer.LastSequence + 1
                || (current.Timestamp - prior.Timestamp).TotalMinutes > 30
                || !OrdinaryCue(prior.Text) || !statements && !PassageAllowed(prior, answer, newer)) return none;
            earlier.UnionWith(CueTokens(prior.Text));
            newer = prior;
            if (question || statements) break;
        }

        var latest = CueTokens(current.Text);
        // A repetition (including the same name split differently) does
        // not count as a second clue. Keep independent details on both sides.
        RemoveSharedCues(earlier, latest);
        // Apply the same rarity test to discovery and final evidence.
        int limit = Math.Max(6, catalog.Units.Count / 30);
        if (!hint) limit = Math.Min(limit, 32);
        var postings = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        bool TooCommonOrMissing(string term)
        {
            if (!catalog.TokenIndex.TryGetValue(term, out var hits)) return true;
            // For the player-to-player comparison, repetition by the model
            // is neither evidence nor a reason to discard a player's clue.
            if (statements && hits.Length <= 128)
                hits = hits.Where(i => catalog.Units[i].Role == "user").ToArray();
            if (hits.Length == 0 || hits.Length > limit) return true;
            postings[term] = hits;
            return false;
        }
        earlier.RemoveWhere(TooCommonOrMissing);
        latest.RemoveWhere(TooCommonOrMissing);
        if (earlier.Count == 0 || latest.Count == 0) return none;

        if (statements)
        {
            if (earlier.Count < 2 || latest.Count < 2 || !Independent(current, latest)) return none;
            // Only one earlier passage can qualify. Two separated details in
            // the new input must also occur separately in the later old input.
            // The two preceding player lines must independently match as well.
            var items = catalog.Units;
            LogicalDialogueUnit? found = null;
            foreach (int i in latest.SelectMany(w => postings[w]).Distinct())
            {
                if (i < 2 || !available(i) || !available(i - 1) || !available(i - 2)) continue;
                var detail = items[i];
                if (!IsCuePlayer(detail) || detail.SessionId == _sessionId || detail.Timestamp >= newer.Timestamp
                    || detail.Text.Length > 768 || BreaksCue(detail.Text) || !Independent(detail, latest)) continue;
                var subject = items[i - 2];
                var reply = items[i - 1];
                if (!IsCuePlayer(subject) || subject.SessionId != detail.SessionId || reply.SessionId != subject.SessionId
                    || !IsPassageReply(subject, reply) || detail.FirstSequence != reply.LastSequence + 1
                    || (detail.Timestamp - subject.Timestamp).TotalMinutes > 30 || BreaksCue(subject.Text)
                    || !SamePair(newer, subject, earlier) || !SamePair(current, detail, latest)
                    || reply.SourceSpans.Any(m => excluded.Contains(m.EventId))
                    || !PassageAllowed(subject, reply, detail)) continue;
                if (found != null) return none;
                found = detail;
            }
            return found != null && PassageAllowed(newer, currentAnswer!, current) ? new[] { found } : none;
        }

        // Intersect postings by the *owner* of an exchange. The two clues
        // may lie in one original, or in its question and displayed answer.
        var left = new HashSet<string>(StringComparer.Ordinal);
        var right = new HashSet<string>(StringComparer.Ordinal);
        var replies = new HashSet<LogicalDialogueUnit>();
        void Collect(IEnumerable<string> terms, HashSet<string> owners)
        {
            foreach (var term in terms)
            {
                foreach (int pos in postings[term])
                {
                    if (!available(pos)) continue;
                    var u = catalog.Units[pos];
                    if (u.Timestamp > newer.Timestamp || u.SessionId == _sessionId && u.LastSequence >= newer.FirstSequence
                        || u.SourceSpans.Any(s => excluded.Contains(s.EventId))) continue;
                    if (u.Role == "user") owners.Add(u.AnchorEventId);
                    else if (u.IsMessage && !u.HasGaps && u.HeadKnown && u.Origin == "model")
                    {
                        owners.Add(u.SourceEventId);
                        replies.Add(u);
                    }
                }
            }
        }
        Collect(earlier, left);
        Collect(latest, right);
        left.IntersectWith(right);
        if (left.Count == 0) return NearbyPassages();
        var byOwner = replies.ToLookup(r => r.SourceEventId, StringComparer.Ordinal);
        LogicalDialogueUnit[]? match = null;
        foreach (string key in left)
        {
            if (catalog.FindByEvent(key) is not { } player || !IsCuePlayer(player)
                || excluded.Contains(key) || player.Timestamp > newer.Timestamp) continue;
            LogicalDialogueUnit[]? found = null;
            if (SupportsBoth(player) && OriginalCueAllowed(player)) found = new[] { player };
            foreach (var reply in byOwner[key])
            {
                if (reply.SessionId != player.SessionId || !IsPassageReply(player, reply)
                    || !(SupportsBoth(reply) || SupportsAcross(player, reply))
                    || !PassageAllowed(player, reply)) continue;
                if (found?.Length == 2) return NearbyPassages();
                found = new[] { player, reply };
            }
            if (found == null) continue;
            if (match != null) return NearbyPassages();
            match = found;
        }
        if (match == null) return NearbyPassages();
        var add = match.Where(u => !present.Contains(u.Key)).ToArray();
        if (add.Length > room || add.Sum(u => u.Text.Length) > 768) return NearbyPassages();
        return NearbyPassages(add);

        // An incidental detail can precede or follow the exchange it evokes.
        // Search only bounded postings for the player's own two clues. Never
        // use the intervening assistant guess as a query or a source of truth.
        LogicalDialogueUnit[] NearbyPassages(LogicalDialogueUnit[]? original = null)
        {
            original ??= none;
            if (depth != 0 || original.Length >= room) return original;
            // Common words neither count as support nor veto rarer details.
            var leftClues = earlier.Where(t => postings[t].Length <= 32).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rightClues = latest.Where(t => postings[t].Length <= 32).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (leftClues.Count == 0 || rightClues.Count == 0) return original;
            var positions = new HashSet<int>();
            foreach (string word in rightClues)
            foreach (int pos in postings[word])
                if (catalog.Units[pos].Role == "user" && available(pos)) positions.Add(pos);
            var picked = new List<LogicalDialogueUnit>(original);
            int chars = original.Sum(u => u.Text.Length);
            var items = catalog.Units;
            var ordered = positions.OrderByDescending(i => i).ToArray();
            bool newQuestion = questionNow && !StartsLikeHint(query!);
            // Prefer short passages. Further back, require stronger support
            // from the new detail, then from both ends. Each intervening
            // reply must belong to its own player prompt.
            for (int distance = 1; distance <= 3; distance++)
            foreach (int detailAt in ordered)
            {
                Include(detailAt - 2 * distance, detailAt, distance);
                Include(detailAt + 2 * distance, detailAt, distance);
                if (picked.Count == room) return picked.ToArray();
            }
            return picked.ToArray();

            void Include(int subjectAt, int detailAt, int distance)
            {
                if (subjectAt < 0 || subjectAt >= items.Count || !available(subjectAt) || picked.Count == room) return;
                var subject = items[subjectAt];
                var detail = items[detailAt];
                if (subject.Role != "user" || subject.SessionId != detail.SessionId
                    || subject.ComparableText == detail.ComparableText || !leftClues.Overlaps(subject.MatchingTokens)
                    || !rightClues.Overlaps(detail.MatchingTokens)) return;
                bool leftStrong = Independent(subject, leftClues);
                bool rightStrong = Independent(detail, rightClues);
                int start = Math.Min(subjectAt, detailAt), end = Math.Max(subjectAt, detailAt);
                // A displayed answer and a neighbouring player line may
                // already be available. Two shorter clues can then restore
                // just the missing end of that exchange, never a new passage.
                bool closing = distance == 1 && present.Contains(items[start + 1].Key)
                    && present.Contains(detail.Key);
                if (newQuestion && !rightStrong) return;
                if (!(leftStrong || rightStrong || closing)) return;
                if (distance == 2 && !rightStrong) return;
                if (distance == 3 && !(leftStrong && rightStrong)) return;
                var last = items[end];
                if (last.Timestamp > newer.Timestamp || last.SessionId == _sessionId && last.LastSequence >= newer.FirstSequence
                    || (last.Timestamp - items[start].Timestamp).TotalMinutes > 30) return;
                var extra = new List<LogicalDialogueUnit>();
                int size = 0;
                for (int i = start; i <= end; i++)
                {
                    var unit = items[i];
                    if (!available(i) || unit.SessionId != last.SessionId
                        || unit.SourceSpans.Any(s => excluded.Contains(s.EventId))) return;
                    if ((i - start) % 2 == 0)
                    {
                        if (!IsCuePlayer(unit) || BreaksCue(unit.Text)
                            || i > start && unit.FirstSequence != items[i - 1].LastSequence + 1) return;
                    }
                    else if (!IsPassageReply(items[i - 1], unit)) return;
                    if (present.Contains(unit.Key) || picked.Contains(unit)) continue;
                    extra.Add(unit);
                    size += unit.Text.Length;
                }
                if (extra.Count == 0 || picked.Count + extra.Count > room || chars + size > 768) return;
                for (int i = start; i < end; i += 2)
                    if (!PassageAllowed(items[i], items[i + 1], items[i + 2])) return;
                picked.AddRange(extra);
                chars += size;
            }
        }
        static bool SamePair(LogicalDialogueUnit a, LogicalDialogueUnit b, HashSet<string> words)
        {
            var shared = words.Where(w => a.MatchingTokens.Contains(w) && b.MatchingTokens.Contains(w)).ToArray();
            static int Position(LogicalDialogueUnit u, string w) => u.Text.IndexOf(w, StringComparison.OrdinalIgnoreCase);
            foreach (var x in shared)
            foreach (var y in shared)
            {
                int ax = Position(a, x), ay = Position(a, y);
                int bx = Position(b, x), by = Position(b, y);
                if (ax < 0 || bx < 0 || ay - ax <= 2 || by - bx <= 2) continue;
                // A shared name or verbatim phrase is a single clue, even
                // if it contributed many overlapping bigrams to the index.
                if (ay - ax != by - bx || string.Compare(a.Text, ax, b.Text, bx, ay - ax + 2,
                        StringComparison.OrdinalIgnoreCase) != 0) return true;
            }
            return false;
        }
        static bool Independent(LogicalDialogueUnit u, HashSet<string> words)
        {
            int first = int.MaxValue, last = -1;
            foreach (string word in words.Where(u.MatchingTokens.Contains))
            {
                int i = u.Text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
                if (i < 0) continue;
                first = Math.Min(first, i);
                last = Math.Max(last, i);
            }
            return last >= 0 && last - first > 2;
        }

        bool SupportsBoth(LogicalDialogueUnit u)
        {
            foreach (var x in earlier.Where(u.MatchingTokens.Contains))
            foreach (var y in latest.Where(u.MatchingTokens.Contains))
            {
                int a = u.Text.IndexOf(x, StringComparison.OrdinalIgnoreCase);
                int b = u.Text.IndexOf(y, StringComparison.OrdinalIgnoreCase);
                if (a >= 0 && b >= 0 && Math.Abs(a - b) > 2) return true;
            }
            return false;
        }
        bool SupportsAcross(LogicalDialogueUnit a, LogicalDialogueUnit b) =>
            earlier.Overlaps(a.MatchingTokens) && latest.Overlaps(b.MatchingTokens)
            || latest.Overlaps(a.MatchingTokens) && earlier.Overlaps(b.MatchingTokens);
    }

    private bool OriginalCueAllowed(LogicalDialogueUnit player)
    {
        lock (_experienceLock)
        {
            var raw = GetExperienceValidationView();
            return raw.TryGetUnique(player.AnchorEventId, out var t) && IsConversationRecord(t)
                && raw.GetRawFingerprint(t) == LogicalDialogueCatalog.RawFingerprint(player.Members[0])
                && IsRequestHistoryRecordAllowed(t, SuppressedExperienceIds()) && NaturalMemoryContext(t).Length == 0;
        }
    }

    private static bool IsCuePlayer(LogicalDialogueUnit unit) => IsPassagePlayer(unit)
        && unit.Members[0] is { PageReference: null, ResultReference: null };

    private static bool OrdinaryCue(string text) => !MemorySemantics.SkipAutomaticRecall(text)
        && MemorySemantics.ParseSpeechRelativeRecall(text) == null
        && MemorySemantics.ParseExperienceRecallQuery(text) == null
        && MemorySemantics.RequestedHistorySpeaker(text).Length == 0
        && MemorySemantics.RecallIdentifiers(text).Length == 0
        && UtteranceAttribution.LiteralQuotes(text).Length == 0
        && MemorySemantics.ExperienceContentQuery(text) == text;

    // These cues narrow discovery only. They confer no authority to read,
    // decide whether the prior answer was right, or write a relationship.
    private static bool AllowsCueContinuation(string text) => text.Length <= 120 && !BreaksCue(text);

    private static bool BreaksCue(string text) => Regex.IsMatch(text, @"换(?:个|一个)?话题|说点别的|不说这个|不聊了|不找了|不用找|别找了|算了|先不提|不提了|先放下");

    private static bool StartsLikeHint(string text) => Regex.IsMatch(text, @"^\s*(?:(?:我)?(?:还记得|记得|想起来|印象里)|还有|好像|似乎|就是|那(?:个|次|回|天|里|时候)|当时|应该是|[一-鿿]{2,6}[。…]*\s*$)");

    private static bool IsCueQuestion(string text) =>
        Regex.IsMatch(text, @"[?？]|(?:吗|呢|来着)[。…\s]*$");

    // Presentation only. Never open an archive, change retrieval, or judge a
    // previous reply here. Both questions need their own cue in supplied speech.
    internal static bool HasComparisonCues(string prior, string current, IReadOnlyList<LogicalDialogueUnit> supplied)
    {
        if (supplied.Count == 0 || !AllowsCueContinuation(prior) || !AllowsCueContinuation(current)
            || !IsCueQuestion(prior) || !IsCueQuestion(current)) return false;
        var earlier = CueTokens(prior);
        var latest = CueTokens(current);
        RemoveSharedCues(earlier, latest);
        // A single overlapping bigram in the new question often survives
        // even a complete topic change. Never apply this floor to retrieval.
        bool InView(string cue) => supplied.Any(unit => unit.ContainsExact(cue));
        return earlier.Any(InView) && latest.Where(InView).Take(2).Count() == 2;
    }

    private static void RemoveSharedCues(HashSet<string> earlier, HashSet<string> latest)
    {
        var shared = earlier.Intersect(latest, StringComparer.OrdinalIgnoreCase).ToArray();
        earlier.ExceptWith(shared);
        latest.ExceptWith(shared);
    }

    private static HashSet<string> CueTokens(string text)
    {
        // Remove conversational framing before matching, not after tokenization:
        // adjacent characters across a removed phrase must not form a clue.
        var details = Regex.Replace(text, @"还记得|我记得|记得|想起来|好像|似乎|还有|就是|当时|那个|那次|那回|那天|那里|那时候|上次|以前|什么|怎么|哪里|哪个|来着|我们|咱们|应该是|印象里|有关|细节|线索", " ");
        return MemorySemantics.MatchingTokens(details).Where(w => w.Length == 2)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
