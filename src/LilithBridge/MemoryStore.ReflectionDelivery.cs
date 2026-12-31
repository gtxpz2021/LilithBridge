using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // MemoryStore owns this projection of the existing request/presenter receipts.
    // It stores only identities, outcome and the last actually archived display;
    // generated text is never duplicated here. One latest receipt per user.
    private sealed record ReflectionDeliveryReceipt(int Version, string UserId, string RequestId,
        string SessionId, string Outcome, bool Complete, string LastShownEventId, int ShownChunks = 0,
        long InteractionOrder = 0, string GeneratedPublicKey = "")
    {
        // Actual terminal presenter observation, supplied by its delivery record.
        // Legacy/missing observations remain unknown; no archive/request clock.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? FullDeliveryCompletedAtUtc { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public DisplayAppend? Afterbeat { get; init; }
    }

    // Delivery has two boundaries. Do not change the original question, generated
    // body, attempt, or its ranges. Only a completed presenter callback may bind
    // that exact prefix to the new, complete set of displayed raw events.
    private sealed record DisplayAppend(int MainCount, string MainVersion, string FullVersion, string Attempt);

    internal void FinishDisplayedAfterbeat(ApiResult reply)
    {
        if (!reply.IsAfterbeat || reply.IsLocalFallback || reply.Error.Length != 0
            || reply.StagedFrom is not { Count: > 0, Input.Length: > 0 } anchor
            || reply.AfterbeatParentRequestId != anchor.Request || reply.SourceUserEventId != anchor.Input
            || reply.AfterbeatChunkOffset != anchor.Count || reply.Text != anchor.PlannedText
            || reply.Delivery is not { IsFullyDelivered: true } tail || tail.UnknownChunks > 0
            || tail.RequestId != reply.RequestId || tail.UserEventId != anchor.Input
            || tail.AttemptId != reply.Response.AttemptId || tail.GeneratedText != anchor.PlannedText
            || reply.DeliveredText != tail.DeliveredText) return;
        try
        {
            lock (_experienceLock)
            {
                var ledger = ReflectionDeliveries();
                if (!ledger.TryGetValue(anchor.Input, out var prior) || prior.Afterbeat != null
                    || prior.SessionId != _sessionId || prior.RequestId != anchor.Request
                    || !prior.Complete || prior.Outcome != "completed" || prior.ShownChunks != anchor.Count
                    || prior.LastShownEventId != anchor.Request + ":" + (anchor.Count - 1)) return;
                var view = GetExperienceValidationView();
                var rows = view.GetOwnerReplyEvents(_sessionId, anchor.Input, "model", anchor.Request);
                if (rows.Count != anchor.Count + tail.ShownChunks.Count || view.HasAmbiguousEventIds
                    || !view.TryGetUnique(anchor.Input, out var input) || input.SessionId != _sessionId
                    || input.Role != "user" || input.Origin != "user" || input.Sequence + 1 != rows[0].Sequence
                    || rows.Where((t,i) => t.EventId != anchor.Request + ":" + i
                        || t.Sequence != input.Sequence + 1 + i || t.DeliveryState != "delivered"
                        || i >= anchor.Count && t.Text != tail.ShownChunks[i-anchor.Count].Text).Any()) return;
                var main = new LogicalDialogueUnit(rows.Take(anchor.Count).ToArray(), true);
                var full = new LogicalDialogueUnit(rows, true);
                if (main.Text != anchor.MainDisplay || full.HasGaps || full.Text != main.Text + tail.DeliveredText) return;
                var next = prior with {
                    LastShownEventId = rows[^1].EventId, ShownChunks = rows.Count,
                    FullDeliveryCompletedAtUtc = tail.CompletedAtUtc,
                    Afterbeat = new(anchor.Count, main.VersionFingerprint, full.VersionFingerprint, anchor.Attempt)
                };
                if (!ledger.TryUpdate(anchor.Input, next, prior)) return;
                SaveReflectionDeliveries();
                ReflectionMaterialChanged();
            }
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("memory.afterbeat.unverified", "mod", "system", "display extension unavailable", error.GetType().Name);
        }
    }

    private DisplayAppend? RecordedAppend(LogicalDialogueUnit unit) =>
        ReflectionDeliveries().TryGetValue(unit.SourceEventId, out var receipt)
        && receipt.SessionId == unit.SessionId && receipt.RequestId == unit.RequestId ? receipt.Afterbeat : null;

    private static LogicalDialogueUnit? VerifiedMain(LogicalDialogueUnit unit, DisplayAppend append)
    {
        if (unit.VersionFingerprint != append.FullVersion || unit.HasGaps || !unit.HeadKnown
            || append.MainCount <= 0 || append.MainCount >= unit.Members.Count) return null;
        var main = new LogicalDialogueUnit(unit.Members.Take(append.MainCount).ToArray(), true);
        return main.VersionFingerprint == append.MainVersion ? main : null;
    }

    internal bool ObservationMatches(AnswerQuestion question, LogicalDialogueUnit unit)
    {
        if (RecordedAppend(unit) is not { } append) return unit.VersionFingerprint == question.ReplyVersion;
        return question.End == ObservationEnd.Displayed && append.MainVersion == question.ReplyVersion
            && VerifiedMain(unit, append) != null;
    }
    private ConcurrentDictionary<string, ReflectionDeliveryReceipt>? _reflectionDeliveries;
    private long _reflectionMaterialGeneration;
    internal long ReflectionMaterialGeneration => System.Threading.Interlocked.Read(ref _reflectionMaterialGeneration);
    private void ReflectionMaterialChanged() => System.Threading.Interlocked.Increment(ref _reflectionMaterialGeneration);
    private string ReflectionDeliveryPath => Path.Combine(_root, "v4-reflection-delivery-v1.json");
    private ConcurrentDictionary<string, ReflectionDeliveryReceipt> ReflectionDeliveries()
    {
        var published = System.Threading.Volatile.Read(ref _reflectionDeliveries);
        if (published != null) return published;
        // History projection can run off-thread. Publish only a fully loaded index.
        var loaded = new ConcurrentDictionary<string, ReflectionDeliveryReceipt>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(ReflectionDeliveryPath))
                foreach (var receipt in JsonSerializer.Deserialize<ReflectionDeliveryReceipt[]>(File.ReadAllText(ReflectionDeliveryPath)) ?? Array.Empty<ReflectionDeliveryReceipt>())
                    if (receipt.Version == 1 && !string.IsNullOrEmpty(receipt.UserId) && !string.IsNullOrEmpty(receipt.RequestId))
                        loaded[receipt.UserId] = receipt;
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("memory.reflection.delivery_load_error", "mod", "system", "delivery metadata unavailable; old sessions remain terminal-unknown", error.GetType().Name);
        }
        return System.Threading.Interlocked.CompareExchange(ref _reflectionDeliveries, loaded, null) ?? loaded;
    }
    private bool SaveReflectionDeliveries()
    {
        System.Threading.Interlocked.Increment(ref _reflectionReceiptRevision);
        if (!_longTermEnabled || !_experienceArchiveEnabled) return false;
        try
        {
            Directory.CreateDirectory(_root);
            string temp = ReflectionDeliveryPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(ReflectionDeliveries().Values.OrderBy(r => r.UserId, StringComparer.Ordinal)));
            PortCompat.MoveFile(temp, ReflectionDeliveryPath, true);
            return true;
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("memory.reflection.delivery_save_error", "mod", "system", "delivery receipt not durable; restart revalidates against archived display evidence", error.GetType().Name);
            return false;
        }
    }
    internal void BeginReflectionDelivery(string userId, string requestId)
    {
        if (userId.Length == 0 || requestId.Length == 0) return;
        // Only the real request lifecycle creates this order. Archive imports,
        // file timestamps and reconciliation never assign a recent identity.
        long order = ReflectionDeliveries().Values.Select(r => r.InteractionOrder).DefaultIfEmpty().Max() + 1;
        ReflectionDeliveries()[userId] = new(1, userId, requestId, _sessionId, "open", false, "", InteractionOrder: order);
        SaveReflectionDeliveries();
    }
    internal void EnsureReflectionDelivery(string userId, string requestId)
    {
        if (!ReflectionDeliveries().TryGetValue(userId, out var receipt) || receipt.RequestId != requestId)
            BeginReflectionDelivery(userId, requestId);
    }
    // A local command ends here, including an invalid command. Leaving a
    // received user event open would stall subsequent reflection windows.
    // No model request, interaction order or displayed reply was produced.
    internal void CloseLocalManagementInput(MemoryTurn input)
    {
        if (input.EventId.Length == 0 || input.SessionId != _sessionId) return;
        var receipts = ReflectionDeliveries();
        if (!receipts.TryAdd(input.EventId, new(1, input.EventId, "local:" + input.EventId, _sessionId,
            "local_management", false, ""))) return;
        if (!SaveReflectionDeliveries() && _history.LastOrDefault(t => t.EventId == input.EventId) is { } local)
        {
            // The short-term file can be kept independently of long-term archiving.
            // Keep the command distinct without activating the disabled archive.
            local.LocalManagementInput = true;
            SaveList("sessions\\v4-native-chat.json", _history);
        }
        ReflectionMaterialChanged();
    }
    // Route by an observed transaction, never by parsing an archived sentence.
    private bool IsLocalManagementInput(MemoryTurn turn) => turn.Role == "user" && turn.Kind == "chat"
        && (turn.LocalManagementInput || ReflectionDeliveries().TryGetValue(turn.EventId, out var receipt)
            && receipt.SessionId == turn.SessionId && receipt.Outcome == "local_management");

    internal void EndUnstartedReflectionDelivery(string userId)
    {
        string id = "not_started:" + userId;
        BeginReflectionDelivery(userId, id);
        EndReflectionDelivery(userId, id, "not_started", false);
    }
    internal void EndReflectionDelivery(string userId, string requestId, string outcome, bool complete,
        string lastShownEventId = "", int shownChunks = 0, DateTimeOffset? completedAtUtc = null)
    {
        if (!ReflectionDeliveries().TryGetValue(userId, out var receipt)
            || receipt.RequestId != requestId || receipt.SessionId != _sessionId || receipt.Outcome != "open") return;
        ReflectionDeliveries()[userId] = receipt with { Outcome = outcome, Complete = complete && shownChunks > 0,
            LastShownEventId = lastShownEventId, ShownChunks = shownChunks,
            FullDeliveryCompletedAtUtc = outcome == "completed" && complete && shownChunks > 0
                && completedAtUtc is { } at && at != default ? at : null };
        SaveReflectionDeliveries();
        ReflectionMaterialChanged();
    }
    private bool ReflectionDeliverySettled(MemoryTurn user, HashSet<string>? archivedIds = null)
    {
        bool known = ReflectionDeliveries().TryGetValue(user.EventId, out var receipt);
        // A known shown range remains a constraint after restart. Losing both
        // raw stores cannot turn its missing text into a consumable user-only group.
        if (known && (!ReflectionDisplayedPrefixArchived(receipt!, archivedIds)
            || receipt!.Outcome == "open" && receipt.SessionId == _sessionId)) return false;
        // Only absence of a known gap permits old/unknown-session compatibility.
        if (user.SessionId != _sessionId) return true;
        // Original-game lines are individual observed utterances, not a mod
        // generation. Their delivery extent is unknown; never count them full.
        if (user.Kind == "native") return true;
        return known && receipt!.SessionId == _sessionId && receipt.Outcome != "open";
    }
    private bool ReflectionDisplayedPrefixArchived(ReflectionDeliveryReceipt receipt, HashSet<string>? archivedIds = null)
    {
        if (receipt.ShownChunks == 0) return true;
        archivedIds ??= GetExperienceValidationView().ReflectionArchive.Ids;
        int suffix = receipt.LastShownEventId.LastIndexOf(':');
        if (suffix < 0) return false;
        string replyId = receipt.LastShownEventId[..suffix];
        for (int i = 0; i < receipt.ShownChunks; i++)
            if (!archivedIds.Contains(replyId + ":" + i)) return false;
        return true;
    }
    private bool ReflectionDeliveryMatchesArchive(ReflectionDeliveryReceipt receipt, IReadOnlyList<MemoryTurn>? archive = null,
        IReadOnlyDictionary<string, MemoryTurn>? lastReplies = null)
    {
        MemoryTurn? latest;
        if (lastReplies != null) lastReplies.TryGetValue(receipt.UserId, out latest);
        else latest = (archive ?? ReadExperiences(includeSuppressed: true)).LastOrDefault(t =>
            t.Role == "assistant" && t.DeliveryState == "delivered" && t.SourceEventId == receipt.UserId);
        // A failed rewrite may leave an older valid completed receipt on disk.
        // Newer archived display is durable counterevidence to that receipt.
        return receipt.ShownChunks == 0 ? latest == null : latest?.EventId == receipt.LastShownEventId;
    }
    private bool ReflectionDeliveryComplete(MemoryTurn user, HashSet<string>? archivedIds = null,
        IReadOnlyList<MemoryTurn>? archive = null, IReadOnlyDictionary<string, MemoryTurn>? lastReplies = null) =>
        ReflectionDeliveries().TryGetValue(user.EventId, out var receipt)
        && receipt.SessionId == user.SessionId && receipt.Outcome == "completed" && receipt.Complete
        && ReflectionDeliveryMatchesArchive(receipt, archive, lastReplies)
        && ReflectionDisplayedPrefixArchived(receipt, archivedIds
            ?? archive?.Select(t => t.EventId).ToHashSet(StringComparer.Ordinal));
    private bool ReflectionCutoffSettled(string afterId, string cutoffId)
    {
        var all = ReadExperiences(includeSuppressed: true);
        var archivedIds = all.Select(t => t.EventId).ToHashSet(StringComparer.Ordinal);
        int end = all.FindIndex(t => t.EventId == cutoffId);
        int start = afterId.Length == 0 ? -1 : all.FindIndex(t => t.EventId == afterId);
        return end >= 0 && end > start
            && !all.Skip(start + 1).Take(end - start).Any(t => t.Role == "user" && !ReflectionDeliverySettled(t, archivedIds));
    }
    private string ReflectionDeliveryDescription(MemoryTurn user)
    {
        if (!ReflectionDeliveries().TryGetValue(user.EventId, out var receipt))
            return "terminal_unknown; only archived received/delivered text is evidence; not a verified complete exchange";
        // The same ordered, unfiltered archive as ReadExperiences(true).
        // Borrow the index under the capture lock. Receipts are read live.
        var view = GetExperienceValidationView().ReflectionArchive;
        if (!ReflectionDisplayedPrefixArchived(receipt, view.Ids))
            return "unsettled; known_displayed_prefix_missing; not a complete exchange";
        if (!ReflectionDeliveryMatchesArchive(receipt, view.Archive, view.LastReplies))
            return "terminal_unknown; delivery_receipt_stale; archived display differs from receipt; not a verified complete exchange";
        if (receipt.Outcome == "open" && receipt.SessionId != _sessionId)
            return "interrupted_unknown; only archived displayed prefix is evidence; not a complete exchange";
        return "outcome=" + receipt.Outcome + ";complete=" + ReflectionDeliveryComplete(user, view.Ids, view.Archive, view.LastReplies);
    }
}
