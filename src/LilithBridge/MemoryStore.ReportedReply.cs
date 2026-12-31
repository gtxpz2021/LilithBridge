using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // A line reported as spoken/written now can have been quoted verbatim in
    // an old answer. Compare two bounded strings, not arbitrary substrings in
    // either turn. This only locates an exchange; it never records a relation.
    private static readonly Regex ReportedLine = new(
        @"(?:^|[\s，,。！？!?；;])我(?:就|真|试着|照着|后来|真的)?(?:[对跟向给](?:(?!没|未|不|别)\p{L}){1,6}?)?(?:说|问|回|写下|写|发|答)(?:了|道)?[：:,，\s]*[“「『""]?(?<line>[\p{L}\p{N}]{5,64})(?=$|[\s，,。！？!?；;”」』""])");

    private static (LogicalDialogueUnit? Answer, bool Ambiguous) ReportedAnswer(LogicalDialogueCatalog catalog, MatchCollection reports,
        string current)
    {
        LogicalDialogueUnit? found = null;
        foreach (Match match in reports)
        {
            string line = match.Groups["line"].Value;
            if (MemorySemantics.IsLowInfoGreetingOrFiller(line)) continue;
            var words = MemorySemantics.MatchingTokens(line)
                .Where(t => t.Length == 2 && !B1WeakSearchTokens.Contains(t)).ToArray();
            if (words.Length < 2) continue;
            // The least common bigram is just an index. A second possible
            // speaker or exchange is ambiguity, never a recency tiebreak.
            int[]? rows = null;
            foreach (string word in words)
            {
                if (!catalog.TokenIndex.TryGetValue(word, out var hits)) { rows = null; break; }
                if (rows == null || hits.Length < rows.Length) rows = hits;
            }
            if (rows == null) continue;
            foreach (int i in rows)
            {
                var u = catalog.Units[i];
                if (u.AnchorEventId == current || !u.Text.Contains(line, StringComparison.Ordinal)) continue;
                if (u.Role == "user") return (null, true); // already the player's wording
                if (u.Origin != "model" || !(u.Text.Contains("“" + line + "”", StringComparison.Ordinal)
                    || u.Text.Contains("「" + line + "」", StringComparison.Ordinal)
                    || u.Text.Contains("『" + line + "』", StringComparison.Ordinal)
                    || u.Text.Contains("\"" + line + "\"", StringComparison.Ordinal))) continue;
                if (found != null && found.Key != u.Key) return (null, true);
                found = u;
            }
        }
        return (found, false);
    }

    // Cross-word entry is possible only through a leading answer the normal
    // reader already sent in full. Keep its rank, salience and owner checks.
    private LogicalDialogueUnit? ReportedSemanticAnswer(LogicalDialogueCatalog catalog, string query,
        SemanticRecallResult semantic, B1RecalledQuote[] visible)
    {
        if (!SemanticResultMatches(query, semantic, SemanticDomain.Events)
            || !B1SemanticDiscoveryPermitted(query, semantic)) return null;
        var best = semantic.Candidates.Where(h => h.Kind is "utterance" or "message" or "generated_reply")
            .OrderByDescending(h => h.Score).Take(2).ToArray();
        if (best.Length == 0 || best.Length > 1 && best[0].Score == best[1].Score
            || best[0].Score < MinB1StrongUtteranceScore
            || !B1SemanticCandidatePermitted(best[0], semantic, false, true)
            || (catalog.ResolveCandidate(best[0]) ?? DisplayedAnswer(catalog, best[0], query)) is not { IsMessage: true } reply
            || !visible.Any(r => reply.SourceSpans.Any(s => s.EventId == r.Body.EventId))
            || !B1SemanticUtteranceMatchesQuery(query, reply.Text, best[0], false)) return null;
        return reply;
    }

    // The optional formation reader supplies only verified links. Without it
    // the original question and answer can still stand on their own.
    partial void ExtendReportedReply(B1Document doc, LogicalDialogueCatalog catalog, LogicalDialogueUnit reply,
        string query, BridgeConfig config, B1Packet packet, List<B1Material> extra);

    private B1Material[]? ReportedWords(B1Document doc, LogicalDialogueUnit unit)
    {
        var parts = ReflectionWords(doc, unit, "returned_speech", B1ReplyPermission(doc));
        if (parts == null || parts.Any(m => m.State != "current")) return null;
        return parts.Select(m => m with { Ref = m.Ref with { Purpose = "current" } }).ToArray();
    }

    // A new bubble, retraction or correction may arrive after assembly.
    // Validate only these groups against the live owner, including singletons.
    private bool ReturnedSpeechCurrent(B1Document doc, B1Packet packet)
    {
        if (!packet.Materials.Any(m => m.DependencyRole == "returned_speech")) return true;
        var raw = GetExperienceValidationView();
        var allowed = B1ReplyPermission(doc);
        foreach (var group in packet.Materials.Where(m => m.DependencyRole == "returned_speech").GroupBy(ReflectionUnitKey))
        {
            if (group.Any(m => !ResolveB1(m.Ref with { Purpose = "current" }, doc, new(), needMaterial: false).Found))
                return false;
            var head = group.First();
            if (head.Origin != "model") continue;
            if (!raw.TryGetUnique(head.Ref.Version, out var t) || !HistoryBoundary.TryReplyBubble(t, out string request, out _)
                || !allowed(head.Ref.Version)
                || raw.GetOwnerReplyEvents(t.SessionId, t.SourceEventId, t.Origin, request).Count != group.Count()) return false;
        }
        return true;
    }

    private void RejoinReportedReply(B1Document doc, B1Packet packet, string query, B1Reencounter ordinary,
        SemanticRecallResult? semantic, IReadOnlyList<RequestSourceBody>? bodies, IReadOnlyList<RequestSourceBody>? fallback)
    {
        if (packet.Diagnostic == "view_partial_budget" || BreaksCue(query)
            || !packet.Materials.Any(m => m.DependencyRole == "input" && m.Origin == "user" && m.Text == query)) return;
        var reports = ReportedLine.Matches(query);
        var activities = ActivityReport.Matches(query);
        bool mayFollow = semantic is { Unavailable.Length: 0, IndexComplete: true }
            && ordinary.Quotes.Any(q => q.Body.Role == "assistant");
        if ((reports.Count == 0 && activities.Count == 0 && !mayFollow
            && !ordinary.Quotes.Any(q => q.Body.Role == "user")) || !TrailAllowed(ordinary.Config, query, false)) return;

        var catalog = CurrentLogicalMessageCatalog();
        if (catalog.FindByEvent(packet.UserEventId) is not { } submitted || !OriginalSpeech(submitted)) return;
        var (answer, ambiguous) = ReportedAnswer(catalog, reports, packet.UserEventId);
        // A paraphrase can still have a strong semantic owner. A tie cannot
        // be resolved by silently picking one of the competing exchanges.
        if (ambiguous) return;
        if (answer == null && mayFollow) answer = ReportedSemanticAnswer(catalog, query, semantic!, ordinary.Quotes);
        if (answer == null && activities.Count > 0) answer = ActivityOwner(catalog, activities);
        bool adjacent = answer == null;
        if (adjacent) answer = ExplainedAnswer(catalog, ordinary.Quotes, packet.UserEventId);
        if (answer == null || PassageInput(catalog, answer, new HashSet<string> { packet.UserEventId }, _ => true)
                is not { } input || input.AnchorEventId == packet.UserEventId
            || ReportedWords(doc, input) is not { } question || ReportedWords(doc, answer) is not { } reply) return;
        var pair = question.Concat(reply).ToList();
        var shown = packet.Materials.ToDictionary(m => m.Ref.Key, StringComparer.Ordinal);
        bool Present(B1Material m) => shown.ContainsKey(m.Ref.Key);
        bool Carried(B1Material m) => Present(m) || RequestSourceBody.Match(bodies, m) != null;
        if (pair.Any(m => shown.TryGetValue(m.Ref.Key, out var old)
            && (old.SuppliedRanges != null || old.VersionFingerprint != m.VersionFingerprint))
            || reply.Any(Present) && !reply.All(Present)) return;

        var extra = new List<B1Material>();
        if (!adjacent) ExtendReportedReply(doc, catalog, answer, query, ordinary.Config, packet, extra);
        // A prior opinion may be absent, withdrawn, or predate the reply.
        // Use only the actual exchange, with no inferred citation or status.
        bool linked = extra.Any(m => m.Origin == "user");
        var next = linked ? null : NextTrailInput(catalog, answer);
        if (!linked && OpaqueContinuation(answer, next, packet.UserEventId)) return;
        if (next != null && CanContinueWith(next, packet.UserEventId))
        {
            var reaction = ImmediateReply(catalog, next);
            bool pickup = Invitation.IsMatch(answer.Text) && Uptake.IsMatch(next.Text);
            if (adjacent || pickup || ExplanationInExchange(answer, next, reaction))
            {
                if (!PassageAllowed(input, answer, next) || ReportedWords(doc, next) is not { } spoken) return;
                if (spoken.Any(m => Present(m) && (shown[m.Ref.Key].SuppliedRanges != null
                    || shown[m.Ref.Key].VersionFingerprint != m.VersionFingerprint))) return;
                extra.InsertRange(0, spoken.Where(m => !Present(m)));
                if (!adjacent && reaction != null && PassageAllowed(next, reaction)
                    && ReportedWords(doc, reaction) is { } response && !response.Any(Present))
                    extra.InsertRange(spoken.Count(m => !Present(m)), response);
            }
        }
        if (extra.Count == 0 && pair.All(Carried)) return;
        var add = pair.Where(m => !Present(m)).ToList();
        if (extra.Count > 0)
        {
            int before = packet.Materials.Count;
            B1ProjectionBudget.TryRejoin(packet, add.Concat(extra).ToArray(), fallback);
            if (packet.Materials.Count != before)
            {
                // Offer only this visible note. LocateB1Formation runs next
                // and retains first claim on the existing single address.
                if (extra.FirstOrDefault(m => m.Ref.Kind == "b1" && m.Relation.Length == 0) is { } note)
                    packet.FormationLookupKey = note.Ref.Key;
                return;
            }
            // The participant's next words outrank the optional note and
            // our response to it. Do not fall back to the earlier guess alone.
            if (extra.Any(m => m.Origin == "user"))
            {
                if (extra.Any(m => m.Ref.Kind == "b1"))
                    B1ProjectionBudget.TryRejoin(packet, add.Concat(extra.Where(m => m.Ref.Kind != "b1")).ToArray(), fallback);
                if (packet.Materials.Count == before && extra.Any(m => m.Origin == "model"))
                    B1ProjectionBudget.TryRejoin(packet, add.Concat(extra.Where(m => m.Origin == "user")).ToArray(), fallback);
                return;
            }
            if (pair.All(Carried)) return;
        }
        // No slicing or evicting to display a note. Keep the exchange whole.
        B1ProjectionBudget.TryRejoin(packet, add, fallback);
    }
}

