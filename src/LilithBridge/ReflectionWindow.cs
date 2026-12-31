using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

/// <summary>
/// What one reflection pass may consume: the newest delivered input, the fact
/// baseline used to notice memory changes, and her own request for a pass.
/// </summary>
internal sealed record ReflectionRecentReceipt(string UserId, string RequestId, string SessionId,
    string LastShownEventId, int ShownChunks, string[] EventIds)
{
    public string Key => SessionId + "/" + RequestId + "/" + UserId + "/" + LastShownEventId + "/" + ShownChunks;
}

internal readonly record struct ReflectionWindowSnapshot(string InputId, long FactActivity, bool ModelRequested,
    ReflectionRecentReceipt[]? RecentConsumed = null, bool RecentInitialized = false,
    ReflectionWork? Work = null, [property: System.Text.Json.Serialization.JsonConverter(typeof(ReflectionSerialJsonConverter))] long ModelRequestSerial = 0, ReflectionRequestOrigin? RequestOrigin = null,
    ReflectionPendingIntent[]? PendingIntents = null, string[]? ImportedTransfers = null,
    int RecentPassesSinceBacklog = 0)
{
    public static readonly ReflectionWindowSnapshot Empty = new("", 0L, false);
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReflectionRevisitCompletion? LastRevisitCompletion { get; init; } = null;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReflectionRevisitCompletion[]? EarlierRevisits { get; init; } = null;
    // A pending private line can outlive the browsable window. Its proof
    // remains solely for validation and erasure, never as another history row.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReflectionRevisitCompletion[]? ReferencedRevisits { get; init; } = null;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReflectionServiceCompletion? LastDialogueService { get; init; } = null;
    // Independent coverage fact: old-lane completion must not erase the last
    // current-session completion. Missing legacy data stays unknown.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReflectionServiceCompletion? LastCurrentDialogueService { get; init; } = null;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReflectionOrdinaryDeferral? OrdinaryDeferral { get; init; } = null;
}

internal enum ReflectionWorkPurpose { Dialogue, ExplicitRevisit }

// One unfinished reflection, in the existing consumption file. Target never
// contains another Work. The response is saved before any artifact is changed.
internal sealed record ReflectionWork(ReflectionRequestSnapshot Request, MemoryTurn[] Window,
    ReflectionWindowSnapshot Target, ReflectionResult? Result = null, ReflectionChainOutcome? Progress = null,
    bool RequestedAgain = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ReflectionWorkPurpose Purpose { get; init; }
    // Optional retry facts, written only while the ordinary reflection budget is enabled.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReflectionRetryHistory? RetryHistory { get; init; }
    // Missing legacy provenance cannot authorize a new pacing intention.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? StartedInSessionId { get; init; }
}

internal static class ReflectionWindow
{
    /// <summary>
    /// True when a finished pass must give its window back so the same material
    /// can be reviewed later. A pass consumes the window only when it produced a
    /// product, legitimately found nothing new, had already handled the material,
    /// or the material it cited changed underneath. A transport or format
    /// failure (no reason), a malformed proposal, or a failed save keeps it.
    /// Unknown reasons keep the window too: the retry is still bounded by the
    /// existing cadence, while consuming wrongly would lose the material.
    /// </summary>
    public static bool RetainsForRetry(string? reason)
    {
        if (string.IsNullOrEmpty(reason))
            return true;
        return !ConsumedReasons.Contains(reason);
    }

    public static string CompletionReason(string aggregate, ReflectionChainOutcome chains)
    {
        // One saved artifact must not hide a different proposed chain's failed
        // save or malformed result. A later retry may lawfully reject duplicates.
        if (chains.NoteProposed && RetainsForRetry(chains.NoteReason)
            || chains.LessonProposed && RetainsForRetry(chains.LessonReason)
            || chains.ReadingProposed && RetainsForRetry(chains.ReadingReason))
            return "partial_retry";
        return aggregate;
    }

    internal static bool AllChainsCompleted(ReflectionChainOutcome? chains) =>
        chains != null
        && (!chains.NoteProposed || !RetainsForRetry(chains.NoteReason))
        && (!chains.SettleProposed || !RetainsForRetry(chains.SettleReason))
        && (!chains.LessonProposed || !RetainsForRetry(chains.LessonReason))
        && (!chains.ReadingProposed || !RetainsForRetry(chains.ReadingReason));

    private static readonly HashSet<string> ConsumedReasons = new(StringComparer.Ordinal)
    {
        // A product was written.
        "saved", "settled", "lesson_saved", "reading_saved",
        // The pass ran and legitimately had nothing to add.
        "no_new_note", "no_new_evidence", "no_new_experience",
        "no_lesson", "no_reading", "no_change",
        "duplicate_note", "duplicate_lesson", "duplicate_reading",
        // Already handled, or the cited material moved on underneath the pass.
        "already_applied", "already_settled",
        "stale_settle", "stale_revision", "stale_lesson", "stale_reading",
        "unavailable_source", "unavailable_day_artifact", "unavailable_note",
        "note_not_in_request",
        "source_version_changed", "target_withdrawn", "correction_not_incorporated"
    };
}

/// <summary>
/// The live reflection cursor. Only one pass runs at a time, so a single staged
/// snapshot puts a failed window back while its durable work remains recoverable.
/// </summary>
internal sealed class ReflectionWindowCursor
{
    private ReflectionWindowSnapshot _current = ReflectionWindowSnapshot.Empty;
    private ReflectionWindowSnapshot? _beforePass;
    internal long ModelRequestVersion { get; private set; }

    internal bool Initialized { get; private set; }
    internal bool InitializationSucceeded { get; private set; }
    internal void MarkInitialized(bool succeeded) { Initialized = true; InitializationSucceeded = succeeded; }
    public string InputId => _current.InputId;
    public long FactActivity => _current.FactActivity;
    public bool ModelRequested => _current.ModelRequested;
    public ReflectionWindowSnapshot Snapshot => _current;
    public bool PassActive => _beforePass.HasValue;
    internal void SetWork(ReflectionWork? work)
    {
        _current = _current with { Work = work };
        if (_beforePass is { } previous) _beforePass = previous with { Work = work };
    }
    internal void SetOrdinaryDeferral(ReflectionOrdinaryDeferral? deferral)
    {
        _current = _current with { OrdinaryDeferral = deferral };
        if (_beforePass is {} previous) _beforePass = previous with { OrdinaryDeferral = deferral };
    }
    internal void SetDialogueServices(ReflectionServiceCompletion? completion, ReflectionServiceCompletion? currentCompletion)
        => _current = _current with { LastDialogueService = completion, LastCurrentDialogueService = currentCompletion };
    // In-flight material has not been consumed. Persist only the previous
    // receipt, plus any model request that arrived while this pass was running.
    public ReflectionWindowSnapshot DurableSnapshot => _beforePass is { } previous
        ? previous with { ModelRequested = previous.ModelRequested || _current.ModelRequested, ModelRequestSerial = ModelRequestVersion, RequestOrigin = _current.RequestOrigin, PendingIntents = MergeIntents(previous.PendingIntents, _current.PendingIntents) }
        : _current;
    public void Restore(ReflectionWindowSnapshot snapshot) { _current = snapshot; _beforePass = null; ModelRequestVersion = snapshot.ModelRequestSerial; MarkInitialized(true); }

    /// <summary>New fact baseline after a session start or a config reload.</summary>
    public void ResetFactBaseline(long factActivity) =>
        _current = _current with { FactActivity = factActivity };

    /// <summary>She asked for a look back; the next pass may consume that request.</summary>
    public void MarkModelRequested(ReflectionRequestOrigin? origin = null, ReflectionPendingIntent[]? intents = null)
    {
        ModelRequestVersion++;
        _current = _current with { ModelRequested = true, ModelRequestSerial = ModelRequestVersion, RequestOrigin = origin,
            PendingIntents = MergeIntents(_current.PendingIntents, intents?.Select(i => i with { Serial = ModelRequestVersion }).ToArray()) };
        if (_current.Work is { } work) SetWork(work with { RequestedAgain = true });
    }

    private static ReflectionPendingIntent[] MergeIntents(ReflectionPendingIntent[]? first, ReflectionPendingIntent[]? second) =>
        (first ?? Array.Empty<ReflectionPendingIntent>()).Concat(second ?? Array.Empty<ReflectionPendingIntent>())
            .DistinctBy(i => (i.Serial, i.TagIndex)).OrderBy(i => i.Serial).ThenBy(i => i.TagIndex).ToArray();

    internal void ForgetRequestOrigin(HashSet<string> ids)
    {
        _current = MemoryStore.ForgetRevisitCompletion(_current, ids);
        if (_beforePass is {} earlier) _beforePass = MemoryStore.ForgetRevisitCompletion(earlier, ids);
        _current = _current with { PendingIntents = _current.PendingIntents?.Where(i => !MemoryStore.ReflectionIntentReferences(i, ids)).ToArray() };
        if (_beforePass is {} priorIntents) _beforePass = priorIntents with { PendingIntents = priorIntents.PendingIntents?.Where(i => !MemoryStore.ReflectionIntentReferences(i, ids)).ToArray() };
        if (_current.RequestOrigin is {} current && ids.Contains(current.UserEventId)) _current = _current with { RequestOrigin = null };
        if (_beforePass is {} previous && previous.RequestOrigin is {} prior && ids.Contains(prior.UserEventId))
            _beforePass = previous with { RequestOrigin = null };
    }

    /// <summary>Stage what this pass may consume, keeping the previous window aside.</summary>
    public void BeginPass(ReflectionWindowSnapshot requested)
    {
        _beforePass = _current;
        _current = requested with { ModelRequestSerial = ModelRequestVersion };
    }

    /// <summary>
    /// Finish the pass. Returns true when the window was put back. The cadence
    /// clock is owned by the caller and is not rewound, so a retained window is
    /// retried on the normal schedule instead of in a busy loop.
    /// </summary>
    public bool EndPass(string? reason, Func<ReflectionWindowSnapshot, bool>? commit = null)
    {
        bool retained = ReflectionWindow.RetainsForRetry(reason);
        // A legal result is not a durable receipt until the cursor save succeeds.
        if (!retained && commit != null && !commit(_current))
            retained = true;
        if (retained && _beforePass is { } previous)
            _current = previous with { ModelRequested = previous.ModelRequested || _current.ModelRequested, ModelRequestSerial = ModelRequestVersion, RequestOrigin = _current.RequestOrigin, PendingIntents = MergeIntents(previous.PendingIntents, _current.PendingIntents) };
        _beforePass = null;
        return retained;
    }
}
