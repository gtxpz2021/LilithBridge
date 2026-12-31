using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// Public, bounded purpose text from an actual accepted MAIN tool call. It is
// not private reasoning, user evidence, or a fabricated model reflect tag.
internal sealed record MainRevisitOrigin(string RequestId, string UserEventId, string ToolCallId,
    string Reason, ReflectionReasonBasis? Basis)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeCurrentMessage { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OwnTime { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ExchangeIds { get; init; }
}

internal sealed partial class MemoryStore
{
    internal const string OwnTimeRevisitEntry = "own_time_tool_call";
    internal const string MainRevisitEntry = "main_tool_call";
    private ThoughtRevisitTarget? RevisitVisibleTarget(MemoryTurn note, string body, string location,
        Func<string, MemoryTurn?>? read = null)
    {
        if (note.Kind != "reflection.note" || body.Length == 0 || note.Origin != "reflection"
            || !(IsActiveLifecycle(note) || IsSettledLifecycle(note))) return null;
        var target = SourceVersion("note", note);
        var current = read == null ? CaptureExplicitRevisitTarget(note.EventId)
            : read(note.EventId) is { } live ? SourceVersion("note", live) : null;
        return current == target ? new(target, body, location) : null;
    }

    internal string DescribeRecentRevisitAnnotationForNote(MemoryTurn note)
    {
        if (note == null || string.IsNullOrWhiteSpace(note.EventId)) return "";
        lock (_experienceLock)
        {
            var saved = LoadReflectionWindow();
            var completion = saved?.LastRevisitCompletion;
            if (completion == null || !ValidRevisitCompletion(completion)
                || !string.Equals(completion.Invocation.DataRoot, _root, StringComparison.OrdinalIgnoreCase)
                || RevisitCompletionReferences(completion, DeletedReflectionSources()))
                return "";
            bool isTarget = completion.Invocation.Target.EventId == note.EventId;
            bool isResult = completion.ResultIds.Contains(note.EventId);
            if (!isTarget && !isResult) return "";
            return completion.Outcome switch
            {
                "completed_with_output" when isResult => " [近期重看结果：这是当时留下的记录]",
                "completed_with_output" when isTarget => " [近期重看结果：当时另有记录]",
                "completed_no_output" => " [近期重看结果：本次没有留下新记录]",
                "blocked" or "rejected" or "result_unavailable" => " [近期重看结果：本次未完成或结果不可用]",
                _ => ""
            };
        }
    }

    // The existing renderer supplies a complete labelled thought line. Merely
    // appearing in a permission footprint, an ID, or a truncated block is not a body.
    internal void CaptureRevisitBaseTargets(DialogueRequest request, string actualContext)
    {
        lock (_experienceLock)
        {
            var lastCompletion = LoadReflectionWindow()?.LastRevisitCompletion;
            // Bind only the exact rendered line from this preparation. A repeated
            // sentence (including one quoted by the player) cannot renumber a note.
            var pool = request.MethodRuntimeSources.Concat(request.B1HostFootprint)
                .Where(t => t.Kind == "reflection.note")
                .OrderByDescending(t => t.ProjectedThoughtLine.Length > 0)
                .DistinctBy(t => (t.EventId, SourceVersion("note", t))).ToArray();
            bool Shown(MemoryTurn t) => t.ProjectedThoughtLine.Length > 0
                && actualContext.Contains(t.ProjectedThoughtLine, StringComparison.Ordinal);
            var visible = pool.Where(t => t.ProjectedThoughtLine.Length > 0
                ? Shown(t) : actualContext.Contains(DescribeThoughtVersion(t, pool), StringComparison.Ordinal)).ToArray();
            var read = _longTermEnabled && _experienceArchiveEnabled && visible.Length > 0
                ? CreateRevisitNoteReader(visible.Select(t => t.EventId)) : null;
            request.ThoughtSourceHandles.Clear();
            if (request.RequestConfig.CanExpandThoughtSources && request.ReviewToolEnabled && !request.IsAutonomousImpulse)
            {
                // A day summary has no write target. Bind its own declared
                // utterances only when this exact summary was actually included.
                if (request.UserEventId.Length > 0 && request.RequestConfig.MemoryDreamsEnabled && _dreamsEnabled)
                {
                    var days = request.MethodRuntimeSources.Concat(request.B1HostFootprint)
                        .Where(t => t.Kind == DayConsolidationKind && t.DayProvenanceVersion >= 2 && t.SourceEventIds.Length > 0 && t.Text.Length > 0
                            && actualContext.Contains(ContextBuilder.ConsolidationHeader + Environment.NewLine + t.Text + Environment.NewLine, StringComparison.Ordinal))
                        .Select(t => SourceVersion("day", t)).Distinct().Take(2).ToArray();
                    if (days.Length == 1) request.ThoughtSourceHandles.Add("#day", days[0]);
                }
                foreach (var group in pool.Where(t => t.ProjectedThoughtHandle.Length > 0 && Shown(t))
                    .GroupBy(t => t.ProjectedThoughtHandle, StringComparer.OrdinalIgnoreCase))
                {
                    if (group.Count() != 1) continue;
                    var t = group.Single();
                    if (RevisitVisibleTarget(t, t.Text, "current_context", read) is {} target)
                        request.ThoughtSourceHandles.Add(group.Key, target.Target);
                }
            }
            request.RevisitBaseTargets = visible
                .Select(t => RevisitVisibleTarget(t, t.Text, "current_context:note=" + t.EventId, read))
                .Where(t => t != null
                    && !(lastCompletion != null
                        && lastCompletion.Invocation.Target == t!.Target
                        && lastCompletion.Invocation.Main?.UserEventId == request.UserEventId
                        && lastCompletion.Outcome is "completed_no_output" or "completed_with_output"))
                .Cast<ThoughtRevisitTarget>().ToArray();
        }
    }

    // Called after final page fitting, in the same source-checked transcript
    // append as the read result. Metadata-only and omitted bodies grant nothing.
    internal void AppendRevisitToolTargets(DialogueRequest request, ReviewToolOutcome outcome, string callId)
    {
        lock (_experienceLock)
        {
            bool alone = request.IsAutonomousImpulse;
            if (alone && (!request.CanRevisitInOwnTime || outcome.IsControlReceipt || outcome.InspectionBodiesOmitted)) return;
            if (alone && outcome.LogicalMessage is { Then: { Tried: false }, ProgramRead: true } scene)
            {
                // Bind only fully shown speech. A self-question, generation
                // record or an interpretation of the scene is not evidence.
                request.LastOpenedExchange = scene.ExchangeReply != null && scene.Pages.All(p => p.BodyIncluded && p.Offset == 0
                    && p.NextOffset == null && p.Text == p.Unit.Text) && scene.ActualSourceRecords.Count is >= 2 and <= 32
                    ? scene.ActualSourceRecords.Select(t => t.EventId).ToArray() : null;
            }
            void AddTarget(MemoryTurn turn, string body, string location)
            {
                if (RevisitVisibleTarget(turn, body, location) is not { } target) return;
                if (alone) request.RevisitToolTargets.Clear();
                if (!request.RevisitToolTargets.Any(t => t.Target == target.Target)) request.RevisitToolTargets.Add(target);
            }
            var bodies = new List<(MemoryTurn Turn, string Text)>();
            if (outcome.RevisitRead is {} revisit)
            {
                bodies.AddRange(revisit.Items.Select(i => (i.Turn, i.Text)));
                // In her own time a focused comparison is an intentional
                // read too. Only offer a complete, still revisitable note.
                if (alone && revisit.Options.Scope == "focus")
                {
                    var available = revisit.Items.Where(i => i.Material.Ref.Kind == "note"
                        && (IsActiveLifecycle(i.Turn) || IsSettledLifecycle(i.Turn))).ToArray();
                    if (available.Length == 1 && available[0] is { Offset: 0, NextOffset: null } i && i.Text == i.Turn.Text)
                        AddTarget(i.Turn, i.Text, "tool:" + callId);
                }
            }
            if (outcome.ChatHistory is {} history) bodies.AddRange(history.Items.Where(i => i.BodyIncluded).Select(i => (i.Turn, i.Text)));
            if (outcome.DayArtifacts is {} days) bodies.AddRange(days.Items.Select(i => (i.Turn, i.Text)));
            if (outcome.ThoughtRead is {} thoughts && thoughts.Options.Scope == "record")
                foreach (var item in thoughts.Items)
                    if (request.AppendRevisitThoughtPage(item, callId) is {} location)
                        AddTarget(item.Turn, item.Turn.Text, location);
            if (!alone)
                foreach (var body in bodies) AddTarget(body.Turn, body.Text, "tool:" + callId);
            var basis = CaptureReflectionReasonSources(bodies.Where(b => b.Text.Length > 0).Select(b => b.Turn)
                .Concat(outcome.LogicalMessage?.ActualSourceRecords ?? Array.Empty<MemoryTurn>())
                .Concat(outcome.ThoughtRead?.Items.Select(i => i.Turn) ?? Array.Empty<MemoryTurn>())
                .Concat(outcome.ThoughtRead?.AnchorTurn is {} anchor ? new[] { anchor } : Array.Empty<MemoryTurn>()),
                Array.Empty<MethodSource>(), null, true);
            request.RevisitToolBasis = DialogueRequest.MergeReflectionBases(request.RevisitToolBasis, basis,
                outcome.RevisitRead?.Purpose?.Basis);
        }
    }

    internal IReadOnlyList<MemoryTurn> ExpandThoughtSourceRecordsForHandle(string noteEventId)
    {
        if (string.IsNullOrWhiteSpace(noteEventId)) return Array.Empty<MemoryTurn>();
        lock (_experienceLock)
        {
            var note = _reflectionNotes.Concat(_reflectionLessons).FirstOrDefault(t => t.EventId == noteEventId);
            if (note == null || !IsMentionAllowed(note) || !IsNativeSupplyAllowed(note))
                return Array.Empty<MemoryTurn>();
            var ids = note.SourceEventIds.ToHashSet(StringComparer.Ordinal);
            return GetExperienceValidationTurns()
                .Where(t => ids.Contains(t.EventId) && IsMentionAllowed(t) && IsNativeSupplyAllowed(t))
                .OrderBy(t => t.Timestamp).ThenBy(t => t.Sequence)
                .Select(t => t.Copy())
                .ToArray();
        }
    }

    // A game-only launch does not advance the conversation. A player's words
    // without a reply, and an independently delivered model line, both do.
    // Select the session before applying permissions. Never substitute an older
    // exchange for a withheld one, or use a native line as its representative.
    private static bool IsConversationRecord(MemoryTurn t) =>
        t.Kind == "chat" && (t.Role == "user" && t.Origin == "user" && t.DeliveryState == "received"
            || t.Role == "assistant" && t.Origin == "model" && t.DeliveryState == "delivered");

    private string? PreviousConversationId()
    {
        var previous = GetExperienceValidationTurns(includeSuppressed: true)
            .Where(t => t.SessionId.Length > 0 && t.SessionId != _sessionId && IsConversationRecord(t) && !IsLocalManagementInput(t))
            .MaxBy(t => (t.Timestamp, t.Sequence));
        return previous?.SessionId;
    }

    internal IReadOnlyList<MemoryTurn> GetPreviousSessionPermittedTurns(int maxTurns)
    {
        lock (_experienceLock)
        {
            string? previous = PreviousConversationId();
            if (previous == null) return Array.Empty<MemoryTurn>();
            var denied = SuppressedExperienceIds();
            return GetExperienceValidationTurns(includeSuppressed: true)
                .Where(t => t.SessionId == previous && IsConversationRecord(t)
                    && IsRequestHistoryRecordAllowed(t, denied))
                .OrderBy(t => t.Sequence).ThenBy(t => t.Timestamp)
                .TakeLast(Math.Clamp(maxTurns, 1, 24)).Select(t => t.Copy()).ToArray();
        }
    }

    internal ReflectionRevisitInvocation MainRevisitInvocation(ThoughtRevisitChoice choice, string requestId,
        string userEventId, string toolCallId, ReflectionReasonBasis? basis) =>
        new(choice.OwnTime ? OwnTimeRevisitEntry : MainRevisitEntry, requestId, DateTimeOffset.UtcNow, _root, _sessionId, choice.Target,
            new(requestId, userEventId, toolCallId, choice.Reason, basis)
            { IncludeCurrentMessage = choice.IncludeCurrentMessage, OwnTime = choice.OwnTime, ExchangeIds = choice.ExchangeIds });

    private static bool ValidMainRevisitOrigin(MainRevisitOrigin r) => r != null
        && !string.IsNullOrWhiteSpace(r.RequestId) && r.RequestId.Length <= 256
        && (r.OwnTime
            ? r.UserEventId == "" && !r.IncludeCurrentMessage && (r.ExchangeIds == null ||
                r.ExchangeIds.Length is >= 2 and <= 32 && r.ExchangeIds.Distinct().Count() == r.ExchangeIds.Length
                && r.ExchangeIds.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 256))
            : r.ExchangeIds == null && !string.IsNullOrWhiteSpace(r.UserEventId) && r.UserEventId.Length <= 256)
        && !string.IsNullOrWhiteSpace(r.ToolCallId) && r.ToolCallId.Length <= 256
        && !string.IsNullOrWhiteSpace(r.Reason) && r.Reason.Length <= 600
        && r.Basis is { Dependencies: not null };

    private bool MainRevisitOriginPermitted(MainRevisitOrigin? origin, ReflectionRequestSnapshot? request = null) => origin == null
        || ValidMainRevisitOrigin(origin) && IsMentionTextAllowed(origin.Reason) && !SuppressedTextMatches(origin.Reason)
            && ReflectionReasonBasisCurrent(origin.Basis, request);

    private static bool MainRevisitOriginReferences(MainRevisitOrigin? origin, HashSet<string> ids) => origin != null
        && (ids.Contains(origin.RequestId) || ids.Contains(origin.UserEventId)
            || origin.Basis?.Dependencies.Any(d => ids.Contains(d.Id)) == true
            || origin.Basis?.GeneratedSources?.Any(d => ids.Contains(d.Key)) == true);
}
