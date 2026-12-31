using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

// An explicit control invocation or actual MAIN action, never a fabricated reflect tag.
internal sealed record ReflectionRevisitInvocation(string EntryPoint, string CauseId,
    DateTimeOffset RequestedAt, string DataRoot, string SessionId, DaySourceDependency Target,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] MainRevisitOrigin? Main = null);
internal sealed record ReflectionRevisitCompletion(string OperationId, ReflectionRevisitInvocation Invocation,
    DateTimeOffset CompletedAt, string Outcome, string Reason, string[] ResultIds)
{
    // Older receipts only identify results by event and operation. Bind
    // new ones to the written body and its sources, independent of retirement.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DaySourceDependency[]? ResultVersions { get; init; }
}

internal sealed partial class MemoryStore
{
    private const string ExplicitRevisitEntry = "explicit_control_call";
    internal Action<string>? ExplicitRevisitCheckpointForTests { get; set; }

    private static bool ValidRevisitInvocation(ReflectionRevisitInvocation r) => r != null
        && (r.EntryPoint == ExplicitRevisitEntry && r.Main == null
            || r.Main != null && r.EntryPoint == (r.Main.OwnTime ? OwnTimeRevisitEntry : MainRevisitEntry)
                && ValidMainRevisitOrigin(r.Main) && r.CauseId == r.Main.RequestId)
        && !string.IsNullOrWhiteSpace(r.CauseId) && r.CauseId.Length <= 256
        && r.RequestedAt != default && !string.IsNullOrWhiteSpace(r.DataRoot) && !string.IsNullOrWhiteSpace(r.SessionId)
        && r.Target is { Kind: "note" } && !string.IsNullOrWhiteSpace(r.Target.EventId) && r.Target.EventId.Length <= 256
        && r.Target.Fingerprint is { Length: 64 } && r.Target.Fingerprint.All(Uri.IsHexDigit);

    private static bool ValidRevisitCompletion(ReflectionRevisitCompletion c) => c != null
        && !string.IsNullOrWhiteSpace(c.OperationId) && c.OperationId.Length <= 256 && ValidRevisitInvocation(c.Invocation)
        && c.CompletedAt != default && c.Outcome is "completed_no_output" or "completed_with_output" or "blocked" or "result_unavailable" or "rejected"
        && !string.IsNullOrWhiteSpace(c.Reason) && c.Reason.Length <= 256
        && c.ResultIds != null && c.ResultIds.Length <= 4 && c.ResultIds.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 256)
        && (c.ResultVersions == null || c.ResultVersions.Length == c.ResultIds.Length
            && c.ResultVersions.All(v => v != null && v.Fingerprint is { Length: 64 })
            && c.ResultVersions.Select(v => v.EventId).SequenceEqual(c.ResultIds));

    private bool ValidReflectionWorkPurpose(ReflectionWork work) => work.Purpose switch
    {
        ReflectionWorkPurpose.Dialogue => work.Request.RevisitContext == null && work.Window.Length > 0,
        ReflectionWorkPurpose.ExplicitRevisit => work.Window.Length == 0 && work.Target == ReflectionWindowSnapshot.Empty
            && work.Request.RevisitContext is {} r && ValidRevisitInvocation(r)
            && string.Equals(r.DataRoot, _root, StringComparison.OrdinalIgnoreCase)
            && work.Request.RequestOriginContext == null && work.Request.PurposeContexts.Length == 0
            && ReflectionRevisitContextBound(work.Request),
        _ => false
    };

    private static object RevisitProjection(ReflectionRevisitInvocation r) => r.Main is {} main ? new {
        entry_point = r.EntryPoint, cause_id = r.CauseId, requested_at = r.RequestedAt,
        main_request_id = main.RequestId, user_event_id = main.UserEventId, tool_call_id = main.ToolCallId,
        reason = main.Reason, reason_basis = main.Basis?.Complete == true ? "tracked" : "partially_tracked",
        target = new { kind = r.Target.Kind, id = r.Target.EventId, version = r.Target.Fingerprint }
    } : new {
        entry_point = r.EntryPoint, cause_id = r.CauseId, requested_at = r.RequestedAt,
        target = new { kind = r.Target.Kind, id = r.Target.EventId, version = r.Target.Fingerprint }
    };

    private bool ReflectionRevisitContextBound(ReflectionRequestSnapshot request)
    {
        if (request.RevisitContext == null) return true;
        var r = request.RevisitContext;
        if (!ValidRevisitInvocation(r)
            || !string.Equals(r.DataRoot, _root, StringComparison.OrdinalIgnoreCase)
            || request.RequestOriginContext != null || request.PurposeContexts.Length != 0
            || request.Dependencies == null || !request.Dependencies.Contains(r.Target)
            || request.Notes.Concat(request.Settled).Count(t => t.EventId == r.Target.EventId) != 1) return false;
        try
        {
            using var doc = JsonDocument.Parse(request.Source);
            if (r.Main is { IncludeCurrentMessage: true } main)
            {
                var matches = request.Evidence.Where(t => t.EventId == main.UserEventId).Take(2).ToArray();
                if (matches.Length != 1) return false;
                var current = matches[0];
                if (!RevisitCurrentMatches(main, current, r.SessionId)
                    || !request.Dependencies.Contains(SourceVersion("utterance", current))
                    || !doc.RootElement.TryGetProperty("current_message_ref", out var reference)
                    || reference.ValueKind != JsonValueKind.String || request.ShortAliases == null
                    || !request.ShortAliases.TryGetValue(reference.GetString() ?? "", out var id)
                    || id != current.EventId) return false;
            }
            if (r.Main?.ExchangeIds is { } ids && (!MatchOpenedSpeech(r.Main, request.Evidence)
                || !doc.RootElement.TryGetProperty("opened_exchange", out var keys) || keys.ValueKind != JsonValueKind.Array
                || request.ShortAliases == null || !keys.EnumerateArray().Select(k => k.ValueKind == JsonValueKind.String
                    && request.ShortAliases.TryGetValue(k.GetString()!, out var id) ? id : "").SequenceEqual(ids))) return false;
            return doc.RootElement.TryGetProperty("explicit_revisit", out var projection)
                && projection.GetRawText() == JsonSerializer.SerializeToElement(RevisitProjection(r), DialogueMaterialEnvelope.DataJson).GetRawText();
        }
        catch (JsonException) { return false; }
    }

    private bool RevisitCurrentMatches(MainRevisitOrigin main, MemoryTurn turn, string sessionId) =>
        turn is { Role: "user", Origin: "user", Kind: "chat", DeliveryState: "received" }
        && turn.EventId == main.UserEventId && turn.SessionId == sessionId
        && main.Basis?.Dependencies.Any(d => d.Kind == "utterance" && d.Id == turn.EventId
            && d.Fingerprint == SourceVersion("utterance", turn).Fingerprint) == true;

    // Only source-bound displayed records from the exact read may join
    // the old note. The caller's reason never becomes an utterance.
    private bool MatchOpenedSpeech(MainRevisitOrigin main, IReadOnlyList<MemoryTurn> evidence) =>
        main.ExchangeIds != null && main.ExchangeIds.All(id => evidence.Any(t => t.EventId == id
            && IsConversationRecord(t) && main.Basis?.Dependencies.Any(d => d.Kind == "utterance" && d.Id == id
                && d.Fingerprint == SourceVersion("utterance", t).Fingerprint) == true));

    // One call under _experienceLock. No result or permission memo survives
    // the current capture. Active and settled records follow distinct rules.
    private Func<string, MemoryTurn?> CreateRevisitNoteReader(IEnumerable<string> ids)
    {
        var requested = ids.ToHashSet(StringComparer.Ordinal);
        var unique = _reflectionNotes.Where(t => requested.Contains(t.EventId))
            .GroupBy(t => t.EventId, StringComparer.Ordinal).Where(g => g.Count() == 1)
            .Select(g => g.Single()).Where(t => t.Kind == "reflection.note" && t.Origin == "reflection")
            .ToDictionary(t => t.EventId, StringComparer.Ordinal);
        var active = unique.Values.Where(IsActiveLifecycle).Select(t => t.EventId).ToHashSet(StringComparer.Ordinal);
        var settled = unique.Values.Where(IsSettledLifecycle).Select(t => t.EventId).ToHashSet(StringComparer.Ordinal);
        if (active.Count > 0)
            active.IntersectWith(SelectBoundReflectionNotes(int.MaxValue, null, null, active).Select(t => t.EventId));
        if (settled.Count > 0)
            settled.IntersectWith(SelectBoundSettledNotes(int.MaxValue, null, settled).Select(t => t.EventId));
        Func<MemoryTurn, bool>? permitted = null;
        return id => unique.TryGetValue(id, out var note) && (active.Contains(id) || settled.Contains(id))
            && (permitted ??= CreateRecordPermissionEvaluator())(note) && IsNativeSupplyAllowed(note)
            ? note.Copy() : null;
    }

    private MemoryTurn? ReadExplicitRevisitNote(string id) => CreateRevisitNoteReader(new[] { id })(id);

    // Read-only exact lookup for an explicit caller. No target search or ranking.
    internal DaySourceDependency? CaptureExplicitRevisitTarget(string id)
    {
        lock (_experienceLock)
        {
            if (!_longTermEnabled || !_experienceArchiveEnabled) return null;
            var note = ReadExplicitRevisitNote(id);
            return note == null ? null : SourceVersion("note", note);
        }
    }

    internal ReflectionRevisitInvocation ExplicitRevisitInvocation(DaySourceDependency target, string causeId) =>
        new(ExplicitRevisitEntry, causeId, DateTimeOffset.UtcNow, _root, _sessionId, target);

    internal ReflectionRequestSnapshot? CaptureExplicitRevisitRequest(string operationId,
        ReflectionRevisitInvocation invocation, out string reason)
    {
        lock (_experienceLock)
        {
            reason = "invalid_invocation";
            if (string.IsNullOrWhiteSpace(operationId) || !ValidRevisitInvocation(invocation)
                || invocation.DataRoot != _root || invocation.SessionId != _sessionId) return null;
            reason = "reason_source_changed"; if (!MainRevisitOriginPermitted(invocation.Main)) return null;
            reason = "memory_disabled";
            if (!_longTermEnabled || !_experienceArchiveEnabled) return null;
            long generation = CurrentB1SelectionGeneration();
            reason = "selection_unavailable"; if (generation < 0) return null;
            var target = ReadExplicitRevisitNote(invocation.Target.EventId);
            reason = "target_unavailable"; if (target == null) return null;
            reason = "target_version_changed"; if (SourceVersion("note", target) != invocation.Target) return null;
            var ids = target.SourceEventIds.ToHashSet(StringComparer.Ordinal);
            // A conversation can include the current message. In her own
            // time there is no current player turn, only explicitly read speech.
            var current = invocation.Main is { IncludeCurrentMessage: true } ? invocation.Main : null;
            if (current != null) ids.Add(current.UserEventId);
            var opened = invocation.Main?.ExchangeIds;
            if (opened != null) ids.UnionWith(opened);
            var evidence = GetExperienceValidationTurns().Where(t => ids.Contains(t.EventId)
                && IsMentionAllowed(t) && IsNativeSupplyAllowed(t)).Select(t => t.Copy()).ToArray();
            reason = "source_unavailable";
            if (ids.Count == 0 || evidence.Length != ids.Count
                || opened != null && !MatchOpenedSpeech(invocation.Main!, evidence)) return null;
            if (current != null)
            {
                reason = "current_message_unavailable";
                var incoming = evidence.SingleOrDefault(t => t.EventId == current.UserEventId);
                if (incoming == null || !IsCurrentRequestUserSource(incoming)
                    || !RevisitCurrentMatches(current, incoming, _sessionId)) return null;
            }
            var dayIds = target.SourceDayIds.ToHashSet(StringComparer.Ordinal);
            var allowedDays = AvailableDayArtifactIds();
            var days = _dreams.Where(t => dayIds.Contains(t.EventId) && allowedDays.Contains(t.EventId)).Select(t => t.Copy()).ToArray();
            if (days.Length != dayIds.Count) return null;
            reason = "material_budget";
            if (evidence.Sum(t => (long)t.Text.Length) + target.Text.Length + days.Sum(t => (long)t.Text.Length) > 24000) return null;
            var notes = IsActiveLifecycle(target) ? new[] { target } : Array.Empty<MemoryTurn>();
            var settled = IsSettledLifecycle(target) ? new[] { target } : Array.Empty<MemoryTurn>();
            var aliases = new ShortAliasTable();
            aliases.RegisterAll("e", evidence);
            aliases.RegisterAll("n", notes);
            aliases.RegisterAll("s", settled);
            aliases.RegisterAll("d", days);
            var history = CaptureNoteHistory(new[] { target }, aliases);
            object Note(MemoryTurn t) => new { note_id = aliases.AliasOrId(t.EventId), text = t.Text, state = t.LifecycleState,
                revision = t.Revision, revises = aliases.AliasOrRegister("h", t.SourceEventId),
                source_event_ids = aliases.AliasOrIds(t.SourceEventIds),
                at = t.Timestamp, settled_at = t.SettledAt, settle_reason = t.SettleReason,
                source_context = DescribeSourceAttribution(t),
                surfaced_usage = DescribeReflectionUsageLocked(t.EventId) };
            string source = JsonSerializer.Serialize(new {
                work_kind = "explicit_thought_revisit", explicit_revisit = RevisitProjection(invocation),
                current_message_ref = current == null ? null : aliases.AliasOrId(current.UserEventId),
                opened_exchange = opened == null ? null : aliases.AliasOrIds(opened),
                context = opened != null
                    ? "独处时选了这页笔记，也带来了自己刚翻过的交谈原话（opened_exchange）。没有新消息。笔记原有依据见 source_event_ids。reason 是重看的缘由。"
                    : current == null ? "重看指定旧想法及当时的依据。本次没有附上新的交流原话。"
                    : "current_message_ref 指向玩家本次发来的原话，尚无本轮答复。旧想法原有的依据见它的 source_event_ids。reason 仅说明重看的缘由。",
                now = DateTimeOffset.UtcNow, window_event_ids = Array.Empty<string>(),
                window_start = (DateTimeOffset?)null, window_end = (DateTimeOffset?)null, turn_count = evidence.Length,
                utterances = evidence.Select(t => new { event_id = aliases.AliasOrId(t.EventId), speaker = t.Role, origin = t.Origin,
                    text = t.Text, at = t.Timestamp, source_label = UtteranceAttribution.InputSource(t), source_revision_context = NaturalMemoryContext(t),
                    reported_speech = UtteranceAttribution.Reported(t.Role, t.Text) }),
                previous_notes = notes.Select(Note), settled_notes = settled.Select(Note), note_history = history.Projection,
                day_artifacts = days.Select(t => new { day_id = aliases.AliasOrId(t.EventId), kind = t.Kind, at = t.Timestamp,
                    text = t.Text, source_context = DescribeSourceAttribution(t) })
            }, DialogueMaterialEnvelope.DataJson);
            var request = new ReflectionRequestSnapshot(operationId, source, evidence, notes,
                Array.Empty<MemoryTurn>(), Array.Empty<MemoryTurn>(), days, settled) {
                CapturedInSession = _sessionId,
                RevisitContext = invocation, SelectionGeneration = generation,
                Dependencies = CaptureReflectionVersions(evidence, new[] { target }, Array.Empty<MemoryTurn>(), Array.Empty<MemoryTurn>(), days),
                NoteHistory = history.Notes, NoteHistoryPermissions = history.Permissions,
                ShortAliases = aliases.AliasToId
            };
            reason = "captured"; return request;
        }
    }

    internal bool BeginExplicitRevisitWork(ReflectionWindowCursor cursor, ReflectionRequestSnapshot request)
    {
        lock (_experienceLock)
        {
            if (!cursor.InitializationSucceeded || cursor.PassActive || cursor.Snapshot.Work != null
                || ReadB1ReflectionJournal() is not { Work: null } || request.RevisitContext == null
                || !ReflectionMaterialsCurrent(request)) return false;
            var work = new ReflectionWork(request, Array.Empty<MemoryTurn>(), ReflectionWindowSnapshot.Empty) {
                Purpose = ReflectionWorkPurpose.ExplicitRevisit, StartedInSessionId = _sessionId
            };
            if (!ValidReflectionWorkPurpose(work) || !SaveReflectionWindow(cursor.DurableSnapshot with { Work = work })) return false;
            _reflectionCursors.Add(cursor); cursor.SetWork(work); return true;
        }
    }

    private IEnumerable<MemoryTurn> RevisitResults(string operationId) => _reflectionNotes.Where(t => t.OperationId == operationId
            || t.ReflectionSettlementOperationId == operationId).Concat(_reflectionLessons.Where(t => t.OperationId == operationId
            || t.ReflectionSettlementOperationId == operationId))
        .Concat(_relationshipReadings.Where(t => t.OperationId == operationId)).DistinctBy(t => t.EventId);

    internal bool RecordBlockedExplicitRevisit(ReflectionWindowCursor cursor, string operationId,
        ReflectionRevisitInvocation invocation, string reason)
    {
        lock (_experienceLock)
        {
            if (!cursor.InitializationSucceeded || cursor.PassActive || cursor.Snapshot.Work != null
                || !ValidRevisitInvocation(invocation)) return false;
            var completed = new ReflectionRevisitCompletion(operationId, invocation, DateTimeOffset.UtcNow, "blocked", reason, Array.Empty<string>());
            if (!ValidRevisitCompletion(completed)) return false;
            var next = RememberRevisit(cursor.DurableSnapshot, completed);
            if (!SaveReflectionWindow(next)) return false;
            cursor.Restore(next); return true;
        }
    }

    private bool FinishExplicitRevisit(ReflectionWindowCursor cursor, ReflectionWork work, string outcome, string reason)
    {
        if (cursor.PassActive || cursor.Snapshot.Work?.Request.RequestId != work.Request.RequestId) return false;
        var results = RevisitResults(work.Request.RequestId).Select(t => DayDependency(B1Kind(t), t)).ToArray();
        var completed = new ReflectionRevisitCompletion(work.Request.RequestId, work.Request.RevisitContext!,
            DateTimeOffset.UtcNow, outcome, reason, results.Select(d => d.EventId).ToArray())
            { ResultVersions = results.Length > 0 ? results : null };
        if (!ValidRevisitCompletion(completed)) return false;
        // Use the live receipt, never work.Target: unrelated/later requests stay.
        var next = RememberRevisit(cursor.DurableSnapshot with { Work = null }, completed);
        if (!SaveReflectionWindow(next)) return false;
        cursor.Restore(next); return true;
    }

    // Local recovery only: no dispatch delegate and no return to normal retry.
    internal bool ResumeExplicitRevisit(ReflectionWindowCursor cursor, out string reason)
    {
        lock (_experienceLock)
        {
            reason = "no_explicit_revisit";
            if (cursor.PassActive || cursor.Snapshot.Work is not { Purpose: ReflectionWorkPurpose.ExplicitRevisit } work) return false;
            if (!ValidReflectionWorkPurpose(work)) { reason = "invalid_revisit_work"; return false; }
            if (work.Result == null)
            {
                reason = "send_outcome_unknown";
                return FinishExplicitRevisit(cursor, work, "result_unavailable", reason);
            }
            if (!ReflectionMaterialsCurrent(work.Request, recovering: true))
            {
                reason = "source_or_version_changed";
                return FinishExplicitRevisit(cursor, work, "blocked", reason);
            }
            ApplyReflectionNote(work.Result, work.Request, work.Progress, out reason, out var outcome);
            ExplicitRevisitCheckpointForTests?.Invoke("after_artifacts_before_completion");
            bool saveFailed = outcome.NoteReason == "persistence_failed" || outcome.LessonReason == "persistence_failed"
                || outcome.ReadingReason == "persistence_failed";
            if (saveFailed)
            {
                var pending = work with { Progress = outcome };
                if (SaveReflectionWindow(cursor.DurableSnapshot with { Work = pending })) cursor.SetWork(pending);
                reason = "persistence_pending"; return false;
            }
            string completion = ReflectionWindow.CompletionReason(reason, outcome);
            string status = ReflectionWindow.RetainsForRetry(completion) ? "rejected"
                : RevisitResults(work.Request.RequestId).Any() ? "completed_with_output" : "completed_no_output";
            // Invalid proposals terminate this one call; only persistence retries
            // replay its accepted result. No implicit additional model attempt.
            return FinishExplicitRevisit(cursor, work, status, completion);
        }
    }

    internal static bool RevisitCompletionReferences(ReflectionRevisitCompletion? completion, HashSet<string> ids) =>
        completion != null && (ids.Contains(completion.Invocation.Target.EventId) || ids.Contains(completion.Invocation.CauseId)
            || MainRevisitOriginReferences(completion.Invocation.Main, ids) || completion.ResultIds.Any(ids.Contains));
    internal static bool SnapshotRevisitCompletionReferences(ReflectionWindowSnapshot snapshot, HashSet<string> ids) =>
        RevisitProofs(snapshot).Any(c => RevisitCompletionReferences(c, ids))
            || snapshot.Work is {} w && RevisitProofs(w.Target).Any(c => RevisitCompletionReferences(c, ids));

    internal static ReflectionWindowSnapshot ForgetRevisitCompletion(ReflectionWindowSnapshot snapshot, HashSet<string> ids)
    {
        // Never promote an older receipt into the "last" annotation on deletion.
        ReflectionWindowSnapshot CleanReceipt(ReflectionWindowSnapshot s)
        {
            if (RevisitCompletionReferences(s.LastRevisitCompletion, ids)) s = s with { LastRevisitCompletion = null };
            if (s.EarlierRevisits is {} earlier && earlier.Any(c => RevisitCompletionReferences(c, ids)))
            {
                var keep = earlier.Where(c => !RevisitCompletionReferences(c, ids)).ToArray();
                s = s with { EarlierRevisits = keep.Length == 0 ? null : keep };
            }
            if (s.ReferencedRevisits is {} referenced && referenced.Any(c => RevisitCompletionReferences(c, ids)))
            {
                var keep = referenced.Where(c => !RevisitCompletionReferences(c, ids)).ToArray();
                s = s with { ReferencedRevisits = keep.Length == 0 ? null : keep };
            }
            return s;
        }
        snapshot = CleanReceipt(snapshot);
        return snapshot.Work is {} work
            ? snapshot with { Work = work with { Target = CleanReceipt(work.Target) } } : snapshot;
    }
}
