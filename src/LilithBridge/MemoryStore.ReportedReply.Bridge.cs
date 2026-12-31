using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Compose with the formation reader. Mere presence in a past prompt
    // does not qualify. Do not invent a citation of the answer from one of
    // its input. Leave unrelated targets and competing readings to my_trail.
    partial void ExtendReportedReply(B1Document doc, LogicalDialogueCatalog catalog, LogicalDialogueUnit reply,
        string query, BridgeConfig config, B1Packet packet, List<B1Material> extra)
    {
        var matches = FindReplyThreads(reply, query, config, 4)
            .Where(t => t.CitesReply || t.CitesInput && t.NextCitedEventId.Length != 0).ToArray();
        if (matches.Length != 1) return;
        var hit = matches[0];
        if (FindB1(doc, hit.Version) is not { } e || e.Target.Length > 0
            || !SelectionTargetAvailable(doc, e.Version, new())
            || TrailMaterial(doc, "b1", hit.Version) is not { } note
            || packet.Materials.Any(m => m.Ref.Key == note.Ref.Key || m.Ref.Kind == "b1"
                && m.OriginKeys.Split('\u001f').Intersect(note.OriginKeys.Split('\u001f')).Any())) return;
        string from = hit.CitesInput ? reply.SourceEventId : reply.AnchorEventId;
        if (!e.Sources.Any(s => s.Kind == "utterance" && s.Version == from)) return;
        if (hit.NextCitedEventId.Length > 0)
        {
            // Only the next *cited* submission, never the next on the clock.
            if (hit.NextCitedEventId == packet.UserEventId
                || catalog.FindByEvent(hit.NextCitedEventId) is not { } next || !IsPassagePlayer(next)
                || BreaksCue(next.Text) || MemorySemantics.SkipAutomaticRecall(next.Text)
                || ReportedWords(doc, next) is not { } words) return;
            extra.AddRange(words);
            // Keep her immediate response if the same formation received it
            // intact as well. It remains context even when it acknowledges
            // a correction. Nothing labels the new input an answer to either.
            var answers = e.Packet.Materials.Where(m => m.Ref.Kind == "utterance" && m.Origin == "model")
                .Select(m => catalog.FindByEvent(m.Ref.Version)).OfType<LogicalDialogueUnit>()
                .Where(u => u.SourceEventId == next.AnchorEventId).Distinct().Take(2).ToArray();
            if (answers.Length == 1 && answers[0] is { } then
                && PassageInput(catalog, then, new HashSet<string>(), _ => true) == next
                && ReportedWords(doc, then) is { } response
                && response.All(m => e.Packet.Materials.Any(p => p.Ref.Key == m.Ref.Key
                    && p.VersionFingerprint == m.VersionFingerprint && p.SuppliedRanges == null
                    && p.Text == m.Text && B1ReadOnlyMaterialAllowed(p)))) extra.AddRange(response);
            if (extra.Any(m => packet.Materials.Any(old => m.Ref.Key == old.Ref.Key)))
            { extra.Clear(); return; }
        }
        extra.Add(note with { DependencyRole = "direct_citation", DisplayedReplyFragments = null,
            DiscoverySource = e.Sources.First(s => s.Kind == "utterance" && s.Version == from) });
    }
}

