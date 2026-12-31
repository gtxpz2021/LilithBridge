using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;

namespace LilithBridge;

internal sealed partial class BridgeController
{
    private DialogueRequest? _activeDialogue;
    private readonly ReviewHandoff _reviewHandoff = new();
    private PendingScreenCapture? _pendingScreenCapture;

    private sealed record PendingScreenCapture(DialogueRequest Owner, int EarliestFrame,
        float EarliestTime, TaskCompletionSource<VisionImage> Completion, CancellationToken Token);

    [HideFromIl2Cpp]
    internal DialogueRequest BeginDialogueRequest(BridgeConfig config, string userEventId,
        string? userText = null, string? modeOverride = null, bool reviewAuthorized = false,
        SensoryRoutingHint? sensoryHint = null)
    {
        if (_b1ReflectionOwner != null) CancelReflectionPreparation("new_dialogue_request");
        bool requestPending = _requestPending;
        if (_activeDialogue != null && !_activeDialogue.IsCancelled) CancelPendingDialogue(preserveReview:true);
        _requestPending = requestPending;
        _activeDialogue?.Dispose();
        DialogueRequest? owner = null;
        owner = new DialogueRequest(config, userEventId, token => CaptureForDialogueAsync(owner!, token),
            userText, modeOverride, "dialogue", reviewAuthorized, sensoryHint);
        _reviewHandoff.Configuration=()=>_config;
        owner.ReviewHandoff=_reviewHandoff;
        owner.MethodOwner=_memory.SyncReadMethods(config);
        owner.ReviewStore=_memory;owner.PaperTraces=_paperTraces;owner.ReviewCurrentText=userText??"";
        owner.ReviewDataRoot=DataPaths.Root();owner.ReviewConfigRoot=config.DataDirectory;owner.ReviewSessionIdentity=_memory.ReviewSessionIdentity;
        if (config.RevisitThoughtToolEnabled)
            owner.RevisitAction = (choice, callId, basis, permission) => AdmitMainThoughtRevisit(owner, choice, callId, basis, permission);
        if (config.SealedEncounterEnabled)
            owner.EncounterWorkspace = new SealedEncounterWorkspace(DataPaths.Root());
        _reviewHandoff.BeginWorkReferenceTurn(owner);
        AttachEmbodiedVerbs(owner, allowAmbush: true);
        _activeDialogue = owner;
        PreparePendingNotes(owner);
        BeginTemporaryWork(owner, config);
        _memory.BeginReflectionDelivery(userEventId, owner.Id);
        return owner;
    }

    [HideFromIl2Cpp]
    private async Task<VisionImage> CaptureForDialogueAsync(DialogueRequest owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<VisionImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => completion.TrySetCanceled(token));
        _mainThread.Enqueue(() =>
        {
            if (!IsCurrentDialogue(owner) || token.IsCancellationRequested)
            { completion.TrySetCanceled(token); return; }
            // Main-thread frames only. Input has been hidden before submission;
            // two further frames prevent capture of the pre-hide render.
            _pendingScreenCapture = new(owner, Time.frameCount + 2,
                Time.unscaledTime + 0.05f, completion, token);
        });
        return await completion.Task.ConfigureAwait(false);
    }

    [HideFromIl2Cpp]
    internal bool IsCurrentDialogue(DialogueRequest? request) => request == null
        || (ReferenceEquals(request, _activeDialogue) && !request.IsCancelled);

    [HideFromIl2Cpp]
    internal void TickScreenCapture()
    {
        var pending = _pendingScreenCapture;
        if (pending == null) return;
        if (pending.Token.IsCancellationRequested || !IsCurrentDialogue(pending.Owner))
        {
            _pendingScreenCapture = null;
            pending.Completion.TrySetCanceled(pending.Token);
            return;
        }
        if (Time.frameCount < pending.EarliestFrame || Time.unscaledTime < pending.EarliestTime) return;
        _pendingScreenCapture = null;
        if (_listening || !_config.VisionEnabled)
        {
            pending.Completion.TrySetResult(new VisionImage { CaptureOutcome = "input_open_or_vision_disabled" });
            return;
        }
        VisionImage frame = VisionCapture.Capture(_config);
        if (pending.Token.IsCancellationRequested || !IsCurrentDialogue(pending.Owner))
            pending.Completion.TrySetCanceled(pending.Token);
        else pending.Completion.TrySetResult(frame);
    }

    [HideFromIl2Cpp]
    internal void CancelPendingDialogue(bool preserveReview=false, string reason="request_cancelled")
    {
        // Observe the UI before cancelling ownership; an appeared bubble counts
        // in full, while an unconfirmed accepted call remains uncertain.
        NativeBubblePresenter.FlushObservedAppearance();
        bool wasActiveOrUnfinished = _activeDialogue != null && (_requestPending || _queuedReply != null
            || _aiSpeechActive || NativeBubblePresenter.HasPendingReply
            || _reviewHandoff.HasRunning || !(_activeDialogue.DeliveryCompleted || _activeDialogue.SettledWithoutReply));
        if (!preserveReview || wasActiveOrUnfinished) _client?.IdleSocket.Reset();
        if(!preserveReview)_reviewHandoff.Stop();
        _activeDialogue?.PreparationTrace?.Finish("cancelled");
        CloseActiveTrialSessionBestEffort("dialogue_cancelled_" + reason);
        // Nullable-owner proactive callbacks share this cancellation generation.
        _conversationGeneration++;
        InvalidateB1ReflectionForInput();
        RetainAndStopTemporaryWork(reason);
        CancelMemoResultContinuation(reason, finishDelivery: false);
        // A generated reply waiting for its playback window belongs to the
        // cancelled request: close its delivery record before display so it
        // cannot arrive late or enter history.
        CancelNativeLinkage(reason);
        CancelQueuedReply(reason);
        _requestPending = false;
        _proactiveRequest = false;
        _activeProactiveKind = "";
        _storyRecallInProgress = false;
        _memoryRecallInProgress = false;
        if (_activeDialogue == null) {CancelAiSpeech(reason);return;}
        var cancelled = _activeDialogue;
        cancelled.StagedChoicePlan = null;
        cancelled.Cancel();
        _pendingScreenCapture?.Completion.TrySetCanceled(cancelled.Token);
        _pendingScreenCapture = null;
        CancelAiSpeech(reason);
        // Ownership is cancelled, callbacks reject this request, and both the
        // controller queue and presenter have now been synchronously cleared.
        if (wasActiveOrUnfinished)
        {
            _memory.EndReflectionDelivery(cancelled.UserEventId, cancelled.Id, "cancelled", false);
            NativeEventLog.Trace("dialogue.cancelled", "mod", reason is "sleep" or "session_end" ? "system" : "player", "ordinary dialogue cancelled",
                "request_id=" + cancelled.Id + ";http_attempts=" + cancelled.HttpAttempts + ";reason=" + reason);
        }
    }

    [HideFromIl2Cpp]
    private void RecordVisualSupply(ApiResult result)
    {
        if (result.DialogueRequest is not { } request) return;
        _sessionState.VisualSupply.Record(request.Receipt());
        VisionImage? frame = request.Frame;
        if (frame is { DataUrl.Length: > 0 })
            _sessionState.WorkingDesk.SetScreenSummary("刚才一起看过的桌面画面");
        NativeEventLog.Trace("vision.supply", "mod", "system", "request-bound visual supply",
            JsonSerializer.Serialize(new
            {
                request_id = request.Id, user_event_id = request.UserEventId,
                requested = request.ScreenRequested, outcome = request.Receipt().Outcome,
                capture_outcome = frame?.CaptureOutcome ?? "not_requested",
                captured_at = frame?.CapturedAt, x = frame?.X, y = frame?.Y,
                source_width = frame?.SourceWidth, source_height = frame?.SourceHeight,
                width = frame?.Width, height = frame?.Height, sha256 = frame?.Sha256 ?? ""
            }));
    }
}
