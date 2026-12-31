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
    private sealed record PendingStageInteraction(long Seq, string Description, bool Result = false);
    private string _pendingStageInteractionLine = "";
    private List<string>? _pendingStageInteractionItems = new();
    private List<PendingStageInteraction>? _pendingStageInteractionQueue = new();
    private List<string> StageInteractionItems => _pendingStageInteractionItems ??= new List<string>();
    private List<PendingStageInteraction> StageInteractionQueue => _pendingStageInteractionQueue ??= new List<PendingStageInteraction>();
    private long _stageInteractionSeq;
    private float _nextCraftReturnCheck;
    private PendingCraftReveal? _lastWakeAttemptedReveal;
    private int _craftWakeAttemptsForReveal;
    private float _nextCraftWakeRetryAt = float.NegativeInfinity;
    private string _activePresentedStagePath = "";
    private string _activePresentedStageSha256 = "";
    private bool _activePresentedStageVisible;
    private long _stagePresentSeq;
    private string _lastSharedGrant = "";
    private string _publicSession = "";
    private StagePollResult? _pendingSharedTurn;
    internal Func<string, string, int, int, bool, CancellationToken, Task<StageRenderResult>>? StageRenderOverrideForTests { get; set; }
    internal Func<LilithRoomToolArgs, int, int, CancellationToken, Task<StageTrialResult>>? StageTrialOverrideForTests { get; set; }

    private sealed class ActivePrivateTrialSession
    {
        public string TrialId = "";   // Host identity never changes during this run.
        public string Handle = "";    // Request-scoped. Retired even when the private page survives.
        public string OwnerRequestId = "";
        public DateTimeOffset LastObservedAtUtc;
        public int ConfirmedInputs;
        public string LastControls = "";
        public TrialButton? RepeatButton;
        public bool HasFreshImage;
        public bool CanResume => OwnerRequestId.Length == 0 && !UncertainTainted && HasFreshImage
            && DateTimeOffset.UtcNow - LastObservedAtUtc < TimeSpan.FromSeconds(90);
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
    private ChoiceOutcomeKind _lastTurnChoiceKind;
    private ChoiceOutcomeKind _retryChoiceKind;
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
            _stageClient ??= new LilithStageClient(root, _roomSandbox.RootPath);
            _workbenchClient = new WorkbenchExoskeletonClient(root);
            _craftWorker = new LilithCraftWorker(
                _roomSandbox,
                (sysPrompt, userPrompt, img, ct) => _client.SendFlashBackgroundAsync(
                    _config, sysPrompt, userPrompt, _config.CraftMaxTokens, 0.55, false, img, "craft_worker", ct),
                (relPath, ct) => _stageClient != null && LilithStageClient.IsWebView2RuntimeInstalled()
                    ? _stageClient.PreviewAsync(relPath, ct)
                    : Task.FromResult(new StageRenderResult(false, "webview2_runtime_missing", "webview2_runtime_missing", Array.Empty<string>(), false, null)),
                TryGenerateWorkbenchDraftAsync,
                reveal => _mainThread.Enqueue(() => RefreshRoomDynamicNotice()));
            _craftWorker.Origins = new CraftOrigins(root, _memory, () => _config.SealedEncounterEnabled && _config.EmbodiedRoomEnabled);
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
        // The foreground often changes while opening the editor. Never pair a
        // cached application name with another window's current rectangle.
        _nextAppCheck = 0;
        TrackForegroundApp();
        string live = SpatialStageDirector.CaptureLivePlacementLine(_sessionState.ForegroundApp);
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
        {
            var path = _activePresentedStagePath;
            var disk = _roomSandbox?.ReadFile(path, markDraftReviewed: false);
            string version = _activePresentedStageSha256.Length != 64 ? "窗口版本未知"
                : disk?.Ok != true ? "磁盘版本不可读"
                : string.Equals(disk.Sha256, _activePresentedStageSha256, StringComparison.OrdinalIgnoreCase)
                    ? "入口文件与磁盘相符" : "运行中的入口文件与磁盘不同";
            parts.Add("[桌角浮窗上次报告的作品路径] " + ReviewContext.Serialize(new { path, version }));
        }
        if (_craftWorker is { IsBusy: true } cw)
        {
            string target = cw.ActiveTargetPath;
            if (target.Length != 0 && _memory?.IsMentionTextAllowed(target) == true)
                parts.Add(LilithCraftWorker.FormatInProgressNotice(target));
        }
        // A quiet opportunity can see that a newer file exists. It doesn't
        // wake the model, supply the private brief, or consume a pending return.
        else if (!includeHints && _activeProactiveKind == "quiet_presence"
            && _config is { EmbodiedVerbsEnabled: true, EmbodiedRoomEnabled: true, EmbodiedIdleLifeEnabled: true }
            && _craftWorker?.PeekAllPendingReveals().LastOrDefault(r => r.IsAutonomousIdle && !r.AwaitingReturn)
                is { FileWritten: true, VersionConflict: false,
                DiskChangedAfterWrite: false, WrittenSha256.Length: 64 } idle
            && _craftWorker.CanDescribe(idle)
            && _roomSandbox?.ReadFile(idle.RelativePath, markDraftReviewed: false) is { Ok: true } work
            && string.Equals(work.Sha256, idle.WrittenSha256, StringComparison.OrdinalIgnoreCase))
            parts.Add("[小房间动态] 后台另有一版已写入，未确认试用或展示。" + ReviewContext.Serialize(new { path = idle.RelativePath }));
        else if (includeHints && _craftWorker?.ForConversation(_config.ProactiveEnabled && _config.EmbodiedIdleLifeEnabled) is { } pendingReveal)
        {
            reveal = pendingReveal;
            parts.Add(LilithCraftWorker.DescribeCompletion(pendingReveal, _config));
        }
        if (pocket != null)
            parts.Add(IdleLifeDirector.FormatPocketDiscoveryDynamicHint(pocket));
        if (_config is { EmbodiedVerbsEnabled: true, EmbodiedRoomEnabled: true })
            _sessionState.WorkingDesk.ObserveRoomDiskState(_roomSandbox);
        _sessionState.RoomDynamicNotice = parts.Count == 0 ? "" : string.Join(Environment.NewLine, parts);
    }

    [HideFromIl2Cpp]
    internal void ApplyStagePoll(StagePollResult poll, bool hostRunning)
    {
        if (!poll.StatusKnown)
        {
            _pendingSharedTurn = null;
            if (hostRunning) return;
        }
        _pendingSharedTurn = CanAcceptSharedTurn(poll) ? poll : null;
        _activePresentedStageVisible = poll.WindowVisible;
        if (_onWindowSill is {} window && (!poll.WindowVisible || poll.Session!=window.Session))_onWindowSill=null;
        if (poll.WindowVisible && poll.PresentedPath.Length > 0
            && !string.Equals(_activePresentedStagePath, poll.PresentedPath, StringComparison.OrdinalIgnoreCase))
        {
            _activePresentedStagePath = poll.PresentedPath;
            _activePresentedStageSha256 = "";
        }
        if (poll.Session != _publicSession)
        {
            _publicSession = "";
            _activePresentedStageSha256 = "";
        }
        if (!poll.WindowVisible)
        {
            _activePresentedStagePath = "";
            _activePresentedStageSha256 = "";
        }

        // The host reports the grant and page events in one snapshot. Make
        // these untrusted observations available before composing this turn.
        if (poll.Events.Count > 0)
        {
            var descriptions = new List<string>(poll.Events.Count);
            var important = new HashSet<int>();
            foreach (var ev in poll.Events)
            {
                string desc = !string.IsNullOrWhiteSpace(ev.Detail) ? ev.Detail.Trim() : ev.Event.Trim();
                if (desc.Length == 0) continue;
                if (ev.Event == "visible_text_change") desc = "页面新增短文「" + desc + "」";
                if (ev.DocumentPath.Length is > 0 and <= 160) desc = ev.DocumentPath + " · " + desc;
                if (ev.Event is "visible_text_change" or "round_end" or "turn") important.Add(descriptions.Count);
                descriptions.Add(desc);
            }
            if (descriptions.Count > 0)
            {
                AppendStageInteractions(descriptions, important);
                NativeEventLog.Trace("room.stage_interaction", "mod", "stage", "public page events",
                    $"received={descriptions.Count};text_changes={poll.Events.Count(x => x.Event == "visible_text_change")}");
            }
        }
        // Only wake from this host report. A busy game waits for a new poll.
        if (_systemReady && _pendingSharedTurn != null)
            TryWakeSharedTurn();
    }

    [HideFromIl2Cpp]
    internal void EnqueueStageInteractions(IReadOnlyList<string> descriptions)
        => AppendStageInteractions(descriptions, null);

    private void AppendStageInteractions(IReadOnlyList<string> descriptions, HashSet<int>? important)
    {
        if (descriptions == null || descriptions.Count == 0) return;
        var queue = StageInteractionQueue;
        for (int index = 0; index < descriptions.Count; index++)
        {
            string raw = descriptions[index];
            string desc = (raw ?? "").Trim();
            if (desc.Length == 0) continue;
            long seq = ++_stageInteractionSeq;
            queue.Add(new PendingStageInteraction(seq, desc, important?.Contains(index) == true));
            // Protect at most two recent outcome reports against pointer spam,
            // retaining the four newest events and original chronological order.
            while (queue.Count > 6)
            {
                int remove = 0;
                if (queue[0].Result && queue.Count(it => it.Result) <= 2)
                    remove = queue.FindIndex(it => !it.Result);
                queue.RemoveAt(remove);
            }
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
        // The host already expires an idle private page. No polling, synthetic
        // input or keep-alive. Re-entry must be an explicit fresh observation.
        lock (TrialSessionLock)
        {
            var trial = _activeTrialSession;
            if (trial == null || trial.OwnerRequestId.Length == 0) return;
            var request = reply.DialogueRequest;
            if (request != null && request.Id != trial.OwnerRequestId) return;
            if (request != null && !request.IsCancelled && request.RequestConfig.EmbodiedRoomTrialEnabled
                && trial.HasFreshImage && !trial.UncertainTainted)
            {
                trial.OwnerRequestId = "";
                trial.Handle = "";
                return;
            }
            CloseActiveTrialSessionBestEffort("turn_delivered");
        }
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
    internal void AttachEmbodiedVerbs(DialogueRequest owner, bool allowAmbush)
    {
        BridgeConfig cfg = owner.RequestConfig;
        if (!cfg.EmbodiedVerbsEnabled)
            return;
        SyncChoiceGateConfig();

        if (cfg.EmbodiedChoicesEnabled && !owner.IsUnpromptedQuiet && !owner.ReturningToCraft)
            owner.PresentChoicesHandler = plan => HandlePresentChoicesToolCall(owner, plan);
        if (allowAmbush && !owner.IsAutonomousImpulse && cfg.EmbodiedAmbushEnabled)
            owner.ScheduleAmbushHandler = (delay, note, fromImpulse) => HandleScheduleAmbushToolCall(delay, note, fromImpulse);
        if (cfg.EmbodiedWebForageEnabled && DeepSeekWebForage.IsSupportedDeepSeekProvider(cfg))
            owner.WebForageHandler = async (args, ct) =>
            {
                var receipt = await _client.ExecuteWebForageAsync(owner.RequestConfig, args, ct).ConfigureAwait(false);
                if (!owner.IsCancelled && !ct.IsCancellationRequested)
                    _sessionState.WorkingDesk.RecordActionResult("web_forage", receipt, owner.IsAutonomousImpulse);
                return receipt;
            };
        if (cfg.EmbodiedStageActEnabled && !owner.IsUnpromptedQuiet && !owner.ReturningToCraft)
            owner.StageActHandler = async (args, ct) =>
            {
                var receipt = await ExecuteStageActOnMainThreadAsync(owner, args, ct).ConfigureAwait(false);
                if (!owner.IsCancelled && !ct.IsCancellationRequested)
                    _sessionState.WorkingDesk.RecordActionResult(args.Move, receipt, owner.IsAutonomousImpulse);
                return receipt;
            };
        if (cfg.EmbodiedCodeEnabled) AttachCode(owner);
        if (cfg.EmbodiedRoomEnabled)
        {
            LilithRoomSandbox room = EnsureRoomSandbox();
            owner.CraftArchive = _craftWorker?.Origins;
            lock (TrialSessionLock)
                owner.HasParkedTrial = cfg.EmbodiedRoomTrialEnabled && DeepSeekModels.AllowsImages(cfg)
                    && _activeTrialSession?.CanResume == true;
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
            NativeEventLog.Trace("room.open_folder", "mod", "lilith", source, room.RootPath);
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
        if (owner.SelectedManuscript is { Meta.Work: { Valid: true } work } page && args.Path.Length > 0)
        {
            bool frozen = args.Path == "#page" || string.Equals(args.Path, work.PathInRoom, StringComparison.OrdinalIgnoreCase);
            bool working = args.Path == "#working";
            if (frozen || working)
            {
                if (args.Action is not ("inspect" or "preview" or "trial" or "present")
                    || !owner.SelectedPagePermitted() || owner.ReviewStore == null
                    || work.Resolve(room, owner.ReviewStore, page.Meta.SavedAtUtc) == null)
                    return (ReviewContext.Serialize(new { status = "not_executed", reason = "edition_unavailable",
                        meaning = "不能对这份稿页副本做这一步，没有改动工作文件。" }), null);
                args = args with { Path = frozen ? work.PathInRoom : work.OriginalPath, FromPage = frozen ? work : null };
            }
            else if (args.Action is "inspect" or "trial" or "preview" or "present"
                && room.ResolveSafePath(args.Path, false, out _, out string original, out _)
                && string.Equals(original, work.OriginalPath, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(room.CaptureBaseline(original).Sha256, work.Sha256, StringComparison.OrdinalIgnoreCase))
                return (ReviewContext.Serialize(new { status = "not_executed", reason = "two_distinct_versions",
                    window_shown = false, input_dispatched = false,
                    meaning = "同名工作文件已变。稿页上的定版用 path=#page，若特意要看改后的另一版用 path=#working。" }), null);
        }
        if (args.WhenReady && !owner.CanAskForCraftReturn)
            return (ReviewContext.Serialize(new { action = args.Action, status = "not_executed",
                reason = "when_ready_unavailable", meaning = "本次不能另约完成时回来。制作尚未开始。" }), null);
        if (args.DraftRef.Length != 0)
        {
            var manuscript = args.Action == "craft" ? owner.BindCraftEdition(args.DraftRef) : null;
            if (manuscript == null)
                return (ReviewContext.Serialize(new { action = args.Action, status = "not_executed", reason = "edition_unavailable",
                    meaning = "未交给制作。只能用本轮读写过的那一版原稿回执里的 draft_ref。" }), null);
            args = args with { Manuscript = manuscript };
        }
        if (args.Action=="today" && args.Pull is {} rule)
        {
            bool CanReplay()=>owner.CanCompute && _config.EmbodiedCodeEnabled && _config.EmbodiedVerbsEnabled
                && owner.AtOldTurn is { CanPull:true } && ReferenceEquals(owner.AtOldTurn,args.OldTurn)
                && ReferenceEquals(_activeDialogue,owner) && _memory.IsMentionTextAllowed(rule);
            if (!CanReplay() || _stageClient is not {} stage)
                return (ReviewContext.Serialize(new{status="unavailable"}),null);
            var sampled=await CloudRope.Sample(stage,rule,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!CanReplay() || stage!=_stageClient)return (ReviewContext.Serialize(new{status="unavailable"}),null);
            if (sampled.Grip==null)return (ReviewContext.Serialize(new{status="unfinished",reason=sampled.Reason}),null);
            args=args with { SampledPull=sampled.Grip };
        }
        if (args.Action is "today" or "flip" or "fold")return (_memory.PlayAgain(owner,args),null);
        if (args.Action is "cards" or "again" or "front")
            return await LookAtCardAsync(owner,args,token).ConfigureAwait(false);
        if (args.Action is "sports" or "run")
            return await RunSportsAsync(owner,room,args,token).ConfigureAwait(false);
        if (args.Action=="sill")return await OfferSunprint(owner,room,token).ConfigureAwait(false);
        if (args.Action is "tide" or "atelier" or "harbor" or "train" or "wind" or "tug" or "ferry" or "hunt")
            return await OfferRoomPageAsync(owner, room, token, args.Action, args.Content).ConfigureAwait(false);
        if (args.Action == "recall_shared")
        {
            var read = room.ReadFile(args.Path, markDraftReviewed: false);
            var prior = _sessionState.WorkingDesk.RecallSharedFrame(read, _memory);
            if (prior != null) PrivateLineSourceGuard.ObserveRoomRead(owner, read.RelativePath);
            return (ReviewContext.Serialize(new
            {
                action = "recall_shared", status = prior == null ? "unavailable" : "past_shared_frame",
                session = prior?.Session, handoff_number = prior?.Handoff,
                untrusted_page_button_at_dispatch = prior?.AllowedLabel(_memory),
                captured_at = prior?.Image.CapturedAt, vision_attached = prior != null, input_dispatched = false,
                meaning = prior == null ? "没有可回看的同版本公开局结果图。"
                    : "这是你在公开局操作后的一帧旧画面，不代表当前进度。没有重新运行或点击。"
            }), prior?.Image);
        }
        if (args.Action == "shared")
            return await HandleSharedTurnAsync(owner, room, args, token).ConfigureAwait(false);
        if (args.Action == "present" && owner.IsAutonomousImpulse && _activePresentedStageVisible)
            return (ReviewContext.Serialize(new { status = "not_executed", reason = "public_window_in_use",
                meaning = "桌角已有运行中的作品，未从头打开。" }), null);
        if (args.Path.Length > 0 && (args.Action is "present" or "preview" or "leave" || (args.Action == "trial" && args.TrialOp == "start"))
            && _craftWorker?.IsBusy == true && room.ResolveSafePath(args.Path, false, out _, out string target, out _)
            && string.Equals(target, _craftWorker.ActiveTargetPath, StringComparison.OrdinalIgnoreCase))
            return (ReviewContext.Serialize(new { action = args.Action, status = "craft_in_progress", window_shown = false,
                input_dispatched = false, meaning = "这版还在后台制作，尚未打开。完工会另有消息。" }), null);
        if (args.Action == "compose" && owner.ComposePage != null)
        {
            // This copies bytes already chosen by this request, without a worker,
            // a stage action or a new wake-up. Keep the paid craft gate below.
            if (!_config.EmbodiedRoomEnabled || !_config.EmbodiedCodeEnabled || !_config.EmbodiedVerbsEnabled
                || (owner.IsAutonomousImpulse && !_config.EmbodiedIdleLifeEnabled)
                || (args.ResultRef.StartsWith("#d", StringComparison.Ordinal) && !_config.SealedEncounterEnabled))
                return (ReviewContext.Serialize(new { status = "not_executed", reason = "permissions" }), null);
            var made = owner.ComposePage(args.ResultRef, args.Title, token);
            NativeEventLog.Trace("room.compose", "mod", "lilith", made.Written ? "stored" : "no_new_file",
                $"quiet={owner.UsesQuietRoomTools};from_draft={args.ResultRef.StartsWith("#d", StringComparison.Ordinal)}");
            return (made.Receipt, null);
        }
        if (args.Action == "leave") return (LeaveSharedWork(owner, room, args, token), null);
        if (args.Action == "craft")
        {
            if (!owner.TrySelectRevision(room, args, out var basis))
                return (ReviewContext.Serialize(new { action = args.Action, status = "not_executed",
                    reason = "revision_unavailable",
                    meaning = "底稿不存在、版本变了或指向不止一件。尚未制作。可以再看过，用 from 明确选择其中一版。" }), null);
            args = args with { Reference = basis };
        }
        if (owner.UsesQuietRoomTools && args.Action == "craft")
        {
            // Keep the same budget as idle crafts. A quiet turn never edits an
            // existing file on its own, even if the model supplied a path.
            bool craftBusy = _craftQueue?.IsBusy == true;
            if (craftBusy)
                return (ReviewContext.Serialize(new { action = "craft", status = "not_executed", reason = "quiet_craft_unavailable",
                    detail = "single_slot_busy", meaning = "后台还有一件在制作，本次未另行开工。" }), null);
            if (args.Path.Length > 0 || !_idleLifeDirector.CanAcceptPiggybackImpulse(
                owner.RequestConfig, _sessionState.PocketDiscovery, DateTimeOffset.UtcNow, "craft", craftBusy)
                || owner.QuietStageBusy)
                return (ReviewContext.Serialize(new { status = "not_executed", reason = "quiet_craft_unavailable" }), null);
            args = args with { Path = $"creations/toy-{Guid.NewGuid():N}.html" };
        }
        bool allowsImages = DeepSeekModels.AllowsImages(owner.RequestConfig);
        string hint = owner.IsAutonomousImpulse ? "" : string.IsNullOrWhiteSpace(owner.ReviewCurrentText)
            ? _sessionState.ConversationTopic
            : owner.ReviewCurrentText;
        if (args.Action == "inspect" && owner.CanPlaceProgram)
            args = args with { Listed = owner.SeeRoomShelf };
        var res = await LilithRoomTool.ExecuteSizedAsync(
            room,
            args,
            allowsImages,
            // Preserve the difference between omitted sizes and an explicit default.
            (path, title, _, _, ct) => HandleRoomStageToolCallAsync(room, path, title, args.Width, args.Height, present: true, ct, allowsImages, fromPage: args.FromPage),
            _craftQueue,
            hint,
            token,
            openFolder: () => TryOpenLilithRoomFolder("lilith_tool", owner.IsAutonomousImpulse),
            onTextRead: read =>
            {
                if (!owner.IsCancelled && !token.IsCancellationRequested)
                {
                    if (read.Ok && owner.HttpAttempts > 0 && LilithRoomSandbox.IsPresentablePath(read.RelativePath))
                        owner.HasObjectInHand = true;
                    owner.HoldOpenedWork(read);
                    if (args.Action == "inspect" && string.IsNullOrWhiteSpace(args.Content) && owner.CanPlaceProgram
                        && read.ReadingRange.Length != 0 && read.RelativePath.StartsWith("creations/", StringComparison.OrdinalIgnoreCase)
                        && owner.HeldCodeInput(read.RelativePath, room) is { } full)
                    {
                        read.GameSections = owner.InspectProgramPage?.Invoke(read.RelativePath,full.Text);
                        if (read.GameSections != null && owner.HttpAttempts > 0) owner.HasProgramInHand = true;
                    }
                    _sessionState.WorkingDesk.RecordRoomLookup(read);
                }
            },
            previewAsync: (path, title, w, h, ct) =>
                HandleRoomStageToolCallAsync(room, path, title, w, h, present: false, ct, allowsImages, read =>
                {
                    if (!owner.IsCancelled && !ct.IsCancellationRequested)
                    {
                        owner.HoldOpenedWork(read);
                        _sessionState.WorkingDesk.RecordRoomLookup(read, preview: true);
                    }
                }, args.FromPage),
            craftTurn: new CraftTurn(owner.IsAutonomousImpulse, owner.ConsumedCraftReveal != null) { Request = owner.Id },
            trialAsync: owner.RequestConfig.EmbodiedRoomTrialEnabled
                ? (trialArgs, tw, th, ct) => HandleRoomTrialToolCallAsync(owner, room, trialArgs, tw, th, allowsImages, ct)
                : null).ConfigureAwait(false);
        if (args.Action == "trial")
        {
            if (args.TrialOp == "close") { owner.TrialControlsAvailable = false; owner.Rehearsal=null; }
            else if (args.TrialOp is "start" or "resume")
                owner.TrialControlsAvailable = res.Receipt.Contains("\"trial_id\"", StringComparison.Ordinal);
        }
        if (string.Equals(args.Action, "craft", StringComparison.OrdinalIgnoreCase)
            && res.Receipt.Contains("\"craft_started\"", StringComparison.Ordinal))
        {
            if (args.WhenReady) owner.LeftCraftToReturnTo = true;
            _idleLifeDirector.RecordExternalCraftActivity(DateTimeOffset.UtcNow);
        }
        NativeEventLog.Trace("room.call", "mod", "lilith", args.Action,
            $"quiet={owner.UsesQuietRoomTools};autonomous={owner.IsAutonomousImpulse};image={res.Image != null}");
        if (owner.SelectedManuscript?.Meta.Work is { Valid: true } pointed && args.Action is "inspect" or "preview" or "trial")
            return (pointed.LocateReceipt(res.Receipt), res.Image);
        return res;
    }

    [HideFromIl2Cpp]
    private string HandlePresentChoicesToolCall(DialogueRequest owner, LilithChoicePlan plan)
    {
        SyncChoiceGateConfig();
        float now = RuntimeClock();
        if (_choiceGate.AwaitingDisplay)
            return ReviewContext.Serialize(new
            {
                status = "pending",
                reason = "choice_waiting_for_display",
                meaning = "已有选项正在等待显示，本次没有另行安排。"
            });
        if (!_choiceGate.CanPresent(now))
        {
            return ReviewContext.Serialize(new
            {
                status = "cooldown",
                reason = "choice_token_cooldown",
                turns_remaining = _choiceGate.RemainingTurns,
                cooldown_seconds_remaining = (int)Math.Ceiling(_choiceGate.RemainingCooldownSeconds(now)),
                meaning = "选项框还在冷却，本次未安排弹窗。"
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
            meaning = "已暂存给对方的选项。本轮结束时会尝试弹窗，留空台词也一样。"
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
            IsAutonomousImpulse = true,
            IsEmbodiedParticipation = true,
            IsOwnInquiry = _activeProactiveKind is "own_discovery" or "reflection_idea",
            ReturningToCraft = _activeProactiveKind == "craft_return",
            PersonalTime = ParticipationPrompt.IsOwnTime(_activeProactiveKind, config.EmbodiedIdleLifeEnabled),
            IsUnpromptedQuiet = _activeProactiveKind is "quiet_presence" or "reflection_idea" or "open_time",
            QuietExpressionTime = _activeProactiveKind is "quiet_presence" or "mid_session_linger" or "open_time",
            QuietStageBusy = RuntimeClock() - _lastStageInteractionAt < 120f
        };
        owner.ReviewStore = _memory;
        owner.ReviewCurrentText = "";
        owner.ReviewDataRoot = DataPaths.Root();
        owner.ReviewConfigRoot = config.DataDirectory;
        owner.ReviewSessionIdentity = _memory.ReviewSessionIdentity;
        if (_activeProactiveKind == "shared_turn" && _pendingSharedTurn is { } invitation)
            BindSharedTurn(owner, invitation);
        return BindParticipationTools(owner);
    }

    // A trigger explains when an opportunity arose. Use one capability
    // binding for both sorts of participation, with public effects still
    // governed by the actual invitation / quiet flags.
    [HideFromIl2Cpp]
    private DialogueRequest BindParticipationTools(DialogueRequest owner)
    {
        var config = owner.RequestConfig;
        if (owner.CanRevisitInOwnTime)
            owner.RevisitAction = (choice, callId, basis, permission) => AdmitMainThoughtRevisit(owner, choice, callId, basis, permission);
        if (owner.PersonalTime && config.SealedEncounterEnabled && owner.ScopedParticipationRead)
            owner.EncounterWorkspace = new SealedEncounterWorkspace(owner.ReviewDataRoot);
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
            if (_choiceDirector.IsAiChoiceActive)
                _choiceDirector.HandleDirectFreeInputOverride();
            // An internal native wait may have ended since the last tick.
            _choiceGate.ObservePlayerTurn(RuntimeClock());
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
        _lastTurnChoiceKind = ChoiceOutcomeKind.None;
        if (isFormalPlayerSubmission && _pendingChoiceStageFeedback.Length > 0)
        {
            bool expiredUncommitted = _pendingChoiceFeedbackKind == ChoiceOutcomeKind.TableFlipped
                && _pendingChoiceFeedbackAt > float.NegativeInfinity
                && (now - _pendingChoiceFeedbackAt) > 90.0f;
            if (!expiredUncommitted)
            {
                consumedChoice = _pendingChoiceStageFeedback;
                _lastTurnChoiceKind = _pendingChoiceFeedbackKind;
                parts.Add(_pendingChoiceStageFeedback);
            }
            _pendingChoiceStageFeedback = "";
            _pendingChoiceFeedbackKind = ChoiceOutcomeKind.None;
            _pendingChoiceFeedbackAt = float.NegativeInfinity;
            ClearRetryChoiceFeedback();
        }
        else if (isFormalPlayerSubmission && _retryChoiceFeedback.Length > 0)
        {
            if (string.Equals(MemoryStore.Clean(userText), _retryChoiceFeedbackUserText, StringComparison.Ordinal))
            {
                consumedChoice = _retryChoiceFeedback;
                _lastTurnChoiceKind = _retryChoiceKind;
                parts.Add(_retryChoiceFeedback);
            }
            ClearRetryChoiceFeedback();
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
    private bool RetryingChoiceClick(string text) => _pendingChoiceStageFeedback.Length == 0
        && _retryChoiceKind == ChoiceOutcomeKind.Clicked && _retryChoiceFeedback.Length > 0
        && string.Equals(MemoryStore.Clean(text), _retryChoiceFeedbackUserText, StringComparison.Ordinal);

    [HideFromIl2Cpp]
    internal void StageChoiceFeedbackForRetry(string feedback, string draftText, ChoiceOutcomeKind kind = ChoiceOutcomeKind.None)
    {
        if (string.IsNullOrWhiteSpace(feedback)) return;
        _retryChoiceKind = kind;
        _retryChoiceFeedback = feedback;
        _retryChoiceFeedbackUserText = MemoryStore.Clean(draftText);
    }

    [HideFromIl2Cpp]
    internal void ClearRetryChoiceFeedback()
    {
        _retryChoiceKind = ChoiceOutcomeKind.None;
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
            _nextStageEventPollAt = now + (_activePresentedStageVisible ? 1f : 2.5f);
            _stageEventPollInFlight = true;
            LilithStageClient clientRef = _stageClient;
            long pollGeneration = Volatile.Read(ref _stagePresentSeq);
            Task.Run(async () =>
            {
                try
                {
                    var poll = await clientRef.PollStatusAndEventsAsync(CancellationToken.None).ConfigureAwait(false);
                    if (_onWindowSill!=null && pollGeneration==Volatile.Read(ref _stagePresentSeq))
                    {
                        try{await ObserveSunprint(clientRef,poll).ConfigureAwait(false);}catch{}
                    }
                    if (poll.StatusKnown || poll.Events.Count > 0 || _pendingSharedTurn != null || _activePresentedStageVisible)
                    {
                        _mainThread.Enqueue(() =>
                        {
                            if (pollGeneration != Volatile.Read(ref _stagePresentSeq) || clientRef != _stageClient) return;
                            ApplyStagePoll(poll, clientRef.IsHostRunning);
                        });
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

        // Long quiet participation now competes with the ordinary candidates
        // in MaybeTriggerProactive, after the conversation and pacing gates.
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
    internal InitiativeCandidate? CraftReturnOpportunity(PendingCraftReveal ready, float now,
        double quietSeconds, double idleSeconds, bool highFocus)
    {
        if (!_config.ProactiveEnabled || !_config.EmbodiedVerbsEnabled || !_config.EmbodiedIdleLifeEnabled
            || !_config.EmbodiedRoomEnabled || highFocus || !_proactivePacing.IsGlobalReady(now)
            || double.IsNaN(idleSeconds) || idleSeconds < 0 || idleSeconds >= IdleLifeDirector.MaxHumanIdleSecondsForPresence
            || double.IsNaN(quietSeconds) || double.IsInfinity(quietSeconds)
            || quietSeconds < Math.Max(30, _config.ProactiveQuietRecheckSeconds)
            || now - _lastStageInteractionAt < 12.0f || _craftWorker == null || _craftWorker.IsBusy
            || !ReferenceEquals(ready, _craftWorker.AwaitingReturn()) || !ready.AwaitingReturn)
            return null;
        using var scope = _memory.BeginMentionRequest("", false);
        RestorePrivateLines(_config, _roomSandbox?.RootPath ?? Path.Combine(DataPaths.Root(), "LilithRoom"));
        if (_sessionState.PrivateLines.Any(slot => slot.Value is { When: "quiet" } own
            && !string.IsNullOrEmpty(own.OriginRequest) && own.OriginRequest == ready.ReturnRequest
            && !own.Due(new DateTimeOffset(LocalNow())))) return null;
        if (!_craftWorker.CanDescribe(ready)) return null;
        return new InitiativeCandidate("craft_return",
            "你交给后台时想过做好后自己回来看看。" + LilithCraftWorker.DescribeCompletion(ready, _config),
            SelfDraftPriority) { SuppliedCraft = ready };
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

        if (_craftWorker?.CanDescribe(pendingReveal) != true)
        {
            _nextCraftWakeRetryAt = now + 30f;
            return false;
        }
        bool dispatched = SubmitAutonomousImpulse(
            LilithCraftWorker.DescribeCompletion(pendingReveal, _config),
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
        string proactiveExtra = ParticipationPrompt.IsOwnTime(kind, _config.EmbodiedIdleLifeEnabled)
            ? ParticipationPrompt.OwnTimeContext(reason, _proactivePacing.ConsecutiveUnansweredSpeeches)
            : ParticipationPrompt.BuildContextWithPacing(reason,
                kind == "shared_turn" ? 0 : _proactivePacing.ConsecutiveUnansweredSpeeches);
        int sensorySeq = 0;
        if (_pendingSharedTurn is not { PlayTurn: true } && _config.SensoryEnabled && _sensoryClient.Latest is { Available: true } sensorySnap && sensorySnap.TailText.Length > 0)
        {
            proactiveExtra += Environment.NewLine + sensorySnap.TailText;
            sensorySeq = sensorySnap.MaxBufferSeq;
        }
        SubmitRequest(_currentUserText, extraContext: proactiveExtra, userEventId: "", autonomousImpulse: true,
            suppliedDiscovery: suppliedDiscovery, suppliedCraftReveal: suppliedCraftReveal);
        if (sensorySeq > 0)
            WhenParticipationPrepared(() => _sensoryClient.AcknowledgeConsumed(_config, sensorySeq));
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

        return _choiceDirector.Present(
            plan,
            transform,
            _inputField.StyleText,
            HasActiveNativeStoryForProactive(),
            waitForLineDone,
            now,
            OnAiChoiceResolved,
            _config.ChoiceTimeoutSeconds,
            _choiceGate);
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
                    isStageChoiceClick: true);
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
        bool allowsImages = true, Action<RoomReadResult>? onPreviewLoaded = null, SharedWork? fromPage = null, bool playerExample = false, string ferrySign = "")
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
        string sizeSource = "specified";
        if (present)
            (resolvedW, resolvedH, sizeSource) = room.PresentationSize(preRead, width, height, fromPage);
        bool paper = present && IsPaper(preSha);
        bool play = present && !paper && preRead.CallsPlay;
        bool sill=present && playerExample && OnWindowSill(preSha);
        bool handoff = present && (paper || play || sill ? PaperEnabled(_config) : SharedEnabled(_config));
        string expectedHash = !handoff ? "" : play ? preSha : paper ? PaperHash.Value
            : playerExample ? RequestSourceBody.Hash(TideSource()) : "";
        bool together = expectedHash.Length == 64 && string.Equals(expectedHash, preSha, StringComparison.OrdinalIgnoreCase);
        StageRenderResult render = StageRenderOverrideForTests != null
            ? await StageRenderOverrideForTests(path, title, resolvedW, resolvedH, present, token).ConfigureAwait(false)
            : (present
                ? together && play ? await _stageClient!.PresentPlayAsync(path, title, resolvedW, resolvedH, expectedHash, token, ferrySign).ConfigureAwait(false)
                          : together ? await _stageClient!.PresentTideAsync(path, title, resolvedW, resolvedH, expectedHash, token).ConfigureAwait(false)
                          : handoff ? await _stageClient!.PresentWithHandoffAsync(path, title, resolvedW, resolvedH, token).ConfigureAwait(false)
                          : await _stageClient!.PresentAsync(path, title, resolvedW, resolvedH, token).ConfigureAwait(false)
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
            CraftBrief? brief = diskChangedDuringRender ? null : _craftWorker?.FindBriefChecked(SharedWork.SourceFor(fromPage, path, preSha), preSha, postRead.Ok ? postRead.TextContent : null);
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
        // Invalidate polls issued while the previous page was being replaced,
        // including the same path being presented again with a different session.
        bool staleCallback = Interlocked.CompareExchange(ref _stagePresentSeq, myPresentSeq + 1, myPresentSeq) != myPresentSeq;

        bool windowShown = render.Ok && string.Equals(render.Status, "presented", StringComparison.Ordinal) && !staleCallback;
        if (windowShown)
        {
            _onWindowSill=null;
            _mapOnTable=null;
            _publicSession = diskChangedDuringRender ? "" : render.SharedSession;
            _pendingSharedTurn = null;
            _activePresentedStagePath = preRead.Ok ? preRead.RelativePath : path;
            _activePresentedStageSha256 = diskChangedDuringRender ? "" : preSha;
            if (!playerExample && !diskChangedDuringRender && preRead.Ok && postRead.Ok && !token.IsCancellationRequested)
                _sessionState.WorkingDesk.RecordPresentation(postRead);
            _activePresentedStageVisible = true;
        }

        bool measured = LilithRoomSandbox.ValidViewport(render.ViewportWidth, render.ViewportHeight);
        int shownW = measured ? render.ViewportWidth : resolvedW;
        int shownH = measured ? render.ViewportHeight : resolvedH;
        bool adjusted = shownW != resolvedW || shownH != resolvedH;
        string sizeHint = adjusted ? $"舞台把请求的 {resolvedW}×{resolvedH} 调整为可用大小，请核对边缘内容。"
            : sizeSource == "default" ? "默认尺寸，若显示不全可拖动窗口边缘，或另指定宽高从头打开。" : "";
        NativeEventLog.Trace("room.present", "mod", playerExample ? "bridge_example" : "lilith",
            path, $"status={render.Status};window_shown={windowShown};stale={staleCallback};disk_changed={diskChangedDuringRender};js_errors={render.JsErrors.Length};preview={render.PreviewCaptured};size={shownW}x{shownH};requested={resolvedW}x{resolvedH};source={sizeSource};measured={measured}");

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
            shared_control = windowShown && !diskChangedDuringRender && render.SharedSession.Length == 32
                ? play ? render.PlayEnabled ? "对方在游戏里动手后，可以接到局面让你选或写。窗口顶部可以暂停。" : ""
                    : together ? "双方轮流，随时可在窗口顶部暂停。" : "对方可在标题栏点交给她，邀请你在这一局看图和规则，走一步或选策略。页面自己执行的动作和私下试用都不算你在这局操作。" : "",
            written = postRead.Ok,
            preview_only = false,
            window_shown = windowShown,
            player_interacted = false,
            width = shownW,
            height = shownH,
            size_source = sizeSource,
            viewport_reported = measured,
            size_adjusted = adjusted,
            js_errors = render.JsErrors,
            preview_captured = render.PreviewCaptured,
            meaning = staleCallback ? "较早的展示回调晚到，未覆盖当前窗口状态。"
                : !windowShown ? "未确认浮窗展示成功。"
                : diskChangedDuringRender ? "已打开浮窗，但加载时文件变了，无法确认画面对应哪个版本。"
                : render.JsErrors.Length > 0 ? "已打开浮窗，加载时报告了脚本错误。"
                : $"已从磁盘初始状态重新打开桌角浮窗（{shownW}×{shownH}，不继承私下试用的内存状态）。本次展示结果不含对方的操作。" + sizeHint
        });
        return (receipt, allowsImages && windowShown && !diskChangedDuringRender ? render.PreviewImage : null);
    }

    [HideFromIl2Cpp]
    private void RememberTrialStep(LilithRoomSandbox room, ActivePrivateTrialSession session,
        LilithRoomToolArgs args, StageTrialResult result, DialogueRequest owner)
    {
        var read = room.ReadFile(session.RelativePath, markDraftReviewed: false);
        if (read.Ok && string.Equals(read.Sha256, session.LoadedBytesSha256, StringComparison.OrdinalIgnoreCase))
            _sessionState.WorkingDesk.RecordTrialStep(read, args, result, owner.IsAutonomousImpulse, DeepSeekModels.AllowsImages(owner.RequestConfig));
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

        if (op == "recall")
        {
            // No client start, no dispatch, no private id and no fresh-frame credit.
            var read = room.ReadFile(args.Path, markDraftReviewed: false);
            var still = allowsImages && _memory != null
                ? _sessionState.WorkingDesk.TrialSnapshot(read, _memory, args.TrialFrameSeq) : default;
            var prior = still.Image;
            var trace = still.Trace;
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock", action = "trial", trial_op = "recall",
                status = prior == null ? "unavailable" : "past_trial_frame",
                observed_frame = trace?.Frame, available_frames = still.Available ?? Array.Empty<int>(),
                private_copies_opened = trace?.Openings, inputs_in_this_copy = trace?.Inputs,
                last_inputs = trace?.Moves, untrusted_page_text_at_stop = trace?.PageText,
                craft_brief = prior == null ? null : _craftWorker?.FindBriefChecked(SharedWork.SourceFor(args.FromPage, read.RelativePath, read.Sha256), read.Sha256, read.TextContent),
                path = read.RelativePath, file_sha256 = prior == null ? "" : read.Sha256,
                captured_at = prior?.CapturedAt, vision_attached = prior != null,
                input_dispatched = false, window_shown = false,
                meaning = prior == null ? "没有这张同版本试用画面。可回看的帧见 available_frames。"
                    : "此前私下试用中取得的旧帧，输入计数和顺序截至这一帧。可用 recall 和 frame_seq 取 available_frames 中其他旧帧。没有重新点击或开窗。"
            }), prior);
        }

        if (op == "close")
        {
            ActivePrivateTrialSession? toClose;
            lock (TrialSessionLock)
            {
                if (_activeTrialSession == null || _activeTrialSession.OwnerRequestId != owner.Id ||
                    string.IsNullOrEmpty(args.TrialId) || args.TrialId != _activeTrialSession.Handle)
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
                owner.HasRepeatTarget = false;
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
                trial_id = toClose.Handle,
                path = toClose.RelativePath,
                inputs_in_this_copy = toClose.ConfirmedInputs,
                history = _sessionState.WorkingDesk.ClosingMoves(toClose.RelativePath, toClose.LoadedBytesSha256,
                    toClose.FrameSeq, toClose.ConfirmedInputs),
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

        if (op is "start" or "resume") owner.Rehearsal=null;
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
            owner.HasRepeatTarget = false;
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
                    Handle = tr.TrialId,
                    LastControls = tr.A11ySnapshotJson,
                    OwnerRequestId = owner.Id,
                    LastObservedAtUtc = DateTimeOffset.UtcNow,
                    HasFreshImage = allowsImages && tr.PreviewCaptured && tr.PreviewImage is { DataUrl.Length: > 0 },
                    RelativePath = normRel,
                    LoadedBytesSha256 = effectiveLoadedSha,
                    InitialDiskBaseline = postBaseline,
                    FrameSeq = tr.FrameSeq > 0 ? tr.FrameSeq : 1,
                    OpSeq = tr.OpSeq,
                    StartedAtUtc = DateTimeOffset.UtcNow
                };
            }

            bool attach = allowsImages && tr.PreviewCaptured && tr.PreviewImage is { DataUrl.Length: > 0 };
            CraftBrief? brief = _craftWorker?.FindBriefChecked(SharedWork.SourceFor(args.FromPage, normRel, effectiveLoadedSha), effectiveLoadedSha, postRead.Ok ? postRead.TextContent : null);
            if (postRead.Ok && !owner.IsCancelled && !token.IsCancellationRequested && effectiveLoadedSha == postRead.Sha256)
            {
                owner.HoldOpenedWork(postRead);
                _sessionState.WorkingDesk.RecordTrialStart(postRead, tr, attach, brief);
                room.RememberTrialViewport(postRead, tr);
            }
            owner.HasParkedTrial = false;
            if (attach && !token.IsCancellationRequested) owner.CreditTrialFrame("start");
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

        // A resume can only observe the exact running page. Old handles, input
        // coordinates and frame indices have no authority in this request.
        bool resuming = op == "resume";
        var resumeRead = resuming && owner.HasParkedTrial && allowsImages
            ? room.ReadFile(args.Path, markDraftReviewed: false) : null;
        ActivePrivateTrialSession? session;
        lock (TrialSessionLock)
        {
            session = _activeTrialSession;
            if (resuming)
            {
                if (session?.CanResume != true || resumeRead?.Ok != true || _memory == null
                    || !string.Equals(resumeRead.RelativePath, session.RelativePath, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(resumeRead.Sha256, session.LoadedBytesSha256, StringComparison.OrdinalIgnoreCase)
                    || !_memory.IsMentionTextAllowed(resumeRead.RelativePath)
                    || !_memory.IsMentionTextAllowed(resumeRead.TextContent))
                {
                    return (ReviewContext.Serialize(new
                    {
                        source = "lilith_room_airlock", action = "trial", trial_op = "resume",
                        status = "trial_expired", input_dispatched = false, window_shown = false,
                        meaning = "未接回这个版本的原局。没有重开或补做操作。"
                    }), null);
                }
                session.OwnerRequestId = owner.Id;
                session.Handle = Guid.NewGuid().ToString("N");
                owner.HasParkedTrial = false;
                args = args with { TrialId = session.Handle, TrialFrameSeq = session.FrameSeq,
                    TrialX = -1, TrialY = -1, TrialToX = -1, TrialToY = -1, TrialWaitMs = 100 };
            }
        }

        if (session == null || session.Handle.Length == 0 || !string.Equals(session.Handle, args.TrialId, StringComparison.Ordinal))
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
                meaning = "上一轮的临时试用引用不能复用，未派发输入。"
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
                trial_id = session.Handle,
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
                trial_id = session.Handle,
                path = session.RelativePath,
                expected_frame_seq = session.FrameSeq,
                supplied_frame_seq = args.TrialFrameSeq,
                recoverable = true,
                window_shown = false,
                input_dispatched = false,
                meaning = $"传入的帧序号 {args.TrialFrameSeq} 已过期（当前最新帧为 {session.FrameSeq}），未派发输入；请基于最新帧重新定位。"
            }), null);
        }

        if (op == "repeat")
            return await RepeatPrivatePressAsync(owner, session, room, args, width, height, allowsImages, token).ConfigureAwait(false);

        owner.Rehearsal=null;
        string opId = $"{session.TrialId}:op:{session.OpSeq + 1}";
        StageTrialResult step = StageTrialOverrideForTests != null
            ? await StageTrialOverrideForTests(args with { Path = session.RelativePath, TrialId = session.TrialId, TrialOp = resuming ? "wait" : op }, width, height, token).ConfigureAwait(false)
            : op=="reply" ? await _stageClient!.ReplyInTrialAsync(session.TrialId,opId,args,token).ConfigureAwait(false)
            : await _stageClient!.ActTrialAsync(
                session.TrialId, resuming ? "wait" : op, session.FrameSeq, opId,
                args.TrialX, args.TrialY, args.TrialToX, args.TrialToY, args.TrialWaitMs, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();

        if (step.InputUncertain)
        {
            if (!owner.IsCancelled) RememberTrialStep(room, session, args, step, owner);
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
                trial_id = session.Handle,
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
            if (resuming || step.Status == "trial_expired")
                CloseActiveTrialSessionBestEffort("host_reported_expired");
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "trial",
                trial_op = op,
                status = step.Status,
                reason = step.Reason,
                trial_id = session.Handle,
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
                session.LastObservedAtUtc = DateTimeOffset.UtcNow;
                session.HasFreshImage = allowsImages && step.PreviewCaptured && step.PreviewImage is { DataUrl.Length: > 0 };
                if (step.InputDispatched) session.ConfirmedInputs++;
                session.RepeatButton = session.HasFreshImage && !resuming && owner.SharedTurn == null
                    ? TrialButton.Match(session.LastControls, step, args) : null;
                session.LastControls = step.A11ySnapshotJson;
                owner.HasRepeatTarget = session.RepeatButton != null;
            }
        }

        RoomFileBaseline afterStepBaseline = room.CaptureBaseline(session.RelativePath);
        bool diskChangedDuringStep = !BaselinesMatchForTrial(session.InitialDiskBaseline, afterStepBaseline);
        if (diskChangedDuringStep || (resuming && (!session.HasFreshImage || step.InputDispatched
            || step.TrialId != session.TrialId || !string.Equals(step.LoadedBytesSha256, session.LoadedBytesSha256, StringComparison.OrdinalIgnoreCase))))
        {
            CloseActiveTrialSessionBestEffort("trial_observation_invalidated");
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock", action = "trial", trial_op = op, status = "observation_invalidated",
                disk_changed_during_step = diskChangedDuringStep, input_dispatched = step.InputDispatched,
                window_shown = false, vision_attached = false, meaning = "没有取得可信的同版新画面，已结束副本。"
            }), null);
        }
        if (!owner.IsCancelled && !token.IsCancellationRequested)
            RememberTrialStep(room, session, args, step, owner);

        bool attachStep = allowsImages && step.PreviewCaptured && step.PreviewImage is { DataUrl.Length: > 0 } && !diskChangedDuringStep;
        if (!args.InSequence && attachStep && (step.InputDispatched || op == "wait" || resuming) && !token.IsCancellationRequested)
            owner.CreditTrialFrame(op);
        NativeEventLog.Trace("room.trial_step", "mod", "lilith", session.RelativePath,
            $"trial_id={session.TrialId};op={op};frame={session.FrameSeq};dispatched={step.InputDispatched};changed={step.FrameChanged};dom_changed={step.DomTextChanged};reloaded={step.Reloaded};js_errors={step.JsErrors.Length}");

        using var stepA11yDoc = SafeParseJson(step.A11ySnapshotJson);
        owner.Rehearsal=step.Ok && !step.Reloaded
            ? TrialRehearsal.Read(session.Handle,session.FrameSeq,stepA11yDoc.RootElement) : null;
        if (!attachStep && !args.InSequence && (owner.Rehearsal!=null || op=="reply" && step.InputDispatched))
            owner.CreditTrialFrame(op);
        if(owner.Rehearsal!=null)owner.HasRepeatTarget=false;
        using var stepEmitsDoc = SafeParseJson(step.PageEmitsJson);
        using var hitDoc = SafeParseJson(step.HitTargetJson);

        string stepMeaning = resuming
            ? "已接回原来的私下副本。这里只取了新画面，没有代你点击或重放。页面可能随时间自行变化。"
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
            status = resuming ? "trial_resumed" : "trial_step_ok",
            inputs_in_this_copy = session.ConfirmedInputs,
            repeat_same_button_max = owner.RepeatLimit,
            craft_brief = !resuming ? null : _craftWorker?.FindBriefChecked(SharedWork.SourceFor(owner.SelectedManuscript?.Meta.Work, session.RelativePath, session.LoadedBytesSha256), session.LoadedBytesSha256, resumeRead!.TextContent),
            last_room_action_this_turn = owner.RoomBudgetSpent,
            trial_id = session.Handle,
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
            meaning = owner.Rehearsal?.Describe() ?? (op=="reply" && step.InputDispatched
                ? "已经在这份副本里试过你选的那一手。刚才两边都是你自己，看看结果。" : stepMeaning)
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
        catch { return (float)(PortCompat.TickCount64 / 1000.0); }
    }
}
