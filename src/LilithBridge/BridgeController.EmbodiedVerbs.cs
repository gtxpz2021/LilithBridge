using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;

namespace LilithBridge;

internal sealed partial class BridgeController
{
    private readonly LilithChoiceDirector _choiceDirector = new();
    private readonly LilithChoiceGateState _choiceGate = new();
    private readonly AmbushScheduler _ambushScheduler = new();
    private string _pendingChoiceStageFeedback = "";
    private string _lastDismissedChoiceNote = "";
    private bool _midSessionLingerFiredSincePlayerActivity;
    private float _nextAmbushPollAt;
    private float _nextPlacementSampleAt;
    private float _lastIconNudgeSucceededAt = float.NegativeInfinity;

    [HideFromIl2Cpp]
    internal LilithChoiceDirector ChoiceDirector => _choiceDirector;

    [HideFromIl2Cpp]
    internal LilithChoiceGateState ChoiceGate => _choiceGate;

    [HideFromIl2Cpp]
    internal AmbushScheduler AmbushScheduler => _ambushScheduler;

    [HideFromIl2Cpp]
    internal bool IsAiChoiceActive => _choiceDirector.IsAiChoiceActive;

    [HideFromIl2Cpp]
    internal void AttachEmbodiedVerbs(DialogueRequest owner, bool allowAmbush)
    {
        if (!_config.EmbodiedVerbsEnabled)
            return;

        owner.PresentChoicesHandler = plan => HandlePresentChoicesToolCall(owner, plan);
        if (allowAmbush && !owner.IsAutonomousImpulse)
            owner.ScheduleAmbushHandler = (delay, note, fromImpulse) => HandleScheduleAmbushToolCall(delay, note, fromImpulse);
        owner.WebForageHandler = (args, ct) => _client.ExecuteWebForageAsync(owner.RequestConfig, args, ct);
        owner.StageActHandler = (args, ct) => ExecuteStageActOnMainThreadAsync(owner, args, ct);
    }

    [HideFromIl2Cpp]
    private string HandlePresentChoicesToolCall(DialogueRequest owner, LilithChoicePlan plan)
    {
        float now = SafeUnscaledTime();
        if (!_choiceGate.CanPresent(now))
        {
            return ReviewContext.Serialize(new
            {
                status = "cooldown",
                reason = "choice_token_cooldown",
                turns_remaining = _choiceGate.RemainingTurns,
                cooldown_seconds_remaining = (int)Math.Ceiling(_choiceGate.RemainingCooldownSeconds(now)),
                meaning = "选项框目前处于冷却期，本次不会弹出选项；直接自然说话即可。"
            });
        }

        owner.StagedChoicePlan = plan;
        NativeEventLog.Trace("choices.staged", "mod", "lilith",
            plan.FormatLabelsSummary(),
            $"request_id={owner.Id};count={plan.Choices.Count}");
        return ReviewContext.Serialize(new
        {
            status = "staged",
            choices = plan.FormatLabelsSummary(),
            meaning = "选项已准备就绪，会在你本轮台词落定后丝滑弹出；直接自然说出你的开场白即可（不必在正文里复述选项列表）。"
        });
    }

    [HideFromIl2Cpp]
    private string HandleScheduleAmbushToolCall(int delaySeconds, string noteToSelf, bool isFromAutonomousImpulse)
    {
        float now = SafeUnscaledTime();
        AmbushScheduleResult result = _ambushScheduler.TrySchedule(delaySeconds, noteToSelf, now, isFromAutonomousImpulse);
        if (!result.Scheduled)
        {
            NativeEventLog.Trace("ambush.blocked", "mod", "lilith", result.Reason, noteToSelf);
            return ReviewContext.Serialize(new
            {
                status = result.Status,
                reason = result.Reason,
                meaning = "本次空闲期内不能重复埋伏笔，等玩家下次互动后再说；继续自然回应即可。"
            });
        }
        NativeEventLog.Trace("ambush.scheduled", "mod", "lilith",
            noteToSelf,
            $"delay={result.ClampedDelaySeconds};overwrote={result.OverwrotePrevious}");
        return ReviewContext.Serialize(new
        {
            status = "scheduled",
            delay_seconds = result.ClampedDelaySeconds,
            overwrote_previous = result.OverwrotePrevious,
            meaning = "已悄悄记下这个小伏笔；若期间玩家没开口，到点时会把念头递回给你。玩家一开口则自动焚毁。"
        });
    }

    [HideFromIl2Cpp]
    internal DialogueRequest BeginAutonomousImpulseRequest(BridgeConfig config, string userText)
    {
        if (_b1ReflectionOwner != null) CancelReflectionPreparation("autonomous_impulse");
        bool requestPending = _requestPending;
        if (_activeDialogue != null && !_activeDialogue.IsCancelled) CancelPendingDialogue(preserveReview: true);
        _requestPending = requestPending;
        _activeDialogue?.Dispose();

        var owner = new DialogueRequest(config, "", capture: null, userText: userText,
            modeOverride: null, purpose: "proactive", reviewAuthorized: false, sensoryHint: null)
        {
            IsAutonomousImpulse = true
        };
        owner.ReviewStore = _memory;
        owner.ReviewCurrentText = userText;
        owner.ReviewDataRoot = DataPaths.Root();
        owner.ReviewConfigRoot = config.DataDirectory;
        owner.ReviewSessionIdentity = _memory.ReviewSessionIdentity;
        AttachEmbodiedVerbs(owner, allowAmbush: false);
        _activeDialogue = owner;
        BeginTemporaryWork(owner, config);
        return owner;
    }

    [HideFromIl2Cpp]
    internal void NotifyPlayerActivityForEmbodiedVerbs(string source, bool isFormalSubmission)
    {
        if (_ambushScheduler.BurnForPlayerActivity(resetIdleChainGuard: true))
        {
            NativeEventLog.Trace("ambush.burned", "mod", "player",
                "pending ambush burned on player activity", "source=" + source);
        }
        _midSessionLingerFiredSincePlayerActivity = false;
        if (isFormalSubmission)
        {
            _choiceGate.ObservePlayerTurn(SafeUnscaledTime());
            if (_choiceDirector.IsAiChoiceActive)
                _choiceDirector.DismissSilently(timedOut: false, invokeCallback: false);
        }
    }

    [HideFromIl2Cpp]
    internal string ConsumeEmbodiedStageContext(bool isFormalPlayerSubmission)
    {
        var parts = new List<string>();
        if (isFormalPlayerSubmission && _pendingChoiceStageFeedback.Length > 0)
        {
            parts.Add(_pendingChoiceStageFeedback);
            _pendingChoiceStageFeedback = "";
        }
        if (_lastDismissedChoiceNote.Length > 0)
        {
            parts.Add("[轻量舞台状态] " + _lastDismissedChoiceNote);
            _lastDismissedChoiceNote = "";
        }
        return parts.Count == 0 ? "" : string.Join(Environment.NewLine, parts);
    }

    [HideFromIl2Cpp]
    private async Task<string> ExecuteStageActOnMainThreadAsync(DialogueRequest owner, StageActArgs args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Landmine 6: all Unity/Win32 UI stage actions MUST marshal onto Unity main thread Update().
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = token.Register(() => completion.TrySetCanceled(token));
        _mainThread.Enqueue(() =>
        {
            if (token.IsCancellationRequested || !IsCurrentDialogue(owner))
            {
                completion.TrySetCanceled(token);
                return;
            }
            try
            {
                completion.TrySetResult(ExecuteStageActOnMainThreadCore(args));
            }
            catch (Exception error)
            {
                completion.TrySetResult(ReviewContext.Serialize(new
                {
                    status = "unavailable",
                    move = args.Move,
                    reason = error.GetType().Name
                }));
            }
        });
        return await completion.Task.ConfigureAwait(false);
    }

    [HideFromIl2Cpp]
    private string ExecuteStageActOnMainThreadCore(StageActArgs args)
    {
        SensorySnapshot sensory = _config.SensoryEnabled ? _sensoryClient.Latest : SensorySnapshot.Empty;
        bool isHighFocus = _config.SensoryProactiveGateEnabled && sensory.Available
            && string.Equals(sensory.InterruptCost, "high_focus", StringComparison.Ordinal);
        if (isHighFocus)
        {
            NativeEventLog.Trace("stage_act.suppressed", "mod", "system",
                args.Move, "reason=suppressed_by_player_focus");
            return ReviewContext.Serialize(new
            {
                status = "suppressed_by_player_focus",
                move = args.Move,
                meaning = "玩家当前处于高专注状态，本次物理越界动作已自动避让，没有执行。"
            });
        }

        if (args.Move == "peek_from_edge")
        {
            if (NativeStateInspector.IsSleeping || NativeStateInspector.IsNativeQuietForMod() || HasActiveNativeStoryForProactive())
            {
                return ReviewContext.Serialize(new
                {
                    status = "blocked_by_state",
                    move = args.Move,
                    meaning = "当前处于睡眠或原版剧情态，无法执行边缘探头。"
                });
            }
            CharacterController? cc = CharacterController.instance;
            if (cc == null)
                return ReviewContext.Serialize(new { status = "unavailable", move = args.Move, reason = "character_controller_missing" });

            // Landmine 4: intentional stage_act bypasses the 60s passive post-dialogue suppression.
            bool ok = NativeWindowPeekDirector.TryPeek(cc, "ai_intentional:" + args.Reason, allowIntentionalOverride: true);
            NativeEventLog.Trace("stage_act.peek", "mod", "lilith", args.Reason, "ok=" + ok);
            return ReviewContext.Serialize(new
            {
                status = ok ? "executed" : "busy",
                move = args.Move,
                meaning = ok ? "已开始向屏幕边缘隐藏并探头偷看。" : "当前正在别的动作过渡中，未执行探头。"
            });
        }

        string snapshotPath = Path.Combine(DataPaths.Root(), "state", "last-icon-nudge.json");
        if (args.Move == "nudge_blocking_icon")
        {
            float now = SafeUnscaledTime();
            if (_lastIconNudgeSucceededAt > float.NegativeInfinity
                && now - _lastIconNudgeSucceededAt < SpatialStageDirector.IconNudgeCooldownSeconds)
            {
                return ReviewContext.Serialize(new
                {
                    status = "cooldown",
                    move = args.Move,
                    retry_after_seconds = (int)Math.Ceiling(SpatialStageDirector.IconNudgeCooldownSeconds - (now - _lastIconNudgeSucceededAt)),
                    meaning = "桌面图标拨动仍在冷却期，未移动任何图标。"
                });
            }
            if (!SpatialStageDirector.TryCaptureCharacterAndMonitorRects(out DesktopRect monitor, out DesktopRect character))
            {
                return ReviewContext.Serialize(new
                {
                    status = "unavailable",
                    move = args.Move,
                    reason = "character_rect_unavailable",
                    meaning = "暂时无法读取你的桌面坐标，未移动任何图标。"
                });
            }
            IconNudgeOutcome outcome = DesktopArrangeService.NudgeOverlappingCharacterIcon(_config, character, monitor, snapshotPath);
            if (outcome.Status == "nudged")
                _lastIconNudgeSucceededAt = now;
            NativeEventLog.Trace("stage_act.nudge_icon", "mod", "lilith", outcome.Status, "count=" + outcome.Icons.Count);
            return ReviewContext.Serialize(new
            {
                status = outcome.Status,
                move = args.Move,
                moved_count = outcome.Icons.Count,
                error = outcome.Error,
                meaning = outcome.Status == "nudged"
                    ? $"已把挡在你身上的 {outcome.Icons.Count} 个桌面图标轻拨到旁边空位，并保存了精确还原快照。"
                    : outcome.Status == "no_icon_overlapping"
                        ? "检查发现目前并没有桌面图标挡在你身上，所以没有动任何图标（切勿假装拨开了图标）。"
                        : "本次未能移动图标。"
            });
        }

        if (args.Move == "restore_nudged_icons")
        {
            IconNudgeOutcome outcome = DesktopArrangeService.RestoreNudgedIcons(snapshotPath);
            NativeEventLog.Trace("stage_act.restore_icon", "mod", "lilith", outcome.Status, "count=" + outcome.Icons.Count);
            return ReviewContext.Serialize(new
            {
                status = outcome.Status,
                move = args.Move,
                restored_count = outcome.Icons.Count,
                meaning = outcome.Status == "restored"
                    ? $"已将上次拨开的 {outcome.Icons.Count} 个图标精确归位。"
                    : "当前没有待归位的图标记录。"
            });
        }

        return ReviewContext.Serialize(new { status = "invalid_move", move = args.Move });
    }

    [HideFromIl2Cpp]
    private void TickEmbodiedVerbs()
    {
        float now = SafeUnscaledTime();
        _choiceDirector.Tick(now);

        if (_systemReady && now >= _nextPlacementSampleAt)
        {
            _nextPlacementSampleAt = now + 2.0f;
            _sessionState.ScreenPlacementLine = SpatialStageDirector.CaptureLivePlacementLine(_sessionState.ForegroundApp);
        }

        if (!_systemReady || !_config.EmbodiedVerbsEnabled || !_config.ProactiveEnabled)
            return;
        if (now < _nextAmbushPollAt)
            return;
        _nextAmbushPollAt = now + 1.0f;

        if (!_ambushScheduler.HasPending)
            return;

        if (_listening || _choiceDirector.IsAiChoiceActive)
        {
            if (_ambushScheduler.BurnForPlayerActivity(resetIdleChainGuard: false))
                NativeEventLog.Trace("ambush.burned", "mod", "player", "pending ambush burned while input or choices active");
            return;
        }

        SensorySnapshot sensory = _config.SensoryEnabled ? _sensoryClient.Latest : SensorySnapshot.Empty;
        bool isHighFocus = _config.SensoryProactiveGateEnabled && sensory.Available
            && string.Equals(sensory.InterruptCost, "high_focus", StringComparison.Ordinal);
        bool isSleeping = NativeStateInspector.IsSleeping || NativeStateInspector.IsNativeQuietForMod();
        bool isNativeStory = HasActiveNativeStoryForProactive() || NativeWidgetBridge.IsPomodoroWorkActive();
        bool isBusy = _requestPending || _storyRecallInProgress || _queuedReply != null
            || _aiSpeechActive || NativeBubblePresenter.HasPendingReply
            || SharedActivityRunning || SharedActivityUiBusy;

        AmbushPollResult poll = _ambushScheduler.Poll(now, isHighFocus, isSleeping, isNativeStory, isBusy);
        if (poll.Status == AmbushPollStatus.Deferred)
        {
            NativeEventLog.Trace("ambush.deferred", "mod", "system",
                "ambush deferred once due to focus/sleep/busy",
                $"high_focus={isHighFocus};sleeping={isSleeping};story={isNativeStory};busy={isBusy}");
            return;
        }
        if (poll.Status == AmbushPollStatus.DroppedByFocusOrBusy)
        {
            NativeEventLog.Trace("ambush.dropped", "mod", "system",
                "ambush silently dropped after deferral still blocked",
                poll.NoteToSelf);
            return;
        }
        if (poll.Status == AmbushPollStatus.Ready)
        {
            NativeEventLog.Trace("ambush.fire", "mod", "lilith",
                "ambush ready; waking autonomous impulse turn", poll.NoteToSelf);
            SubmitAutonomousImpulse(AmbushPrompt.BuildAmbushContext(poll.NoteToSelf), "ambush");
        }
    }

    [HideFromIl2Cpp]
    private void SubmitAutonomousImpulse(string reason, string kind)
    {
        _proactiveRequest = true;
        _activeProactiveKind = kind;
        _currentUserText = ParticipationPrompt.UserText;
        string proactiveExtra = ParticipationPrompt.BuildContextWithPacing(reason, _proactivePacing.ConsecutiveUnansweredSpeeches);
        if (_config.SensoryEnabled && _sensoryClient.Latest is { Available: true } sensorySnap && sensorySnap.TailText.Length > 0)
        {
            proactiveExtra += Environment.NewLine + sensorySnap.TailText;
            if (sensorySnap.MaxBufferSeq > 0)
                _sensoryClient.AcknowledgeConsumed(_config, sensorySnap.MaxBufferSeq);
        }
        SubmitRequest(_currentUserText, extraContext: proactiveExtra, userEventId: "", autonomousImpulse: true);
    }

    [HideFromIl2Cpp]
    private bool TryPresentStagedChoices(ApiResult reply, bool waitForLineDone)
    {
        if (reply.DialogueRequest?.StagedChoicePlan is not { } plan)
            return false;
        reply.DialogueRequest.StagedChoicePlan = null;

        float now = SafeUnscaledTime();
        if (!_choiceGate.CanPresent(now))
            return false;
        if (NativeStateInspector.IsSleeping || _listening || _b1SelectionWindow.IsOpen)
            return false;

        bool presented = _choiceDirector.Present(
            plan,
            transform,
            _inputField.StyleText,
            HasActiveNativeStoryForProactive(),
            waitForLineDone,
            now,
            OnAiChoiceResolved,
            _config.ChoiceTimeoutSeconds);

        if (presented)
            _choiceGate.ConsumeOnShown(now);
        return presented;
    }

    [HideFromIl2Cpp]
    private void OnAiChoiceResolved(LilithChoiceResolution resolution)
    {
        switch (resolution.Outcome)
        {
            case ChoiceOutcomeKind.Clicked:
                _choiceGate.ObserveResponded();
                NotifyPlayerActivityForEmbodiedVerbs("choice_click", isFormalSubmission: false);
                _pendingChoiceStageFeedback = resolution.StageContextNote;
                SubmitPlayerText(resolution.PlayerSubmissionText, reviewAuthorized: false, attachment: null, skipProfileCapture: true);
                break;

            case ChoiceOutcomeKind.TableFlipped:
                _choiceGate.ObserveResponded();
                _pendingChoiceStageFeedback = resolution.StageContextNote;
                break;

            case ChoiceOutcomeKind.TimedOut:
                _choiceGate.ObserveUnansweredTimeout();
                _lastDismissedChoiceNote = resolution.StageContextNote;
                break;

            case ChoiceOutcomeKind.Cancelled:
                _lastDismissedChoiceNote = resolution.StageContextNote;
                break;
        }
    }

    private static float SafeUnscaledTime()
    {
        try { return Time.unscaledTime; }
        catch { return (float)(Environment.TickCount64 / 1000.0); }
    }
}
