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
    private readonly ScreenPlacementThrottle _placementThrottle = new();
    private readonly IdleLifeDirector _idleLifeDirector = new();
    private string _latestLivePlacementLine = "";
    private PendingRoomChangeBatch? _pendingRoomChangeBatch;
    private string _pendingStageInteractionLine = "";
    private readonly List<string> _pendingStageInteractionItems = new();
    private string _lastLoggedRoomNotice = "";
    private string _pendingChoiceStageFeedback = "";
    private string _lastDismissedChoiceNote = "";
    private bool _midSessionLingerFiredSincePlayerActivity;
    private float _nextAmbushPollAt;
    private float _nextPlacementSampleAt;
    private float _nextRoomScanAt;
    private float _nextStageEventPollAt;
    private float _nextQuietIdleCheckAt;
    private bool _stageEventPollInFlight;
    private float _lastStageInteractionAt = float.NegativeInfinity;
    private float _lastRoomFolderOpenAt = float.NegativeInfinity;
    private float _lastIconNudgeSucceededAt = float.NegativeInfinity;
    private LilithRoomSandbox? _roomSandbox;
    private LilithStageClient? _stageClient;
    private WorkbenchExoskeletonClient? _workbenchClient;
    private LilithCraftWorker? _craftWorker;
    private ILilithCraftQueue? _craftQueue;
    private bool _workbenchProbeInFlight;

    [HideFromIl2Cpp]
    private LilithRoomSandbox EnsureRoomSandbox()
    {
        if (_roomSandbox == null)
        {
            string root = DataPaths.Root();
            _roomSandbox = new LilithRoomSandbox(root);
            _stageClient = new LilithStageClient(root, _roomSandbox.RootPath);
            _workbenchClient = new WorkbenchExoskeletonClient(root);
            _craftWorker = new LilithCraftWorker(
                _roomSandbox,
                (sysPrompt, userPrompt, img, ct) => _client.SendFlashBackgroundAsync(
                    _config, sysPrompt, userPrompt, 8192, 0.55, false, img, "craft_worker", ct),
                (relPath, ct) => _stageClient != null && LilithStageClient.IsWebView2RuntimeInstalled()
                    ? _stageClient.PreviewAsync(relPath, ct)
                    : Task.FromResult(new StageRenderResult(false, "webview2_runtime_missing", "webview2_runtime_missing", Array.Empty<string>(), false, null)),
                TryGenerateWorkbenchDraftAsync,
                reveal => _mainThread.Enqueue(() => RefreshRoomDynamicNotice()));
            _craftWorker.SizedPreviewAsync = (relPath, w, h, ct) => _stageClient != null && LilithStageClient.IsWebView2RuntimeInstalled()
                ? _stageClient.PreviewAsync(relPath, w, h, ct)
                : Task.FromResult(new StageRenderResult(false, "webview2_runtime_missing", "webview2_runtime_missing", Array.Empty<string>(), false, null));
            _craftQueue = _craftWorker;
        }
        return _roomSandbox;
    }

    [HideFromIl2Cpp]
    private async Task<string?> TryGenerateWorkbenchDraftAsync(LilithCraftJobRequest job, CancellationToken token)
    {
        if (!_config.WorkbenchEnabled || _workbenchClient == null || !_workbenchClient.IsHealthyOnline)
            return null;
        string draftName = Path.GetFileName(job.TargetPath);
        if (!WorkbenchExoskeletonClient.TryNormalizeDraftTarget(draftName, out string draftRel, out _))
            return null;
        WorkbenchJobResult res = await _workbenchClient.SubmitJobAsync(
            _config, new WorkbenchDelegateArgs(job.Idea, draftRel, job.SourceContextHint), token).ConfigureAwait(false);
        if (!res.Ok || _roomSandbox == null)
            return null;
        RoomReadResult read = _roomSandbox.ReadFile(res.DraftRelativePath, markDraftReviewed: true);
        return read.Ok && !read.IsImage ? read.TextContent : null;
    }

    [HideFromIl2Cpp]
    internal void DisposeEmbodiedResources()
    {
        _choiceDirector.Destroy();
        try { _craftWorker?.Dispose(); } catch { }
        try { _stageClient?.Dispose(); } catch { }
        try { _workbenchClient?.Dispose(); } catch { }
        _craftWorker = null;
        _craftQueue = null;
        _stageClient = null;
        _workbenchClient = null;
    }

    [HideFromIl2Cpp]
    internal LilithChoiceDirector ChoiceDirector => _choiceDirector;

    [HideFromIl2Cpp]
    internal LilithChoiceGateState ChoiceGate => _choiceGate;

    [HideFromIl2Cpp]
    internal AmbushScheduler AmbushScheduler => _ambushScheduler;

    [HideFromIl2Cpp]
    internal bool IsAiChoiceActive => _choiceDirector.IsAiChoiceActive;

    [HideFromIl2Cpp]
    private void SyncChoiceGateConfig()
    {
        _choiceGate.Configure(
            _config.ChoiceMinTurnGap,
            _config.ChoiceCooldownSeconds,
            _config.ChoiceTimeoutBackoffSeconds);
    }

    [HideFromIl2Cpp]
    internal void PreparePlacementForDialogueTurn()
    {
        if (!_systemReady)
            return;
        string live = _latestLivePlacementLine;
        if (live.Length == 0)
            live = SpatialStageDirector.CaptureLivePlacementLine(_sessionState.ForegroundApp);
        _latestLivePlacementLine = live;
        _sessionState.ScreenPlacementLine = _placementThrottle.ConsumeForDialogueTurn(live);
    }

    [HideFromIl2Cpp]
    internal void RefreshPlacementAfterDialogueTurn()
    {
        if (!_systemReady)
            return;
        _sessionState.ScreenPlacementLine = _placementThrottle.PeekForTick(_latestLivePlacementLine);
    }

    [HideFromIl2Cpp]
    internal void RefreshRoomDynamicNotice(bool includePocketHint = true, bool includeCraftRevealHint = true)
    {
        var parts = new List<string>(4);
        if (_pendingRoomChangeBatch is { Diff.HasChanges: true } batch && batch.Diff.SingleLineSummary.Length > 0)
            parts.Add(batch.Diff.SingleLineSummary);
        if (_pendingStageInteractionLine.Length > 0)
            parts.Add(_pendingStageInteractionLine);
        if (_craftWorker is { IsBusy: true } cw && cw.ActiveTargetPath.Length > 0)
            parts.Add(LilithCraftWorker.FormatInProgressNotice(cw.ActiveTargetPath));
        else if (includeCraftRevealHint && _craftWorker?.PeekPendingReveal() is { } pendingReveal)
            parts.Add(LilithCraftWorker.FormatPendingRevealNotice(pendingReveal));
        if (includePocketHint && _sessionState.PocketDiscovery is { } pocket)
            parts.Add(IdleLifeDirector.FormatPocketDiscoveryDynamicHint(pocket));
        _sessionState.RoomDynamicNotice = parts.Count == 0 ? "" : string.Join(Environment.NewLine, parts);
    }

    [HideFromIl2Cpp]
    internal void CapturePendingRoomDeliverySnapshot(
        out PendingRoomChangeBatch? batch,
        out string stageInteractionLine,
        out PocketDiscovery? pocketDiscovery,
        out PendingCraftReveal? craftReveal)
    {
        batch = _pendingRoomChangeBatch is { Diff.HasChanges: true } pending ? pending : null;
        stageInteractionLine = _pendingStageInteractionLine;
        pocketDiscovery = _sessionState.PocketDiscovery;
        craftReveal = _craftWorker?.PeekPendingReveal();
    }

    [HideFromIl2Cpp]
    internal void CommitDeliveredRoomChanges(ApiResult reply)
    {
        PendingRoomChangeBatch? batch = reply.PendingRoomChanges ?? reply.DialogueRequest?.PendingRoomChanges;
        string stageLine = reply.ConsumedStageInteractionLine.Length > 0
            ? reply.ConsumedStageInteractionLine
            : (reply.DialogueRequest?.ConsumedStageInteractionLine ?? "");
        PocketDiscovery? pocket = reply.ConsumedPocketDiscovery ?? reply.DialogueRequest?.ConsumedPocketDiscovery;
        PendingCraftReveal? craftReveal = reply.ConsumedCraftReveal ?? reply.DialogueRequest?.ConsumedCraftReveal;

        if (batch != null && batch.Commits.Count > 0)
        {
            try { _roomSandbox?.CommitPlayerChanges(batch); } catch { }
            if (ReferenceEquals(_pendingRoomChangeBatch, batch))
                _pendingRoomChangeBatch = null;
        }
        if (stageLine.Length > 0 && string.Equals(_pendingStageInteractionLine, stageLine, StringComparison.Ordinal))
        {
            _pendingStageInteractionLine = "";
            _pendingStageInteractionItems.Clear();
        }
        if (pocket != null && ReferenceEquals(_sessionState.PocketDiscovery, pocket))
            _sessionState.PocketDiscovery = null;
        if (craftReveal != null)
            _craftWorker?.ClearPendingRevealIfMatches(craftReveal.RelativePath);

        RefreshRoomDynamicNotice();
        if (_sessionState.RoomDynamicNotice.Length == 0)
            _lastLoggedRoomNotice = "";
    }

    [HideFromIl2Cpp]
    internal void TryDispatchIdleImpulseFromB1(IdleImpulsePlan impulse)
    {
        bool craftBusy = _craftWorker?.IsBusy == true;
        if (string.Equals(impulse.Act, "craft", StringComparison.OrdinalIgnoreCase)
            && _lastStageInteractionAt > float.NegativeInfinity
            && (SafeUnscaledTime() - _lastStageInteractionAt) < 120.0f)
        {
            NativeEventLog.Trace("idle_life.craft_skipped", "mod", "system", "player_actively_using_stage");
            return;
        }
        if (!_idleLifeDirector.CanAcceptPiggybackImpulse(
            _config, _sessionState.PocketDiscovery, DateTimeOffset.UtcNow, impulse.Act, craftBusy))
            return;
        LilithRoomSandbox room = EnsureRoomSandbox();
        BridgeConfig cfgSnap = _config;
        ILilithCraftQueue? craftQ = _craftQueue;
        Task.Run(async () =>
        {
            try
            {
                IdleExecutionOutcome outcome = await _idleLifeDirector.ExecuteImpulseAsync(
                    impulse,
                    room,
                    (wfArgs, ct) => _client.ExecuteWebForageAsync(cfgSnap, wfArgs, ct),
                    craftQ,
                    DateTimeOffset.UtcNow,
                    CancellationToken.None).ConfigureAwait(false);
                if (outcome.Executed && outcome.Discovery != null)
                {
                    _mainThread.Enqueue(() =>
                    {
                        if (_sessionState.PocketDiscovery == null)
                        {
                            _sessionState.PocketDiscovery = outcome.Discovery;
                            RefreshRoomDynamicNotice();
                        }
                    });
                }
            }
            catch (Exception err)
            {
                NativeEventLog.Trace("idle_life.b1_piggyback_error", "mod", "system", err.GetType().Name);
            }
        });
    }

    [HideFromIl2Cpp]
    internal void AttachEmbodiedVerbs(DialogueRequest owner, bool allowAmbush)
    {
        if (!_config.EmbodiedVerbsEnabled)
            return;
        SyncChoiceGateConfig();

        if (_config.EmbodiedChoicesEnabled)
            owner.PresentChoicesHandler = plan => HandlePresentChoicesToolCall(owner, plan);
        if (allowAmbush && !owner.IsAutonomousImpulse && _config.EmbodiedAmbushEnabled)
            owner.ScheduleAmbushHandler = (delay, note, fromImpulse) => HandleScheduleAmbushToolCall(delay, note, fromImpulse);
        if (_config.EmbodiedWebForageEnabled)
            owner.WebForageHandler = (args, ct) => _client.ExecuteWebForageAsync(owner.RequestConfig, args, ct);
        if (_config.EmbodiedStageActEnabled)
            owner.StageActHandler = (args, ct) => ExecuteStageActOnMainThreadAsync(owner, args, ct);
        if (_config.EmbodiedRoomEnabled)
        {
            LilithRoomSandbox room = EnsureRoomSandbox();
            owner.UnifiedRoomHandler = (args, ct) => HandleUnifiedRoomToolCallAsync(owner, room, args, ct);
        }
    }

    [HideFromIl2Cpp]
    internal (bool Ok, string Status, string Reason) TryOpenLilithRoomFolder(string source, bool fromAutonomousImpulse = false)
    {
        if (fromAutonomousImpulse)
            return (false, "blocked_in_proactive", "proactive_cannot_pop_explorer");
        float now = SafeUnscaledTime();
        if (_lastRoomFolderOpenAt > float.NegativeInfinity && (now - _lastRoomFolderOpenAt) < 5.0f)
            return (true, "already_opened_recently", "cooldown_5s");
        try
        {
            LilithRoomSandbox room = EnsureRoomSandbox();
            Directory.CreateDirectory(room.RootPath);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", room.RootPath)
            {
                UseShellExecute = true
            });
            _lastRoomFolderOpenAt = now;
            NativeEventLog.Trace("room.open_folder", "mod", source == "slash_command" ? "player" : "lilith", source, room.RootPath);
            return (true, "opened", "");
        }
        catch (Exception ex)
        {
            NativeEventLog.Trace("room.open_folder_failed", "mod", "system", source, ex.GetType().Name);
            return (false, "failed", ex.GetType().Name);
        }
    }

    [HideFromIl2Cpp]
    private async Task<(string Receipt, VisionImage? Image)> HandleUnifiedRoomToolCallAsync(
        DialogueRequest owner, LilithRoomSandbox room, LilithRoomToolArgs args, CancellationToken token)
    {
        bool allowsImages = DeepSeekModels.AllowsImages(owner.RequestConfig);
        string hint = string.IsNullOrWhiteSpace(owner.ReviewCurrentText)
            ? _sessionState.ConversationTopic
            : owner.ReviewCurrentText;
        var res = await LilithRoomTool.ExecuteSizedAsync(
            room,
            args,
            allowsImages,
            (path, title, w, h, ct) => HandleRoomStageToolCallAsync(room, path, title, w, h, present: true, ct),
            _craftQueue,
            hint,
            token,
            openFolder: () => TryOpenLilithRoomFolder("lilith_tool", owner.IsAutonomousImpulse)).ConfigureAwait(false);
        if (string.Equals(args.Action, "craft", StringComparison.OrdinalIgnoreCase)
            && res.Receipt.Contains("\"craft_started\"", StringComparison.Ordinal))
        {
            _idleLifeDirector.RecordExternalCraftActivity(DateTimeOffset.UtcNow);
        }
        return res;
    }

    [HideFromIl2Cpp]
    private string HandlePresentChoicesToolCall(DialogueRequest owner, LilithChoicePlan plan)
    {
        SyncChoiceGateConfig();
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
            _latestLivePlacementLine = SpatialStageDirector.CaptureLivePlacementLine(_sessionState.ForegroundApp);
            _sessionState.ScreenPlacementLine = _placementThrottle.PeekForTick(_latestLivePlacementLine);
        }
        if (_systemReady && _config.EmbodiedVerbsEnabled && _config.EmbodiedRoomEnabled && now >= _nextRoomScanAt)
        {
            _nextRoomScanAt = now + 15.0f;
            try
            {
                LilithRoomSandbox room = EnsureRoomSandbox();
                PendingRoomChangeBatch batch = room.PeekPlayerChanges();
                if (batch.Diff.HasChanges)
                {
                    _pendingRoomChangeBatch = batch;
                    RefreshRoomDynamicNotice();
                    if (!string.Equals(_lastLoggedRoomNotice, batch.Diff.SingleLineSummary, StringComparison.Ordinal))
                    {
                        _lastLoggedRoomNotice = batch.Diff.SingleLineSummary;
                        NativeEventLog.Trace("room.diff_detected", "mod", "player", batch.Diff.SingleLineSummary);
                    }
                }
                else if (_pendingRoomChangeBatch != null)
                {
                    _pendingRoomChangeBatch = null;
                    RefreshRoomDynamicNotice();
                }
            }
            catch { }
        }
        if (_systemReady && _stageClient != null && !_stageEventPollInFlight && now >= _nextStageEventPollAt)
        {
            _nextStageEventPollAt = now + 2.5f;
            _stageEventPollInFlight = true;
            LilithStageClient clientRef = _stageClient;
            Task.Run(async () =>
            {
                try
                {
                    var events = await clientRef.PollEventsAsync(CancellationToken.None).ConfigureAwait(false);
                    if (events.Count > 0)
                    {
                        var descriptions = new List<string>(events.Count);
                        foreach (var ev in events)
                        {
                            string desc = !string.IsNullOrWhiteSpace(ev.Detail)
                                ? ev.Detail.Trim()
                                : ev.Event.Trim();
                            if (desc.Length == 0) continue;
                            if (descriptions.Count == 0 || !string.Equals(descriptions[^1], desc, StringComparison.Ordinal))
                                descriptions.Add(desc);
                        }
                        if (descriptions.Count > 0)
                        {
                            _mainThread.Enqueue(() =>
                            {
                                foreach (string desc in descriptions)
                                {
                                    if (_pendingStageInteractionItems.Count == 0
                                        || !string.Equals(_pendingStageInteractionItems[^1], desc, StringComparison.Ordinal))
                                    {
                                        _pendingStageInteractionItems.Add(desc);
                                    }
                                    while (_pendingStageInteractionItems.Count > 4)
                                        _pendingStageInteractionItems.RemoveAt(0);
                                }
                                string summary = string.Join(" → ", _pendingStageInteractionItems);
                                _pendingStageInteractionLine = $"[桌角小舞台动静] 他刚在你摆出来的小玩意里点了几下：{summary}";
                                _lastStageInteractionAt = SafeUnscaledTime();
                                RefreshRoomDynamicNotice();
                                NativeEventLog.Trace("room.stage_interaction", "mod", "player", _pendingStageInteractionLine);
                            });
                        }
                    }
                }
                catch { }
                finally { _stageEventPollInFlight = false; }
            });
        }
        if (_systemReady && _config.WorkbenchEnabled && !_workbenchProbeInFlight)
        {
            EnsureRoomSandbox();
            if (_workbenchClient != null && _workbenchClient.ShouldProbeNow(DateTimeOffset.UtcNow))
            {
                _workbenchProbeInFlight = true;
                BridgeConfig cfgSnap = _config;
                WorkbenchExoskeletonClient wbRef = _workbenchClient;
                Task.Run(async () =>
                {
                    try { await wbRef.ProbeHealthAsync(cfgSnap, CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                    finally { _workbenchProbeInFlight = false; }
                });
            }
        }

        if (_systemReady && _config.EmbodiedVerbsEnabled && _config.EmbodiedRoomEnabled && _craftWorker != null)
        {
            PendingCraftReveal? pendingReveal = _craftWorker.PeekPendingReveal();
            // Autonomous idle crafts (from B1 piggyback / quiet presence) stay peacefully in
            // RoomDynamicNotice (like PocketDiscovery) instead of interrupting the player mid-play;
            // only explicit user-promised crafts wake Lilith proactively once quiet.
            if (pendingReveal != null && !pendingReveal.IsAutonomousIdle)
            {
                SensorySnapshot craftSensory = _config.SensoryEnabled ? _sensoryClient.Latest : SensorySnapshot.Empty;
                bool craftHighFocus = _config.SensoryProactiveGateEnabled && craftSensory.Available
                    && string.Equals(craftSensory.InterruptCost, "high_focus", StringComparison.Ordinal);
                bool craftBlocked = craftHighFocus || _listening || _choiceDirector.IsAiChoiceActive
                    || NativeStateInspector.IsSleeping || NativeStateInspector.IsNativeQuietForMod()
                    || HasActiveNativeStoryForProactive() || NativeWidgetBridge.IsPomodoroWorkActive()
                    || _requestPending || _storyRecallInProgress || _queuedReply != null
                    || _aiSpeechActive || NativeBubblePresenter.HasPendingReply
                    || SharedActivityRunning || SharedActivityUiBusy;
                bool stageQuiet = _lastStageInteractionAt <= float.NegativeInfinity
                    || (now - _lastStageInteractionAt) >= 12.0f;
                bool quietWindowReached = (now - _lastAiSpeechEndAt) >= 8.0f
                    && NativeStateInspector.TimeSinceLastInteractionSeconds >= 8.0
                    && stageQuiet;
                if (!craftBlocked && quietWindowReached)
                {
                    PendingCraftReveal? consumed = _craftWorker.ConsumePendingReveal();
                    if (consumed != null)
                    {
                        RefreshRoomDynamicNotice();
                        NativeEventLog.Trace("craft.reveal_wake", "mod", "lilith", consumed.RelativePath);
                        SubmitAutonomousImpulse(LilithCraftWorker.BuildCraftReadyContext(consumed), "craft_ready");
                    }
                }
            }
        }

        // Channel 2 quiet coexistence presence fallback (AFK > 600s => 0 HTTP requests!).
        if (_systemReady && _config.EmbodiedVerbsEnabled && _config.EmbodiedIdleLifeEnabled
            && now >= _nextQuietIdleCheckAt)
        {
            _nextQuietIdleCheckAt = now + 60.0f;
            bool qSleeping = NativeStateInspector.IsSleeping || NativeStateInspector.IsNativeQuietForMod();
            bool qNativeStory = HasActiveNativeStoryForProactive() || NativeWidgetBridge.IsPomodoroWorkActive();
            bool qBusy = _listening || _choiceDirector.IsAiChoiceActive || _requestPending
                || _storyRecallInProgress || _queuedReply != null || _aiSpeechActive
                || NativeBubblePresenter.HasPendingReply || SharedActivityRunning || SharedActivityUiBusy;
            double humanIdleSec = IdleLifeDirector.GetSystemIdleSeconds();
            double quietChatSec = NativeStateInspector.TimeSinceLastInteractionSeconds;
            DateTimeOffset utcNow = DateTimeOffset.UtcNow;
            if (_idleLifeDirector.ShouldOfferQuietPresenceOpportunity(
                _config, humanIdleSec, quietChatSec, qSleeping, qBusy, qNativeStory, _sessionState.PocketDiscovery, utcNow))
            {
                LilithRoomSandbox room = EnsureRoomSandbox();
                BridgeConfig cfgSnap = _config;
                ILilithCraftQueue? craftQ = _craftQueue;
                var topicSnippets = new List<string>();
                if (!string.IsNullOrWhiteSpace(_sessionState.ConversationTopic))
                    topicSnippets.Add(_sessionState.ConversationTopic);
                if (!string.IsNullOrWhiteSpace(_sessionState.LastUserText))
                    topicSnippets.Add(_sessionState.LastUserText);
                Task.Run(async () =>
                {
                    try
                    {
                        IdleExecutionOutcome outcome = await _idleLifeDirector.RunQuietPresenceCheckAsync(
                            (sysPrompt, mat, ct) => _client.SendFlashBackgroundAsync(
                                cfgSnap, sysPrompt, mat, 220, 0.35, true, null, "idle_life_quiet_check", ct),
                            topicSnippets,
                            room,
                            (wfArgs, ct) => _client.ExecuteWebForageAsync(cfgSnap, wfArgs, ct),
                            craftQ,
                            DateTimeOffset.UtcNow,
                            CancellationToken.None).ConfigureAwait(false);
                        if (outcome.Executed && outcome.Discovery != null)
                        {
                            _mainThread.Enqueue(() =>
                            {
                                if (_sessionState.PocketDiscovery == null)
                                {
                                    _sessionState.PocketDiscovery = outcome.Discovery;
                                    RefreshRoomDynamicNotice();
                                }
                            });
                        }
                    }
                    catch (Exception err)
                    {
                        NativeEventLog.Trace("idle_life.quiet_check_error", "mod", "system", err.GetType().Name);
                    }
                });
            }
        }

        if (!_systemReady || !_config.EmbodiedVerbsEnabled || !_config.EmbodiedAmbushEnabled || !_config.ProactiveEnabled)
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

        SyncChoiceGateConfig();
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
                if (LilithChoiceSession.BuildSceneEvent(resolution) is { } clickEv)
                    _sessionState.AddSceneEvent(clickEv);
                SubmitPlayerText(resolution.PlayerSubmissionText, reviewAuthorized: false, attachment: null,
                    skipProfileCapture: true, isStageChoiceClick: true);
                break;

            case ChoiceOutcomeKind.TableFlipped:
                _choiceGate.ObserveResponded();
                _pendingChoiceStageFeedback = resolution.StageContextNote;
                if (LilithChoiceSession.BuildSceneEvent(resolution) is { } flipEv)
                    _sessionState.AddSceneEvent(flipEv);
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

    [HideFromIl2Cpp]
    private static string HandleRoomReadToolCall(LilithRoomSandbox room, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            var files = room.ListFiles();
            return ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                status = "listed",
                files,
                meaning = "以上是你小房间 LilithRoom/ 当前的文件清单。"
            });
        }
        RoomReadResult res = room.ReadFile(path, markDraftReviewed: true);
        if (!res.Ok)
        {
            return ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                status = res.Status,
                path = res.RelativePath,
                error = res.Error
            });
        }
        return ReviewContext.Serialize(new
        {
            source = "lilith_room_airlock",
            status = "ok",
            path = res.RelativePath,
            is_image = res.IsImage,
            bytes = res.ByteSize,
            sha256 = res.Sha256,
            content = res.TextContent,
            meaning = "读取完毕（仅限本轮工具上下文参考，不会污染长期用户画像）。"
        });
    }

    [HideFromIl2Cpp]
    private static string HandleRoomWriteToolCall(LilithRoomSandbox room, string path, string content)
    {
        RoomWriteResult res = room.WriteText(path, content, author: "lilith");
        if (res.Ok)
            NativeEventLog.Trace("room.write", "mod", "lilith", res.RelativePath, $"bytes={res.ByteSize}");
        return ReviewContext.Serialize(new
        {
            source = "lilith_room_airlock",
            status = res.Status,
            path = res.RelativePath,
            bytes = res.ByteSize,
            error = res.Error,
            meaning = res.Ok
                ? "已写入你的 LilithRoom 沙盒；若是 .html/.svg，可先调 room_preview 离屏看渲染效果，或直接调 room_present 端上桌角。"
                : "写入被沙盒拒绝：" + res.Error
        });
    }

    [HideFromIl2Cpp]
    private async Task<(string Receipt, VisionImage? Preview)> HandleRoomStageToolCallAsync(
        LilithRoomSandbox room, string path, string title, int width, int height, bool present, CancellationToken token)
    {
        if (present)
        {
            if (!room.CanPresentFile(path, out string normRel, out _, out string rejectReason))
            {
                string msg = rejectReason == "draft_must_be_reviewed_before_present"
                    ? "这是外部工坊放在 drafts/ 的草稿，请先自己调用 lilith_room(action=\"inspect\") 过目后再端上桌面。"
                    : "无法展示该文件：" + rejectReason;
                return (ReviewContext.Serialize(new
                {
                    source = "lilith_room_airlock",
                    status = rejectReason == "draft_must_be_reviewed_before_present" ? "review_required" : "rejected",
                    reason = rejectReason,
                    path = normRel,
                    meaning = msg
                }), null);
            }
            path = normRel;
        }
        else
        {
            if (!room.ResolveSafePath(path, forWrite: false, out string fullPath, out string normRel, out string pathErr))
                return (ReviewContext.Serialize(new { source = "lilith_room_airlock", status = "rejected", reason = pathErr }), null);
            if (!LilithRoomSandbox.IsPresentablePath(normRel) || !File.Exists(fullPath))
                return (ReviewContext.Serialize(new { source = "lilith_room_airlock", status = "rejected", reason = "html_or_svg_file_not_found" }), null);
            room.MarkDraftReviewed(normRel);
            path = normRel;
        }

        if (_stageClient == null)
            return (ReviewContext.Serialize(new { source = "lilith_room_airlock", status = "webview2_runtime_missing", meaning = "微舞台不可用，仅保留文件读写。" }), null);

        int resolvedW = StageAirlockPolicy.ClampStageWidth(width);
        int resolvedH = StageAirlockPolicy.ClampStageHeight(height);
        StageRenderResult render = present
            ? await _stageClient.PresentAsync(path, title, resolvedW, resolvedH, token).ConfigureAwait(false)
            : await _stageClient.PreviewAsync(path, resolvedW, resolvedH, token).ConfigureAwait(false);

        NativeEventLog.Trace(present ? "room.present" : "room.preview", "mod", "lilith",
            path, $"status={render.Status};js_errors={render.JsErrors.Length};preview={render.PreviewCaptured};size={resolvedW}x{resolvedH}");

        string receipt = ReviewContext.Serialize(new
        {
            source = "lilith_room_airlock",
            status = render.Status,
            reason = render.Reason,
            path,
            width = resolvedW,
            height = resolvedH,
            js_errors = render.JsErrors,
            preview_captured = render.PreviewCaptured,
            meaning = render.Ok
                ? (render.JsErrors.Length > 0
                    ? "已经渲染出来了，但还有一点小毛病（见 js_errors），你可以顺手改一下，或直接拿半成品跟对方调侃。"
                    : (present ? $"已摆上桌角浮窗（{resolvedW}×{resolvedH}），对方现在可以直接点着玩、也可以自由缩放；用你自己的口吻自然搭一句就好，不用念文件名或技术词。" : "预览渲染完毕，没有报错。"))
                : "桌角浮窗当前不可用（" + render.Status + "），文件仍完好保存在房间里，请勿假装已经弹窗展示。"
        });
        return (receipt, render.PreviewImage);
    }

    [HideFromIl2Cpp]
    private async Task<string> HandleWorkbenchDelegateAsync(WorkbenchDelegateArgs args, CancellationToken token)
    {
        EnsureRoomSandbox();
        if (_workbenchClient == null)
            return ReviewContext.Serialize(new { status = "offline", reason = "workbench_unavailable" });
        WorkbenchJobResult job = await _workbenchClient.SubmitJobAsync(_config, args, token).ConfigureAwait(false);
        return ReviewContext.Serialize(new
        {
            status = job.Status,
            job_id = job.JobId,
            draft_path = job.DraftRelativePath,
            reason = job.Reason,
            meaning = job.Ok
                ? $"已委托本地工坊在 {job.DraftRelativePath} 起草；完成后记得先调 room_read 或 room_preview 自己过目改写，再决定要不要 room_present。"
                : "本地工坊离线或拒绝，未委派任务；你可以自己用 room_write 直接写。"
        });
    }

    private static float SafeUnscaledTime()
    {
        try { return Time.unscaledTime; }
        catch { return (float)(Environment.TickCount64 / 1000.0); }
    }
}
