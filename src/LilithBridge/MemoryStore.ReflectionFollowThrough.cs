using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // This small session cache has no utterance, draft or day body. A missing
    // receipt (including after reopening) never suppresses a visible utterance.
    private sealed record ProactiveRead(string Version, B1ReadLink[] Links);
    private readonly Queue<ProactiveRead> _proactiveReads = new();

    internal void RememberDisplayedRead(ApiResult reply)
    {
        if (!_dreamsEnabled || !reply.IsProactiveTurn || reply.IsAfterbeat || reply.IsLocalFallback
            || reply.SourceUserEventId.Length != 0 || reply.Error.Length != 0
            || reply.Delivery is not { IsFullyDelivered: true } shown
            || shown.RequestId != reply.RequestId || shown.AttemptId != reply.Response.AttemptId
            || reply.DialogueRequest is not { } owner || owner.Id != reply.RequestId
            || owner.ReviewSessionIdentity != _sessionId || !ReferenceEquals(owner.ReviewStore, this)) return;
        try
        {
            var receipt = owner.B1ReadIndexForAttempt(shown.AttemptId);
            if (receipt == null || receipt.RequestId != reply.RequestId || receipt.AttemptId != shown.AttemptId) return;
            // Bound direct, complete day pages only. A referenced source, a
            // partial page or an unsent tool response grants no extra context.
            var links = receipt.Links.Where(l => l.Carrier == "artifact" && l.Source.Kind == "day"
                && l.Source.Version == l.OwnerVersion && l.Offset == 0 && l.Chars > 0
                && l.Chars == l.TotalChars && l.SliceHash == l.BodyHash).TakeLast(12).ToArray();
            if (links.Length == 0) return;
            lock (_experienceLock)
            {
                var rows = GetExperienceValidationView().GetOwnerReplyEvents(_sessionId, "", "model", reply.RequestId);
                if (rows.Count != shown.ShownChunks.Count || rows.Count == 0
                    || rows.Where((r,i) => r.Text != shown.ShownChunks[i].Text).Any()) return;
                _proactiveReads.Enqueue(new(new LogicalDialogueUnit(rows, true).VersionFingerprint, links));
                if (_proactiveReads.Count > 8) _proactiveReads.Dequeue();
            }
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("memory.proactive_read.unavailable", "mod", "system", "no verified day links", error.GetType().Name);
        }
    }

    private sealed record BeforeInput(MemoryTurn Input, IReadOnlyList<MemoryTurn> Shown, MemoryTurn[] Supplied);
    private BeforeInput? FindDisplayedBeforeInput(IReadOnlyList<MemoryTurn> window, IReadOnlyList<MemoryTurn> days)
    {
        var raw = GetExperienceValidationView();
        if (raw.HasAmbiguousEventIds) return null;
        var archive = raw.ReflectionArchive;
        var denied = SuppressedExperienceIds();
        foreach (var input in window.Reverse().Where(t => t is { Role: "user", Origin: "user", Kind: "chat" }))
        {
            // Walk the unfiltered archive. Neither a hidden intervening line nor
            // a later remark can become the immediate predecessor of this input.
            if (!archive.Positions.TryGetValue(input.EventId, out int end) || end == 0) continue;
            var last = archive.Archive[end-1];
            if (last.SourceEventId.Length != 0 || last.SessionId != input.SessionId
                || !last.RequestKind.StartsWith("proactive:", StringComparison.Ordinal)
                || !HistoryBoundary.TryReplyBubble(last, out string request, out int index)) continue;
            var rows = raw.GetOwnerReplyEvents(input.SessionId, "", "model", request);
            if (rows.Count == 0 || rows.Count > 12 || rows.Count != index+1 || rows.Count > end
                || rows.Sum(r => (long)r.Text.Length) > 2000 || rows.Where((r,i) =>
                    r.EventId != request + ":" + i || archive.Positions[r.EventId] != end - rows.Count + i
                    || r.Sequence != input.Sequence - rows.Count + i || r.Timestamp > input.Timestamp
                    || r.RequestKind != last.RequestKind || r.DeliveryState != "delivered"
                    || denied.Contains(r.EventId) || !IsMentionAllowed(r) || !IsNativeSupplyAllowed(r)).Any()) continue;
            var supplied = new List<MemoryTurn>();
            var version = new LogicalDialogueUnit(rows, true).VersionFingerprint;
            var receipt = _proactiveReads.LastOrDefault(r => r.Version == version);
            if (_dreamsEnabled && receipt != null)
            {
                var visible = GetDayArtifacts(int.MaxValue);
                int extra = 0;
                foreach (var link in receipt.Links.Reverse())
                {
                    var day = visible.FirstOrDefault(t => t.EventId == link.OwnerVersion);
                    if (day == null || day.Timestamp > rows[0].Timestamp || !IsNativeSupplyAllowed(day)
                        || day.Text.Length != link.TotalChars || B1Hash(day.Text) != link.BodyHash
                        || ArtifactVersion("day",day) != link.VersionFingerprint
                        || supplied.Any(t => t.EventId == day.EventId)) continue;
                    if (!days.Any(t => t.EventId == day.EventId) && extra++ >= 3) continue;
                    supplied.Add(day);
                }
            }
            return new(input, rows, supplied.ToArray());
        }
        return null;
    }

    private const int MaxCompanionHistoricalUtterances = 12;
    private sealed record ReflectionFollowUp(MemoryTurn Note, string[] Exchange, string NextInput);

    // Check the two neighbours in the unfiltered archive. Filtering first could
    // make a withdrawn exchange disappear and join two strangers across the gap.
    // The ledger proves supply at display time, never agreement or even uptake.
    private ReflectionFollowUp? FindReflectionFollowUp(IReadOnlyList<MemoryTurn> recent,
        IReadOnlyList<MemoryTurn> available)
    {
        if (!_retrospectiveLessons || available.Count == 0 || _recallLog.Count == 0) return null;
        var archive = GetExperienceValidationView();
        if (archive.HasAmbiguousEventIds) return null;
        var view = archive.ReflectionArchive;
        var current = recent.Select(t => t.EventId).ToHashSet(StringComparer.Ordinal);
        var receipts = ReflectionDeliveries();
        var denied = SuppressedExperienceIds();
        foreach (var input in recent.Reverse().Where(t => t.Role == "user"))
        {
            if (!view.Positions.TryGetValue(input.EventId, out int pos) || pos < 2
                || !receipts.TryGetValue(input.EventId, out var now) || now.InteractionOrder < 2
                || IsLocalManagementInput(input) || UtteranceAttribution.GestureKind(input) != null
                || RecentReflectionGroup(now, view) is not { } next || !next.EventIds.All(current.Contains))
                continue;
            var last = view.Archive[pos - 1];
            if (last.Origin != "model" || !receipts.TryGetValue(last.SourceEventId, out var prior)
                || prior.SessionId != input.SessionId || prior.InteractionOrder != now.InteractionOrder - 1
                || prior.LastShownEventId != last.EventId || RecentReflectionGroup(prior, view) is not { } group
                || group.EventIds.Length > pos) continue;
            var rows = group.EventIds.Select(id => view.ById[id]).ToArray();
            if (IsLocalManagementInput(rows[0])
                || rows.Where((t,i) => view.Positions[t.EventId] != pos - rows.Length + i
                    || denied.Contains(t.EventId) || !IsMentionAllowed(t) || !IsNativeSupplyAllowed(t)).Any()
                || rows.Skip(1).Any(t => t.Origin != "model" || !HistoryBoundary.TryReplyBubble(t, out var request, out _)
                    || request != prior.RequestId)) continue;
            var extra = rows.Where(t => !current.Contains(t.EventId)).ToArray();
            // Leave room for the note's original anchors. Never trim a reply
            // halfway through the bubbles actually delivered.
            if (extra.Length > MaxCompanionHistoricalUtterances - 2 || extra.Sum(t => (long)t.Text.Length) > 2000) continue;

            var supplied = ReflectionWindowSupplies(rows);
            foreach (string id in supplied.Keys)
                if (available.FirstOrDefault(n => n.EventId == id) is { } note)
                    return new(note, group.EventIds, input.EventId);
        }
        return null;
    }

    private static object FollowUpExchange(ReflectionFollowUp pair, ShortAliasTable aliases) => new
    {
        input_ref = aliases.AliasOrId(pair.Exchange[0]),
        reply_refs = aliases.AliasOrIds(pair.Exchange.Skip(1)),
        next_input_ref = aliases.AliasOrId(pair.NextInput),
        record = "答这一次时，程序提供过这条笔记。紧接着的玩家输入也可能另起了话题。"
    };

    // An old source is a way to find an edition, never a way to vouch for it.
    // No text matching between notes, no family guess from RecallId alone.
    private MemoryTurn? FindRevisionByEarlierSource(IEnumerable<MemoryTurn> candidates,
        IReadOnlyDictionary<string, MemoryTurn> versions, IReadOnlyDictionary<string, DirectRecallRank> ranks,
        Func<string, bool> inScope)
    {
        lock (_experienceLock)
        {
            Func<string, string, bool>? readable = null;
            var hits = new List<(MemoryTurn Head, DirectRecallRank Rank)>();
            foreach (var head in candidates.Where(t => IsActiveLifecycle(t) && t.Revision > 1 && t.RecallId.Length > 0))
            {
                var path = new List<MemoryTurn>();
                var child = head;
                while (child.Revision > 1 && versions.TryGetValue(child.SourceEventId, out var parent)
                    && parent.RecallId == head.RecallId && parent.Revision == child.Revision - 1
                    && IsNoteRevisionOf(child, parent) && IsSupersededLifecycle(parent) && IsNativeSupplyAllowed(parent))
                {
                    path.Add(parent);
                    child = parent;
                    var hit = parent.SourceEventIds.Where(id => ranks.ContainsKey(id) && inScope(id))
                        .Select(id => ranks[id]).OrderBy(r => r.Priority).ThenBy(r => r.Rank).FirstOrDefault();
                    if (hit == null) continue;
                    readable ??= CreateNoteHistoryPermissionEvaluator(out _);
                    if (!readable("note", head.EventId) || !path.All(t => readable("note", t.EventId))) break;
                    hits.Add((head, hit));
                    break;
                }
            }
            return hits.OrderBy(h => h.Rank.Priority).ThenBy(h => h.Rank.Rank)
                .ThenByDescending(h => h.Head.Timestamp).Select(h => h.Head).FirstOrDefault();
        }
    }

    // A short, complete player utterance can travel next to her interpretation.
    // Multiple sources need the normal source reader rather than a chosen quote.
    private MemoryTurn? RevisionInput(MemoryTurn note, HashSet<string> supplied)
    {
        if (note.SourceEventIds.Length != 1 || supplied.Contains(note.SourceEventIds[0])) return null;
        lock (_experienceLock)
        {
            var row = GetExperienceValidationTurns().FirstOrDefault(t => t.EventId == note.SourceEventIds[0]);
            return row is { Role: "user", Kind: "chat", Origin: "user", DeliveryState: "received",
                    RequestKind: "input:direct" or "choice:input", Text.Length: > 0 and <= 400 }
                && !IsLocalManagementInput(row) && IsMentionAllowed(row) && IsNativeSupplyAllowed(row)
                && row.PageReference == null ? row.Copy() : null;
        }
    }
}
