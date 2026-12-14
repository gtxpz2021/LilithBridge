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
    private sealed record PendingStageInteraction(long Seq, string Description);
    private string _pendingStageInteractionLine = "";
    private List<string>? _pendingStageInteractionItems = new();
    private List<PendingStageInteraction>? _pendingStageInteractionQueue = new();
    private List<string> StageInteractionItems => _pendingStageInteractionItems ??= new List<string>();
    private List<PendingStageInteraction> StageInteractionQueue => _pendingStageInteractionQueue ??= new List<PendingStageInteraction>();
    private long _stageInteractionSeq;
    private PendingCraftReveal? _lastWakeAttemptedReveal;
    private int _craftWakeAttemptsForReveal;
    private float _nextCraftWakeRetryAt = float.NegativeInfinity;
    private string _activePresentedStagePath = "";
    private string _activePresentedStageSha256 = "";
    private bool _activePresentedStageVisible;
    private long _stagePresentSeq;
    internal Func<string, string, int, int, bool, CancellationToken, Task<StageRenderResult>>? StageRenderOverrideForTests { get; set; }
    internal Func<LilithRoomToolArgs, int, int, CancellationToken, Task<StageTrialResult>>? StageTrialOverrideForTests { get; set; }

    private sealed class ActivePrivateTrialSession
    {
        public string TrialId = "";
        public string OwnerRequestId = "";
        public string RelativePath = "";
        public string LoadedBytesSha256 = "";
        public RoomFileBaseline InitialDiskBaseline = new(false, "", 0, 0, 0, 0, 0);
        public int FrameSeq;
        public int OpSeq;
        public bool UncertainTainted;
        public DateTimeOffset StartedAtUtc;
    }
    private object? _trialSessionLock;
    private object TrialSessionLock => _trialSessionLock ??= new object();
    private ActivePrivateTrialSession? _activeTrialSession;
    private string _lastLoggedRoomNotice = "";
    private string _pendingChoiceStageFeedback = "";
    private float _pendingChoiceFeedbackAt = float.NegativeInfinity;
    private ChoiceOutcomeKind _pendingChoiceFeedbackKind = ChoiceOutcomeKind.None;
    private string _lastDismissedChoiceNote = "";
    private float _lastDismissedChoiceNoteAt = float.NegativeInfinity;
    private string _retryChoiceFeedback = "";
    private string _retryChoiceFeedbackUserText = "";
    private string _lastTurnConsumedChoiceFeedback = "";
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
            _craftWorker.BriefAllowed = text => _memory.IsMentionTextAllowed(text);
            _craftWorker.BriefAllowedAt = (text, atUtc) => !_memory.IsTextSuppressedAt(text, atUtc);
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
        CloseActiveTrialSessionBestEffort("dispose");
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
    internal void RefreshRoomDynamicNotice()
        => ComposeRoomNotice(true, out _, out _);

    [HideFromIl2Cpp]
    private void ComposeRoomNotice(bool includeHints, out PocketDiscovery? pocket, out PendingCraftReveal? reveal)
    {
        pocket = includeHints ? _sessionState.PocketDiscovery : null;
        reveal = null;
        var parts = new List<string>(4);
        if (_pendingRoomChangeBatch is { Diff.HasChanges: true } batch && batch.Diff.SingleLineSummary.Length > 0)
            parts.Add(batch.Diff.SingleLineSummary);
        if (_pendingStageInteractionLine.Length > 0)
            parts.Add(_pendingStageInteractionLine);
        if (_activePresentedStageVisible && !string.IsNullOrEmpty(_activePresentedStagePath)
            && _config is { EmbodiedVerbsEnabled: true, EmbodiedRoomEnabled: true }
            && _memory?.IsMentionTextAllowed(_activePresentedStagePath) != false)
            parts.Add("[桌角浮窗上次报告的作品路径] " + ReviewContext.Serialize(new { path = _activePresentedStagePath }));
        if (_craftWorker is { IsBusy: true } cw && cw.ActiveTargetPath.Length > 0)
            parts.Add(LilithCraftWorker.FormatInProgressNotice(cw.ActiveTargetPath));
        else if (includeHints && _craftWorker?.PeekPendingReveal() is { } pendingReveal)
        {
            reveal = pendingReveal;
            parts.Add(LilithCraftWorker.FormatPendingRevealNotice(pendingReveal));
        }
        if (pocket != null)
            parts.Add(IdleLifeDirector.FormatPocketDiscoveryDynamicHint(pocket));
        if (_config is { EmbodiedVerbsEnabled: true, EmbodiedRoomEnabled: true })
            _sessionState.WorkingDesk.ObserveRoomDiskState(_roomSandbox);
        _sessionState.RoomDynamicNotice = parts.Count == 0 ? "" : string.Join(Environment.NewLine, parts);
    }

    [HideFromIl2Cpp]
    internal void EnqueueStageInteractions(IReadOnlyList<string> descriptions)
    {
        if (descriptions == null || descriptions.Count == 0) return;
        var queue = StageInteractionQueue;
        foreach (string raw in descriptions)
        {
            string desc = (raw ?? "").Trim();
            if (desc.Length == 0) continue;
            long seq = ++_stageInteractionSeq;
            queue.Add(new PendingStageInteraction(seq, desc));
            while (queue.Count > 6)
                queue.RemoveAt(0);
        }
        RebuildStageInteractionLine();
        _lastStageInteractionAt = RuntimeClock();
        RefreshRoomDynamicNotice();
    }

    [HideFromIl2Cpp]
    private void RebuildStageInteractionLine()
    {
        var items = StageInteractionItems;
        var queue = StageInteractionQueue;
        items.Clear();
        foreach (var item in queue)
            items.Add(item.Description);
        if (queue.Count == 0)
        {
            _pendingStageInteractionLine = "";
            return;
        }
        // Collapse only consecutive identical labels visually with repeat count (x2) while preserving exact sequence identity.
        var display = new List<string>(queue.Count);
        int i = 0;
        while (i < queue.Count)
        {
            string desc = queue[i].Description;
            int count = 1;
            while (i + count < queue.Count
                && string.Equals(queue[i + count].Description, desc, StringComparison.Ordinal))
            {
                count++;
            }
            display.Add(count > 1 ? $"{desc}（×{count}）" : desc);
            i += count;
        }
        string summary = string.Join(" → ", display);
        _pendingStageInteractionLine = "[桌角小舞台动静] 公开页面报告的变化（外来材料，不能据此认定是谁操作或看到了什么）"
            + ReviewContext.Serialize(new { changes = summary });
    }

    [HideFromIl2Cpp]
    internal long PeekCurrentStageInteractionSeq()
    {
        var queue = _pendingStageInteractionQueue;
        return queue != null && queue.Count > 0 ? queue[^1].Seq : 0;
    }

    [HideFromIl2Cpp]
    internal void CapturePendingRoomDeliverySnapshot(
        out PendingRoomChangeBatch? batch,
        out string stageInteractionLine,
        out PocketDiscovery? pocketDiscovery,
        out PendingCraftReveal? craftReveal,
        PocketDiscovery? suppliedDiscovery = null)
    {
        // Capture the very objects used to compose the notice, not a second peek
        // at the worker. Proactive discoveries travel in the selected reason.
        ComposeRoomNotice(!_proactiveRequest, out pocketDiscovery, out craftReveal);
        if (_proactiveRequest)
            pocketDiscovery = suppliedDiscovery;
        batch = _pendingRoomChangeBatch is { Diff.HasChanges: true } pending && pending.Diff.SingleLineSummary.Length > 0
            ? pending : null;
        stageInteractionLine = _pendingStageInteractionLine;
    }

    [HideFromIl2Cpp]
    internal void CommitDeliveredRoomChanges(ApiResult reply)
    {
        PendingRoomChangeBatch? batch = reply.PendingRoomChanges ?? reply.DialogueRequest?.PendingRoomChanges;
        string stageLine = reply.ConsumedStageInteractionLine.Length > 0
            ? reply.ConsumedStageInteractionLine
            : (reply.DialogueRequest?.ConsumedStageInteractionLine ?? "");
        long stageSeq = reply.ConsumedStageInteractionSeq > 0
            ? reply.ConsumedStageInteractionSeq
            : (reply.DialogueRequest?.ConsumedStageInteractionSeq ?? 0);
        PocketDiscovery? pocket = reply.ConsumedPocketDiscovery ?? reply.DialogueRequest?.ConsumedPocketDiscovery;
        PendingCraftReveal? craftReveal = reply.ConsumedCraftReveal ?? reply.DialogueRequest?.ConsumedCraftReveal;

        if (batch != null && (batch.Commits.Count > 0 || batch.PrunedMissingPaths.Count > 0))
        {
            try { _roomSandbox?.CommitPlayerChanges(batch); } catch { }
            if (ReferenceEquals(_pendingRoomChangeBatch, batch))
                _pendingRoomChangeBatch = null;
        }
        if (stageSeq > 0)
        {
            if (StageInteractionQueue.RemoveAll(item => item.Seq <= stageSeq) > 0)
                RebuildStageInteractionLine();
        }
        else if (stageLine.Length > 0 && (_pendingStageInteractionQueue == null || _pendingStageInteractionQueue.Count == 0)
            && string.Equals(_pendingStageInteractionLine, stageLine, StringComparison.Ordinal))
        {
            _pendingStageInteractionLine = "";
            _pendingStageInteractionItems?.Clear();
        }
        if (pocket != null && ReferenceEquals(_sessionState.PocketDiscovery, pocket))
            _sessionState.PocketDiscovery = null;
        if (craftReveal != null)
        {
            _craftWorker?.ClearPendingRevealIfMatches(craftReveal);
            if (ReferenceEquals(_lastWakeAttemptedReveal, craftReveal))
            {
                _lastWakeAttemptedReveal = null;
                _craftWakeAttemptsForReveal = 0;
                _nextCraftWakeRetryAt = float.NegativeInfinity;
            }
        }

        RefreshRoomDynamicNotice();
        if (_sessionState.RoomDynamicNotice.Length == 0)
            _lastLoggedRoomNotice = "";
        CloseActiveTrialSessionBestEffort("turn_delivered");
    }

    [HideFromIl2Cpp]
    internal void CloseActiveTrialSessionBestEffort(string reason)
    {
        ActivePrivateTrialSession? existing;
        lock (TrialSessionLock)
        {
            existing = _activeTrialSession;
            _activeTrialSession = null;
        }
        if (existing == null || string.IsNullOrEmpty(existing.TrialId))
            return;
        LilithStageClient? client = _stageClient;
        if (client != null)
        {
            string tid = existing.TrialId;
            _ = Task.Run(async () =>
            {
                try { await client.CloseTrialAsync(tid, CancellationToken.None).ConfigureAwait(false); }
                catch { }
            });
        }
        NativeEventLog.Trace("room.trial_closed", "mod", "system", existing.RelativePath,
            $"trial_id={existing.TrialId};reason={reason};ops={existing.OpSeq}");
    }

    [HideFromIl2Cpp]
    internal void TryDispatchIdleImpulseFromB1(IdleImpulsePlan impulse)
    {
        bool craftBusy = _craftWorker?.IsBusy == true;
        if (string.Equals(impulse.Act, "craft", StringComparison.OrdinalIgnoreCase)
            && _lastStageInteractionAt > float.NegativeInfinity
            && (RuntimeClock() - _lastStageInteractionAt) < 120.0f)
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
        BridgeConfig cfg = owner.RequestConfig;
        if (!cfg.EmbodiedVerbsEnabled)
            return;
        SyncChoiceGateConfig();

        if (cfg.EmbodiedChoicesEnabled)
            owner.PresentChoicesHandler = plan => HandlePresentChoicesToolCall(owner, plan);
        if (allowAmbush && !owner.IsAutonomousImpulse && cfg.EmbodiedAmbushEnabled)
            owner.ScheduleAmbushHandler = (delay, note, fromImpulse) => HandleScheduleAmbushToolCall(delay, note, fromImpulse);
        if (cfg.EmbodiedWebForageEnabled && DeepSeekWebForage.IsSupportedDeepSeekProvider(cfg))
            owner.WebForageHandler = (args, ct) => _client.ExecuteWebForageAsync(owner.RequestConfig, args, ct);
        if (cfg.EmbodiedStageActEnabled)
            owner.StageActHandler = (args, ct) => ExecuteStageActOnMainThreadAsync(owner, args, ct);
        if (cfg.EmbodiedRoomEnabled)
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
        float now = RuntimeClock();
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
        token.ThrowIfCancellationRequested();
        if (owner.IsCancelled)
            return (ReviewContext.Serialize(new { status = "cancelled" }), null);
        if (!LilithRoomTool.AllowedForTurn(owner, args.Action))
            return (ReviewContext.Serialize(new { status = "not_executed", reason = "not_offered_in_this_turn" }), null);
        if (owner.IsOrdinaryParticipation && args.Action == "craft")
        {
            // Keep the same budget as idle crafts. A quiet turn never edits an
            // existing file on its own, even if the model supplied a path.
            if (args.Path.Length > 0 || !_idleLifeDirector.CanAcceptPiggybackImpulse(
                owner.RequestConfig, _sessionState.PocketDiscovery, DateTimeOffset.UtcNow, "craft", _craftQueue?.IsBusy == true)
                || owner.QuietStageBusy)
                return (ReviewContext.Serialize(new { status = "not_executed", reason = "quiet_craft_unavailable" }), null);
            args = args with { Path = $"creations/toy-{Guid.NewGuid():N}.html" };
        }
        bool allowsImages = DeepSeekModels.AllowsImages(owner.RequestConfig);
        string hint = owner.IsAutonomousImpulse ? "" : string.IsNullOrWhiteSpace(owner.ReviewCurrentText)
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
            openFolder: () => TryOpenLilithRoomFolder("lilith_tool", owner.IsAutonomousImpulse),
            onTextRead: read =>
            {
                if (!owner.IsCancelled && !token.IsCancellationRequested)
                    _sessionState.WorkingDesk.RecordRoomLookup(read);
            },
            previewAsync: (path, title, w, h, ct) =>
                HandleRoomStageToolCallAsync(room, path, title, w, h, present: false, ct, allowsImages, read =>
                {
                    if (!owner.IsCancelled && !ct.IsCancellationRequested)
                        _sessionState.WorkingDesk.RecordRoomLookup(read, preview: true);
                }),
            craftTurn: new CraftTurn(owner.IsAutonomousImpulse, owner.ConsumedCraftReveal != null),
            trialAsync: owner.RequestConfig.EmbodiedRoomTrialEnabled
                ? (trialArgs, tw, th, ct) => HandleRoomTrialToolCallAsync(owner, room, trialArgs, tw, th, allowsImages, ct)
                : null).ConfigureAwait(false);
        if (string.Equals(args.Action, "craft", StringComparison.OrdinalIgnoreCase)
            && res.Receipt.Contains("\"craft_started\"", StringComparison.Ordinal))
        {
            _idleLifeDirector.RecordExternalCraftActivity(DateTimeOffset.UtcNow);
        }
        NativeEventLog.Trace("room.call", "mod", "lilith", args.Action,
            $"quiet={owner.IsOrdinaryParticipation};autonomous={owner.IsAutonomousImpulse};image={res.Image != null}");
        return res;
    }

    [HideFromIl2Cpp]
    private string HandlePresentChoicesToolCall(DialogueRequest owner, LilithChoicePlan plan)
    {
        SyncChoiceGateConfig();
        float now = RuntimeClock();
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
        float now = RuntimeClock();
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
            _choiceGate.ObservePlayerTurn(RuntimeClock());
            if (_choiceDirector.IsAiChoiceActive)
                _choiceDirector.HandleDirectFreeInputOverride();
        }
    }

    [HideFromIl2Cpp]
    internal void OnInputCancelledForEmbodiedVerbs()
    {
        // If player dismissed choices by opening input and then cancelled via Esc without sending,
        // do not keep uncommitted TableFlipped feedback pinned to bind to an unrelated later message.
        if (_pendingChoiceStageFeedback.Length > 0 && _pendingChoiceFeedbackKind == ChoiceOutcomeKind.TableFlipped)
        {
            _lastDismissedChoiceNote = _pendingChoiceStageFeedback.Replace("[舞台反馈] ", "", StringComparison.Ordinal).Trim();
            _lastDismissedChoiceNoteAt = RuntimeClock();
            _pendingChoiceStageFeedback = "";
            _pendingChoiceFeedbackKind = ChoiceOutcomeKind.None;
            _pendingChoiceFeedbackAt = float.NegativeInfinity;
        }
    }

    [HideFromIl2Cpp]
    internal string ConsumeEmbodiedStageContext(bool isFormalPlayerSubmission, string userText = "")
    {
        float now = RuntimeClock();
        var parts = new List<string>();
        string consumedChoice = "";
        if (isFormalPlayerSubmission && _pendingChoiceStageFeedback.Length > 0)
        {
            bool expiredUncommitted = _pendingChoiceFeedbackKind == ChoiceOutcomeKind.TableFlipped
                && _pendingChoiceFeedbackAt > float.NegativeInfinity
                && (now - _pendingChoiceFeedbackAt) > 90.0f;
            if (!expiredUncommitted)
            {
                consumedChoice = _pendingChoiceStageFeedback;
                parts.Add(_pendingChoiceStageFeedback);
            }
            _pendingChoiceStageFeedback = "";
            _pendingChoiceFeedbackKind = ChoiceOutcomeKind.None;
            _pendingChoiceFeedbackAt = float.NegativeInfinity;
            _retryChoiceFeedback = "";
            _retryChoiceFeedbackUserText = "";
        }
        else if (isFormalPlayerSubmission && _retryChoiceFeedback.Length > 0)
        {
            if (string.Equals(MemoryStore.Clean(userText), _retryChoiceFeedbackUserText, StringComparison.Ordinal))
            {
                consumedChoice = _retryChoiceFeedback;
                parts.Add(_retryChoiceFeedback);
            }
            _retryChoiceFeedback = "";
            _retryChoiceFeedbackUserText = "";
        }
        if (_lastDismissedChoiceNote.Length > 0)
        {
            bool expiredDismissed = _lastDismissedChoiceNoteAt > float.NegativeInfinity
                && (now - _lastDismissedChoiceNoteAt) > 180.0f;
            if (!expiredDismissed)
                parts.Add("[轻量舞台状态] " + _lastDismissedChoiceNote);
            _lastDismissedChoiceNote = "";
            _lastDismissedChoiceNoteAt = float.NegativeInfinity;
        }
        _lastTurnConsumedChoiceFeedback = consumedChoice;
        return parts.Count == 0 ? "" : string.Join(Environment.NewLine, parts);
    }

    [HideFromIl2Cpp]
    internal void StageChoiceFeedbackForRetry(string feedback, string draftText)
    {
        if (string.IsNullOrWhiteSpace(feedback)) return;
        _retryChoiceFeedback = feedback;
        _retryChoiceFeedbackUserText = MemoryStore.Clean(draftText);
    }

    [HideFromIl2Cpp]
    internal void ClearRetryChoiceFeedback()
    {
        _retryChoiceFeedback = "";
        _retryChoiceFeedbackUserText = "";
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
            float now = RuntimeClock();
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
        float now = RuntimeClock();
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
                    if (batch.PrunedMissingPaths.Count > 0)
                    {
                        try { room.CommitPlayerChanges(batch); } catch { }
                    }
                    _pendingRoomChangeBatch = null;
                    RefreshRoomDynamicNotice();
                }
                else if (batch.PrunedMissingPaths.Count > 0)
                {
                    try { room.CommitPlayerChanges(batch); } catch { }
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
                    var poll = await clientRef.PollStatusAndEventsAsync(CancellationToken.None).ConfigureAwait(false);
                    var events = poll.Events;
                    if (poll.StatusKnown)
                    {
                        _mainThread.Enqueue(() =>
                        {
                            _activePresentedStageVisible = poll.WindowVisible;
                            if (poll.WindowVisible && poll.PresentedPath.Length > 0
                                && !string.Equals(_activePresentedStagePath, poll.PresentedPath, StringComparison.OrdinalIgnoreCase))
                            {
                                _activePresentedStagePath = poll.PresentedPath;
                                _activePresentedStageSha256 = "";
                            }
                            if (!poll.WindowVisible)
                            {
                                _activePresentedStagePath = "";
                                _activePresentedStageSha256 = "";
                            }
                        });
                    }
                    if (events.Count > 0)
                    {
                        var descriptions = new List<string>(events.Count);
                        foreach (var ev in events)
                        {
                            string desc = !string.IsNullOrWhiteSpace(ev.Detail)
                                ? ev.Detail.Trim()
                                : ev.Event.Trim();
                            if (desc.Length == 0) continue;
                            if (ev.Event == "visible_text_change") desc = "页面新增短文「" + desc + "」";
                            if (ev.DocumentPath.Length is > 0 and <= 160) desc = ev.DocumentPath + " · " + desc;
                            descriptions.Add(desc);
                        }
                        if (descriptions.Count > 0)
                        {
                            _mainThread.Enqueue(() =>
                            {
                                EnqueueStageInteractions(descriptions);
                                NativeEventLog.Trace("room.stage_interaction", "mod", "stage", "public page events",
                                    $"received={descriptions.Count};text_changes={events.Count(x => x.Event == "visible_text_change")}");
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
            // Only dialogue-origin completions keep the existing wake path.
            // A tool call by itself does not establish a promise to the player.
            if (pendingReveal != null && !pendingReveal.IsAutonomousIdle && !_craftWorker.IsBusy)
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
                    TryWakePendingCraftReveal(pendingReveal, now);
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
    internal bool TryWakePendingCraftReveal(PendingCraftReveal pendingReveal, float now)
    {
        if (pendingReveal == null || pendingReveal.IsAutonomousIdle || _craftWorker?.IsBusy == true
            || !ReferenceEquals(_craftWorker?.PeekPendingReveal(), pendingReveal))
            return false;
        if (!ReferenceEquals(_lastWakeAttemptedReveal, pendingReveal))
        {
            _lastWakeAttemptedReveal = pendingReveal;
            _craftWakeAttemptsForReveal = 0;
            _nextCraftWakeRetryAt = float.NegativeInfinity;
        }
        // Bounded wake budget: never retry every frame, and never discard pendingReveal before delivery!
        if (_craftWakeAttemptsForReveal >= 2 || now < _nextCraftWakeRetryAt)
            return false;

        bool dispatched = SubmitAutonomousImpulse(
            LilithCraftWorker.BuildCraftReadyContext(pendingReveal),
            "craft_ready",
            suppliedDiscovery: null,
            suppliedCraftReveal: pendingReveal);
        if (!dispatched)
        {
            _nextCraftWakeRetryAt = now + 15.0f;
            NativeEventLog.Trace("craft.reveal_wake_deferred", "mod", "system", pendingReveal.RelativePath, "reason=submit_blocked");
            return false;
        }
        _craftWakeAttemptsForReveal++;
        _nextCraftWakeRetryAt = now + 60.0f;
        NativeEventLog.Trace("craft.reveal_wake", "mod", "lilith", pendingReveal.RelativePath, "attempt=" + _craftWakeAttemptsForReveal);
        return true;
    }

    [HideFromIl2Cpp]
    private bool SubmitAutonomousImpulse(string reason, string kind, PocketDiscovery? suppliedDiscovery = null,
        PendingCraftReveal? suppliedCraftReveal = null)
    {
        if (_requestPending || _storyRecallInProgress)
        {
            NativeEventLog.Trace("meta.proactive.pending_blocked", "mod", "system",
                "autonomous impulse skipped because another request is pending", "kind=" + kind);
            return false;
        }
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
        SubmitRequest(_currentUserText, extraContext: proactiveExtra, userEventId: "", autonomousImpulse: true,
            suppliedDiscovery: suppliedDiscovery, suppliedCraftReveal: suppliedCraftReveal);
        return true;
    }

    [HideFromIl2Cpp]
    private bool TryPresentStagedChoices(ApiResult reply, bool waitForLineDone)
    {
        if (reply.DialogueRequest?.StagedChoicePlan is not { } plan)
            return false;
        reply.DialogueRequest.StagedChoicePlan = null;
        if (reply.DialogueRequest.IsCancelled || !MatchesConversationGeneration(reply))
            return false;

        SyncChoiceGateConfig();
        float now = RuntimeClock();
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
                _pendingChoiceFeedbackKind = ChoiceOutcomeKind.Clicked;
                _pendingChoiceFeedbackAt = RuntimeClock();
                if (LilithChoiceSession.BuildSceneEvent(resolution) is { } clickEv)
                    _sessionState.AddSceneEvent(clickEv);
                SubmitPlayerText(resolution.PlayerSubmissionText, reviewAuthorized: false, attachment: null,
                    skipProfileCapture: true, isStageChoiceClick: true);
                break;

            case ChoiceOutcomeKind.TableFlipped:
                _choiceGate.ObserveResponded();
                _pendingChoiceStageFeedback = resolution.StageContextNote;
                _pendingChoiceFeedbackKind = ChoiceOutcomeKind.TableFlipped;
                _pendingChoiceFeedbackAt = RuntimeClock();
                if (LilithChoiceSession.BuildSceneEvent(resolution) is { } flipEv)
                    _sessionState.AddSceneEvent(flipEv);
                break;

            case ChoiceOutcomeKind.TimedOut:
                _choiceGate.ObserveUnansweredTimeout();
                _lastDismissedChoiceNote = resolution.StageContextNote;
                _lastDismissedChoiceNoteAt = RuntimeClock();
                break;

            case ChoiceOutcomeKind.Cancelled:
                _lastDismissedChoiceNote = resolution.StageContextNote;
                _lastDismissedChoiceNoteAt = RuntimeClock();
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
        LilithRoomSandbox room, string path, string title, int width, int height, bool present, CancellationToken token,
        bool allowsImages = true, Action<RoomReadResult>? onPreviewLoaded = null)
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
            // A render never counts as reading or accepting an external draft.
            path = normRel;
        }

        if (_stageClient == null && StageRenderOverrideForTests == null)
            return (ReviewContext.Serialize(new { source = "lilith_room_airlock", status = "webview2_runtime_missing", meaning = "微舞台不可用，仅保留文件读写。" }), null);

        int resolvedW = StageAirlockPolicy.ClampStageWidth(width);
        int resolvedH = StageAirlockPolicy.ClampStageHeight(height);
        long myPresentSeq = present ? Interlocked.Increment(ref _stagePresentSeq) : 0;
        RoomReadResult preRead = room.ReadFile(path, markDraftReviewed: false);
        if (!present && !preRead.Ok)
            return (ReviewContext.Serialize(new { source = "lilith_room_airlock", action = "preview",
                status = preRead.Status, path, reason = preRead.Error, window_shown = false }), null);
        string preSha = preRead.Ok ? preRead.Sha256 : "";
        StageRenderResult render = StageRenderOverrideForTests != null
            ? await StageRenderOverrideForTests(path, title, resolvedW, resolvedH, present, token).ConfigureAwait(false)
            : (present
                ? await _stageClient!.PresentAsync(path, title, resolvedW, resolvedH, token).ConfigureAwait(false)
                : await _stageClient!.PreviewAsync(path, resolvedW, resolvedH, token).ConfigureAwait(false));

        RoomReadResult postRead = room.ReadFile(path, markDraftReviewed: false);
        string postSha = postRead.Ok ? postRead.Sha256 : "";
        bool loadedShaMismatch = !string.IsNullOrEmpty(render.LoadedBytesSha256)
            && ((!string.IsNullOrEmpty(preSha) && !string.Equals(render.LoadedBytesSha256, preSha, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(postSha) && !string.Equals(render.LoadedBytesSha256, postSha, StringComparison.OrdinalIgnoreCase)));
        bool diskChangedDuringRender = loadedShaMismatch || (preRead.Ok && (!postRead.Ok || !string.Equals(preSha, postSha, StringComparison.OrdinalIgnoreCase)));
        if (!present)
        {
            token.ThrowIfCancellationRequested();
            bool loaded = render.Ok && render.Status == "previewed";
            if (loaded && !diskChangedDuringRender) onPreviewLoaded?.Invoke(postRead);
            bool attach = loaded && !diskChangedDuringRender && allowsImages && render.PreviewCaptured
                && render.PreviewImage is { DataUrl.Length: > 0 };
            CraftBrief? brief = diskChangedDuringRender ? null : _craftWorker?.FindBriefChecked(path, preSha, postRead.Ok ? postRead.TextContent : null);
            string meaning = diskChangedDuringRender ? "预览期间文件变了，画面版本无法确认，未附图。"
                : !loaded ? "未能加载，未附图。可用 inspect 查看源文件。"
                : attach ? "仅附离屏加载的一帧，没有试按，也未向对方展示；首帧不代表后续互动或结局。"
                : "只有加载结果，未附图、未试按或展示。可用 inspect 查看源文件。";
            NativeEventLog.Trace("room.preview", "mod", "lilith", path,
                $"status={render.Status};window_shown=false;disk_changed={diskChangedDuringRender};js_errors={render.JsErrors.Length};frame_attached={attach};brief={brief != null};size={resolvedW}x{resolvedH}");
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock", action = "preview", status = render.Status, reason = render.Reason,
                path, file_sha256 = preSha, loaded_bytes_sha256 = render.LoadedBytesSha256, current_disk_sha256 = postSha, disk_changed_during_render = diskChangedDuringRender,
                preview_only = true, window_shown = false, player_interacted = false, input_sent = false,
                width = resolvedW, height = resolvedH, js_errors = render.JsErrors,
                preview_captured = render.PreviewCaptured, vision_attached = attach, craft_brief = brief, meaning
            }), attach ? render.PreviewImage : null);
        }
        bool staleCallback = myPresentSeq != Volatile.Read(ref _stagePresentSeq);

        bool windowShown = render.Ok && string.Equals(render.Status, "presented", StringComparison.Ordinal) && !staleCallback;
        if (windowShown)
        {
            _activePresentedStagePath = path;
            _activePresentedStageSha256 = preSha;
            _activePresentedStageVisible = true;
        }

        NativeEventLog.Trace("room.present", "mod", "lilith",
            path, $"status={render.Status};window_shown={windowShown};stale={staleCallback};disk_changed={diskChangedDuringRender};js_errors={render.JsErrors.Length};preview={render.PreviewCaptured};size={resolvedW}x{resolvedH}");

        string receipt = ReviewContext.Serialize(new
        {
            source = "lilith_room_airlock",
            status = render.Status,
            reason = render.Reason,
            path,
            file_sha256 = preSha,
            loaded_bytes_sha256 = render.LoadedBytesSha256,
            presented_sha256 = windowShown && !diskChangedDuringRender ? preSha : "",
            current_disk_sha256 = postSha,
            disk_changed_during_render = diskChangedDuringRender,
            stale_callback_ignored = staleCallback,
            fresh_instance_from_disk = true,
            private_trial_state_carried = false,
            written = postRead.Ok,
            preview_only = false,
            window_shown = windowShown,
            player_interacted = false,
            width = resolvedW,
            height = resolvedH,
            js_errors = render.JsErrors,
            preview_captured = render.PreviewCaptured,
            meaning = staleCallback ? "较早的展示回调晚到，未覆盖当前窗口状态。"
                : !windowShown ? "未确认浮窗展示成功。"
                : diskChangedDuringRender ? "已打开浮窗，但加载时文件变了，无法确认画面对应哪个版本。"
                : render.JsErrors.Length > 0 ? "已打开浮窗，加载时报告了脚本错误。"
                : $"已从磁盘初始状态重新打开桌角浮窗（{resolvedW}×{resolvedH}，不继承私下试用的内存状态）。本次展示结果不含对方的操作。"
        });
        return (receipt, windowShown && !diskChangedDuringRender ? render.PreviewImage : null);
    }

    [HideFromIl2Cpp]
    private static bool BaselinesMatchForTrial(RoomFileBaseline a, RoomFileBaseline b)
    {
        if (!a.Exists || !b.Exists) return false;
        if (!string.Equals(a.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
        if (a.FileIndex != 0 && b.FileIndex != 0 && (a.VolumeSerial != b.VolumeSerial || a.FileIndex != b.FileIndex))
            return false;
        return true;
    }

    [HideFromIl2Cpp]
    private async Task<(string Receipt, VisionImage? Preview)> HandleRoomTrialToolCallAsync(
        DialogueRequest owner, LilithRoomSandbox room, LilithRoomToolArgs args, int width, int height,
        bool allowsImages, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (owner.IsCancelled)
            return (ReviewContext.Serialize(new { source = "lilith_room_airlock", action = "trial", status = "cancelled", window_shown = false, input_dispatched = false }), null);

        string op = (args.TrialOp ?? "").Trim().ToLowerInvariant();

        if (op == "close")
        {
            ActivePrivateTrialSession? toClose;
            lock (TrialSessionLock)
            {
                if (_activeTrialSession == null || (!string.IsNullOrEmpty(args.TrialId) && !string.Equals(_activeTrialSession.TrialId, args.TrialId, StringComparison.Ordinal)))
                {
                    return (ReviewContext.Serialize(new
                    {
                        source = "lilith_room_airlock",
                        action = "trial",
                        trial_op = "close",
                        status = "trial_not_found",
                        trial_id = args.TrialId,
                        window_shown = false,
                        input_dispatched = false
                    }), null);
                }
                toClose = _activeTrialSession;
                _activeTrialSession = null;
            }
            if (_stageClient != null && StageTrialOverrideForTests == null)
                await _stageClient.CloseTrialAsync(toClose.TrialId, token).ConfigureAwait(false);
            NativeEventLog.Trace("room.trial_closed", "mod", "lilith", toClose.RelativePath, $"trial_id={toClose.TrialId};ops={toClose.OpSeq}");
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "trial",
                trial_op = "close",
                status = "trial_closed",
                trial_id = toClose.TrialId,
                path = toClose.RelativePath,
                window_shown = false,
                input_dispatched = false
            }), null);
        }

        if (_stageClient == null && StageTrialOverrideForTests == null)
        {
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "trial",
                trial_op = op,
                status = "webview2_runtime_missing",
                window_shown = false,
                input_dispatched = false,
                meaning = "微舞台不可用，无法打开离屏试用副本。"
            }), null);
        }

        if (op == "start")
        {
            // Private trial NEVER approves drafts/ (same non-approval rule as preview).
            if (!room.ResolveSafePath(args.Path, forWrite: false, out string fullPath, out string normRel, out string pathErr))
                return (ReviewContext.Serialize(new { source = "lilith_room_airlock", action = "trial", trial_op = "start", status = "rejected", reason = pathErr, window_shown = false, input_dispatched = false }), null);
            if (!LilithRoomSandbox.IsPresentablePath(normRel) || !File.Exists(fullPath))
                return (ReviewContext.Serialize(new { source = "lilith_room_airlock", action = "trial", trial_op = "start", status = "rejected", reason = "html_or_svg_file_not_found", path = normRel, window_shown = false, input_dispatched = false }), null);

            RoomFileBaseline preBaseline = room.CaptureBaseline(normRel);
            RoomReadResult preRead = room.ReadFile(normRel, markDraftReviewed: false);
            if (!preRead.Ok)
                return (ReviewContext.Serialize(new { source = "lilith_room_airlock", action = "trial", trial_op = "start", status = preRead.Status, reason = preRead.Error, path = normRel, window_shown = false, input_dispatched = false }), null);

            // Close any previous trial session cleanly before starting a fresh one.
            CloseActiveTrialSessionBestEffort("replaced_by_new_trial");

            int baselineWait = args.TrialWaitMs > 0 ? Math.Min(args.TrialWaitMs, 600) : 150;
            StageTrialResult tr = StageTrialOverrideForTests != null
                ? await StageTrialOverrideForTests(args with { Path = normRel, TrialOp = "start" }, width, height, token).ConfigureAwait(false)
                : await _stageClient!.StartTrialAsync(normRel, width, height, baselineWait, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            if (!tr.Ok)
            {
                string failMeaning = tr.Status == "host_unsupported"
                    ? "当前舞台宿主版本不支持私下试按（trial），可退回单帧 preview 或 inspect 查看源文件；未打开公开浮窗。"
                    : "未能启动私下离屏试用副本（" + tr.Status + "），未打开公开浮窗。";
                return (ReviewContext.Serialize(new
                {
                    source = "lilith_room_airlock",
                    action = "trial",
                    trial_op = "start",
                    status = tr.Status,
                    reason = tr.Reason,
                    path = normRel,
                    fallback_available = tr.Status == "host_unsupported" ? "preview" : "inspect",
                    window_shown = false,
                    input_dispatched = false,
                    vision_attached = false,
                    meaning = failMeaning
                }), null);
            }

            RoomFileBaseline postBaseline = room.CaptureBaseline(normRel);
            RoomReadResult postRead = room.ReadFile(normRel, markDraftReviewed: false);
            bool loadedMatchesPre = string.IsNullOrEmpty(tr.LoadedBytesSha256)
                || string.Equals(tr.LoadedBytesSha256, preBaseline.Sha256, StringComparison.OrdinalIgnoreCase);
            bool loadedMatchesPost = string.IsNullOrEmpty(tr.LoadedBytesSha256)
                || string.Equals(tr.LoadedBytesSha256, postBaseline.Sha256, StringComparison.OrdinalIgnoreCase);
            bool diskChanged = !BaselinesMatchForTrial(preBaseline, postBaseline) || !loadedMatchesPre || !loadedMatchesPost;
            if (diskChanged)
            {
                if (_stageClient != null && StageTrialOverrideForTests == null && !string.IsNullOrEmpty(tr.TrialId))
                    try { await _stageClient.CloseTrialAsync(tr.TrialId, CancellationToken.None).ConfigureAwait(false); } catch { }
                return (ReviewContext.Serialize(new
                {
                    source = "lilith_room_airlock",
                    action = "trial",
                    trial_op = "start",
                    status = "disk_changed_during_load",
                    reason = "file_changed_while_loading_trial",
                    path = normRel,
                    pre_disk_sha256 = preBaseline.Sha256,
                    loaded_bytes_sha256 = tr.LoadedBytesSha256,
                    current_disk_sha256 = postBaseline.Sha256,
                    recoverable = true,
                    window_shown = false,
                    input_dispatched = false,
                    vision_attached = false,
                    meaning = "加载期间磁盘文件发生了改动（或被改稿后还原/重建），已关闭旧副本并丢弃过期画面；可重新 trial(start) 加载最新磁盘版本。"
                }), null);
            }

            string effectiveLoadedSha = !string.IsNullOrEmpty(tr.LoadedBytesSha256) ? tr.LoadedBytesSha256 : postBaseline.Sha256;
            lock (TrialSessionLock)
            {
                _activeTrialSession = new ActivePrivateTrialSession
                {
                    TrialId = tr.TrialId,
                    OwnerRequestId = owner.Id,
                    RelativePath = normRel,
                    LoadedBytesSha256 = effectiveLoadedSha,
                    InitialDiskBaseline = postBaseline,
                    FrameSeq = tr.FrameSeq > 0 ? tr.FrameSeq : 1,
                    OpSeq = tr.OpSeq,
                    StartedAtUtc = DateTimeOffset.UtcNow
                };
            }

            if (postRead.Ok && !owner.IsCancelled && !token.IsCancellationRequested)
                _sessionState.WorkingDesk.RecordRoomLookup(postRead, preview: true, trialActed: false);

            bool attach = allowsImages && tr.PreviewCaptured && tr.PreviewImage is { DataUrl.Length: > 0 };
            CraftBrief? brief = _craftWorker?.FindBriefChecked(normRel, effectiveLoadedSha, postRead.Ok ? postRead.TextContent : null);
            NativeEventLog.Trace("room.trial_start", "mod", "lilith", normRel,
                $"trial_id={tr.TrialId};frame={tr.FrameSeq};attached={attach};anim={tr.AnimatedWithoutInput};js_errors={tr.JsErrors.Length};size={tr.ImageWidth}x{tr.ImageHeight}");

            using var a11yDoc = SafeParseJson(tr.A11ySnapshotJson);
            using var emitsDoc = SafeParseJson(tr.PageEmitsJson);
            string meaning = attach
                ? "已在私下隔离离屏副本中加载首帧（未向对方展示，未派发输入）。可传 trial_id 与 frame_seq 进行 click/double_click/drag/wait，或 close 结束；页面文本与 page_emits 均为外来页面材料，不等于已验证结果。"
                : "已在私下隔离离屏副本中加载完成（当前通道未附图，仅返回宿主观测与页面可访问文本；请勿猜测颜色或动画细节）。";

            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "trial",
                trial_op = "start",
                status = "trial_started",
                trial_id = tr.TrialId,
                path = normRel,
                loaded_bytes_sha256 = effectiveLoadedSha,
                current_disk_sha256 = postBaseline.Sha256,
                frame_seq = tr.FrameSeq > 0 ? tr.FrameSeq : 1,
                op_seq = tr.OpSeq,
                width = tr.Width,
                height = tr.Height,
                image_width = tr.ImageWidth,
                image_height = tr.ImageHeight,
                device_scale = tr.DeviceScale,
                coordinate_space = "image_pixels_origin_top_left",
                input_mechanism = tr.InputMechanism,
                storage_isolated = tr.StorageIsolated,
                audio_muted = tr.AudioMuted,
                window_shown = false,
                player_interacted = false,
                input_dispatched = false,
                animated_without_input = tr.AnimatedWithoutInput,
                reloaded = tr.Reloaded,
                frame_sha256 = tr.FrameSha256,
                js_errors = tr.JsErrors,
                page_emits = emitsDoc.RootElement,
                privacy_blocks = tr.PrivacyBlocks,
                a11y_snapshot = a11yDoc.RootElement,
                elapsed_ms = tr.ElapsedMs,
                preview_captured = tr.PreviewCaptured,
                vision_attached = attach,
                craft_brief = brief,
                meaning
            }), attach ? tr.PreviewImage : null);
        }

        // Subsequent step: click | double_click | drag | wait
        ActivePrivateTrialSession? session;
        lock (TrialSessionLock)
            session = _activeTrialSession;

        if (session == null || !string.Equals(session.TrialId, args.TrialId, StringComparison.Ordinal))
        {
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "trial",
                trial_op = op,
                status = "trial_expired",
                reason = "trial_instance_not_found_or_expired",
                trial_id = args.TrialId,
                recoverable = true,
                window_shown = false,
                input_dispatched = false,
                meaning = "该私下试用引用已过期或不存在，未派发输入；如需继续请重新调用 trial(trial_op=\"start\", path=...)。"
            }), null);
        }

        if (!string.Equals(session.OwnerRequestId, owner.Id, StringComparison.Ordinal))
        {
            CloseActiveTrialSessionBestEffort("cross_turn_ref_expired");
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "trial",
                trial_op = op,
                status = "trial_expired",
                reason = "trial_ref_expired_across_turns",
                trial_id = args.TrialId,
                recoverable = true,
                window_shown = false,
                input_dispatched = false,
                meaning = "上一轮的临时试用引用不能跨轮复用，未派发输入；请用 trial(trial_op=\"start\", path=...) 重新打开。"
            }), null);
        }

        if (session.UncertainTainted)
        {
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "trial",
                trial_op = op,
                status = "trial_tainted_uncertain",
                reason = "previous_action_outcome_uncertain_restart_required",
                trial_id = session.TrialId,
                recoverable = true,
                window_shown = false,
                input_dispatched = false,
                meaning = "上一步操作通信超时结果不确定，为防止重放副作用已锁定该实例；请重新 trial(start)。"
            }), null);
        }

        // Strict disk drift check BEFORE dispatching input — never click on an old frame against a newer file!
        RoomFileBaseline liveBaseline = room.CaptureBaseline(session.RelativePath);
        if (!BaselinesMatchForTrial(session.InitialDiskBaseline, liveBaseline)
            || !string.Equals(liveBaseline.Sha256, session.LoadedBytesSha256, StringComparison.OrdinalIgnoreCase))
        {
            string oldSha = session.LoadedBytesSha256;
            string relPath = session.RelativePath;
            CloseActiveTrialSessionBestEffort("disk_changed_before_step");
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "trial",
                trial_op = op,
                status = "stale_version",
                reason = liveBaseline.Exists ? "disk_changed_since_trial_start" : "file_deleted_since_trial_start",
                trial_id = args.TrialId,
                path = relPath,
                loaded_bytes_sha256 = oldSha,
                current_disk_sha256 = liveBaseline.Sha256,
                recoverable = true,
                window_shown = false,
                input_dispatched = false,
                meaning = "磁盘上的文件已相对试用加载时的版本发生变化（或已删除），已拒绝在旧帧上执行输入并关闭旧副本；可重新 trial(start) 查看最新版本。"
            }), null);
        }

        if (op != "wait" && args.TrialFrameSeq != session.FrameSeq)
        {
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "trial",
                trial_op = op,
                status = "stale_frame",
                reason = "frame_seq_mismatch",
                trial_id = session.TrialId,
                path = session.RelativePath,
                expected_frame_seq = session.FrameSeq,
                supplied_frame_seq = args.TrialFrameSeq,
                recoverable = true,
                window_shown = false,
                input_dispatched = false,
                meaning = $"传入的帧序号 {args.TrialFrameSeq} 已过期（当前最新帧为 {session.FrameSeq}），未派发输入；请基于最新帧重新定位。"
            }), null);
        }

        string opId = $"{session.TrialId}:op:{session.OpSeq + 1}";
        StageTrialResult step = StageTrialOverrideForTests != null
            ? await StageTrialOverrideForTests(args with { Path = session.RelativePath }, width, height, token).ConfigureAwait(false)
            : await _stageClient!.ActTrialAsync(
                session.TrialId, op, session.FrameSeq, opId,
                args.TrialX, args.TrialY, args.TrialToX, args.TrialToY, args.TrialWaitMs, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();

        if (step.InputUncertain)
        {
            lock (TrialSessionLock)
            {
                if (ReferenceEquals(_activeTrialSession, session))
                    session.UncertainTainted = true;
            }
            CloseActiveTrialSessionBestEffort("execution_uncertain");
            NativeEventLog.Trace("room.trial_uncertain", "mod", "system", session.RelativePath,
                $"trial_id={session.TrialId};op={op};reason={step.Reason}");
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "trial",
                trial_op = op,
                status = "execution_uncertain",
                reason = step.Reason,
                trial_id = session.TrialId,
                path = session.RelativePath,
                input_dispatched = "uncertain",
                auto_retried = false,
                recoverable = true,
                window_shown = false,
                vision_attached = false,
                meaning = "输入已发出但与宿主通信中断或超时，无法确认该步是否实际执行；程序没有自动重放，且已回收该副本。"
            }), null);
        }

        if (!step.Ok)
        {
            if (step.Status == "trial_expired")
                CloseActiveTrialSessionBestEffort("host_reported_expired");
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "trial",
                trial_op = op,
                status = step.Status,
                reason = step.Reason,
                trial_id = session.TrialId,
                path = session.RelativePath,
                frame_seq = session.FrameSeq,
                op_seq = session.OpSeq,
                recoverable = true,
                window_shown = false,
                input_dispatched = false,
                vision_attached = false
            }), null);
        }

        lock (TrialSessionLock)
        {
            if (ReferenceEquals(_activeTrialSession, session))
            {
                session.FrameSeq = step.FrameSeq > 0 ? step.FrameSeq : session.FrameSeq + 1;
                session.OpSeq = step.OpSeq > 0 ? step.OpSeq : session.OpSeq + 1;
            }
        }

        RoomFileBaseline afterStepBaseline = room.CaptureBaseline(session.RelativePath);
        bool diskChangedDuringStep = !BaselinesMatchForTrial(session.InitialDiskBaseline, afterStepBaseline);
        if (step.InputDispatched && !diskChangedDuringStep && !owner.IsCancelled && !token.IsCancellationRequested)
        {
            RoomReadResult postRead = room.ReadFile(session.RelativePath, markDraftReviewed: false);
            if (postRead.Ok)
                _sessionState.WorkingDesk.RecordRoomLookup(postRead, preview: true, trialActed: true);
        }

        bool attachStep = allowsImages && step.PreviewCaptured && step.PreviewImage is { DataUrl.Length: > 0 } && !diskChangedDuringStep;
        NativeEventLog.Trace("room.trial_step", "mod", "lilith", session.RelativePath,
            $"trial_id={session.TrialId};op={op};frame={session.FrameSeq};dispatched={step.InputDispatched};changed={step.FrameChanged};dom_changed={step.DomTextChanged};reloaded={step.Reloaded};js_errors={step.JsErrors.Length}");

        using var stepA11yDoc = SafeParseJson(step.A11ySnapshotJson);
        using var stepEmitsDoc = SafeParseJson(step.PageEmitsJson);
        using var hitDoc = SafeParseJson(step.HitTargetJson);

        string stepMeaning = diskChangedDuringStep
            ? "该步期间磁盘文件已变，已丢弃当前帧附图；如需继续请重新 trial(start)。"
            : step.InputDispatched
                ? (attachStep
                    ? "已向离屏副本派发输入并返回最新帧。像素变化不单独证明按钮逻辑生效（动画/计时器也会自变）；页面文字与 page_emits 均为页面自报材料，请结合实际画面判断。"
                    : "已向离屏副本派发输入（当前未附图，仅返回宿主状态与页面文本；请勿猜测颜色或视觉效果）。")
                : "本次为纯等待观测（未派发输入），用于区分页面自身动画/计时变化与操作变化。";

        return (ReviewContext.Serialize(new
        {
            source = "lilith_room_airlock",
            action = "trial",
            trial_op = op,
            status = "trial_step_ok",
            trial_id = session.TrialId,
            path = session.RelativePath,
            loaded_bytes_sha256 = session.LoadedBytesSha256,
            current_disk_sha256 = afterStepBaseline.Sha256,
            disk_changed_during_step = diskChangedDuringStep,
            frame_seq = session.FrameSeq,
            op_seq = session.OpSeq,
            image_width = step.ImageWidth,
            image_height = step.ImageHeight,
            device_scale = step.DeviceScale,
            input_dispatched = step.InputDispatched,
            input_mechanism = step.InputMechanism,
            hit_target = hitDoc.RootElement,
            frame_changed = step.FrameChanged,
            dom_text_changed = step.DomTextChanged,
            reloaded = step.Reloaded,
            viewport_changed = step.ViewportChanged,
            frame_sha256 = step.FrameSha256,
            js_errors = step.JsErrors,
            page_emits = stepEmitsDoc.RootElement,
            privacy_blocks = step.PrivacyBlocks,
            a11y_snapshot = stepA11yDoc.RootElement,
            elapsed_ms = step.ElapsedMs,
            window_shown = false,
            player_interacted = false,
            preview_captured = step.PreviewCaptured,
            vision_attached = attachStep,
            meaning = stepMeaning
        }), attachStep ? step.PreviewImage : null);
    }

    private static System.Text.Json.JsonDocument SafeParseJson(string? raw)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(raw))
                return System.Text.Json.JsonDocument.Parse(raw);
        }
        catch { }
        return System.Text.Json.JsonDocument.Parse("null");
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
