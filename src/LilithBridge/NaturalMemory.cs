namespace LilithBridge;

// Existing records can carry source links, revisions and withdrawals. Resolving
// these is independent of whether a new conversation produces a memory write.
internal sealed partial class MemoryStore
{
    private const string NaturalRevisionKind = "natural.memory.revision";

    private bool NaturalSourceCurrent(string id, string quote) => VerifyUserEvidence(id, quote)
        && !HasUnincorporatedCorrection(new MemoryTurn { SourceEventIds = new[] { id } })
        && !HasRawSourceCorrection(id);

    // A later source correction does not mutate the old save or its original
    // speech. Neither may occupy a current-fact slot on its own. Keep separate
    // correction links intact even when the same utterance was corrected twice.
    private static bool CurrentRecallFact(MemoryTurn turn, IReadOnlyList<MemoryTurn> corrections)
    {
        if (turn.Kind == "chat")
            return !corrections.Any(c => IsActiveLifecycle(c) && c.SourceEventId != turn.EventId
                && c.SourceEventIds.Contains(turn.EventId));
        return turn.Kind is not ("autonomous" or NaturalRevisionKind)
            || !HasUnincorporatedCorrectionFast(turn, corrections);
    }

    // The family link is bounded to the revised record; no general recall algorithm changes.
    private MemoryTurn? NaturalParent(MemoryTurn current) => NaturalAncestors(current).OrderByDescending(t => t.Revision).FirstOrDefault();

    private IEnumerable<MemoryTurn> NaturalAncestors(MemoryTurn current) => current.Kind != NaturalRevisionKind
        ? Array.Empty<MemoryTurn>() : _autonomous.Where(t => t.RecallId == current.RecallId && t.Revision < current.Revision
            && IsDerivedMemoryVisible(t) && VerifyUserEvidence(t.SourceEventId, t.Evidence));

    private string NaturalMemoryContext(MemoryTurn turn)
    {
        var current = turn.Kind == NaturalRevisionKind ? turn : _autonomous.FirstOrDefault(t => t.Kind == NaturalRevisionKind
            && IsActiveLifecycle(t) && IsDerivedMemoryVisible(t) && (t.SourceEventId == turn.EventId || t.SourceEventIds.Contains(turn.EventId)));
        // Historical and semantic readers use this same association for
        // presentation and revalidation. Do not quote an unrequested update.
        if ((current != null && HasUnincorporatedCorrection(current)) || HasRawSourceCorrection(turn.EventId))
            return "[原话更正关联，历史记录]";
        var parent = current == null ? null : NaturalParent(current);
        var root = current == null ? null : NaturalAncestors(current).OrderBy(t => t.Revision).FirstOrDefault();
        return parent == null ? "" : "[记录修订关联；旧说法仅用于历史定位，不是当前事实] 旧原话=" + parent.Text
            + (root != null && root.EventId != parent.EventId ? "; 最初对象原话=" + root.Text : "")
            + "; 新原话=" + current!.Text + "; 当前记录=" + current.RecallId + "; revision=" + current.Revision;
    }

    private MemoryTurn WithNaturalMemoryContext(MemoryTurn turn)
    {
        var copy = turn.Copy(); copy.NaturalMemoryReadContext = NaturalMemoryContext(turn); return copy;
    }

    private IReadOnlyList<MemoryTurn> RankWithNaturalRevisions(List<MemoryTurn> available, string? query, int max)
    {
        var linked = available.Where(t => NaturalAncestors(t).Any(parent => MemorySemantics.IsRelevantRecall(query, parent.Text)))
            .OrderByDescending(t => t.Timestamp);
        return linked.Concat(MemorySemantics.RankForRecall(available, query, DateTimeOffset.UtcNow, max))
            .GroupBy(t => t.EventId).Select(g => g.First()).Take(Math.Max(0, max)).Select(WithNaturalMemoryContext).ToList();
    }
}
