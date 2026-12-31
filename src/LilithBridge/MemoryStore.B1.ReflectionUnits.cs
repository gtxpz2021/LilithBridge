using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Keep the original delivery records for verification. A reflection can
    // cite the displayed speech once, with one alias covering the exact set
    // supplied. A gap, a missing head or ambiguous order cannot create a
    // second voice. Legacy independent records keep their own identity.
    private static bool ReflectionUnitAllowed(LogicalDialogueUnit unit) =>
        unit.IsMessage ? unit.HeadKnown && !unit.HasGaps
            : !HistoryBoundary.TryReplyId(unit.AnchorEventId, out _, out _);

    private B1Material[]? ReflectionWords(B1Document doc, LogicalDialogueUnit unit,
        string role, Func<string, bool> replyAllowed)
    {
        if (!ReflectionUnitAllowed(unit) || !replyAllowed(unit.AnchorEventId)) return null;
        var parts = new List<B1Material>();
        foreach (var t in unit.Members)
        {
            if (!IsConversationRecord(t) || IsLocalManagementInput(t)) return null;
            var reference = new B1Ref("utterance", t.EventId, B1Hash(t.Text), "history");
            var resolved = ResolveB1(reference, doc, new());
            if (resolved.Material is not { } m || !B1ReadOnlyMaterialAllowed(m)) return null;
            parts.Add(m with { DependencyRole = role });
        }
        if (parts.Count == 1) return parts.ToArray();
        var first = parts[0].Ref;
        var root = new B1Ref("utterance", unit.SourceEventId, "", "history");
        return parts.Select(m => m with { ReplyRunFirst = first, ReplyRoot = root }).ToArray();
    }

    private static string ReflectionUnitKey(B1Material m) => m.ReplyRunFirst?.Key ?? m.Ref.Key;

    private static void AssignReflectionRefs(B1Packet packet)
    {
        var visible = new B1Packet { Id = packet.Id,
            Materials = packet.Materials.DistinctBy(ReflectionUnitKey).ToList() };
        B1Continuity.AssignShortRefs(visible);
        foreach (var pair in visible.ShortRefs) packet.ShortRefs.Add(pair.Key, pair.Value);
    }

    // A later bubble changes what constitutes this answer. Recheck membership
    // even for a former singleton, before dispatch and again before retaining.
    private bool ReflectionSpeechUnchanged(B1Packet packet, B1Document doc)
    {
        if (!B1FollowingCurrent(packet)) return false;
        var catalog = CurrentLogicalMessageCatalog();
        var allowed = B1ReplyPermission(doc);
        foreach (var group in packet.Materials.Where(m => m.Ref.Kind == "utterance" && m.Origin == "model")
            .GroupBy(ReflectionUnitKey))
        {
            var first = group.First();
            if (catalog.FindByEvent(first.Ref.Version) is not { } unit || !ReflectionUnitAllowed(unit)
                || !allowed(first.Ref.Version) || group.Key != first.Ref.Key
                || !group.Select(m => m.Ref.Version).SequenceEqual(unit.SourceSpans.Select(s => s.EventId))) return false;
        }
        return true;
    }

    private static string[] CitationUnitKeys(IEnumerable<B1Ref> sources, LogicalDialogueCatalog catalog) =>
        sources.Where(r => r.Kind == "utterance")
            .Select(r => catalog.FindByEvent(r.Version)?.Key ?? r.Key)
            .Distinct(StringComparer.Ordinal).ToArray();
}
