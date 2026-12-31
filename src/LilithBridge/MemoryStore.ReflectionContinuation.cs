using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // A read past the accounting window is a companion, not another
    // completed exchange. Use the unfiltered neighbour, never skip a gap.
    private sealed record NextLine(MemoryTurn End, MemoryTurn Input, ReflectionRecentReceipt Group)
    {
        internal string Stamp => B1Hash(LogicalDialogueCatalog.RawFingerprint(End)
            + "|" + LogicalDialogueCatalog.RawFingerprint(Input));
    }

    private NextLine? NextReflectionLine(string endId)
    {
        var archive = GetExperienceValidationView();
        if (archive.HasAmbiguousEventIds) return null;
        var view = archive.ReflectionArchive;
        if (!view.Positions.TryGetValue(endId,out int index) || index + 1 >= view.Archive.Count) return null;
        var end = view.Archive[index];
        var input = view.Archive[index+1];
        if (end is not { Role:"assistant", Origin:"model", DeliveryState:"delivered", Kind:"chat" }
            || input is not { Role:"user", Origin:"user", DeliveryState:"received", Kind:"chat" }
            || input.RequestKind == "choice:clicked" || UtteranceAttribution.GestureKind(input) != null
            || end.SessionId.Length == 0 || end.SessionId != input.SessionId || end.Sequence <= 0
            || input.Sequence != end.Sequence+1 || end.Timestamp == default || input.Timestamp < end.Timestamp
            || input.Timestamp-end.Timestamp > TimeSpan.FromMinutes(30)
            || input.Text.Length is 0 or > 1000 || IsLocalManagementInput(input)
            || MemorySemantics.SkipAutomaticRecall(input.Text)) return null;
        var deliveries = ReflectionDeliveries();
        if (!deliveries.TryGetValue(end.SourceEventId,out var prior) || prior.InteractionOrder <= 0
            || prior.UserId != end.SourceEventId || prior.LastShownEventId != endId || prior.SessionId != end.SessionId
            || !deliveries.TryGetValue(input.EventId,out var next) || next.SessionId != input.SessionId
            || next.UserId != input.EventId || next.InteractionOrder != prior.InteractionOrder+1
            || RecentReflectionGroup(prior,view) is not {} group)
            return null;
        // Reflection workers do not necessarily inherit a dialogue read scope.
        // A new companion must remain readable in its own right, even then.
        using var mention = BeginMentionRequest("", false);
        var denied = SuppressedExperienceIds();
        bool Allowed(MemoryTurn t) => IsRequestHistoryRecordAllowed(t,denied);
        if (!Allowed(input) || group.EventIds.Length > index+1) return null;
        for (int i = 0; i < group.EventIds.Length; i++)
        {
            var row = view.Archive[index+1-group.EventIds.Length+i];
            if (row.EventId != group.EventIds[i] || !Allowed(row)) return null;
            if (i != 0 && (row.Origin != "model" || !HistoryBoundary.TryReplyBubble(row,out var request,out _)
                || request != prior.RequestId)) return null;
        }
        return new(end,input,group);
    }

    // One last opportunity to rebuild a not-yet-sent ordinary source.
    // Never used for a durable Work, a transport retry or a B1 reading.
    internal bool ReflectionLineArrived(ReflectionRequestSnapshot snapshot)
    {
        lock (_experienceLock)
            return snapshot.FollowingInput == null && snapshot.LastWindowReply is {} end && NextReflectionLine(end) is {} pair
                && !snapshot.Evidence.Any(t => t.EventId == pair.Input.EventId);
    }

    // This late fact is not a new source of the model's writing. Keep only
    // a non-authorizing stamp when the note cites the exchange at the cut.
    private string? MissedReflectionLine(ReflectionRequestSnapshot snapshot, string[] sources)
    {
        if (snapshot.FollowingInput != null || snapshot.LastWindowReply is not {} end || NextReflectionLine(end) is not {} pair
            || !snapshot.Evidence.Any(t => t.EventId == end) || snapshot.Evidence.Any(t => t.EventId == pair.Input.EventId)
            || !pair.Group.EventIds.Any(sources.Contains)) return null;
        return pair.Stamp;
    }

    // The note may have cited the question only. If that same input returns
    // in its own full exchange, shared aliases alone cannot reveal this read.
    private string? ReadAheadLine(ReflectionRequestSnapshot snapshot, string[] sources)
    {
        if (snapshot.FollowingInput is not {} input || sources.Contains(input)
            || snapshot.LastWindowReply is not {} end || NextReflectionLine(end) is not {} pair
            || pair.Input.EventId != input || !pair.Group.EventIds.Any(sources.Contains)
            || !snapshot.Evidence.Any(t => t.EventId == input)) return null;
        return pair.Stamp;
    }

    private NextLine? ReopenReflectionLine(MemoryTurn note, string? stamp)
    {
        if (stamp is not {Length:64}) return null;
        var view = GetExperienceValidationView().ReflectionArchive;
        foreach (string id in note.SourceEventIds.Reverse())
        {
            if (!view.ById.TryGetValue(id,out var cited)) continue;
            string input = cited.Role == "user" ? id : cited.SourceEventId;
            if (ReflectionDeliveries().TryGetValue(input,out var receipt)
                && NextReflectionLine(receipt.LastShownEventId) is {} pair
                && pair.Group.EventIds.Contains(id) && pair.Stamp == stamp) return pair;
        }
        return null;
    }

    private bool ReflectionCompanionCurrent(ReflectionRequestSnapshot snapshot)
    {
        if (snapshot.NativeCompanion is {} native)
        {
            var ids = snapshot.Evidence.Select(t => t.EventId).ToHashSet(StringComparer.Ordinal);
            if (!ids.Contains(native.Node) || ReflectionNativeAt(native.First, native.Input, ids) != native) return false;
        }
        if (snapshot.FollowingInput == null) return true;
        return snapshot.LastWindowReply is {} end && NextReflectionLine(end) is {} pair
            && pair.Input.EventId == snapshot.FollowingInput
            && snapshot.Evidence.Any(t => t.EventId == pair.Input.EventId
                && LogicalDialogueCatalog.RawFingerprint(t) == LogicalDialogueCatalog.RawFingerprint(pair.Input));
    }

    private string MissedLineInChat(MemoryTurn note)
    {
        if (ReopenReflectionLine(note,note.ReflectionLateInputStamp) is not {} pair) return "";
        return " | 这次回想的交谈段止于" + pair.End.Timestamp.ToLocalTime().ToString("MM-dd HH:mm:ss")
            + "，写下时已有下一句来话未列入（" + pair.Input.Timestamp.ToLocalTime().ToString("MM-dd HH:mm:ss") + "收到）";
    }

    private string MissedLineInReflection(MemoryTurn note, IReadOnlyList<MemoryTurn> recent,ShortAliasTable aliases)
    {
        if (ReopenReflectionLine(note,note.ReflectionReadAheadStamp) is {} seen
            && recent.Any(t => t.EventId == seen.Input.EventId))
            return "本页的 " + aliases.AliasOrId(seen.Input.EventId)
                + " 在写这篇时已随上一段送到，未被直接引用。两处是同一次来话。";
        if (ReopenReflectionLine(note,note.ReflectionLateInputStamp) is not {} pair
            || !recent.Any(t => t.EventId == pair.Input.EventId)) return "";
        return "写这篇时，交谈窗口紧接着的来话 " + aliases.AliasOrId(pair.Input.EventId)
            + " 已到，但没列在那份原话中。它也可能换了话题。";
    }
}
