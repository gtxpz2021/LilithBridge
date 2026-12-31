using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LilithBridge;

// Host-only locator, not a citation grant. Only the immediate next *record*
// may supply NextCitedEventId. That fact says nothing about its intent.
internal sealed record B1ReplyThread(string Version, bool CitesReply, bool CitesInput, string NextCitedEventId);

internal sealed partial class MemoryStore
{
    // This is the specific renderer that presents the whole trigger/context
    // window. Neither its search footprint, an omitted row, an ambient hit
    // nor the attached material of some parent is part of this window.
    private static bool HasTrailWindow(B1Entry entry) =>
        entry.GeneratedBy == "b1_reconsideration" && entry.Selection == "explicit_retain"
        && entry.Packet.SearchMode == "association_driven_b1_retrospective";

    private static bool CitesTrailUnit(B1Entry entry, LogicalDialogueUnit unit) =>
        unit.Members.All(row => entry.Sources.Any(s => s.Kind == "utterance"
            && s.Version == row.EventId && s.Sha256 == B1Hash(row.Text)));

    // A complete shown run, including every bubble exactly once and in order.
    // Older windows stored their bubbles separately. Require the same full
    // membership; a single cited fragment remains on the direct-source path.
    private bool InTrailWindow(B1Entry entry, LogicalDialogueUnit unit)
    {
        if (!HasTrailWindow(entry) || unit.Members.Count == 0 || !ReflectionUnitAllowed(unit)) return false;
        var materials = entry.Packet.Materials;
        int first = materials.FindIndex(m => m.Ref.Kind == "utterance" && m.Ref.Version == unit.AnchorEventId);
        if (first < 0 || first + unit.Members.Count > materials.Count) return false;
        var ids = unit.Members.Select(row => row.EventId).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != unit.Members.Count || materials.Count(m => m.Ref.Kind == "utterance"
            && ids.Contains(m.Ref.Version)) != ids.Count) return false;
        for (int i = 0; i < unit.Members.Count; i++)
        {
            var row = unit.Members[i];
            var saved = materials[first + i];
            if ((unit.Role == "user" ? saved.DependencyRole is not ("trigger" or FollowingRole) : saved.DependencyRole != "context")
                || saved.Ref.Kind != "utterance" || saved.Ref.Version != row.EventId
                || saved.Ref.Sha256 != B1Hash(row.Text) || saved.Text != row.Text || saved.Origin != row.Origin
                || saved.VersionFingerprint != SourceVersion("utterance", row).Fingerprint
                || saved.At != row.Timestamp || saved.SuppliedRanges != null
                || saved.ReplyRunFirst != materials[first].ReplyRunFirst
                || saved.ReplyRunFirst != null && saved.ReplyRunFirst != materials[first].Ref
                || !B1ReadOnlyMaterialAllowed(saved)) return false;
        }
        return true;
    }

    // An adjacent human submission can be used as a locator only if there
    // really is exactly one in unfiltered storage. Never walk past a gap.
    private LogicalDialogueUnit? NextTrailInput(LogicalDialogueCatalog catalog, LogicalDialogueUnit reply)
        => NextStoredInput(catalog, reply, acrossSessions: false);

    // Only the explicit side-by-side reading can cross a session boundary.
    // Never let the next session's first line stand in as a reply or a citation.
    private LogicalDialogueUnit? NextStoredInput(LogicalDialogueCatalog catalog, LogicalDialogueUnit reply, bool acrossSessions)
    {
        var raw = GetExperienceValidationView();
        var index = raw.ReflectionArchive;
        if (!index.Positions.TryGetValue(reply.AnchorEventId, out int at)
            || at + reply.Members.Count >= index.Archive.Count) return null;
        foreach (var part in reply.Members)
            if (index.Archive[at++].EventId != part.EventId || !raw.TryGetUnique(part.EventId, out _)) return null;
        var next = index.Archive[at];
        return (next.SessionId == reply.SessionId ? next.Sequence == reply.LastSequence + 1
                : acrossSessions && next.Sequence == 1 && next.Timestamp > reply.Members[^1].Timestamp)
            && raw.TryGetUnique(next.EventId, out _) && next.Timestamp >= reply.Members[^1].Timestamp
            && catalog.FindByEvent(next.EventId) is { Role: "user", Origin: "user",
                Coverage: "single_user_record" } found ? found : null;
    }

    // Probe one already chosen displayed answer only. Do not enumerate the
    // archive for matches, retrieve a second layer, or mutate the caller's
    // projection. Resolution and source permissions are checked afresh.
    internal B1ReplyThread[] FindReplyThreads(LogicalDialogueUnit reply, string query, BridgeConfig config, int limit = 3)
    {
        if (limit < 1 || reply is not { Role: "assistant", Origin: "model", IsMessage: true }
            || !TrailAllowed(config, query, false)) return Array.Empty<B1ReplyThread>();
        lock (_experienceLock)
        {
            using var isolated = IsolatePlayerDirectedReadPoliciesIfDifferentQuery(query, requireConfig: true);
            using var mention = MentionScopeFor(query, _mentionReadPolicy.Value?.PlayerDirected != false, refresh: true);
            using var native = BeginNativeDialogueRequest(query, true, config);
            if (ReadB1Storage(initializeMissing: false) is not { } doc || doc.Entries.Count == 0)
                return Array.Empty<B1ReplyThread>();
            var catalog = CurrentLogicalMessageCatalog();
            if (catalog.FindByKey(reply.Key) is not { } current || current.VersionFingerprint != reply.VersionFingerprint
                || !DialogueRequest.CanLocateVisibleArchiveUnit(current) || !TrailAnswerAllowed(current))
                return Array.Empty<B1ReplyThread>();
            var candidates = doc.Entries.Where(e => HasTrailWindow(e)
                && doc.Current.GetValueOrDefault(e.LogicalId) == e.Version
                && !IsB1ManagedInactiveState(B1ManagementState(doc, e.Version))
                && InTrailWindow(e, current)).OrderByDescending(e => e.At)
                .ThenBy(e => e.Version, StringComparer.Ordinal).ToArray();
            if (candidates.Length == 0) return Array.Empty<B1ReplyThread>();
            using var session = BeginOrReuseB1ReadSession();
            using var outer = session == null ? BeginBorrowedB1BooleanRead() : null;
            using var clear = session == null ? new MentionScope(_b1FoundMemo.Clear) : null;
            BeginB1Read(borrowArchive: true);
            var denied = SuppressedExperienceIds();
            bool Live(LogicalDialogueUnit u) => u.Members.All(t => TrailRecord(doc, t, denied) != null
                && NaturalMemoryContext(t).Length == 0 && !HasRawSourceCorrection(t.EventId));
            if (!B1ReplyPermission(doc)(current.AnchorEventId) || !Live(current)) return Array.Empty<B1ReplyThread>();
            var input = catalog.FindByEvent(current.SourceEventId);
            bool owns = input is { Role: "user", Origin: "user", Coverage: "single_user_record" }
                && input.SessionId == current.SessionId && input.LastSequence < current.FirstSequence
                && input.Timestamp <= current.Timestamp && Live(input);
            var results = new List<B1ReplyThread>();
            LogicalDialogueUnit? next = null;
            foreach (var e in candidates)
            {
                if (e.Sources.Any(s => s.Kind == "b1" && IsB1ManagedInactiveState(B1ManagementState(doc, s.Version)))
                    || e.Sources.Any(s => s.Kind == "utterance"
                        && !ResolveB1(s with { Purpose = "current" }, doc, new(), needMaterial: false).Found)
                    || !SelectionTargetAvailable(doc, e.Version, new())) continue;
                if (results.Count == 0) next = NextTrailInput(catalog, current);
                bool Cited(LogicalDialogueUnit u) => CitesTrailUnit(e, u) && InTrailWindow(e, u);
                results.Add(new(e.Version, CitesTrailUnit(e, current), owns && Cited(input!),
                    next != null && Cited(next) && Live(next) ? next.AnchorEventId : ""));
                if (results.Count >= Math.Min(4, limit)) break;
            }
            return results.ToArray();
        }
    }

    // Old reflection records declare source IDs, not a supplied text packet.
    // Retain that weaker meaning. Never infer a prompt, endorsement or timestamp
    // of reading from the source list or a note's commit time.
    private B1Material? DeclaredTrailNote(B1Document doc, MemoryTurn note, LogicalDialogueUnit anchor)
    {
        if (ChatHistoryIdentityError(note, "note").Length != 0 || note.Timestamp < anchor.Members[^1].Timestamp
            || !anchor.Members.All(m => note.SourceEventIds.Contains(m.EventId))
            || _reflectionNotes.Count(n => n.EventId == note.EventId) != 1
            || TrailMaterial(doc, "note", note.EventId) is not { } saved
            || saved.VersionFingerprint != SourceVersion("note", note).Fingerprint) return null;
        return saved;
    }

    private ThoughtTrail? ReflectionAtPlace(DialogueRequest owner, string locator, B1Document doc,
        LogicalDialogueCatalog catalog, LogicalDialogueUnit anchor, HashSet<string> denied,
        List<PrivateLineDependency> evidence, int cap)
    {
        var hit = _reflectionNotes.Where(n => n.SourceEventIds.Contains(anchor.AnchorEventId)
                && !n.SourceEventIds.Contains(owner.UserEventId))
            .OrderByDescending(n => n.Timestamp).Select(n => (Turn: n, Saved: DeclaredTrailNote(doc, n, anchor)))
            .FirstOrDefault(pair => pair.Saved != null);
        if (hit.Saved is not { } note) return null;
        evidence.Add(new("note", note.Ref.Version, note.VersionFingerprint));

        // Only at the recorded end of the note, offer one immediately
        // adjacent submission, independently qualified. A new read is needed
        // to see the next note. No chain, topic matching or causal claim.
        LogicalDialogueUnit? next = null;
        string? alias = null;
        if (cap > 1 && anchor.Role == "assistant"
            && hit.Turn.SourceEventIds.LastOrDefault() == anchor.Members[^1].EventId
            && NextTrailInput(catalog, anchor) is { } adjacent
            && adjacent.Text.Length <= ReviewContext.MaxRecordChars
            && !hit.Turn.SourceEventIds.Contains(adjacent.AnchorEventId)
            && TrailMaterial(doc, "utterance", adjacent.AnchorEventId) is { } input
            && MayOpenTrailPlace(adjacent, input, owner.UserEventId)
            && TrailRecord(doc, adjacent.Members[0], denied) is { } dep)
        {
            next = adjacent;
            if (owner.CanStartReviewRead) alias = owner.ReserveVisibleArchiveAlias();
            evidence.Add(dep);
        }

        string json = ReviewContext.Serialize(new {
            status = "ok", scope = "my_trail", @ref = "history:" + locator,
            当时的回想 = new {
                记下时间 = TrailTime(note.At), 所查整段列于记录来源 = true,
                笔记 = TrailShort(note.Text, ReviewContext.MaxRecordChars)
            },
            交谈中紧接这段的下一条 = next == null ? null : new {
                时间 = TrailTime(next.Timestamp), 来源 = UtteranceAttribution.ArchiveSpeaker(next),
                文字 = next.Text, my_trail_ref = alias == null ? null : "history:" + alias, archive_search_ref = alias
            },
            范围 = "来源表只记关联，未记当时逐字读到了什么。"
                + (next == null ? "" : "下一条按交谈顺序另列，不在这篇来源里，可能已换题。")
        });
        if (Encoding.UTF8.GetByteCount(json) > ChatHistoryMaterialBytes) return null;
        return new ThoughtTrail(json, evidence.Distinct().ToArray(), owner.IsAutonomousImpulse)
        {
            Places = next == null || alias == null ? Array.Empty<TrailPlace>() : new[] { new TrailPlace(next, alias) },
            HistoryPage = new(anchor, new[] { note }, next == null ? Array.Empty<LogicalDialogueUnit>() : new[] { next })
        };
    }
}
