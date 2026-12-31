using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// Same renderer receipts and full-unit test as the visible archive. A line
// supplied only as context is weaker than a retrieval hit.
internal sealed record B1RecalledQuote(RequestSourceBody Body, bool Hit);

internal sealed record B1Reencounter(BridgeConfig Config, bool CanLookUp, B1RecalledQuote[] Quotes);

internal sealed partial class DialogueRequest
{
    internal B1Reencounter ReencounterForB1(bool natural, IReadOnlyList<RequestSourceBody>? bodies)
    {
        bool canRead = natural && SourceEnvelope && CanReadTrail && NativeTools && RequestConfig.ReviewContextSlimSchema;
        return new(RequestConfig, canRead && CanStartReviewRead, canRead ? RecalledWordsForB1(bodies) : Array.Empty<B1RecalledQuote>());
    }

    private B1RecalledQuote[] RecalledWordsForB1(IReadOnlyList<RequestSourceBody>? supplied)
    {
        if (supplied == null) return Array.Empty<B1RecalledQuote>();
        lock (_b1Ownership)
        {
            var roots = new List<B1RecalledQuote>();
            foreach (var view in _contextBodyViews.Where(v => v.ProgramBlockId is "lexical" or "semantic" or "revision"))
            foreach (var unit in view.Units)
                if (VisibleArchiveSource(view, unit, supplied) is { } body)
                    roots.Add(new(body, unit.Members.Any(t => view.DirectEventIds.Contains(t.EventId)
                        || view.AnchorEventIds.Contains(t.EventId))));
            return roots.GroupBy(r => r.Body.EventId).Where(g => g.Count() == 1)
                .Select(g => g.First()).OrderByDescending(r => r.Hit).ToArray();
        }
    }
}

internal sealed partial class MemoryStore
{
    // The general historical-read permission deliberately survives withdrawal
    // of a judgment. An automatic addition has a narrower qualification. Check
    // it again for both the ordinary packet and the frozen readable copy.
    private bool RejoinedB1Current(B1Document doc, B1Packet packet)
    {
        if (!ReturnedSpeechCurrent(doc, packet)) return false;
        foreach (var m in packet.Materials.Where(m => m.DependencyRole is "direct_citation" or "joined_judgment"
            || m.Ref.Key == packet.FormationLookupKey))
        {
            if (IsB1ManagedInactiveState(B1ManagementState(doc, m.Ref.Version))
                || m.Target.StartsWith("b1:", StringComparison.Ordinal)
                    && IsB1ManagedInactiveState(B1ManagementState(doc, m.Target[3..]))) return false;
            // A superseded parent can only be here beside its actual revision.
            if (!doc.Current.TryGetValue(m.LogicalId, out var head)
                || head != m.Ref.Version && !packet.Materials.Any(n => n.Ref.Kind == "b1"
                    && n.Ref.Version == head && n.Relation == "revises" && n.Target == m.Ref.Key)) return false;
        }
        return true;
    }

    // Give the already supplied note its own existing my_thoughts address.
    // Never publish the missing target key or turn an omission into a supplied
    // source. An explicit read still revalidates the actual formation packet.
    private void LocateB1Formation(B1Document doc, B1Packet packet)
    {
        if (packet.Diagnostic == "view_partial_budget") return;
        foreach (var m in packet.Materials.Where(m => m.Ref.Kind == "b1" && m.Target.StartsWith("b1:", StringComparison.Ordinal)
            && !packet.Materials.Any(t => t.Ref.Key == m.Target)).OrderByDescending(m => m.Relation == "qualify")
            .ThenByDescending(m => m.At))
        {
            if (!Guid.TryParseExact(m.Ref.Version, "N", out _)
                || FindB1(doc, m.Ref.Version) is not { } note || doc.Current.GetValueOrDefault(note.LogicalId) != note.Version
                || FindB1(doc, m.Target[3..]) is not { } prior
                || IsB1ManagedInactiveState(B1ManagementState(doc, note.Version))
                || IsB1ManagedInactiveState(B1ManagementState(doc, prior.Version))
                || doc.Current.GetValueOrDefault(prior.LogicalId) != prior.Version
                || !note.Sources.Any(s => s.Key == m.Target)
                || !note.Packet.Materials.Any(s => s.Ref.Key == m.Target && s.Text == prior.Text
                    && s.SuppliedRanges == null && B1ReadOnlyMaterialAllowed(s))) continue;
            packet.FormationLookupKey = m.Ref.Key;
            return;
        }
    }

    // One step from material which survived the ordinary selection. A comparison
    // is not a correction. It can fill a visible gap but cannot fan out sideways.
    private void RejoinB1(B1Document doc, B1Packet packet, string query, BridgeConfig cfg,
        B1RecalledQuote[] roots, IReadOnlyList<RequestSourceBody>? bodies, IReadOnlyList<RequestSourceBody>? fallback)
    {
        if (packet.Diagnostic == "view_partial_budget" || doc.Entries.Count == 0
            || !packet.Materials.Any(m => m.DependencyRole == "input")) return;
        var shown = packet.Materials.ToDictionary(m => m.Ref.Key, StringComparer.Ordinal);
        var missing = new HashSet<string>(packet.Materials.Where(m => m.Ref.Kind == "b1" && m.Target.Length > 0)
            .Select(m => m.Target), StringComparer.Ordinal);
        bool Current(B1Entry e) => doc.Current.GetValueOrDefault(e.LogicalId) == e.Version
            && !IsB1ManagedInactiveState(B1ManagementState(doc, e.Version));
        B1Material? Read(B1Entry e)
        {
            if (IsB1ManagedInactiveState(B1ManagementState(doc, e.Version))
                || e.Target.StartsWith("b1:", StringComparison.Ordinal) && IsB1ManagedInactiveState(B1ManagementState(doc, e.Target[3..]))
                || e.Sources.Any(s => s.Kind == "b1" && IsB1ManagedInactiveState(B1ManagementState(doc, s.Version)))
                || !SelectionTargetAvailable(doc, e.Version, new())) return null;
            return TrailMaterial(doc, "b1", e.Version) is { } m ? m with
                { DependencyRole = "joined_judgment", DisplayedReplyFragments = null } : null;
        }
        var candidates = doc.Entries.Where(e => !shown.ContainsKey("b1:" + e.Version)
            && e.Selection == "explicit_retain" && e.Packet.SearchMode != AnotherReadingMode
            && Current(e)).OrderByDescending(e => e.At).ThenBy(e => e.Version, StringComparer.Ordinal).ToArray();

        // The later statement targets this very version, or both ends of a
        // chain already appeared and the omitted middle connects them.
        foreach (var e in candidates.Where(e => shown.ContainsKey(e.Target)
            && (e.Relation is "revises" or "qualify" || e.Relation == "compare" && missing.Contains("b1:" + e.Version)))
            .OrderByDescending(e => e.Relation == "revises").ThenByDescending(e => missing.Contains("b1:" + e.Version)))
        {
            if (Read(e) is not { } note) continue;
            B1ProjectionBudget.TryRejoin(packet, new[] { note }, fallback);
            return;
        }

        if (roots.Length == 0 || !TrailAllowed(cfg, query, false)) return;
        // Use the same permission, complete quotation and shorthand rules as
        // my_trail. Do not infer a citation from the note's packet or ancestors.
        foreach (var (body, hit) in roots)
        {
            // A neighbouring line only qualifies when it was itself an explicit
            // object as well as a verified citation when she wrote the note.
            string digest = body.Sha256;
            bool Cites(B1Entry e) => e.Sources.Any(s => s.Kind == "utterance" && s.Version == body.EventId
                && s.Sha256 == digest) && (hit || e.ObjectAnchors.Any(a => a.Kind == "utterance"
                    && a.Version == body.EventId && a.Sha256 == digest))
                && !(e.GeneratedBy == "main_reply" && e.Packet.UserEventId == body.EventId);
            var ids = candidates.Where(Cites).Select(e => e.Version).ToArray();
            if (ids.Length == 0) continue;
            var links = ReadCitationNotes(body.EventId, query, cfg, 1, new("", packet.UserEventId, false, ids));
            if (links.Count == 0 || FindB1(doc, links[0].NoteVersion) is not { } e || Read(e) is not { } note
                || TrailMaterial(doc, "utterance", body.EventId) is not { } quote || note.At <= quote.At
                || RequestSourceBody.Match(bodies, quote) != body) continue;
            var add = new List<B1Material>();
            if (shown.TryGetValue(quote.Ref.Key, out var original))
            {
                if (original.SuppliedRanges != null || original.Ref.Sha256 != quote.Ref.Sha256) continue;
            }
            else add.Add(quote with { DependencyRole = "judgment_source", DisplayedReplyFragments = null });
            if (e.Target.Length > 0 && !shown.ContainsKey(e.Target))
            {
                if (!e.Target.StartsWith("b1:", StringComparison.Ordinal)
                    || FindB1(doc, e.Target[3..]) is not { } prior
                    || !(Current(prior) || e.Relation == "revises" && prior.LogicalId == e.LogicalId)
                    || Read(prior) is not { } left) continue;
                add.Add(left);
            }
            add.Add(note with { DependencyRole = "direct_citation", DiscoverySource = quote.Ref });
            B1ProjectionBudget.TryRejoin(packet, add, fallback);
            return;
        }
    }
}

