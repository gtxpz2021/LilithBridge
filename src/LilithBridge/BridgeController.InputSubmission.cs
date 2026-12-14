using System;
using System.Collections.Generic;
using UnityEngine;
using Il2CppInterop.Runtime.Attributes;
namespace LilithBridge;
internal sealed partial class BridgeController
{
    private readonly ReviewTurnAuthorization _reviewAuthorization = new();
    private readonly SubmitEnterGate _submitEnter = new();
    private bool _attachmentPickerOpen;
    private float _characterFocusLeaseUntil = -1f;
    private float _swallowEnterReleaseUntil = -1f;
    private IntPtr _leaseExternalForegroundHwnd;

    internal bool IsInputListening => _listening;

    internal void NotifyDirectCharacterInteraction(float leaseSeconds = 5.0f)
    {
        float now = Time.unscaledTime;
        _characterFocusLeaseUntil = Math.Max(_characterFocusLeaseUntil, now + Math.Max(1.0f, leaseSeconds));
        _leaseExternalForegroundHwnd = NativeInput.IsGameForeground()
            ? IntPtr.Zero
            : NativeInput.GetForegroundWindowHandle();
    }

    private bool HasActiveCharacterFocusLease(float now) =>
        _characterFocusLeaseUntil > 0f && now <= _characterFocusLeaseUntil;

    private void UpdateCharacterFocusLease(bool isGameForeground, bool overlayActive)
    {
        if (_characterFocusLeaseUntil <= 0f)
            return;
        float now = Time.unscaledTime;
        if (now > _characterFocusLeaseUntil)
        {
            _characterFocusLeaseUntil = -1f;
            return;
        }
        bool mouseDown = NativeInput.IsKeyDown(KeyCode.Mouse0) || NativeInput.IsKeyDown(KeyCode.Mouse1)
            || NativeInput.IsKeyDown(KeyCode.Mouse2);
        bool outsideClick = !isGameForeground && mouseDown && !_inputField.ContainsPointer(Input.mousePosition)
            && !TransparentWindowNew.IsCursorOverCharacter;
        if (!DialogueUiFocus.RetainLease(isGameForeground, _leaseExternalForegroundHwnd,
            NativeInput.GetForegroundWindowHandle(), outsideClick))
        {
            _characterFocusLeaseUntil = -1f;
            _leaseExternalForegroundHwnd = IntPtr.Zero;
        }
        else if (isGameForeground) _leaseExternalForegroundHwnd = IntPtr.Zero;
    }

    [HideFromIl2Cpp]
    internal bool TryHandleWindowFileDrop(IReadOnlyList<string>? droppedPaths)
    {
        if (!_systemReady || _b1SelectionWindow.IsOpen || NativeStateInspector.IsSleeping)
            return false;
        if (droppedPaths == null || droppedPaths.Count == 0)
            return false;

        _config = ConfigStore.Load();
        PendingChatAttachment? chosenAttachment = null;
        string firstRejectReason = "";
        string chosenPath = "";

        foreach (string rawPath in droppedPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            DropHandlingKind kind = ChatAttachmentLoader.ClassifyDroppedPath(
                rawPath, _config, _listening, out PendingChatAttachment? candidate, out string rejectReason);
            if (kind == DropHandlingKind.AttachToChat && candidate != null)
            {
                chosenAttachment = candidate;
                chosenPath = rawPath;
                break;
            }
            if (kind == DropHandlingKind.RejectInChat && firstRejectReason.Length == 0)
            {
                firstRejectReason = rejectReason;
                chosenPath = rawPath;
            }
        }

        if (chosenAttachment != null)
        {
            if (!_listening)
                OpenInput();
            if (!_listening)
                return false;
            NotifyDirectCharacterInteraction(120f);
            _inputField.SetPendingAttachment(chosenAttachment);
            _inputField.EnsureFocus();
            NativeEventLog.Trace("chat.attachment.drop", "mod", "player",
                chosenAttachment.DisplayName,
                $"kind={chosenAttachment.Kind};size={chosenAttachment.ByteSize}");
            return true;
        }

        if (firstRejectReason.Length > 0)
        {
            if (!_listening)
                OpenInput();
            if (_listening)
            {
                NotifyDirectCharacterInteraction(60f);
                _inputField.SetPendingAttachment(_inputField.PendingAttachment, firstRejectReason);
                _inputField.EnsureFocus();
            }
            NativeEventLog.Trace("chat.attachment.drop_rejected", "mod", "player", firstRejectReason, chosenPath);
            return true;
        }

        return false;
    }

    private void PickChatAttachmentFromDialog()
    {
        if (_attachmentPickerOpen || !_listening) return;
        _attachmentPickerOpen = true;
        ChatAttachmentLoader.ShowFilePickerDialogAsync(selectedPath =>
        {
            _mainThread.Enqueue(() =>
            {
                _attachmentPickerOpen = false;
                if (!string.IsNullOrWhiteSpace(selectedPath) && _listening)
                {
                    _config = ConfigStore.Load();
                    _inputField.TryAttachFilePath(selectedPath, _config);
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
            && LilithChoiceDirector.AllowsEnterWhenOptionsShowing(_sessionState.PlayerOptionsShowing, _choiceDirector.IsAiChoiceActive)
            && (_aiSpeechActive
                || _sessionState.NativeDialogueActive
                || _sessionState.BusyOrAwaitingResponse
                || !ActionDirector.NativeBusy(_sessionState));
    }

    private void OnInputSubmitted(string text)
    {
        using var preparationObservation=BeginPreparationObservation();
        _submitEnter.Submitted(Time.unscaledTime);
        _swallowEnterReleaseUntil = Time.unscaledTime + 0.25f;
        NotifyDirectCharacterInteraction(8.0f);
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
    internal void SubmitPlayerText(string text, bool reviewAuthorized = false, PendingChatAttachment? attachment = null, bool skipProfileCapture = false, bool isStageChoiceClick = false)
    {
        // Settings UI changes must apply to the very next submission, not a later reload tick.
        _config = ConfigStore.Load();
        // Auto-detect a pasted local image/small text file path if no chip was already attached.
        // Never allow AI-authored stage choice labels to trigger local file reads or slash commands.
        if (!isStageChoiceClick && attachment == null && ChatAttachmentLoader.TryExtractPathFromUserInput(text, out string detectedPath, out string remaining))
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
        // A normal text attachment has a visible name and an independently
        // readable body. A caption never doubles as a command or goes to the desk.
        bool sealedFile = !isStageChoiceClick && _config.SealedEncounterEnabled
            && attachment?.Kind == ChatAttachmentKind.TextFile;
        if (sealedFile)
        {
            var placed = EncounterSubmission.Stage(DataPaths.Root(), text, attachment!);
            if (placed.Error.Length != 0)
            {
                _inputField.StageReplyFailure(text, true, placed.Error);
                return;
            }
            text = placed.PublicText;
            attachment = null;
        }
        // Preserve the submitted words; command/lookup normalization belongs
        // to its own consumers, not to the archived or outbound user body.
        if (string.IsNullOrWhiteSpace(text) && attachment == null) return;
        if (!isStageChoiceClick && !sealedFile && attachment == null)
        {
            string cmd = text.Trim();
            if (string.Equals(cmd, "/room", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cmd, "/房间", StringComparison.Ordinal))
            {
                TryOpenLilithRoomFolder("slash_command", fromAutonomousImpulse: false);
                return;
            }
        }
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
                string userCaption = text?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(text))
                    text = $"[递过来一张图：{attachment.DisplayName}]";
                _sessionState.WorkingDesk.SetImage(attachment.DisplayName, attachedImage?.Width ?? 0, attachedImage?.Height ?? 0, userCaption);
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
        NotifyPlayerActivityForEmbodiedVerbs("player_submit", isFormalSubmission: true);
        string stageFeedback = ConsumeEmbodiedStageContext(isFormalPlayerSubmission: true, userText: text);
        if (stageFeedback.Length > 0)
            extraContext = extraContext.Length > 0 ? extraContext + Environment.NewLine + stageFeedback : stageFeedback;
        CancelPendingDialogue(preserveReview:true);
        ValidPlayerSubmission();
        CancelAiSpeech("input_submit");
        _proactiveRequest=false;_activeProactiveKind="";_pendingProactiveReason=null;
        if (!skipProfileCapture && !isStageChoiceClick)
            _memory.CaptureProfile(text);
        MemoryTurn? userTurn;
        using(PreparationTiming.Measure("input.archive"))userTurn=_memory.AddHistory("user",text);
        PreparationTiming.Current?.Mark("input.archived");
        _reviewHandoff.Trim(_memory,_config);
        UserMemoryOperationResult? memoryOutcome = null;
        if (!isStageChoiceClick && TryHandleMemoryCommand(userTurn, out memoryOutcome)) return;
        bool reusedUserTurn = _sessionState.LastUserEventId.Length > 0 && userTurn != null && _sessionState.LastUserEventId == userTurn.EventId;
        _sessionState.LastUserText=text;_sessionState.LastUserEventId=userTurn?.EventId??"";
        if (!reusedUserTurn)
        {
            string cleanInteractionSummary = StructuredInputHygiene.SummarizeForInteractionLog(text);
            _sessionState.AddSceneEvent(new LilithSceneEvent{EventId=userTurn?.EventId??Guid.NewGuid().ToString("N"),Kind=SceneEventKind.UserInput,Actor="player",Details=cleanInteractionSummary});
            if (!isStageChoiceClick && !StructuredInputHygiene.IsSyntheticAttachmentPlaceholder(text))
                _memory.AddInteractionMemory("玩家说："+cleanInteractionSummary,"","user_input");
        }
        NativeEventLog.Trace("chat.send","mod","player",text);
        SubmitRequest(text, extraContext: extraContext, userEventId: userTurn?.EventId ?? "",
            memoryOperation: memoryOutcome, reviewAuthorized: reviewAuthorized, attachedImage: attachedImage,
            skipNaturalMemory: isStageChoiceClick);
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
