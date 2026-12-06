using System;
using UnityEngine;
using Il2CppInterop.Runtime.Attributes;
namespace LilithBridge;
internal sealed partial class BridgeController
{
    private readonly ReviewTurnAuthorization _reviewAuthorization = new();
    private readonly SubmitEnterGate _submitEnter = new();
    private bool _attachmentPickerOpen;

    private void PickChatAttachmentFromDialog()
    {
        if (_attachmentPickerOpen || !_listening) return;
        _attachmentPickerOpen = true;
        BridgeConfig cfg = _config;
        ChatAttachmentLoader.ShowFilePickerDialogAsync(selectedPath =>
        {
            _mainThread.Enqueue(() =>
            {
                _attachmentPickerOpen = false;
                if (!string.IsNullOrWhiteSpace(selectedPath) && _listening)
                {
                    _inputField.TryAttachFilePath(selectedPath, cfg);
                    _inputField.EnsureFocus();
                }
            });
        });
    }
    internal bool ReadEnterKey(bool down, bool focused)
        => _submitEnter.Read(down, focused, _listening, Time.unscaledTime);
    private bool ConsumeReviewAuthorization() => _reviewAuthorization.Consume();
    private bool CanOpenReplyWindow()
    {
        return _systemReady
            && !_listening
            && !NativeStateInspector.IsSleeping
            && (_requestPending || _storyRecallInProgress || _queuedReply != null || _config.ReplyWindowSeconds <= 0
                || (_replyWindowUntil > 0f && Time.unscaledTime <= _replyWindowUntil))
            && !_sessionState.PlayerOptionsShowing
            && (_aiSpeechActive
                || _sessionState.NativeDialogueActive
                || _sessionState.BusyOrAwaitingResponse
                || !ActionDirector.NativeBusy(_sessionState));
    }

    private void OnInputSubmitted(string text)
    {
        using var preparationObservation=BeginPreparationObservation();
        _submitEnter.Submitted(Time.unscaledTime);
        // The authorization belongs to the submitted input even when a local
        // memory command or an empty input ends the turn without a model call.
        bool reviewAuthorized = ConsumeReviewAuthorization();
        PendingChatAttachment? attachment = _inputField.ConsumeAttachment();
        CancelSttRecording(restorePrefix: false);
        _listening = false;
        try
        {
            TransparentWindowNew.EndKeyboardInput();
        }
        catch
        {
            // Ignore.
        }
        SubmitPlayerText(text, reviewAuthorized, attachment);
    }
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal void SubmitPlayerText(string text, bool reviewAuthorized = false, PendingChatAttachment? attachment = null)
    {
        // Settings UI changes must apply to the very next submission, not a later reload tick.
        _config = ConfigStore.Load();
        // Auto-detect a pasted local image/small text file path if no chip was already attached.
        if (attachment == null && ChatAttachmentLoader.TryExtractPathFromUserInput(text, out string detectedPath, out string remaining))
        {
            if (ChatAttachmentLoader.TryLoadFile(detectedPath, _config, out PendingChatAttachment? pathAttachment, out string pathError)
                && pathAttachment != null)
            {
                attachment = pathAttachment;
                text = remaining;
            }
            else if (pathError.Length > 0 && string.IsNullOrWhiteSpace(remaining))
            {
                _inputField.StageReplyFailure(text, true, pathError);
                NativeEventLog.Trace("chat.attachment.rejected", "mod", "player", pathError, detectedPath);
                return;
            }
        }
        // Preserve the submitted words; command/lookup normalization belongs
        // to its own consumers, not to the archived or outbound user body.
        if (string.IsNullOrWhiteSpace(text) && attachment == null) return;
        string extraContext = "";
        VisionImage? attachedImage = null;
        if (attachment != null)
        {
            if (attachment.Kind == ChatAttachmentKind.Image)
            {
                if (!DeepSeekModels.AllowsImages(_config))
                {
                    _inputField.StageReplyFailure(text, true, "当前模型（仅文本）暂不支持看图，切换到 Flash 或 OpenAI 后即可传图");
                    NativeEventLog.Trace("chat.attachment.vision_unsupported", "mod", "system", _config.Model);
                    return;
                }
                attachedImage = attachment.Image;
                if (string.IsNullOrWhiteSpace(text))
                    text = $"[递过来一张图：{attachment.DisplayName}]";
                _sessionState.WorkingDesk.SetImage(attachment.DisplayName, attachedImage?.Width ?? 0, attachedImage?.Height ?? 0, text);
                extraContext = $"玩家刚在对话框顺手附带了一张图片（{attachment.DisplayName}）；请直接结合画面里确实看清的内容自然回应，不对看不清的细节凭空脑补。";
                NativeEventLog.Trace("chat.attachment.image", "mod", "player", attachment.DisplayName,
                    $"size={attachment.ByteSize};dims={attachedImage?.Width}x{attachedImage?.Height}");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(text))
                    text = $"[递过来一个小文件：{attachment.DisplayName}]";
                _sessionState.WorkingDesk.SetFile(attachment.DisplayName, attachment.TextContent);
                NativeEventLog.Trace("chat.attachment.file", "mod", "player", attachment.DisplayName,
                    $"size={attachment.ByteSize};chars={attachment.TextContent.Length}");
            }
        }
        else
        {
            _sessionState.WorkingDesk.ObserveUserTurn(text);
        }
        // Formal nonempty input, never opening/draft/IME, transfers ownership.
        NativeStateInspector.NotifyPlayerInteraction();
        CancelPendingDialogue(preserveReview:true);
        ValidPlayerSubmission();
        CancelAiSpeech("input_submit");
        _proactiveRequest=false;_pendingProactiveReason=null;
        _memory.CaptureProfile(text);
        MemoryTurn? userTurn;
        using(PreparationTiming.Measure("input.archive"))userTurn=_memory.AddHistory("user",text);
        PreparationTiming.Current?.Mark("input.archived");
        _reviewHandoff.Trim(_memory,_config);
        if(TryHandleMemoryCommand(userTurn,out var memoryOutcome))return;
        bool reusedUserTurn = _sessionState.LastUserEventId.Length > 0 && userTurn != null && _sessionState.LastUserEventId == userTurn.EventId;
        _sessionState.LastUserText=text;_sessionState.LastUserEventId=userTurn?.EventId??"";
        if (!reusedUserTurn)
        {
            _sessionState.AddSceneEvent(new LilithSceneEvent{EventId=userTurn?.EventId??Guid.NewGuid().ToString("N"),Kind=SceneEventKind.UserInput,Actor="player",Details=text});
            _memory.AddInteractionMemory("玩家说："+text,"","user_input");
        }
        NativeEventLog.Trace("chat.send","mod","player",text);
        SubmitRequest(text, extraContext: extraContext, userEventId: userTurn?.EventId ?? "",
            memoryOperation: memoryOutcome, reviewAuthorized: reviewAuthorized, attachedImage: attachedImage);
    }
    private void InjectPlayerText(string text)
    { SubmitPlayerText(text,ConsumeReviewAuthorization());_lastTestInputSentAt=Time.unscaledTime; }
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal void ValidateReviewHandoffBoundary()
    {
        _memory.SyncReadMethods(_config);
        _reviewHandoff.InvalidateScope(_memory,_config);
        if(_activeDialogue is {IsCancelled:false} owner && owner.ReviewDataRoot.Length>0
            && (owner.ReviewDataRoot!=DataPaths.Root() || owner.ReviewConfigRoot!=_config.DataDirectory
                || owner.ReviewSessionIdentity!=_memory.ReviewSessionIdentity))
        {CancelPendingDialogue();return;}
        if(_reviewHandoff.Current is not { } p)return;
        p.RevalidateInFlight(_memory);
        if(ReviewContextModes.Normalize(_config.ReviewContextMode)==ReviewContextModes.Off)
            _reviewHandoff.Stop("permission_revoked");
    }
}
