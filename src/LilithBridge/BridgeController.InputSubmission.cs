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
    private IntPtr _leaseExternalForegroundHwnd;

    internal bool IsInputListening => _listening;
    private float _characterPressAt = float.NegativeInfinity;
    private const float CharacterPressSeconds = 5f;

    internal void NotifyCharacterPress()
    {
        _characterPressAt = Time.unscaledTime;
        NotifyDirectCharacterInteraction(CharacterPressSeconds);
    }

    // Give the same click its chance to open chat before preparing an idle turn.
    private bool AwaitingChatGesture(float now) =>
        HasActiveCharacterFocusLease(now) && now - _characterPressAt < CharacterPressSeconds;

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
            && !TransparentWindowNew.IsCursorOverCharacter && !IsOnLilith(Input.mousePosition);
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
    private bool ConsumeReviewAuthorization() => _reviewAuthorization.Consume();
    private bool CanOpenReplyWindow()
    {
        return _systemReady
            && !_listening
            && !NativeStateInspector.IsSleeping
            && (_requestPending || _storyRecallInProgress || _queuedReply != null || _saveStatus.HasMemoryReceipt
                || _config.ReplyWindowSeconds <= 0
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
    internal void SubmitPlayerText(string text, bool reviewAuthorized = false, PendingChatAttachment? attachment = null, bool isStageChoiceClick = false)
    {
        // Settings UI changes must apply to the very next submission, not a later reload tick.
        _config = ConfigStore.Load();
        // Retrying the same failed click cannot turn a model-authored label
        // into a command, a local path or a player profile declaration.
        if (attachment != null) ClearRetryChoiceFeedback();
        else if (!isStageChoiceClick) isStageChoiceClick = RetryingChoiceClick(text);
        // Auto-detect a pasted local image/small text file path if no chip was already attached.
        // Never allow AI-authored stage choice labels to trigger local file reads.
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
        CellInput? delivery = null;
        if (attachment?.Kind == ChatAttachmentKind.Delivered)
        {
            using var mention = _memory.BeginMentionRequest(text, true);
            if (!isStageChoiceClick && _config.EmbodiedVerbsEnabled && _config.EmbodiedCodeEnabled)
                delivery = attachment.Delivery?.Resolve(_memory);
            if (delivery == null || (delivery.Picture != null && !DeepSeekModels.AllowsImages(_config)))
            {
                _inputField.StageReplyFailure(text, true, delivery == null
                    ? "刚才指的文件已变化或不可用，消息还没发出。" : "当前模型只读文字，换到能看图的模型再试。");
                if (NativeInput.IsGameForeground() && CanOpenReplyWindow()) OpenInput();
                return;
            }
        }
        bool sealedFile = !isStageChoiceClick && _config.SealedEncounterEnabled
            && attachment?.Kind == ChatAttachmentKind.TextFile;
        // Capture how the player submitted the item before assigning any
        // visible placeholder. A literal caption can have the same spelling.
        bool gestureOnly = attachment != null && !isStageChoiceClick && string.IsNullOrWhiteSpace(text);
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
        // Preserve the submitted words; lookup normalization belongs
        // to its own consumers, not to the archived or outbound user body.
        if (string.IsNullOrWhiteSpace(text) && attachment == null) return;
        string extraContext = "";
        ManuscriptExcerpt? submittedPage = null;
        VisionImage? attachedImage = null;
        if (attachment != null)
        {
            if (delivery != null)
            {
                if (gestureOnly) text = DeliveryReference.Gesture;
                extraContext = DeliveryReference.Context(delivery, gestureOnly);
                attachedImage = delivery.Picture;
                _sessionState.WorkingDesk.ObserveUserTurn(text);
            }
            else if (attachment.Kind == ChatAttachmentKind.Manuscript)
            {
                using var mention = _memory.BeginMentionRequest(text, true);
                submittedPage = !isStageChoiceClick && _config.SealedEncounterEnabled
                    ? attachment.PageReference?.Resolve(new SealedEncounterWorkspace(DataPaths.Root()), _memory) : null;
                if (submittedPage == null)
                {
                    _inputField.StageReplyFailure(text, true, "原先指的稿页已不可用，这句话还没发出。");
                    if (NativeInput.IsGameForeground() && CanOpenReplyWindow()) OpenInput();
                    return;
                }
                if (gestureOnly)
                {
                    text = ManuscriptExcerpt.Gesture;
                    submittedPage = submittedPage with { GestureOnly = true };
                }
                _sessionState.WorkingDesk.ObserveUserTurn(text);
            }
            else if (attachment.Kind == ChatAttachmentKind.Image)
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
        MemoryTurn? userTurn;
        using (PreparationTiming.Measure("input.archive"))
            userTurn = delivery != null ? _memory.AddDeliveryGesture(text, gestureOnly, delivery) : submittedPage != null
                ? _memory.AddPageSubmission(text, submittedPage.Position, gestureOnly)
                : gestureOnly ? _memory.AddAttachmentGesture(text)
                : _memory.AddPlayerInput(text, isStageChoiceClick ? ChoiceOutcomeKind.Clicked : _lastTurnChoiceKind);
        _client?.IdleSocket.Submitted(userTurn?.EventId);
        PreparationTiming.Current?.Mark("input.archived");
        _reviewHandoff.Trim(_memory,_config);
        if (attachment == null && !isStageChoiceClick && !gestureOnly && TryHandleMemoryCommand(userTurn)) return;
        bool reusedUserTurn = _sessionState.LastUserEventId.Length > 0 && userTurn != null && _sessionState.LastUserEventId == userTurn.EventId;
        _sessionState.LastUserText=text;_sessionState.LastUserEventId=userTurn?.EventId??"";
        if (!reusedUserTurn)
        {
            string cleanInteractionSummary = StructuredInputHygiene.SummarizeForInteractionLog(text);
            _sessionState.AddSceneEvent(new LilithSceneEvent
            {
                EventId = userTurn?.EventId ?? Guid.NewGuid().ToString("N"),
                Kind = SceneEventKind.UserInput, Actor = "player", Details = cleanInteractionSummary,
                FromChoiceClick = isStageChoiceClick
            });
            if (!isStageChoiceClick && !gestureOnly && !StructuredInputHygiene.IsSyntheticAttachmentPlaceholder(text))
                _memory.AddInteractionMemory("玩家说："+cleanInteractionSummary,"","user_input");
        }
        // A resubmitted draft can reuse its old archive timestamp and event id.
        // Measure this submission at chat.send, independently of telemetry I/O.
        var submission = _config.InterventionInquiryEnabled ? PlayerSubmission.Start(_memory, userTurn) : null;
        NativeEventLog.Trace("chat.send","mod","player",text);
        SubmitRequest(text, extraContext: extraContext, userEventId: userTurn?.EventId ?? "",
            reviewAuthorized: reviewAuthorized, attachedImage: attachedImage,
            submittedPage: submittedPage, submission: submission,
            submittedFile: attachment == null || isStageChoiceClick ? null : attachment.Kind switch
            {
                ChatAttachmentKind.Delivered => delivery,
                ChatAttachmentKind.TextFile => new CellInput(attachment.DisplayName, attachment.TextContent),
                ChatAttachmentKind.Image when attachedImage != null => new CellInput(attachment.DisplayName, "", attachedImage),
                _ => null
            });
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
