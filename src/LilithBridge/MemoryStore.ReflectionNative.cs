using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// Only the ordinary work receipt needs this proof. Neither display, note
// authorship nor window progress is inferred from a neighbouring game node.
internal sealed record ReflectionNativeLink(string Node, string First, string Input, string Stamp);

internal sealed partial class MemoryStore
{
    private ReflectionNativeLink? FindReflectionNative(IReadOnlyList<MemoryTurn> window,
        BeforeInput? before, HashSet<string> supplied)
    {
        var raw = GetExperienceValidationView();
        if (raw.HasAmbiguousEventIds || raw.NativeHistoryTurns.Count == 0) return null;
        var view = raw.ReflectionArchive;
        foreach (var input in window.Reverse().Where(t => t.SessionId == _sessionId && t.Role == "user" && t.Origin == "user"))
        {
            if (!view.Positions.TryGetValue(input.EventId, out int at) || at == 0) continue;
            var previous = view.Archive[at - 1];
            string first = input.EventId;
            if (before?.Input.EventId == input.EventId)
                first = before.Shown[0].EventId;
            // The next pass may already carry the preceding reply as a note
            // source. Only that actual reply can lead back across the window.
            else if (previous.Origin == "model" && previous.SourceEventId.Length > 0
                && supplied.Contains(previous.EventId) && !window.Any(t => t.EventId == previous.EventId))
                first = previous.SourceEventId;

            if (ReflectionNativeAt(first, input.EventId, supplied) is {} link && !supplied.Contains(link.Node))
                return link;
        }
        return null;
    }

    // Walk the unfiltered archive. A hidden line, a missing bubble or a
    // different session breaks adjacency. Only one whole short node can enter.
    private ReflectionNativeLink? ReflectionNativeAt(string firstId, string inputId, HashSet<string> supplied)
    {
        var raw = GetExperienceValidationView();
        if (raw.HasAmbiguousEventIds || string.IsNullOrEmpty(firstId) || string.IsNullOrEmpty(inputId)) return null;
        var view = raw.ReflectionArchive;
        if (!view.Positions.TryGetValue(firstId, out int start) || start < 1
            || !view.Positions.TryGetValue(inputId, out int end) || end < start || end - start > 13
            || !supplied.Contains(inputId)) return null;
        var node = view.Archive[start - 1];
        var first = view.Archive[start];
        var input = view.Archive[end];
        if (!IsNativeUtterance(node) || node is not { SchemaVersion: 1, DeliveryState: "delivered",
                SourceEventId.Length: 0, Text.Length: > 0 and <= 360, Validity: "confirmed" }
            || node.Sequence <= 0 || node.SessionId.Length == 0
            || node.Timestamp == default || input.Timestamp - node.Timestamp > TimeSpan.FromMinutes(3)
            || input.Timestamp > DateTimeOffset.UtcNow || input is not { Role: "user", Origin: "user", Kind: "chat",
                DeliveryState: "received", RequestKind: "input:direct" or "choice:input" }) return null;

        // Other scene speakers never enter the two-party archive. A retained
        // intervening scene row can veto adjacency, never supply its own body.
        if (SceneRows(_native).Any(t => t.Timestamp > node.Timestamp && t.Timestamp <= input.Timestamp)
            || _nativeDialoguePolicy.Value is {} policy && MemorySemantics.SkipAutomaticRecall(policy.Query))
            return null;
        using var mention = BeginMentionRequest("", false);
        var denied = SuppressedExperienceIds();
        bool Permitted(MemoryTurn row) => _experienceExplicitDialogueMetadata.Contains(row.EventId)
            && _experienceRecordedTimes.TryGetValue(row.EventId, out var at) && at == row.Timestamp
            && IsActiveLifecycle(row) && IsRequestHistoryRecordAllowed(row, denied) && !IsExplicitMentionRecall(row);
        if (!Permitted(node) || NaturalMemoryContext(node).Length != 0) return null;
        if (firstId != inputId)
        {
            var previous = view.Archive[end - 1];
            if (first.Role == "user")
            {
                if (!supplied.Contains(previous.EventId) || previous.SourceEventId != firstId
                    || NextReflectionLine(previous.EventId) is not {} pair || pair.Input.EventId != inputId
                    || pair.Group.EventIds.Length != end - start) return null;
            }
            else
            {
                // Only the exact already supplied before_input group, including
                // its displayed prefix if interrupted. No generated text lookup.
                if (!HistoryBoundary.TryReplyBubble(first, out var request, out int index) || index != 0
                    || raw.GetOwnerReplyEvents(input.SessionId, "", "model", request).Count != end - start) return null;
                for (int i = start; i < end; i++)
                {
                    var row = view.Archive[i];
                    if (!supplied.Contains(row.EventId) || row.EventId != request + ":" + (i - start)
                        || row.SourceEventId.Length != 0 || row.Origin != "model"
                        || !row.RequestKind.StartsWith("proactive:", StringComparison.Ordinal)) return null;
                }
            }
        }
        for (int i = start; i <= end; i++)
        {
            var t = view.Archive[i];
            if (t.SessionId != node.SessionId || t.Sequence != node.Sequence + (i - start + 1)
                || t.Timestamp < view.Archive[i - 1].Timestamp || !Permitted(t)
                || t.Role == "user" && MemorySemantics.SkipAutomaticRecall(t.Text)) return null;
        }
        // A refusal just outside the accounting window is a veto only.
        // Do not pull that input, or the answer to it, into this pass.
        if (ReflectionDeliveries().TryGetValue(inputId, out var delivery)
            && view.Positions.TryGetValue(delivery.LastShownEventId, out int last) && last + 1 < view.Archive.Count
            && view.Archive[last + 1] is { Role: "user", Origin: "user" } next
            && next.SessionId == input.SessionId && MemorySemantics.SkipAutomaticRecall(next.Text)) return null;
        return new(node.EventId, firstId, inputId, LogicalDialogueCatalog.JsonFingerprint(
            Enumerable.Range(start - 1, end - start + 2).Select(i => raw.GetRawFingerprint(view.Archive[i]))));
    }
}
