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
    // The occasion can be spent even if the page itself never enters the request.
    // Never expose this slot as DraftAtHand or as authority to replace its contents.
    internal SessionState.LineSlot? UnreadQuietSlot { get; set; }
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
        _playerSubmittedThisSession = true;
        if (_sessionState.ResumeLines() && _config.PersistedSelfDraftEnabled)
            _memory.SaveSelfLines(_sessionState);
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

    private void RestorePrivateLines(BridgeConfig config, string roomRoot)
    {
        if (_persistedSelfDraftLoadedThisSession) return;
        _persistedSelfDraftLoadedThisSession = config.PersistedSelfDraftEnabled;
        _memory.OpenSelfLines(_sessionState, config.PersistedSelfDraftEnabled, roomRoot);
        if (config.PersistedSelfDraftEnabled && _playerSubmittedThisSession && _sessionState.ResumeLines())
            _memory.SaveSelfLines(_sessionState);
    }

    // Pick only among entries which fit this invitation. A temporary
    // boundary is local to one entry. No preview, count or list in context.
    private (SessionState.LineSlot? Slot, bool Open) FindPrivateLine(BridgeConfig config, string roomRoot, string when,
        DateTimeOffset now, Func<SessionState.PrivateLine, bool> fits, bool preflight = false)
    {
        var choices = _sessionState.PrivateLines.Where(slot => slot.Available && slot.Value is { } line
            && line.When == when && line.Due(now)
            && CanSupplyIdea(config, line) && fits(line));
        // A booked occasion that is not due cannot block an ordinary thought.
        // Once due, oldest appointment first. Equal times retain list order.
        if (preflight) choices = choices.OrderBy(x => x.Value!.NotBeforeUtc ?? DateTimeOffset.MaxValue);
        var offered = choices.ToArray();
        if (offered.Length == 0) return default;

        // Reuse one native view for the whole selection. Actual invitations
        // already have that scope when binding the line to the request.
        List<SessionState.LineSlot>? withheld = null;
        using (preflight ? _memory.BeginNativeDialogueRequest(ParticipationPrompt.UserText, false, config) : null)
        {
            foreach (var slot in offered)
            {
                var guard = PrivateLineSourceGuard.Evaluate(slot.Value!, _memory, roomRoot);
                if (guard.Validity == PrivateLineValidity.Valid) return (slot, false);
                if (guard.Validity == PrivateLineValidity.PermanentlyInvalidated)
                {
                    if (_sessionState.DropLines(x => ReferenceEquals(x, slot)) && config.PersistedSelfDraftEnabled)
                        _memory.SaveSelfLines(_sessionState);
                }
                else if (preflight && !_selfOpportunityUsed && IsReflectionLine(slot.Value!))
                    (withheld ??= new()).Add(slot);
            }
        }
        // Keep the time only if a reflection passed the ordinary eligibility
        // check and was unavailable solely under the native request policy.
        if (withheld != null)
            foreach (var slot in withheld)
                if (PrivateLineSourceGuard.Evaluate(slot.Value!, _memory, roomRoot).Validity == PrivateLineValidity.Valid)
                    return (slot, true);
        return default;
    }

    private static bool IsReflectionLine(SessionState.PrivateLine line) =>
        line.ProposedAct.Length > 0 || line.ReflectionBasis != null && line.OriginRequest.Length == 0;

    private SessionState.LineSlot? _quietCandidate;

    // A completed job alone does not spend an opening. A job which
    // actually carried a booked line must participate in the same clock.
    private void MarkDispatchedOpportunity(string dispatchedKind)
    {
        if (dispatchedKind is "mid_session_linger" or "own_draft" or "quiet_presence" or "reflection_idea" or "open_time"
            || dispatchedKind == "craft_return" && _activeDialogue is { ReturningToCraft: true, LineAtStart.Value.When: "quiet" })
            MarkSelfOpportunityDispatched();
    }

    // Called only after a real dispatch. Keep the in-flight slot identity so
    // cancellation cannot commit a new line and normal settlement can consume it.
    private void MarkSelfOpportunityDispatched()
    {
        _midSessionLingerFiredSincePlayerActivity = true;
        _selfOpportunityUsed = true;
        if (_activeDialogue?.LineAtStart is not { } delivered
            || !_sessionState.SpendQuietOpening(delivered, _activeDialogue.UnreadQuietSlot, new DateTimeOffset(LocalNow()),
                _activeProactiveKind is "own_draft" or "craft_return" ? Math.Max(30, _config.ProactiveCooldownSeconds) : 0)) return;
        if (_config.PersistedSelfDraftEnabled) _memory.SaveSelfLines(_sessionState);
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
            || !slot.Dispatched || !ReferenceEquals(slot, _sessionState.CurrentLineSlot)
            || result.SuccessfulModelRequests != 0 || result.PreviousTransportAttempts.Count != 0
            || result.Text.Length > 0 || result.NoteSupplement.Count != 0 || response.ContentChars != 0
            || response.TextDeltaChars != 0 || response.StreamEvents != 0 || response.FinishReason != "missing"
            || !(response.Outcome is "timeout" or "transport_error" && !response.BodyComplete
                || response.Outcome == "http_error" && response.HttpStatus is 408 or 429 or >= 500 and <= 599))
            return false;
        var retry = line with { RetryAfterUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, _config.ProactiveCooldownSeconds)) };
        if (!_sessionState.ReplaceLine(slot, retry)) return false;
        if (_config.PersistedSelfDraftEnabled) _memory.SaveSelfLines(_sessionState);
        return true;
    }

    internal bool CanCheckIdleDraft
    {
        get
        {
            if (!_config.EmbodiedVerbsEnabled || !_config.EmbodiedIdleLifeEnabled || !_config.ProactiveEnabled) return false;
            return _sessionState.HasQuietLine
                || !_selfOpportunityUsed && !_persistedSelfDraftLoadedThisSession && _config.PersistedSelfDraftEnabled;
        }
    }
    private bool _selfOpportunityUsed;
    private float _nextSelfCheckAt;
    // Same progression as own_time. Only genuine renewals enter this pace.
    internal static float RenewalDelaySeconds(int renewals) => renewals switch
    {
        <= 1 => 0,
        2 => 1800,
        3 => 3600,
        4 => 7200,
        _ => 14400
    };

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
        if (occupied) return null;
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
        string roomRoot = _roomSandbox?.RootPath ?? Path.Combine(DataPaths.Root(), "LilithRoom");
        using var scope = _memory.BeginMentionRequest("", false);
        RestorePrivateLines(_config, roomRoot);
        _nextSelfCheckAt = now + 30;
        var (selected, open) = FindPrivateLine(_config, roomRoot, "quiet", utc, choice =>
            (utc - choice.WrittenAt).TotalSeconds >= wait
            && (!_config.EmbodiedRoomEnabled || _craftWorker?.AwaitingFor(choice.OriginRequest) != true), preflight: true);
        _quietCandidate = selected;
        if (selected?.Value is not { } line) return null;
        if (IsReflectionLine(line))
            return new InitiativeCandidate(open ? "open_time" : "reflection_idea", "有一段空闲。", SelfDraftPriority);
        return new InitiativeCandidate("own_draft", line.NotBeforeUtc != null
            ? "到了你给自己留的再看时间。"
            : "这段空闲里有你自己留下的旧稿。", SelfDraftPriority);
    }

    [HideFromIl2Cpp]
    internal string PrivateLineForTurn(DialogueRequest owner)
    {
        if (owner.IsCancelled || !owner.SupportsPrivateLine || owner.SharedTurn != null) return "";
        // A refresh must keep the original choice, including an empty slot.
        var previous = owner.LineAtStart;
        string extra = owner.IsAutonomousImpulse && owner.UnifiedRoomHandler != null
            ? "\n私下的动作不需要配台词。" : "";
        string roomRoot = _roomSandbox?.RootPath ?? Path.Combine(DataPaths.Root(), "LilithRoom");
        using var mentionScope = _memory.BeginMentionRequest(owner.ReviewCurrentText, !owner.IsAutonomousImpulse);
        RestorePrivateLines(owner.RequestConfig, roomRoot);
        var now = new DateTimeOffset(LocalNow());
        bool own = owner.IsAutonomousImpulse && _activeProactiveKind is "own_draft" or "reflection_idea";
        bool Matches(SessionState.PrivateLine item)
        {
            if (previous != null) return ReferenceEquals(previous.Value, item);
            if (!owner.IsAutonomousImpulse)
                return !IsReflectionLine(item) || !MemorySemantics.SkipAutomaticRecall(owner.ReviewCurrentText);
            if (owner.ReturningToCraft)
                return !string.IsNullOrEmpty(item.OriginRequest)
                    && owner.ConsumedCraftReveal is { ReturnWhenReady: true } supplied
                    && supplied.ReturnRequest == item.OriginRequest && item.OriginSession == _memory.ReviewSessionIdentity;
            return own && ReferenceEquals(_quietCandidate?.Value, item)
                && (!_config.EmbodiedRoomEnabled || _craftWorker?.AwaitingFor(item.OriginRequest) != true);
        }
        var (selected, _) = FindPrivateLine(owner.RequestConfig, roomRoot,
            owner.IsAutonomousImpulse ? "quiet" : "next_exchange", now, item => Matches(item)
                && (item.ChosenDraft == null || owner.PersonalTime && owner.ScopedParticipationRead
                    && owner.EncounterWorkspace != null));
        if (owner.IsAutonomousImpulse && _activeProactiveKind is "open_time" or "reflection_idea" or "own_draft")
        {
            // A permission change between preflight and binding can also leave
            // the time free. Keep the opaque identity off the readable slot.
            if (previous == null && selected == null && _quietCandidate?.Value is { } due && IsReflectionLine(due))
                owner.UnreadQuietSlot = _quietCandidate;
            _quietCandidate = null;
        }
        if (previous != null && (!ReferenceEquals(previous, _sessionState.CurrentLineSlot)
            || previous.Value != null && !ReferenceEquals(previous, selected)))
            throw new SemanticMaterialException("self_line_changed");
        var slot = previous ?? _sessionState.BindLine(selected);
        var line = slot.Value;
        if (line == null) extra += PrepareFuture(owner, roomRoot) + _memory.FutureFailureContext(owner);
        if (line != null)
        {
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
            if (line.When == "next_exchange")
                extra += "\n这是 next_exchange 的一次提示。本轮正常结束未续留就收起，之后不能按页翻这行。";
            if (line.NotBeforeUtc is { } earliest)
            {
                extra += "\n当时给自己留的最早再看时间 " + earliest.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + "，并无截止时间。";
                var until = line.OpeningAfterUtc;
                if (line.Pace is { } pace && (until == null || pace.EarliestUtc > until))
                    until = pace.EarliestUtc;
                if (until is { } end && end > earliest)
                    extra += "\n程序为连续独处留出的间隔到 " + end.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + " 才结束。";
            }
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
        // Quiet settlement can occur later than dispatch. Keep the same
        // short floor for nearby appointments on either side of a restart.
        if (owner.IsAutonomousImpulse && owner.LineAtStart is { Dispatched: true } sent
            && (_activeProactiveKind == "own_draft" || owner.ReturningToCraft)
            && _sessionState.KeepOpeningFloor(sent, new DateTimeOffset(LocalNow()).AddSeconds(Math.Max(30, _config.ProactiveCooldownSeconds)))
            && owner.RequestConfig.PersistedSelfDraftEnabled)
            _memory.SaveSelfLines(_sessionState);
        if (owner.StagedLine?.When == DialogueRequest.SetAside)
        {
            if (owner.LineAtStart is { Value: { } original } held && owner.PrivateLinePermission?.Invoke() == true
                && _sessionState.ReplaceLine(held, original with { WaitForPlayer = true })
                && owner.RequestConfig.PersistedSelfDraftEnabled)
                _memory.SaveSelfLines(_sessionState);
            return;
        }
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
            && slot.Dispatched && slot.Value is { When: "quiet", NotBeforeUtc: not null })
        {
            // Concurrent self-renewals share a progression. Charge only the
            // new appointment, never move the time of an unrelated first visit.
            var now = new DateTimeOffset(LocalNow()).ToUniversalTime();
            var pace = _sessionState.ReserveRenewal(now, _config.ProactiveCooldownSeconds);
            delay = (float)(pace.EarliestUtc - now).TotalSeconds;
            var floor = now.AddSeconds(Math.Max(30, _config.ProactiveCooldownSeconds));
            next = next with { Pace = pace, OpeningAfterUtc = next.NotBeforeUtc < floor ? floor : null };
        }
        if (!_sessionState.ReplaceLine(slot, next)) return;
        string persistence = !owner.RequestConfig.PersistedSelfDraftEnabled ? "off"
            : _memory.SaveSelfLines(_sessionState) ? "ok" : "failed";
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
        string? category = reason.StartsWith("玩家现在正在使用：", StringComparison.Ordinal)
            ? _sessionState.ForegroundApp?.Category ?? "unknown" : null;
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
        int sensorySeq = 0;
        if (_config.SensoryEnabled && _sensoryClient.Latest is { Available: true } sensorySnap && sensorySnap.TailText.Length > 0)
        {
            proactiveExtra += System.Environment.NewLine + sensorySnap.TailText;
            sensorySeq = sensorySnap.MaxBufferSeq;
        }
        SubmitRequest(
            _currentUserText,
            extraContext: proactiveExtra, userEventId: "", suppliedDiscovery: suppliedDiscovery);
        if (category != null) WhenParticipationPrepared(() =>
        {
            try { AppAwareRemarkGate.MarkRemarked(SystemSensor.LocalTime, category); }
            catch { } // Native cooldown tracking is optional.
        });
        if (sensorySeq > 0)
            WhenParticipationPrepared(() => _sensoryClient.AcknowledgeConsumed(_config, sensorySeq));
        return true;
    }

    // Runs before the empty-result fallback and all action / note / memory effects.
    // An accepted explicit empty text (or silent <note> only) is a choice only on the proactive path.
    [HideFromIl2Cpp]
    internal bool TrySettleProactiveSilence(ApiResult result)
    {
        bool inGame = result.DialogueRequest is { SharedTurn.PlayTurn:true, AnsweredInGame:true }
            && result.Response.Outcome == "accepted_tool_call";
        bool quietOrPaperOnly = inGame || result.QuietDecision?.Reserved == true || result.ExplicitEmptyText || result.NoteSupplement.Count > 0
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
        string note = savedNote ? "_note" : queued > 0 ? "_note_queued" : requested > 0 ? "_note_skipped" : "";
        string outcome = (inGame ? "in_game" : choices ? "choices" : result.QuietDecision?.Outcome ?? "quiet") + note;
        if (!inGame && choices && _choiceDirector.WatchPendingDisplay(
            shown => result.DeliveryOutcome = (shown ? "choices" : "quiet") + note))
            outcome = "choices_queued" + note;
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
