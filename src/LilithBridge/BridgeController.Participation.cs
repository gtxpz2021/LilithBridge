using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

/// <summary>
/// Transport-level pacing for proactive participation opportunities (never a
/// programmatic decision substitute or permanent session mute):
/// - Quiet (no bubble, no note) applies a light global recheck (default 90s) + per-kind cooldown;
/// - Quiet Note (silent paper) applies normal base cooldown (default 600s) without unanswered penalty;
/// - Spoken proactive bubbles space transport intervals with bounded backoff (capped by
///   ProactiveMaxUnansweredBeforeQuietMode exponent and 7200s max), while still letting
///   Lilith herself decide on future opportunities;
/// - Any player message immediately resets unanswered count and restores normal base spacing;
/// - late_night latches once per night bucket so the system never re-sends the same night cue.
/// </summary>
internal sealed class ProactivePacingState
{
    private readonly Dictionary<string, float> _kindCooldownUntil = new(StringComparer.Ordinal);
    private float _nextEligibleAt = float.NegativeInfinity;
    private float _lastDispatchedAt = float.NegativeInfinity;
    private int _consecutiveUnansweredSpeeches;
    private string _consumedLateNightBucket = "";
    private int _openingAttempts;

    internal float NextEligibleAt => _nextEligibleAt;
    internal int ConsecutiveUnansweredSpeeches => _consecutiveUnansweredSpeeches;
    internal string ConsumedLateNightBucket => _consumedLateNightBucket;

    internal static string ComputeLateNightBucket(DateTime localNow) =>
        (localNow.Hour < 5 ? localNow.Date.AddDays(-1) : localNow.Date).ToString("yyyy-MM-dd");

    internal bool IsGlobalReady(float now) => now >= _nextEligibleAt;

    internal float RemainingSeconds(float now) => Math.Max(0f, _nextEligibleAt - now);

    internal HashSet<string> BuildSuppressedKinds(float now, DateTime localNow)
    {
        var suppressed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in _kindCooldownUntil)
        {
            if (now < kv.Value)
                suppressed.Add(kv.Key);
        }
        if (_consumedLateNightBucket == ComputeLateNightBucket(localNow))
            suppressed.Add("late_night");
        return suppressed;
    }

    internal void MarkDispatched(float now, string kind, DateTime localNow, BridgeConfig config)
    {
        _lastDispatchedAt = now;
        _nextEligibleAt = now + Math.Max(30, config.ProactiveCooldownSeconds);
        // A failed opening may try once more after normal cooldown. Do not
        // consume the player's opening context or keep sending it all day.
        if (kind == "unfinished_topic" && ++_openingAttempts >= 2)
            _kindCooldownUntil[kind] = float.PositiveInfinity;
        if (string.Equals(kind, "late_night", StringComparison.Ordinal))
            _consumedLateNightBucket = ComputeLateNightBucket(localNow);
    }

    internal void ObserveQuiet(float now, string kind, BridgeConfig config)
    {
        if (kind == "shared_turn") return;
        _nextEligibleAt = now + Math.Max(15, config.ProactiveQuietRecheckSeconds);
        if (!string.IsNullOrEmpty(kind))
            _kindCooldownUntil[kind] = now + Math.Max(30, config.ProactiveCooldownSeconds);
    }

    internal void ObserveQuietNote(float now, string kind, BridgeConfig config)
    {
        if (kind == "shared_turn") return;
        float cd = Math.Max(30, config.ProactiveCooldownSeconds);
        _nextEligibleAt = now + cd;
        if (!string.IsNullOrEmpty(kind))
            _kindCooldownUntil[kind] = now + cd;
    }

    internal float ObserveSpokenDelivered(float now, string kind, BridgeConfig config)
    {
        if (kind == "shared_turn") return RemainingSeconds(now);
        _consecutiveUnansweredSpeeches++;
        int cappedExponent = Math.Min(_consecutiveUnansweredSpeeches, Math.Max(1, config.ProactiveMaxUnansweredBeforeQuietMode));
        double mult = Math.Pow(Math.Max(1.0, config.ProactiveUnansweredBackoffMultiplier), cappedExponent);
        float backoffSeconds = (float)Math.Min(7200.0, Math.Max(30, config.ProactiveCooldownSeconds) * mult);
        _nextEligibleAt = now + backoffSeconds;
        if (!string.IsNullOrEmpty(kind))
            _kindCooldownUntil[kind] = now + backoffSeconds;
        return backoffSeconds;
    }

    internal void ObservePlayerReply(float now, BridgeConfig config)
    {
        bool hadPenalty = _consecutiveUnansweredSpeeches > 0;
        _consecutiveUnansweredSpeeches = 0;
        if (hadPenalty && _lastDispatchedAt > float.NegativeInfinity)
            _nextEligibleAt = Math.Min(_nextEligibleAt, _lastDispatchedAt + Math.Max(30, config.ProactiveCooldownSeconds));
    }
}

internal sealed partial class DialogueRequest
{
    internal bool HasNewDraftText { get; set; }

    // A new source can justify another visit even if the reminder stays the same.
    // Ignore automatic context matches and new edition IDs for identical text.
    internal bool HasNewWorkForTimer(SessionState.PrivateLine previous, SessionState.PrivateLine next)
    {
        if (LeftCraftToReturnTo || HasPlacedPage || HasNewDraftText) return true;
        var known = previous.Dependencies ?? Array.Empty<PrivateLineDependency>();
        return (next.Dependencies ?? Array.Empty<PrivateLineDependency>()).Any(d =>
            d.Fingerprint.Length == 64 && (d == next.ChosenDraft || PrivateLineToolDependencies.Contains(d))
            && !known.Any(old => old.Kind == d.Kind && old.Fingerprint == d.Fingerprint));
    }
}

internal sealed partial class BridgeController
{
    private readonly ProactivePacingState _proactivePacing = new();
    private string _pendingProactiveKind = "";
    private string _activeProactiveKind = "";
    internal Func<float>? ParticipationClockForTests { get; set; }
    internal Func<DateTime>? LocalClockForTests { get; set; }

    [HideFromIl2Cpp]
    internal ProactivePacingState ProactivePacing => _proactivePacing;

    [HideFromIl2Cpp]
    private float RuntimeClock() => ParticipationClockForTests?.Invoke() ?? SafeUnscaledTime();

    [HideFromIl2Cpp]
    private DateTime LocalNow() => LocalClockForTests?.Invoke() ?? DateTime.Now;

    private void AcknowledgeProactivePlayerReply(float now)
    {
        _proactivePacing.ObservePlayerReply(now, _config);
        _selfOpportunityUsed = false;
        _nextSelfCheckAt = 0;
        _timerOnlyDelaySeconds = 0;
        _playerSubmittedThisSession = true;
        var slot = _sessionState.CurrentLineSlot;
        if (slot.Value is { WaitForPlayer: true } held)
        {
            var ready = held with { WaitForPlayer = false };
            if (_sessionState.ReplaceLine(slot, ready) && _config.PersistedSelfDraftEnabled)
                PersistedSelfDraftStore.Save(DataPaths.Root(), ready);
        }
    }

    // Ordinary participation keeps the original timer, context and read-only B1
    // consumer. This opportunity exists independently of rooms or other UI.
    [HideFromIl2Cpp]
    internal DialogueRequest? BeginOrdinaryParticipation(BridgeConfig cfg, string text)
    {
        if (!cfg.EmbodiedVerbsEnabled || !cfg.EmbodiedIdleLifeEnabled)
            return null;
        var owner = new DialogueRequest(cfg, "", capture: null, userText: text, modeOverride: null,
            purpose: "ordinary_participation", reviewAuthorized: false, sensoryHint: null)
        {
            IsAutonomousImpulse = true, IsOrdinaryParticipation = true, ReviewStore = _memory,
            PersonalTime = true, IsUnpromptedQuiet = true,
            QuietExpressionTime = _activeProactiveKind is "quiet_presence" or "mid_session_linger",
            ReviewDataRoot = DataPaths.Root(), ReviewConfigRoot = cfg.DataDirectory,
            ReviewSessionIdentity = _memory.ReviewSessionIdentity,
            // The scheduler's internal prompt is not a player query or a grant to mention anything.
            ReviewCurrentText = "",
            QuietStageBusy = RuntimeClock() - _lastStageInteractionAt < 120f
        };
        return BindParticipationTools(owner);
    }

    private bool _persistedSelfDraftLoadedThisSession;
    private bool _playerSubmittedThisSession;

    private SessionState.LineSlot RestorePrivateLine(BridgeConfig config, string roomRoot)
    {
        var slot = _sessionState.CurrentLineSlot;
        if (slot.Value != null || !config.PersistedSelfDraftEnabled || _persistedSelfDraftLoadedThisSession)
            return slot;
        _persistedSelfDraftLoadedThisSession = true;
        var restored = PersistedSelfDraftStore.LoadValidated(DataPaths.Root(), _memory, roomRoot);
        if (restored is { When: "quiet" } && _memory.AlreadyDeferred(restored.OriginRequest))
            return slot; // book committed just before a shutdown or failed slot cleanup
        if (restored != null)
        {
            bool resume = restored.WaitForPlayer && _playerSubmittedThisSession;
            if (resume) restored = restored with { WaitForPlayer = false };
            if (_sessionState.ReplaceLine(slot, restored) && resume)
                PersistedSelfDraftStore.Save(DataPaths.Root(), restored);
        }
        return _sessionState.CurrentLineSlot;
    }

    private SessionState.LineSlot? _lastDispatchedLine;

    // Called only after a real dispatch. Keep the in-flight slot identity so
    // cancellation cannot commit a new line and normal settlement can consume it.
    private void MarkSelfOpportunityDispatched()
    {
        _midSessionLingerFiredSincePlayerActivity = true;
        _selfOpportunityUsed = true;
        if (_activeDialogue?.LineAtStart is not { Value: { When: "quiet" } line } delivered
            || !ReferenceEquals(delivered, _sessionState.CurrentLineSlot)) return;
        _lastDispatchedLine = delivered;
        if (_config.PersistedSelfDraftEnabled)
            PersistedSelfDraftStore.Save(DataPaths.Root(), line with { WaitForPlayer = true });
    }

    // Restore eligibility, never replay a payload. A later idle opportunity
    // needs a fresh owner, source checks and current circumstances. No retry
    // after the first tool decision, partial output or cancellation.
    private bool ReturnUnseenLine(ApiResult result)
    {
        var response = result.Response;
        if (result.DialogueRequest is not { IsAutonomousImpulse: true, IsCancelled: false, HttpAttempts: 1,
                LineAtStart: { Value: { When: "quiet", RetryAfterUtc: null } line } slot } owner
            || result.RequestId != owner.Id || owner.ReviewStore != _memory || owner.ReviewDataRoot != DataPaths.Root()
            || !ReferenceEquals(slot, _lastDispatchedLine) || !ReferenceEquals(slot, _sessionState.CurrentLineSlot)
            || result.SuccessfulModelRequests != 0 || result.PreviousTransportAttempts.Count != 0
            || result.Text.Length > 0 || result.NoteSupplement.Count != 0 || response.ContentChars != 0
            || response.TextDeltaChars != 0 || response.StreamEvents != 0 || response.FinishReason != "missing"
            || !(response.Outcome is "timeout" or "transport_error" && !response.BodyComplete
                || response.Outcome == "http_error" && response.HttpStatus is 408 or 429 or >= 500 and <= 599))
            return false;
        var retry = line with { RetryAfterUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, _config.ProactiveCooldownSeconds)) };
        if (!_sessionState.ReplaceLine(slot, retry)) return false;
        if (_config.PersistedSelfDraftEnabled) PersistedSelfDraftStore.Save(DataPaths.Root(), retry);
        return true;
    }

    internal bool CanCheckIdleDraft
    {
        get
        {
            if (!_config.EmbodiedVerbsEnabled || !_config.EmbodiedIdleLifeEnabled || !_config.ProactiveEnabled) return false;
            var slot = _sessionState.CurrentLineSlot;
            if (slot.Value == null)
                return !_selfOpportunityUsed && !_persistedSelfDraftLoadedThisSession && _config.PersistedSelfDraftEnabled;
            // An unrelated opportunity may have run while this draft wasn't
            // due. Only the slot actually supplied can have been spent.
            return slot.Value is { When: "quiet", WaitForPlayer: false }
                && (!_selfOpportunityUsed || !ReferenceEquals(slot, _lastDispatchedLine));
        }
    }
    private bool _selfOpportunityUsed;
    private float _nextSelfCheckAt;
    private float _timerOnlyDelaySeconds;

    // A fresh invitation is still one-shot. Only a new line with a chosen
    // time can request a further occasion without a player message.
    private const double SelfDraftPriority = 0.62;

    // Selected last, once per process session. Use time actually spent here
    // as well as the native idle clock (it may predate this process).
    internal InitiativeCandidate? ClaimQuietPresence(float now, double quietSeconds, double idleSeconds,
        bool occupied, DateTimeOffset utc)
    {
        if (_selfOpportunityUsed || !_config.EmbodiedIdleLifeEnabled || !_config.EmbodiedVerbsEnabled || !_config.ProactiveEnabled
            || !_proactivePacing.IsGlobalReady(now) || now < _nextQuietIdleCheckAt
            || now - _systemReadyAt < IdleLifeDirector.MinQuietCoexistenceSeconds) return null;
        _nextQuietIdleCheckAt = now + 60f;
        if (occupied || _sessionState.CurrentLineSlot.Value is { When: "quiet" }) return null;
        if (!_idleLifeDirector.TryClaimPresence(_config, idleSeconds, quietSeconds,
            false, false, false, _sessionState.PocketDiscovery, utc)) return null;
        _nextQuietIdleCheckAt = float.PositiveInfinity;
        return new InitiativeCandidate("quiet_presence",
            "有一段较长的空闲。没有新的玩家发言，也没有指定要接着做的事。", 0);
    }

    internal InitiativeCandidate? QuietDraftOpportunity(float now, double quietSeconds, double idleSeconds,
        bool highFocus, DateTimeOffset utc)
    {
        int wait = Math.Max(30, _config.ProactiveQuietRecheckSeconds);
        if (!CanCheckIdleDraft || now < _nextSelfCheckAt || highFocus || double.IsNaN(idleSeconds) || idleSeconds < 0
            || idleSeconds >= IdleLifeDirector.MaxHumanIdleSecondsForPresence || double.IsNaN(quietSeconds)
            || double.IsInfinity(quietSeconds) || quietSeconds < wait || now - _systemReadyAt < wait
            || !_proactivePacing.IsGlobalReady(now)) return null;
        using var scope = _memory.BeginMentionRequest("", false);
        string roomRoot = _roomSandbox?.RootPath ?? Path.Combine(DataPaths.Root(), "LilithRoom");
        var slot = RestorePrivateLine(_config, roomRoot);
        if (slot.Value is not { When: "quiet", WaitForPlayer: false } line
            || !CanSupplyIdea(_config, line) || (utc - line.WrittenAt).TotalSeconds < wait
            || line.NotBeforeUtc > utc || line.RetryAfterUtc > utc
            || (_config.EmbodiedRoomEnabled && _craftWorker?.AwaitingFor(line.OriginRequest) == true)) return null;
        _nextSelfCheckAt = now + 30;
        var guard = PrivateLineSourceGuard.Evaluate(line, _memory, roomRoot);
        if (guard.Validity == PrivateLineValidity.PermanentlyInvalidated
            && _sessionState.ReplaceLine(slot, null) && _config.PersistedSelfDraftEnabled)
            PersistedSelfDraftStore.Save(DataPaths.Root(), null);
        if (guard.Validity != PrivateLineValidity.Valid) return null;
        if (line.ProposedAct.Length > 0 || line.ReflectionBasis != null && line.OriginRequest.Length == 0)
            return new InitiativeCandidate("reflection_idea", "有一段空闲。你在回看时给自己留过一行。", SelfDraftPriority);
        return new InitiativeCandidate("own_draft", line.NotBeforeUtc != null
            ? "到了你给自己留的再看时间。"
            : "这段空闲里有你自己留下的旧稿。", SelfDraftPriority);
    }

    [HideFromIl2Cpp]
    internal string PrivateLineForTurn(DialogueRequest owner)
    {
        if (owner.IsCancelled || !owner.SupportsPrivateLine || owner.SharedTurn != null) return "";
        // An internal opportunity cannot consume a draft reserved for the player.
        owner.LineAtStart = null;
        string extra = owner.IsAutonomousImpulse && owner.UnifiedRoomHandler != null
            ? "\n私下的动作不需要配台词。" : "";
        string roomRoot = _roomSandbox?.RootPath ?? Path.Combine(DataPaths.Root(), "LilithRoom");
        using var mentionScope = _memory.BeginMentionRequest(owner.ReviewCurrentText, !owner.IsAutonomousImpulse);
        var slot = RestorePrivateLine(owner.RequestConfig, roomRoot);
        var line = slot.Value;
        // A held draft for a different time must not monopolize her attention.
        // If that draft is due, it takes precedence over associative material.
        bool reserved = line != null && (line.WaitForPlayer || line.When != (owner.IsAutonomousImpulse ? "quiet" : "next_exchange")
            || line.NotBeforeUtc > new DateTimeOffset(LocalNow()));
        if (line == null || reserved) extra += PrepareFuture(owner, roomRoot);
        if (line != null)
        {
            var guard = PrivateLineSourceGuard.Evaluate(line, _memory, roomRoot);
            if (guard.Validity == PrivateLineValidity.PermanentlyInvalidated)
            {
                if (!_sessionState.ReplaceLine(slot, null)) return extra;
                if (owner.RequestConfig.PersistedSelfDraftEnabled)
                    PersistedSelfDraftStore.Save(DataPaths.Root(), null);
                owner.LineAtStart = _sessionState.CurrentLineSlot;
                return extra;
            }
            // Only this job's own note can follow it back. A selected time,
            // player-reserved line, or unrelated later draft keeps its turn.
            bool returning = owner.ReturningToCraft && !string.IsNullOrEmpty(line.OriginRequest)
                && owner.ConsumedCraftReveal is { ReturnWhenReady: true } supplied
                && supplied.ReturnRequest == line.OriginRequest && line.OriginSession == _memory.ReviewSessionIdentity;
            // A different occasion or temporary mention pause neither reads nor destroys the pending draft.
            if (line.WaitForPlayer || line.RetryAfterUtc > new DateTimeOffset(LocalNow()) || line.When != (owner.IsAutonomousImpulse ? "quiet" : "next_exchange")
                || (line.NotBeforeUtc is { } due && ((!returning && _activeProactiveKind != "own_draft") || due > new DateTimeOffset(LocalNow())))
                || (owner.IsAutonomousImpulse && !returning && (_activeProactiveKind is not ("own_draft" or "reflection_idea")
                    || (_config.EmbodiedRoomEnabled && _craftWorker?.AwaitingFor(line.OriginRequest) == true)))
                || guard.Validity == PrivateLineValidity.TemporarilyWithheld) return extra;
            if (!CanSupplyIdea(owner.RequestConfig, line)) return extra;
            // Never consume a choice in an interval where its page cannot be opened.
            if (line.ChosenDraft != null && (!owner.PersonalTime || !owner.ScopedParticipationRead
                || owner.EncounterWorkspace == null)) return extra;
            var store = _memory;
            owner.PrivateLinePermission = () =>
            {
                using var scope = store.BeginMentionRequest(owner.ReviewCurrentText, !owner.IsAutonomousImpulse);
                return CanSupplyIdea(owner.RequestConfig, line)
                    && PrivateLineSourceGuard.Evaluate(line, store, roomRoot).Validity == PrivateLineValidity.Valid;
            };
            string label = line.ProposedAct switch
            {
                "forage" => "曾在回看时想查的事，尚未执行",
                "craft" => "曾在回看时想做的东西，尚未执行",
                _ => "你先前留给自己的一行，未公开的旧稿，可放下"
            };
            extra += "\n[" + label + "] " + ReviewContext.Serialize(new { at = line.WrittenAt.ToLocalTime(), text = line.Text });
            if (line.NotBeforeUtc is { } earliest)
                extra += "\n当时给自己留的最早再看时间 " + earliest.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + "，并无截止时间。";
        }
        owner.LineAtStart = slot;
        if (line != null && _activeProactiveKind == "own_draft" && owner.IsAutonomousImpulse)
            owner.FutureAvailable = FutureEnabled(owner);
        if (owner.KeptEdition != null)
            extra += "\n这行旁边夹着你当时挑的一版存稿。想翻开可用 encounter_text 的 read_kept。";
        if (owner.CanReadDraftConversation && owner.Future == null)
        {
            // A time boundary, not a conclusion about whether the idea still fits.
            // Only signal a change this request could actually open. No bodies here.
            if (owner.IsAutonomousImpulse && line != null
                && _memory.ReadDraftConversation(owner.ReviewCurrentText, owner.RequestConfig, true,
                    _memory.CaptureDraftRead(owner, line))?.Units.Any(u =>
                        u.Role == "user" && u.Timestamp > line.WrittenAt) == true)
                extra += "\n这行写下后，对方又说过话。";
            extra += owner.RequestConfig.ReviewContextSlimSchema
                ? "\n若想知道留稿时说过什么、后来又发生了什么，review_context 有 draft_context。"
                : "\n留稿前后的交谈可按需用 review_context 的 mode=read、source_refs=[\"draft_context\"] 查看。";
        }
        return extra;
    }

    [HideFromIl2Cpp]
    internal void SettlePrivateLine(ApiResult result)
    {
        if (result.IsAfterbeat || result.IsLocalFallback || result.Error.Length > 0 ||
            result.DialogueRequest is not { IsCancelled: false } owner) return;
        _memory.FinishAnswerQuestion(owner, result, _config);
        if (SettleFuture(owner, result) || owner.StagedLine?.When == DialogueRequest.AfterReply
            || owner.LineAtStart is not { } slot) return;
        var next = owner.StagedLine;
        // A failed attempt to replace a line is not a choice to let it go.
        // Leave its identity and any spent quiet opportunity untouched.
        if (next == null && owner.ReplacementDeclined) return;
        if (next != null)
            next = next with { OriginSession = _memory.ReviewSessionIdentity, OriginRequest = result.RequestId,
                ReflectionBasis = owner.DraftAtHand?.ReflectionBasis };
        if (next is { When: "quiet", NotBeforeUtc: null } && owner.IsAutonomousImpulse && _selfOpportunityUsed && !owner.LeftCraftToReturnTo)
            next = next with { WaitForPlayer = true };
        if (next != null)
        {
            string? roomRoot = _roomSandbox?.RootPath ?? Path.Combine(DataPaths.Root(), "LilithRoom");
            var check = PrivateLineSourceGuard.Evaluate(next, _memory, roomRoot);
            if (check.Validity == PrivateLineValidity.PermanentlyInvalidated)
                next = null;
        }
        if (slot.Value == null && next == null) return;
        float delay = 0;
        if (next is { When: "quiet", NotBeforeUtc: not null } && owner.IsAutonomousImpulse
            && ReferenceEquals(slot, _lastDispatchedLine)
            && slot.Value is { When: "quiet", NotBeforeUtc: not null } previous
            && !owner.HasNewWorkForTimer(previous, next))
        {
            // Preserve an unchanged appointment until the next player message.
            // A changed reminder can still continue in solitude, less often.
            if (next.Text == previous.Text)
                next = next with { WaitForPlayer = true };
            else
                delay = Math.Clamp(_timerOnlyDelaySeconds * 2, 1800f, 14400f);
        }
        if (!_sessionState.ReplaceLine(slot, next)) return;
        _timerOnlyDelaySeconds = delay;
        if (delay > 0) _nextSelfCheckAt = RuntimeClock() + delay;
        string persistence = !owner.RequestConfig.PersistedSelfDraftEnabled ? "off"
            : PersistedSelfDraftStore.Save(DataPaths.Root(), next) ? "ok" : "failed";
        NativeEventLog.Trace("continuity.self_line", "mod", "lilith", next == null ? "released" : "held",
            $"persist={persistence};read={slot.Value != null};from={(owner.IsAutonomousImpulse ? "quiet" : "dialogue")};to={next?.When ?? "none"};chars={next?.Text.Length ?? 0};wait_player={next?.WaitForPlayer == true};timer_backoff_s={delay:0}");
    }

    private bool SubmitProactive(string reason, string kind, PocketDiscovery? suppliedDiscovery)
    {
        if (_requestPending || _storyRecallInProgress)
        {
            NativeEventLog.Trace("meta.proactive.pending_blocked", "mod", "system",
                "proactive request skipped because another request is pending", "kind=" + kind);
            return false;
        }
        try
        {
            if (reason.StartsWith("玩家现在正在使用：", StringComparison.Ordinal))
            {
                string category = _sessionState.ForegroundApp?.Category ?? "unknown";
                AppAwareRemarkGate.MarkRemarked(SystemSensor.LocalTime, category);
            }
        }
        catch
        {
            // Native cooldown tracking is optional.
        }
        _proactiveRequest = true;
        _activeProactiveKind = kind;
        _currentUserText = ParticipationPrompt.UserText;
        // A proposed topic is not an event she has already participated in.
        // Actual speech records its own AssistantReply; quiet consumes the
        // session-local candidate only after a successful explicit decision.
        NativeEventLog.Trace("meta.vision.deferred", "mod", "system",
            "trial permits model-requested capture only in player dialogue");
        string proactiveExtra = _config.EmbodiedVerbsEnabled && _config.EmbodiedIdleLifeEnabled
            ? ParticipationPrompt.OwnTimeContext(reason, _proactivePacing.ConsecutiveUnansweredSpeeches)
            : ParticipationPrompt.BuildContextWithPacing(reason, _proactivePacing.ConsecutiveUnansweredSpeeches);
        if (_config.SensoryEnabled && _sensoryClient.Latest is { Available: true } sensorySnap && sensorySnap.TailText.Length > 0)
        {
            proactiveExtra += System.Environment.NewLine + sensorySnap.TailText;
            if (sensorySnap.MaxBufferSeq > 0)
                _sensoryClient.AcknowledgeConsumed(_config, sensorySnap.MaxBufferSeq);
        }
        SubmitRequest(
            _currentUserText,
            extraContext: proactiveExtra, userEventId: "", suppliedDiscovery: suppliedDiscovery);
        return true;
    }

    // Runs before the empty-result fallback and all action / note / memory effects.
    // An accepted explicit empty text (or silent <note> only) is a choice only on the proactive path.
    [HideFromIl2Cpp]
    internal bool TrySettleProactiveSilence(ApiResult result)
    {
        bool inGame = result.DialogueRequest is { SharedTurn.PlayTurn:true, AnsweredInGame:true }
            && result.Response.Outcome == "accepted_tool_call";
        bool quietOrPaperOnly = inGame || result.ExplicitEmptyText || result.NoteSupplement.Count > 0
            || result.StandaloneEmotion.Length > 0;
        bool allowedRequestOwner = result.DialogueRequest == null || result.DialogueRequest.IsAutonomousImpulse;
        if (!_proactiveRequest || !allowedRequestOwner
            || !quietOrPaperOnly || !string.IsNullOrWhiteSpace(result.Text)
            || result.Error.Length != 0 || !inGame && result.Response.Outcome != "accepted")
            return false;

        float now = RuntimeClock();
        string kind = result.ProactiveCandidateKind.Length > 0 ? result.ProactiveCandidateKind : _activeProactiveKind;
        bool savedNote = false;
        int requested = result.NoteSupplement.Count, queued = 0;
        if (requested > 0 && _config.NoteSupplementEnabled)
        {
            result.TryUseSelection(() =>
            {
                int before = _pendingPaperTexts.Count;
                savedNote = TryDeliverReplyPaper(result);
                queued = Math.Max(0, _pendingPaperTexts.Count - before);
                return true;
            });
        }

        // Opening a choice is an explicit tool action. Its hint is not
        // a fallback voice line. Settle other quiet work even if UI declined.
        bool choices = result.DialogueRequest?.StagedChoicePlan != null
            && TryPresentStagedChoices(result, waitForLineDone: TemporaryOutputBlocksFinal);
        if (savedNote || queued > 0 || choices)
            _proactivePacing.ObserveQuietNote(now, kind, _config);
        else
            _proactivePacing.ObserveQuiet(now, kind, _config);

        _memory.RecordB1ProactiveSupply(result.ProactiveProposalVersions);
        SettlePrivateLine(result);
        CommitDeliveredRoomChanges(result);

        // Queuing reserves time, never evidence of delivery or of being read.
        string outcome = (inGame ? "in_game" : choices ? "choices" : "quiet") + (savedNote ? "_note"
            : queued > 0 ? "_note_queued" : requested > 0 ? "_note_skipped" : "");
        FinishNativeLinkage(result, outcome);
        _requestPending = false;
        _proactiveRequest = false;
        _activeProactiveKind = "";
        _currentUserText = "";
        _sessionState.PendingIntent = "";
        _sessionState.MarkOpeningHandled();
        result.DeliveryOutcome = outcome;
        if (result.DialogueRequest is { } finished) finished.SettledWithoutReply = true;
        // "saved" belongs to the note counter. A silent turn can separately
        // have read or saved an edition, or created a local room file.
        var lookup = result.DialogueRequest?.Lookup ?? LookupReceipt.Unknown;
        NativeEventLog.Trace("meta.proactive." + outcome, "mod", "system",
            "proactive turn ended without final speech",
            "request_id=" + result.RequestId + ";attempt_id=" + result.Response.AttemptId + ";kind=" + kind
            + ";notes=" + requested + ";saved=" + (savedNote ? 1 : 0) + ";queued=" + queued
            + ";draft_read=" + ((lookup & LookupReceipt.DraftRead) != 0 ? 1 : 0)
            + ";draft_saved=" + ((lookup & LookupReceipt.DraftSaved) != 0 ? 1 : 0)
            + ";page_stored=" + (result.DialogueRequest?.HasPlacedPage == true ? 1 : 0));
        return true;
    }
}
