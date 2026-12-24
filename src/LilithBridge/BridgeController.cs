using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;

namespace LilithBridge;

internal sealed partial class BridgeController : MonoBehaviour
{
    internal static BridgeController? Instance { get; private set; }

    private readonly MemoryStore _memory = new();
    private RuntimeMemoryPipeline _runtimeMemory = null!;
    private readonly NativeInputField _inputField = new();
    private readonly NativeHistoryWindow _historyWindow = new();
    private readonly ConcurrentQueue<Action> _mainThread = new();
    private readonly DeepSeekClient _client = new();
    private readonly SessionState _sessionState = new();
    private BridgeConfig _config = ConfigStore.Load();
    private ApiResult? _queuedReply;

    private bool _systemReady;
    private bool _reportedFirstUpdate;
    private bool _reportedReadyFault;
    private bool _listening;
    private bool _requestPending;
    private bool _queuedReplyBlockedByStory;
    private readonly Queue<string> _testInputQueue = new();
    private bool _testInputLoaded;
    private float _lastTestInputSentAt = float.NegativeInfinity;
    private bool _aiSpeechActive;
    private bool _nativeWasActive;
    private int _lastNativeNodeId = -1;
    private CharacterHitAreaType _lastNativeHitArea;
    private float _lastNativeHitAreaAt;
    private float _replyWindowUntil = float.PositiveInfinity;
    private float _nextConfigReload;
    private float _nextStateCheck;
    private bool _lastLeft;
    private bool _lastRight;
    private float _lastScroll;
    private int _lastTouch;
    private bool _lastDrag;
    private bool _lastInteract;
    private LilithActionType _lastAction = LilithActionType.None;
    private bool _escapeDown;
    private float _ignoreEnterUntil;
    private float _ignoreEscapeUntil;
    private string _currentUserText = "";
    private bool _proactiveRequest;
    private float _nextAppCheck;
    private float _systemReadyAt;
    private ForegroundAppInfo? _lastApp;
    private bool _focusLost;
    private float _focusLostAt;
    private float _lastReturnAt;
    private float _lastProactiveAt = float.NegativeInfinity;
    private readonly System.Random _rng = new();
    private string? _pendingProactiveReason;
    private float _nextProactiveLog;
    private float _lastAiSpeechEndAt = float.NegativeInfinity;
    private float _lastNativeDialogueEndAt = float.NegativeInfinity;
    private float _lastPlaybackDeferLogAt = float.NegativeInfinity;
    private const float PlaybackDeferLogIntervalSeconds = 5f;
    private float _lastNativeDoubleClickAt = float.NegativeInfinity;
    private Vector2? _pendingManualClick;
    private float _pendingManualClickAt = float.NegativeInfinity;
    private const float ManualClickFallbackSeconds = 0.5f;
    private const float NativeEventGraceSeconds = 1.2f;
    private bool _annotationInProgress;
    private float _nextMemoAnnotationAt;
    private bool _noteSupplementInProgress;
    private bool _actionInventoryGenerated;
    private bool _rawAnimationProbeGenerated;
    private bool _actionPoseClothingAuditGenerated;
    private bool _lastNoteTestTrigger;
    private float _nextNoteSupplementAt;
    private bool _reflectionInProgress;
    private bool _storyRecallInProgress;
    private bool _memoryRecallInProgress;
    private bool _lastReflectionTestTrigger;
    private float _nextReflectionAt;
    private readonly ReflectionWindowCursor _reflectionWindow = new();
    private bool _dayTaskInProgress;
    private string _pendingProactiveRecallQuery = "";
    private float _nextDreamAt;
    private float _nextPersonaSave;
    private float _nextSceneSummarySave;
    private float _nextInteractionSubscribe;
    private bool _debugProactiveTriggered;
    private bool _lastSleep;
    private bool _lastSit;
    private bool _lastLie;
    private bool _lastMusicRunning;
    private bool _lastRivalPet;
    private float _nextNativeStateCheck;
    private bool _leftDragging;
    private float _leftDownAt;
    private Vector2 _leftDownPosition;
    private bool _desktopArrangeProposePending;
    private float _desktopArrangeProposalAt;
    private float _lastDesktopArrangeProposalAt = float.NegativeInfinity;
    private bool _desktopArrangeExecutePending;
    private bool _desktopArrangeUndoPending;
    private bool _desktopArrangeOperationPending;
    private bool _snackSessionActive;
    private DesktopArrangeSnapshot? _lastDesktopArrangeSnapshot;
    private bool _desktopArrangeInspectPending;
    private void Awake()
    {
        Instance = this;
        _client.BindSelectionStore(_memory);
        try
        {
            DontDestroyOnLoad(gameObject);
            Application.runInBackground = true;
        }
        catch
        {
            // BepInEx's global object already persists.
        }
        _runtimeMemory = NaturalMemory.CreatePipeline(_memory, _config);
        TickSemanticRuntime();
        TickSttRuntime();
        TickTtsRuntime();
        NativeEventLog.Trace("memory.natural.initialization", "mod", "system", "natural memory writer initialization",
            "writer=" + _config.MemoryUserWriteEnabled + ";extract_every_turn=" + _config.AutonomousMemoryExtractEveryTurn);
        NativeEventLog.Trace("bridge.start", "mod", "system",
            "LilithBridge ready; native interactions are preserved");
    }

    private void OnApplicationFocus(bool hasFocus)
    {
        if (!hasFocus)
        {
            _focusLost = true;
            _focusLostAt = Time.unscaledTime;
            return;
        }
        if (_focusLost && Time.unscaledTime - _focusLostAt >= 30f)
        {
            _sessionState.PlayerRecentlyReturned = true;
            _lastReturnAt = Time.unscaledTime;
        }
        _focusLost = false;
    }

    private readonly NativeRequestStatus _requestStatus = new();
    private readonly NativeSaveStatus _saveStatus = new();

    private bool _endingSession;
    private readonly WindowLight _windowLight = new();

    private void CloseDialogueForShutdown()
    {
        // The presenter sends its final appearance and cancellation receipts
        // synchronously through Instance. Keep that route alive until it drains.
        if (_endingSession || !ReferenceEquals(Instance, this)) return;
        _endingSession = true;
        try { CancelPendingDialogue(reason: "session_end"); }
        finally { if (ReferenceEquals(Instance, this)) Instance = null; }
    }

    private void OnDestroy()
    {
        try { Plugin.PluginLog.LogInfo("LilithBridge lifecycle: controller destroyed"); } catch { }
        try { CloseDialogueForShutdown(); }
        catch (Exception ex)
        {
            // A failed final receipt must not strand input hooks or workers.
            try { Plugin.PluginLog.LogWarning("Closing dialogue at shutdown: " + ex.GetType().Name); } catch { }
        }
        try { _windowLight.Close(DataPaths.Root()); } catch { }
        DestroySharedActivity();
        StopSemanticRuntime();
        StopSttRuntime();
        StopTtsRuntime();
        LocalInference.Stop();
        _sensoryClient.Dispose();
        _activeDialogue?.Dispose();
        _inputField.Destroy();
        _requestStatus.Destroy();
        _saveStatus.Destroy();
        _historyWindow.Destroy();
        _b1SelectionWindow.Destroy();
        DisposeEmbodiedResources();
        NativeUiViewport.Clear();
        ActionExecutor.Clear();
        NativeWindowPeekDirector.Clear();
        NativePoseGate.Clear();
        NativeInput.UninstallKeyboardHook();
        _client.Dispose();
        try
        {
            LastSceneSummary? summary = _sessionState.CreateLastSceneSummary();
            if (summary != null)
                _memory.SaveLastSceneSummary(summary);
        }
        catch
        {
            // Best-effort on shutdown.
        }
        NativeEventLog.Flush();
    }

    private void Update()
    {
        if (!_reportedFirstUpdate)
        {
            _reportedFirstUpdate = true;
            try { Plugin.PluginLog.LogInfo("LilithBridge lifecycle: first Update"); } catch { }
        }
        BeginPreparationFrame();
        if (Time.unscaledTime >= _nextConfigReload)
        {
            _nextConfigReload = Time.unscaledTime + 1f;
            _config = ConfigStore.Refresh();
            _windowLight.Sample(Time.unscaledTime,_systemReady && WindowLight.Enabled(_config));
            _inputField.RefreshThinkingMode(_config);
        }

        TickSemanticRuntime();
        TickSensoryRuntime();
        TickSttRuntime();
        TickTtsRuntime();
        if (!_systemReady)
            TryBecomeReady();
        if (_systemReady && Time.unscaledTime >= _nextInteractionSubscribe)
        {
            _nextInteractionSubscribe = Time.unscaledTime + 2f;
            NativeInteractionSubscriber.Subscribe();
        }

        TraceInput();
        TrackNativeDialogue();
        NativeBubblePresenter.Tick();
        TickStagedAfterbeat();
        TickEmbodiedVerbs();
        TrackCharacterState();
        MaybeSavePersonaState();
        MaybeSaveLastSceneSummary();
        TrackForegroundApp();
        TrackNativeStateChanges();
        MaybeTriggerProactive();
        TickTestInput();
        TryScheduleMemoAnnotation();
        TryScheduleNoteSupplement();
        TryDeliverPendingPaper();
        TryScheduleReflection();
        TryConsolidateDream();
        TickSharedActivity();
        _b1SelectionWindow.Tick();
        ObservePreparationBeforeDrain();
        DrainMain();
        _requestStatus.Tick(transform, _inputField.StyleText, _activeDialogue,
            _requestPending && !_historyWindow.IsOpen && !_b1SelectionWindow.IsOpen
            && !_sharedWindow.OwnsKeyboard && !_inputField.UiConsumesKeyboard
            && LilithChoiceDirector.AllowsEnterWhenOptionsShowing(_sessionState.PlayerOptionsShowing, _choiceDirector.IsAiChoiceActive)
            && !NativeStateInspector.IsSleeping
            && NativeInput.IsGameForeground(), _listening ? _inputField : null);
        _saveStatus.Tick(transform, _inputField.StyleText, _memory, NativeInput.IsGameForeground());
        NativeUiViewport.Tick();
        _inputField.TickMonitorLease();
        TickScreenCapture();
        ValidateReviewHandoffBoundary();
        TickTemporaryWork();
        UpdateVitalState();
        ActionExecutor.SetWaiting(
            (_listening || (_requestPending && !_proactiveRequest)) && !NativeStateInspector.IsSleeping,
            _sessionState);
        MicroReactionDirector.Tick(_sessionState, Time.unscaledTime, _config);
        NativeWindowPeekDirector.Tick(Time.unscaledTime);
        NativePoseGate.Tick(Time.unscaledTime);
        if (!ActionDirector.NativeBusy(_sessionState))
            ActionExecutor.Tick(Time.unscaledTime);

        bool isGameForeground = NativeInput.IsGameForeground();
        bool effectiveUnityFocus = NativeInput.HasEffectiveUnityFocus(Application.isFocused);
        bool overlayActive = IsOverlayActive();
        bool anyModalOrInputUiOpen = _b1SelectionWindow.IsOpen || _historyWindow.IsOpen || _sharedWindow.IsOpen || _inputField.IsOpen;
        UpdateCharacterFocusLease(isGameForeground, overlayActive);
        bool hasCharacterFocusLease = HasActiveCharacterFocusLease(Time.unscaledTime);
        bool gameHasInputFocus = DialogueUiFocus.AllowsKeyboard(
            isGameForeground,
            effectiveUnityFocus,
            overlayActive,
            anyModalOrInputUiOpen,
            hasCharacterFocusLease);
        bool composing = gameHasInputFocus && anyModalOrInputUiOpen && !string.IsNullOrEmpty(Input.compositionString);
        bool shouldInterceptEnter = Time.unscaledTime < _submitEnter.ReopenAfter
            || (anyModalOrInputUiOpen && gameHasInputFocus)
            || (!anyModalOrInputUiOpen && gameHasInputFocus && CanOpenReplyWindow());
        NativeInput.UpdateEnterInterception(shouldInterceptEnter && gameHasInputFocus && !composing,
            hasCharacterFocusLease && !isGameForeground ? _leaseExternalForegroundHwnd : IntPtr.Zero,
            opening: !anyModalOrInputUiOpen && !_listening && Time.unscaledTime >= _submitEnter.ReopenAfter);

        var enterSource = NativeInput.ReadEnterSource(gameHasInputFocus);
        bool escapeDown = NativeInput.IsKeyDown(KeyCode.Escape);
        bool enter = _submitEnter.ReadSignal(enterSource, composing, _listening, Time.unscaledTime);
        bool escape = escapeDown && !_escapeDown && gameHasInputFocus;
        _escapeDown = escapeDown;
        if (_b1SelectionWindow.IsOpen)
        {
            if (escape && Input.compositionString.Length == 0) CloseB1Selection();
            return; // Selection owns keyboard; Enter never applies or sends chat.
        }
        if (_sharedWindow.OwnsKeyboard)
        {
            if (escape && Input.compositionString.Length == 0) CloseSharedActivity();
            return;
        }
        if (_historyWindow.IsOpen)
        {
            _historyWindow.Tick();
            if (escape && gameHasInputFocus) CloseDialogueHistory();
            return; // History search owns Enter; chat draft and dialogue owner are untouched.
        }
        if (_inputField.UiConsumesKeyboard)
        {
            if (IsSttActive) CancelSttRecording(restorePrefix: false);
            if (escape && gameHasInputFocus) _inputField.CloseMenu();
            return; // Menu Enter/Esc and the closing click never submit the draft.
        }
        TryHandleSttHotkey(gameHasInputFocus);
        if (enter)
        {
            NativeStateInspector.TrySummonIfHidden("enter");
            NativeWindowPeekDirector.CancelForPlayer();
            NativeEventLog.Trace("input.enter", "game", "player",
                "Enter pressed", NativeInput.DescribeFocus()
                    + $";source={enterSource};editing={_listening};frame={Time.frameCount}");
        }
        if (escape)
        {
            NativeStateInspector.TrySummonIfHidden("escape");
            NativeWindowPeekDirector.CancelForPlayer();
            NativeEventLog.Trace("input.escape", "game", "player",
                "Escape pressed", NativeInput.DescribeFocus());
        }
        if (_listening)
        {
            _inputField.EnsureFocus();
            _inputField.RefreshLayout();
            if (gameHasInputFocus
                && (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl))
                && Input.GetKeyDown(KeyCode.V))
            {
                _inputField.TryAttachFromClipboard(_config);
            }
            bool shiftEnter = enter
                && _config.InputMultiLine
                && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift));
            if (enter && gameHasInputFocus && Time.unscaledTime >= _ignoreEnterUntil && !shiftEnter)
            {
                if (HandleEnterWhileSttActive())
                {
                    // Recording ended into the input box for manual review; never auto-submit.
                }
                else if (_inputField.Text.Trim().Length > 0 || _inputField.HasPendingAttachment)
                {
                    _inputField.SubmitCurrent();
                }
                else
                {
                    // The authorization belongs to the submitted input attempt even
                    // when the text is empty; consume it and refresh the visible state.
                    ConsumeReviewAuthorization();
                    _inputField.RefreshReviewAuthorization(false);
                    NativeEventLog.Trace("input.empty", "mod", "player",
                        "empty Enter ignored; input stays open; review authorization consumed");
                }
            }
            else if (escape && gameHasInputFocus)
                CancelInput();
        }
        else if (escape && gameHasInputFocus && Time.unscaledTime >= _ignoreEscapeUntil && TryCancelPendingDelivery("escape"))
        {
            // The shared transition owns the input-independent state change; it
            // covers a pending request, a completed reply waiting for its
            // playback window, and a delivery that is currently displayed.
        }
        else if (enter)
        {
            if (gameHasInputFocus && CanOpenReplyWindow())
            {
                if (_choiceDirector.IsAiChoiceActive)
                    _choiceDirector.HandleEnterTableFlip();
                OpenInput();
            }
            else
            {
                NativeEventLog.Trace("input.blocked", "mod", "player",
                    "Enter pressed but input was not opened",
                    $"foreground={NativeInput.IsGameForeground()};unityFocus={Application.isFocused};overlay={IsOverlayActive()};" +
                    $"replyWindowLeft={Math.Max(0f, _replyWindowUntil - Time.unscaledTime):0.0};" +
                    $"story={HasActiveNativeStory()};pending={_requestPending};queued={_queuedReply != null}");
            }
        }

        if (_queuedReply != null)
        {
            if (!CanShowReplyNow())
            {
                TracePlaybackDeferred();
            }
            else
            {
                ActionDecision decision = ActionDirector.Decide(_queuedReply, _sessionState, _config);
                if (decision.Defer)
                {
                    TracePlaybackDeferred();
                    return;
                }
                if (!decision.Allow)
                {
                    NativeEventLog.Trace("action.rejected", "mod", "lilith",
                        _queuedReply.Action, decision.Reason);
                    CancelQueuedReply("action_rejected", "suppressed");
                    return;
                }
                // The UI-independent tail of this state transfer is shared with
                // the offline harness (Delivery.cs); the native playback gate
                // above stays here in Update.
                TryBeginQueuedReplyDisplay();
            }
        }
        TickDesktopArrange();
        FlushPendingManualClick();
    }

    internal void OnNativeOptionClick(string text, int index)
    {
        bool preservePose = NativeHooks.IsSnackMenuPoseHoldActive;
        if (!preservePose)
        {
            NativeStateInspector.TrySummonIfHidden("option");
            NativeWindowPeekDirector.CancelForPlayer();
        }
        else
        {
            NativeHooks.ClearSnackMenuPoseHold();
        }
        bool hasSpokenText = !string.IsNullOrWhiteSpace(text);
        string value = hasSpokenText ? text.Trim() : "option-" + index;
        string eventId = hasSpokenText ? Guid.NewGuid().ToString("N") : "";
        _memory.AddNative("player", value, "player-option");
        if (hasSpokenText)
        {
            _memory.AddSpokenLine("player", value, eventId);
            _memory.RegisterCurrentNativeSource(eventId);
        }
        _memory.AddEvent("player.option", "selected native option: " + value, "index=" + index);
        NotifyDirectCharacterInteraction();
        NotifyPlayerActivityForEmbodiedVerbs("native_option", isFormalSubmission: false);
        if (_snackSessionActive)
        {
            _memory.AddMemory(
                string.IsNullOrWhiteSpace(value)
                    ? "玩家选择了点心时间选项"
                    : "玩家选择了点心时间选项：" + value);
            if (value.IndexOf("结束", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("点心", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("snack", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _snackSessionActive = false;
            }
        }
        _sessionState.AddSceneEvent(new LilithSceneEvent
        {
            Kind = SceneEventKind.OptionSelected,
            Actor = "player",
            EventId = eventId,
            Details = value + " (index=" + index + ")"
        });
    }

    internal void OnNativeOptionsShown(string joinedOptions)
    {
        if (!NativeHooks.IsSnackMenuPoseHoldActive)
        {
            NativeStateInspector.TrySummonIfHidden("options_shown");
            NativeWindowPeekDirector.CancelForPlayer();
        }
        if (string.IsNullOrWhiteSpace(joinedOptions))
            return;
        _memory.AddEvent("player.options_shown",
            "native player options shown",
            joinedOptions);
        _sessionState.AddSceneEvent(new LilithSceneEvent
        {
            Kind = SceneEventKind.OptionShown,
            Actor = "game",
            Details = joinedOptions
        });
    }

    internal void OnNativeMenuAction(string kind, string text, string details = "")
    {
        NotifyDirectCharacterInteraction();
        NotifyPlayerActivityForEmbodiedVerbs("native_option", isFormalSubmission: false);
        // Opening a menu is an event, not evidence that snack-time began.
        _memory.AddEvent("native.menu." + kind, text, details, "player");
        _sessionState.AddSceneEvent(new LilithSceneEvent
        {
            Kind = SceneEventKind.StateChanged,
            Actor = "game",
            Details = "native_menu=" + kind + ";" + details
        });
        NotifySensoryHostEvent("native_menu_open", kind);
        if (string.Equals(kind, "memories", StringComparison.OrdinalIgnoreCase))
            OnNativePaperInboxOpened("memories_menu");
        NativeEventLog.Trace("native.menu." + kind, "game", "player", text, details);
    }

    internal void OnNativeMemoWritten(string kind, string text)
    {
        _memory.AddEvent("native_memo." + kind, "memo written", text, "lilith");
        _sessionState.AddSceneEvent(new LilithSceneEvent
        {
            Kind = SceneEventKind.StateChanged,
            Actor = "lilith",
            Details = "memo_written=" + kind + ";" + text
        });
    }

    internal void OnNativeHitArea(CharacterHitAreaType hitArea, Vector3 clickWorldPoint)
    {
        NativeStateInspector.TrySummonIfHidden("hit_area");
        NativeWindowPeekDirector.CancelForPlayer();
        if (hitArea == CharacterHitAreaType.Unknown)
            return;
        _lastNativeHitArea = hitArea;
        _lastNativeHitAreaAt = Time.unscaledTime;
        _pendingManualClick = null;
        _pendingManualClickAt = float.NegativeInfinity;
        _memory.AddEvent("player.native_hit_area",
            "touched Lilith " + hitArea,
            string.Format("world={0:0},{1:0};native=true",
                clickWorldPoint.x, clickWorldPoint.y));
        _memory.AddInteractionMemory(
            "玩家触碰了莉莉丝的",
            hitArea.ToString(),
            "native_hit_area");
        _sessionState.AddSceneEvent(new LilithSceneEvent
        {
            Kind = SceneEventKind.NativeHitArea,
            Actor = "player",
            Area = hitArea.ToString(),
            Position = clickWorldPoint,
            Details = "native=true"
        });
    }

    internal void OnNativeDoubleClick()
    {
        NativeWindowPeekDirector.CancelForPlayer();
        _lastNativeDoubleClickAt = Time.unscaledTime;
        _pendingManualClick = null;
        _pendingManualClickAt = float.NegativeInfinity;
        _memory.AddEvent("player.native_double_click", "double-clicked Lilith", "native=true", "player");
        _sessionState.AddSceneEvent(new LilithSceneEvent
        {
            Kind = SceneEventKind.DoubleClick,
            Actor = "player",
            Details = "native=true"
        });
    }

    internal void OnNativeDragStart()
    {
        NativeStateInspector.TrySummonIfHidden("native_drag_start");
        NativeWindowPeekDirector.CancelForPlayer();
        _memory.AddEvent("character.native_drag_start", "native drag started", "", "lilith");
    }

    internal void OnNativeDragEnd()
    {
        NativeStateInspector.TrySummonIfHidden("native_drag_end");
        NativeWindowPeekDirector.CancelForPlayer();
        _memory.AddEvent("character.native_drag_end", "native drag ended", "", "lilith");
    }

    internal void OnNativeHoverEnter()
    {
        NativeEventLog.Trace("input.native_hover", "game", "player",
            "native hover entered Lilith");
    }

    internal void OnNativeHoverExit()
    {
        NativeEventLog.Trace("input.native_hover", "game", "player",
            "native hover left Lilith");
    }

    private void TryBecomeReady()
    {
        try
        {
            if (DialogueManager.instance == null
                || CharacterController.instance == null
                || UnityEngine.Object.FindObjectOfType<PlayerLineController>(true) == null)
                return;
            _systemReady = true;
            _systemReadyAt = Time.unscaledTime;
            if (_config.ActionInventoryEnabled && !_actionInventoryGenerated)
            {
                _actionInventoryGenerated = true;
                NativeActionInventory.TryWriteReport(_config, _sessionState);
            }
            if (_config.RawAnimationProbeEnabled && !_rawAnimationProbeGenerated)
            {
                _rawAnimationProbeGenerated = true;
                RawAnimationProbe.TryWriteReport(_config);
            }
            if (_config.ActionPoseClothingAuditEnabled && !_actionPoseClothingAuditGenerated)
            {
                _actionPoseClothingAuditGenerated = true;
                ActionPoseClothingResolverAudit.TryWriteReport(_config);
            }
            _memory.ApplyPersonaState(_sessionState);
            _nextPersonaSave = Time.unscaledTime + 8f;
            _desktopArrangeInspectPending = _config.DesktopArrangeTestInspect;
            if (_config.ReplyWindowSeconds <= 0)
                _replyWindowUntil = float.PositiveInfinity;
            else
                _replyWindowUntil = Time.unscaledTime + _config.ReplyWindowSeconds;
            NativeEventLog.Trace("bridge.ready", "mod", "system",
                "native dialogue, character and player-line systems are ready");
            NativeEventLog.Trace("input.available", "mod", "player",
                "Enter can open a short reply while Lilith is idle",
                "reply_window=" + (_config.ReplyWindowSeconds <= 0
                    ? "always"
                    : _config.ReplyWindowSeconds.ToString()));
            NativeInteractionSubscriber.Subscribe();
            _nextMemoAnnotationAt = Time.unscaledTime + _config.MemoAnnotationIntervalSeconds;
            // The interval is the cooldown between reflections, not a startup
            // delay: a short session may reflect as soon as it has real material.
            _nextReflectionAt = 0f;
            _memory.InitializeReflectionWindow(_reflectionWindow, _config.ReflectionEnabled);
            InitializePaperTraces();
            if (_config.SealedEncounterEnabled) new SealedEncounterWorkspace(DataPaths.Root()).PrimeShelf();
            // Like reflection: the interval is a cooldown between passes, not a
            // startup delay. The first pass runs once the window has material.
            _nextDreamAt = 0f;
            NativeEventLog.Trace("bridge.config", "mod", "system",
                "runtime meta flags",
                RuntimeDirector.DescribeRuntime(_config));
            try
            {
                string memoSnapshot = NativeMemoContext.Build();
                NativeEventLog.Trace("native_memo.snapshot", "mod", "system",
                    memoSnapshot.Length > 0 ? memoSnapshot : "no memo data",
                    "read_only");
            }
            catch (Exception error)
            {
                NativeEventLog.Trace("native_memo.snapshot_error", "mod", "system",
                    error.Message);
            }
            try
            {
                string snackSnapshot = NativeSnackStatus.Build();
                NativeEventLog.Trace("native.snack.snapshot", "mod", "system",
                    snackSnapshot,
                    "read_only");
            }
            catch (Exception error)
            {
                NativeEventLog.Trace("native.snack.snapshot_error", "mod", "system",
                    error.Message);
            }
            if (_config.DebugProactive && !_debugProactiveTriggered)
            {
                _debugProactiveTriggered = true;
                _pendingProactiveReason = "程序测试：检测到玩家正在使用电脑。";
                NativeEventLog.Trace("meta.proactive.debug", "mod", "system",
                    "debug proactive trigger armed");
            }
        }
        catch (Exception error)
        {
            if (!_reportedReadyFault)
            {
                _reportedReadyFault = true;
                try { Plugin.PluginLog.LogWarning("LilithBridge readiness probe: " + error.GetType().Name); } catch { }
            }
            // Wait for the scene to finish loading.
        }
    }

    private void TrackNativeDialogue()
    {
        try
        {
            DialogueManager? manager = DialogueManager.instance;
            DialogueNode? node = manager?.CurrentNode;
            bool active = manager != null
                && (manager.IsDialogueActive || manager.IsBusyOrAwaitingResponse || SafeOptionsShowing());
            if (active && !_aiSpeechActive && !NativeBubblePresenter.HasPendingReply
                && node is { id: > 0 } && !_nativeLinkage.BlockOpen)
            {
                CancelNativeLinkage("new_native_block");
                _nativeLinkage.Begin();
                _memory.BeginCurrentNativeBlock();
            }

            if (active && !_aiSpeechActive && !NativeBubblePresenter.HasPendingReply
                && node != null && node.id > 0 && _nativeLinkage.ObserveNode(node.id))
            {
                CancelTtsSpeech("native_dialogue");
                _lastNativeNodeId = node.id;
                string role = ResolveNativeSpeaker(node);
                string action = node.actionType is not (LilithActionType.None or LilithActionType.Idle)
                    ? node.actionType.ToString()
                    : "";
                _memory.AddNative(role, node.text, action);
                string eventId = Guid.NewGuid().ToString("N");
                _memory.AddSpokenLine(role, node.text, eventId);
                _memory.RegisterCurrentNativeSource(eventId,
                    !role.Equals("lilith", StringComparison.OrdinalIgnoreCase)
                        && !role.Equals("player", StringComparison.OrdinalIgnoreCase));
                _nativeLinkage.AddSource(eventId);
                if (role.Equals("lilith", StringComparison.OrdinalIgnoreCase))
                {
                    _memory.AddInteractionMemory("莉莉丝当时说：" + node.text, "", "native_line");
                }
                if (_snackSessionActive || IsSnackDialogueNode(node))
                {
                    _snackSessionActive = true;
                    _memory.AddMemory(node.text, "点心时间台词", role);
                }
                NativeEventLog.Trace("native.dialogue_start", "game", role,
                    "native dialogue started",
                    "id=" + node.id + ";action=" + action);
                _sessionState.AddSceneEvent(new LilithSceneEvent
                {
                    EventId = eventId,
                    Kind = SceneEventKind.DialogueStart,
                    Actor = role,
                    Details = node.text
                });
            }

            if (_nativeWasActive && !active)
            {
                _nativeWasActive = false;
                _lastNativeNodeId = -1;
                _lastNativeDialogueEndAt = Time.unscaledTime;
                OnNativeDialogueEnd();
                _nativeLinkage.End(Time.unscaledTime, DateTimeOffset.UtcNow, _config.ReactToNativeDialogue && _config.ProactiveEnabled);
                _sessionState.AddSceneEvent(new LilithSceneEvent
                {
                    Kind = SceneEventKind.DialogueEnd,
                    Actor = "game"
                });
            }
            else if (active)
            {
                _nativeWasActive = true;
            }
            _sessionState.NativeDialogueActive = active;
            _sessionState.PlayerOptionsShowing = SafeOptionsShowing();
            _sessionState.BusyOrAwaitingResponse = manager?.IsBusyOrAwaitingResponse == true;
        }
        catch
        {
            // Native dialogue tracking is best effort.
        }
    }

    private void OnNativeDialogueEnd()
    {
        if (FinishTemporaryBubble()) return;
        bool wasAiSpeech = _aiSpeechActive;
        NativeWindowPeekDirector.SuppressFor(60f);
        NativeEventLog.Trace("window_peek.protect", "mod", "system",
            "state-transition peek cooldown started",
            "seconds=60");
        _replyWindowUntil = _config.ReplyWindowSeconds <= 0
            ? float.PositiveInfinity
            : Time.unscaledTime + _config.ReplyWindowSeconds;
        bool moreChunks = NativeBubblePresenter.OnChunkFinished();
        if (moreChunks)
        {
            _aiSpeechActive = true;
            NativeEventLog.Trace("ai.speech_continue", "mod", "lilith",
                "AI bubble continued with next segment");
        }
        else if (_aiSpeechActive)
        {
            _aiSpeechActive = false;
            _lastAiSpeechEndAt = Time.unscaledTime;
            NativeEventLog.Trace("ai.speech_end", "mod", "lilith", "AI bubble finished");
        }
        NativeEventLog.Trace("dialogue.end", "game", "lilith",
            "native dialogue block ended; Enter may open a short reply",
            "window=" + _config.ReplyWindowSeconds
            + ";source=" + (wasAiSpeech ? "ai_bubble" : "native"));
    }

    private void TrackCharacterState()
    {
        if (Time.unscaledTime < _nextStateCheck)
            return;
        _nextStateCheck = Time.unscaledTime + 0.12f;

        try
        {
            var character = CharacterController.instance;
            var state = UnityEngine.Object.FindObjectOfType<LilithStateManager>(true);
            bool drag = state?.IsDrag == true || character?.IsDrag == true;
            bool interact = state?.IsInteracting == true || character?.IsInteracting == true;
            if (drag && !_lastDrag && !_leftDragging)
            {
                _memory.AddEvent("character.drag", "Lilith was dragged by the player", "", "lilith");
                if (_aiSpeechActive || NativeBubblePresenter.HasPendingReply)
                    NotifySensoryHostEvent("speech_interrupted", "dragged_mid_speech");
                _sessionState.AddSceneEvent(new LilithSceneEvent
                {
                    Kind = SceneEventKind.DragStart,
                    Actor = "lilith"
                });
            }
            if (!drag && _lastDrag)
            {
                _memory.AddEvent("character.drag_end", "the player released Lilith", "", "lilith");
                _sessionState.AddSceneEvent(new LilithSceneEvent
                {
                    Kind = SceneEventKind.DragEnd,
                    Actor = "lilith"
                });
            }
            _lastDrag = drag;

            if (interact && !_lastInteract)
            {
                _memory.AddEvent("character.interact", "the player is touching/interacting with Lilith", "", "lilith");
                _sessionState.AddSceneEvent(new LilithSceneEvent
                {
                    Kind = SceneEventKind.Touch,
                    Actor = "player",
                    Details = "interact_start"
                });
            }
            if (!interact && _lastInteract)
                _memory.AddEvent("character.interact_end", "the player stopped touching Lilith", "", "lilith");
            _lastInteract = interact;

            LilithActionType action = state?.ActionType ?? character?.ActionType ?? LilithActionType.None;
            if (action != _lastAction && IsInterestingAction(action))
            {
                _lastAction = action;
                _memory.AddEvent("character.action", "Lilith action: " + DescribeAction(action), "", "lilith");
                _sessionState.AddSceneEvent(new LilithSceneEvent
                {
                    Kind = SceneEventKind.CharacterAction,
                    Actor = "lilith",
                    Area = action.ToString(),
                    Details = DescribeAction(action)
                });
                ActionExecutor.RecordNativeAction(action);
            }
            else if (action != _lastAction)
            {
                _lastAction = action;
            }

            // An unavailable manager is not an observed false body state.
            // Keep the last readable baseline and snapshot until sampling resumes.
            if (state != null)
            {
                bool sleep = state.IsSleep;
                bool sit = state.IsSit;
                bool lie = state.IsLieDown;
                if (sleep != _lastSleep)
                {
                    _lastSleep = sleep;
                    _memory.AddEvent("character.state", sleep ? "Lilith fell asleep" : "Lilith woke up", "", "lilith");
                    _sessionState.AddSceneEvent(new LilithSceneEvent
                    {
                        Kind = SceneEventKind.NativeStateChanged,
                        Actor = "lilith",
                        Details = sleep ? "sleep" : "awake"
                    });
                }
                if (sit != _lastSit)
                {
                    _lastSit = sit;
                    _memory.AddEvent("character.state", sit ? "Lilith sat down" : "Lilith stood up", "", "lilith");
                    _sessionState.AddSceneEvent(new LilithSceneEvent
                    {
                        Kind = SceneEventKind.NativeStateChanged,
                        Actor = "lilith",
                        Details = sit ? "sit" : "stand"
                    });
                }
                if (lie != _lastLie)
                {
                    _lastLie = lie;
                    _memory.AddEvent("character.state", lie ? "Lilith lay down" : "Lilith got up", "", "lilith");
                    _sessionState.AddSceneEvent(new LilithSceneEvent
                    {
                        Kind = SceneEventKind.NativeStateChanged,
                        Actor = "lilith",
                        Details = lie ? "lie" : "getup"
                    });
                }

                _sessionState.Native.IsSleep = sleep;
                _sessionState.Native.IsLieDown = lie;
                _sessionState.Native.IsSit = sit;
                _sessionState.Native.IsSofaSit = state.IsSofaSit;
                _sessionState.Native.IsSitFrozen = state.IsSitFrozen;
            }
            _sessionState.Native.IsInteracting = interact;
            _sessionState.Native.IsDragging = drag;
            _sessionState.Native.IsSpeaking = character?.IsDialogueActive == true;
            _sessionState.Native.SecondsSinceDragEnd = state?.SecondsSinceDragEnd ?? 0f;
            _sessionState.Native.CharacterHeightWorld = state?.CharacterHeightWorld ?? 0f;
            _sessionState.Native.BubbleHeadDropWorldY = state?.BubbleHeadDropWorldY ?? 0f;
            _sessionState.Native.ActionType = action;
            _sessionState.Belief.ObserveNative(_sessionState.Native.Describe());
        }
        catch
        {
            // Character state tracking is best effort.
        }
    }

    private const float ProactiveReturnSettleSeconds = 10f;

    private void RefreshTimeAndReturnState()
    {
        _sessionState.Now = DateTimeOffset.Now;
        _sessionState.UpdateTimePhase(DateTime.Now);
        if (_lastReturnAt > 0f && Time.unscaledTime - _lastReturnAt > 35f)
        {
            _sessionState.PlayerRecentlyReturned = false;
            _lastReturnAt = 0f;
        }
    }

    private void UpdateVitalState()
    {
        RefreshTimeAndReturnState();
        // Player words remain dialogue evidence. A keyword or mere non-empty
        // utterance does not establish warmth, complaint intent, or a mood.
        // This path owns only these exact derived mood/reason pairs and the
        // neutral initial state. Caring and other owners cannot be overwritten
        // by either a new short-lived candidate or its expiry.
        bool ownsDerivedMood = (_sessionState.Mood, _sessionState.MoodReason) is
            (MoodKind.Calm, "")
            or (MoodKind.Shy, "player_touched_recently")
            or (MoodKind.Happy, "player_returned")
            or (MoodKind.Tired, "late_night");
        if (ownsDerivedMood)
        {
            _sessionState.Mood = MoodKind.Calm;
            _sessionState.MoodReason = "";
            if (_sessionState.RecentEvents.Count > 0)
            {
                LilithSceneEvent last = _sessionState.RecentEvents[^1];
                if (last.Kind is SceneEventKind.Touch or SceneEventKind.NativeHitArea
                    && DateTimeOffset.UtcNow - last.Timestamp < TimeSpan.FromSeconds(90))
                {
                    _sessionState.Mood = MoodKind.Shy;
                    _sessionState.MoodReason = "player_touched_recently";
                }
                else if (_sessionState.PlayerRecentlyReturned)
                {
                    _sessionState.Mood = MoodKind.Happy;
                    _sessionState.MoodReason = "player_returned";
                }
                else if (_sessionState.TimePhase == TimePhase.LateNight)
                {
                    _sessionState.Mood = MoodKind.Tired;
                    _sessionState.MoodReason = "late_night";
                }
            }
        }

        if (_listening)
            _sessionState.Attention = AttentionTarget.Player;
        else if (_requestPending)
            _sessionState.Attention = AttentionTarget.Screen;
        else if (_sessionState.NativeDialogueActive)
            _sessionState.Attention = AttentionTarget.Native;
        else if (_sessionState.ForegroundApp != null
            && !_sessionState.ForegroundApp.Category.Equals("desktop", StringComparison.OrdinalIgnoreCase)
            && !_sessionState.ForegroundApp.Category.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            _sessionState.Attention = AttentionTarget.Screen;
        else if (_sessionState.PlayerRecentlyReturned)
            _sessionState.Attention = AttentionTarget.Player;
        else
            _sessionState.Attention = _sessionState.TimePhase == TimePhase.LateNight
                ? AttentionTarget.Self
                : AttentionTarget.Idle;
        _sessionState.MomentListening = _listening;
        _sessionState.MomentAboutToSpeak = _queuedReply != null;
        _sessionState.MomentWaitingForPlayer = _sessionState.NativeDialogueActive
            || _sessionState.PlayerOptionsShowing
            || _sessionState.BusyOrAwaitingResponse;
    }

    private void MaybeSavePersonaState()
    {
        if (!_systemReady || Time.unscaledTime < _nextPersonaSave)
            return;
        _nextPersonaSave = Time.unscaledTime + 30f;
        try { _memory.SavePersonaState(_sessionState); }
        catch { /* MemoryStore records the stable reason; keep this frame alive. */ }
    }

    private void MaybeSaveLastSceneSummary()
    {
        if (!_systemReady || Time.unscaledTime < _nextSceneSummarySave)
            return;
        _nextSceneSummarySave = Time.unscaledTime + 30f;
        LastSceneSummary? summary = _sessionState.CreateLastSceneSummary();
        if (summary != null)
        {
            try { _memory.SaveLastSceneSummary(summary); }
            catch { /* Preserve the 30-second retry cadence and visible failure. */ }
        }
    }

    private static bool HasAny(string text, params string[] terms)
    {
        foreach (string term in terms)
        {
            if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void TrackForegroundApp()
    {
        if (Time.unscaledTime < _nextAppCheck)
            return;
        _nextAppCheck = Time.unscaledTime + 2f;
        ForegroundAppInfo? app = _config.AppAwarenessEnabled ? AppAwareness.GetCurrent() : null;
        _sessionState.ForegroundApp = app;
        _sessionState.Belief.ObserveForeground(app);
        if (app == null || (_lastApp != null && _lastApp.SameAs(app)))
            return;
        _lastApp = app;
        try
        {
            AppAwareRemarkGate.TrackForeground(app.ProcessName);
        }
        catch
        {
            // Native remark tracking is optional.
        }
        _memory.AddEvent("meta.app_foreground", "foreground app changed", app.DescribeRedacted(), "system");
        _sessionState.AddSceneEvent(new LilithSceneEvent
        {
            Kind = SceneEventKind.AppForeground,
            Actor = "system",
            Details = app.DescribeRedacted()
        });
        NativeStateInspector.LogSnapshot("app_changed");
        return;
    }

    private void TrackNativeStateChanges()
    {
        if (Time.unscaledTime < _nextNativeStateCheck)
            return;
        _nextNativeStateCheck = Time.unscaledTime + 10f;

        bool music = NativeStateInspector.IsMusicPlayerRunning;
        if (music != _lastMusicRunning)
        {
            _lastMusicRunning = music;
            _memory.AddEvent("meta.music_player", music ? "external music player running" : "external music player stopped", "",
                "system");
            _sessionState.AddSceneEvent(new LilithSceneEvent
            {
                Kind = SceneEventKind.StateChanged,
                Actor = "system",
                Details = music ? "music_player=running" : "music_player=stopped"
            });
            NativeEventLog.Trace("meta.music_player", "mod", "system",
                music ? "external music detected" : "external music stopped");
        }

        bool rival = NativeStateInspector.IsRivalPetRunning;
        if (rival != _lastRivalPet)
        {
            _lastRivalPet = rival;
            _memory.AddEvent("meta.rival_pet", rival ? "rival desktop pet running" : "rival desktop pet stopped", "",
                "system");
            _sessionState.AddSceneEvent(new LilithSceneEvent
            {
                Kind = SceneEventKind.StateChanged,
                Actor = "system",
                Details = rival ? "rival_pet=running" : "rival_pet=stopped"
            });
            NativeEventLog.Trace("meta.rival_pet", "mod", "system",
                rival ? "rival pet detected" : "rival pet stopped");
        }
    }

    private void MaybeTriggerProactive()
    {
        if (SharedActivityRunning || SharedActivityUiBusy) return;
        ObserveNativeConversation();
        TickNativeLinkage();
        if (!_config.ProactiveEnabled || !_systemReady)
            return;
        float now = RuntimeClock();
        if (AwaitingChatGesture(now)) return;
        DateTime localNow = LocalNow();
        if (_systemReadyAt > 0f && now - _systemReadyAt < 30f)
            return;
        if (_aiSpeechActive || NativeBubblePresenter.HasPendingReply || _queuedReply != null
            || HasActiveNativeStoryForProactive() || NativeWidgetBridge.IsPomodoroWorkActive())
        {
            if (now >= _nextProactiveLog)
            {
                _nextProactiveLog = now + 3f;
                NativeEventLog.Trace("meta.proactive.priority_gate", "mod", "system",
                    "proactive suppressed while native dialogue or AI playback is active",
                    "ai_speech=" + _aiSpeechActive
                    + ";queued=" + (_queuedReply != null)
                    + ";native_busy=" + HasActiveNativeStoryForProactive());
            }
            return;
        }
        if (now - _lastAiSpeechEndAt < _config.ProactiveAfterReplyCooldownSeconds
            || now - _lastNativeDialogueEndAt
                < _config.ProactiveAfterNativeDialogueCooldownSeconds)
        {
            if (now >= _nextProactiveLog)
            {
                _nextProactiveLog = now + 3f;
                NativeEventLog.Trace("meta.proactive.quiet_gate", "mod", "system",
                    "proactive suppressed during post-conversation quiet window",
                    "reply_seconds_left=" + Math.Max(0f,
                        _config.ProactiveAfterReplyCooldownSeconds
                            - (now - _lastAiSpeechEndAt)).ToString("0")
                    + ";native_seconds_left=" + Math.Max(0f,
                        _config.ProactiveAfterNativeDialogueCooldownSeconds
                            - (now - _lastNativeDialogueEndAt)).ToString("0"));
            }
            return;
        }
        if (NativeStateInspector.IsNativeQuietForMod())
        {
            if (now >= _nextProactiveLog)
            {
                _nextProactiveLog = now + 3f;
                NativeEventLog.Trace("meta.proactive.native_gate", "mod", "system",
                    "native quiet state suppressed proactive",
                    NativeStateInspector.Describe());
            }
            return;
        }
        if (_listening || _requestPending || _queuedReply != null || HasActiveNativeStoryForProactive())
        {
            if (_pendingProactiveReason != null && now >= _nextProactiveLog)
            {
                _nextProactiveLog = now + 3f;
                NativeEventLog.Trace("meta.proactive.deferred", "mod", "system",
                    "proactive message deferred",
                    "reason=" + _pendingProactiveReason
                    + ";listening=" + _listening
                    + ";pending=" + _requestPending
                    + ";queued=" + (_queuedReply != null)
                    + ";busy=" + HasActiveNativeStoryForProactive());
            }
            return;
        }
        if (!_proactivePacing.IsGlobalReady(now))
        {
            if (_pendingProactiveReason != null && now >= _nextProactiveLog)
            {
                _nextProactiveLog = now + 3f;
                NativeEventLog.Trace("meta.proactive.cooldown", "mod", "system",
                    "proactive message in cooldown",
                    "reason=" + _pendingProactiveReason
                    + ";unanswered=" + _proactivePacing.ConsecutiveUnansweredSpeeches
                    + ";left=" + _proactivePacing.RemainingSeconds(now).ToString("0"));
            }
            return;
        }

        // Do not auto-fire proactive LLM turns solely because a native game idle line played.
        RefreshTimeAndReturnState();
        PocketDiscovery? suppliedDiscovery = null;
        PendingCraftReveal? suppliedCraft = null;
        int selectedSensoryProactiveSeq = 0;
        // Select from current state only after the existing wait gates release.
        if (_pendingProactiveReason == null)
        {
            bool appChangeAllowed = false;
            try
            {
                ForegroundAppInfo? foregroundApp = _sessionState.ForegroundApp;
                if (foregroundApp != null
                    && foregroundApp.Category is not ("desktop" or "unknown"))
                {
                    bool remarked = AppAwareRemarkGate.HasRemarkedThisSession(foregroundApp.Category);
                    bool ready = AppAwareRemarkGate.IsGlobalCooldownReady(SystemSensor.LocalTime);
                    appChangeAllowed = !remarked && ready;
                }
            }
            catch
            {
                // App-change remark gate is best effort.
            }
            SensorySnapshot sensory = _config.SensoryEnabled ? _sensoryClient.Latest : SensorySnapshot.Empty;
            string? sensoryProactiveKind = _config.SensoryProactiveReleaseEnabled && sensory.Available ? sensory.PendingProactive?.Kind : null;
            string? sensoryProactiveReason = _config.SensoryProactiveReleaseEnabled && sensory.Available ? sensory.PendingProactive?.Reason : null;
            int sensoryProactiveSeq = sensory.Available ? (sensory.PendingProactive?.Seq ?? 0) : 0;
            string? sensoryInterruptCost = _config.SensoryProactiveGateEnabled && sensory.Available ? sensory.InterruptCost : null;
            HashSet<string> suppressedKinds = _proactivePacing.BuildSuppressedKinds(now, localNow);
            if (_midSessionLingerFiredSincePlayerActivity)
                suppressedKinds.Add("mid_session_linger");
            bool returnSettled = _config.ProactiveOnReturn
                && (_lastReturnAt <= 0f || now - _lastReturnAt >= ProactiveReturnSettleSeconds);
            double sinceInteraction = NativeStateInspector.TimeSinceLastInteractionSeconds;
            // A restored draft can be considered without inventing a new chat.
            // All other candidates keep their original session-start condition.
            double quietSeconds = _sessionState.HasPlayerContribution ? sinceInteraction : -1;
            InitiativeCandidate? candidate = InitiativeSource.PickNextFiltered(
                _sessionState,
                _memory.GetLastSceneSummary(),
                _config.ProactiveOnUnfinishedTopic,
                _config.ProactiveOnAfterIntimate,
                _config.ProactiveOnLateNight,
                returnSettled,
                _config.ProactiveOnAppChange,
                appChangeAllowed,
                sensoryProactiveKind,
                sensoryProactiveReason,
                sensoryInterruptCost,
                suppressedKinds,
                quietSeconds);
            if (!suppressedKinds.Contains("own_draft") && CanCheckIdleDraft
                && (candidate == null || candidate.Priority < SelfDraftPriority) && !_choiceDirector.IsAiChoiceActive
                && !ConversationBusy && !NativeStateInspector.IsSleeping)
            {
                var self = QuietDraftOpportunity(now, sinceInteraction, IdleLifeDirector.GetSystemIdleSeconds(),
                    sensoryInterruptCost == "high_focus", DateTimeOffset.UtcNow);
                if (self != null) candidate = self;
            }
            if ((candidate == null || candidate.Priority < SelfDraftPriority)
                && !suppressedKinds.Contains("craft_return") && now >= _nextCraftReturnCheck && _craftWorker?.AwaitingReturn() is { } returningWork
                && !_choiceDirector.IsAiChoiceActive && !ConversationBusy && !NativeStateInspector.IsSleeping)
            {
                _nextCraftReturnCheck = now + 5f;
                candidate = CraftReturnOpportunity(returningWork, now, sinceInteraction,
                    IdleLifeDirector.GetSystemIdleSeconds(), sensoryInterruptCost == "high_focus") ?? candidate;
            }
            if (candidate == null && _config.EmbodiedVerbsEnabled && _config.EmbodiedIdleLifeEnabled
                && !suppressedKinds.Contains("quiet_presence") && now >= _nextQuietIdleCheckAt
                && now - _systemReadyAt >= IdleLifeDirector.MinQuietCoexistenceSeconds
                && !_choiceDirector.IsAiChoiceActive && !ConversationBusy
                && !NativeStateInspector.IsSleeping && !NativeStateInspector.IsNativeQuietForMod())
            {
                candidate = ClaimQuietPresence(now, sinceInteraction, IdleLifeDirector.GetSystemIdleSeconds(),
                    sensoryInterruptCost == "high_focus", DateTimeOffset.UtcNow);
            }
            if (candidate != null)
            {
                _pendingProactiveReason = candidate.Reason;
                _pendingProactiveKind = candidate.Kind;
                _pendingProactiveRecallQuery = candidate.RecallQuery;
                suppliedDiscovery = candidate.SuppliedDiscovery;
                suppliedCraft = candidate.SuppliedCraft;
                if (sensoryProactiveSeq > 0 && candidate.Kind == (sensoryProactiveKind ?? "activity_settled"))
                    selectedSensoryProactiveSeq = sensoryProactiveSeq;
                NativeEventLog.Trace("meta.proactive.event_candidate", "mod", "system",
                    "event-driven proactive candidate selected",
                    "kind=" + candidate.Kind + ";priority=" + candidate.Priority.ToString("0.00"));
            }
        }
        if (_pendingProactiveReason == null)
            return;
        string reason = _pendingProactiveReason;
        string dispatchedKind = _pendingProactiveKind;
        _pendingProactiveReason = null;
        _pendingProactiveKind = "";
        if (dispatchedKind == "craft_return" && (suppliedCraft == null || _craftWorker?.ClaimReturn(suppliedCraft) != true)) return;
        bool dispatched = (string.Equals(dispatchedKind, "mid_session_linger", StringComparison.Ordinal)
            || string.Equals(dispatchedKind, "own_discovery", StringComparison.Ordinal)
            || dispatchedKind is "own_draft" or "quiet_presence" or "reflection_idea" or "craft_return")
            && _config.EmbodiedVerbsEnabled
            ? SubmitAutonomousImpulse(reason, dispatchedKind, suppliedDiscovery, suppliedCraft)
            : SubmitProactive(reason, dispatchedKind, suppliedDiscovery);
        if (!dispatched)
            return;
        if (selectedSensoryProactiveSeq > 0)
            _sensoryClient.AcknowledgeConsumed(_config, selectedSensoryProactiveSeq, consumedProactive: true);
        _lastProactiveAt = now;
        _proactivePacing.MarkDispatched(now, dispatchedKind, localNow, _config);
        if (dispatchedKind is "mid_session_linger" or "own_draft" or "quiet_presence" or "reflection_idea")
        {
            MarkSelfOpportunityDispatched();
        }
        NativeEventLog.Trace("meta.proactive.send", "mod", "system",
            "proactive message sending", reason);
    }

    private static bool HasActiveNativeStoryForProactive()
    {
        try
        {
            DialogueManager? manager = DialogueManager.instance;
            if (manager?.IsDialogueActive == true
                || SafeOptionsShowing())
                return true;
        }
        catch
        {
            return true;
        }
        return false;
    }

    private static bool SafeOptionsShowing()
    {
        try
        {
            return PlayerLineController.IsAnyOptionsShowing;
        }
        catch
        {
            return false;
        }
    }

    internal bool IsNativeBusyForActions()
    {
        return HasActiveNativeStoryForProactive()
            || _sessionState.NativeDialogueActive
            || _sessionState.PlayerOptionsShowing
            || _sessionState.BusyOrAwaitingResponse;
    }

    internal bool IsAiBubbleActive => _aiSpeechActive;

    private void TraceInput()
    {
        if (BlocksNativePointerInput)
        {
            _lastLeft=Input.GetMouseButton(0);_lastRight=Input.GetMouseButton(1);_leftDragging=false;
            return;
        }
        try
        {
            var mouse = Input.mousePosition;
            bool left = Input.GetMouseButton(0);
            bool right = Input.GetMouseButton(1);
            float scroll = Input.mouseScrollDelta.y;
            if (left != _lastLeft)
            {
                if (left)
                {
                    NativeWindowPeekDirector.CancelForPlayer();
                    _leftDownAt = Time.unscaledTime;
                    _leftDownPosition = mouse;
                    _leftDragging = false;
                    // The native press hook can miss the manual touch fallback.
                    if (IsOnLilith(mouse)) NotifyCharacterPress();
                }
                else
                {
                    EndLeftGesture(mouse);
                }
                _lastLeft = left;
            }
            else if (left
                && !_leftDragging
                && Vector2.Distance(mouse, _leftDownPosition) > 8f
                && IsOnLilith(mouse))
            {
                _leftDragging = true;
                if (_aiSpeechActive || NativeBubblePresenter.HasPendingReply)
                    NotifySensoryHostEvent("speech_interrupted", "dragged_mid_speech");
                _memory.AddEvent("character.drag", "Lilith was dragged by the player",
                    string.Format("start={0:0},{1:0};current={2:0},{3:0}",
                        _leftDownPosition.x, _leftDownPosition.y, mouse.x, mouse.y),
                    "lilith");
            }
            if (right != _lastRight)
            {
                if (right)
                {
                    if (IsOnLilith(mouse))
                        NativeStateInspector.TrySummonIfHidden("right");
                    NativeWindowPeekDirector.CancelForPlayer();
                    string area = GetCharacterHitArea(mouse);
                    string detail = string.Format("x={0:0};y={1:0}", mouse.x, mouse.y);
                    NativeEventLog.Trace(
                        "system.tray_context_menu",
                        "game",
                        "player",
                        "right-click detected; original game uses this for the system tray context menu",
                        detail + ";area=" + area);
                }
                _lastRight = right;
            }
            if (Math.Abs(scroll - _lastScroll) > 0.01f)
            {
                NativeEventLog.Trace("input.scroll", "game", "player", "scroll",
                    string.Format("delta={0:0.##}", scroll));
                _lastScroll = scroll;
            }

            int touches = Input.touchCount;
            if (touches != _lastTouch)
            {
                for (int i = 0; i < touches; i++)
                {
                    Touch touch = Input.GetTouch(i);
                    NativeEventLog.Trace("input.touch", "game", "player", touch.phase.ToString(),
                        string.Format("finger={0};x={1:0};y={2:0}", touch.fingerId, touch.position.x, touch.position.y));
                    if (touch.phase is TouchPhase.Began or TouchPhase.Stationary or TouchPhase.Moved)
                    {
                        if (touch.phase == TouchPhase.Began)
                        {
                            if (IsOnLilith(touch.position))
                                NativeStateInspector.TrySummonIfHidden("touch");
                            NativeWindowPeekDirector.CancelForPlayer();
                        }
                        string detail = string.Format("finger={0};x={1:0};y={2:0}", touch.fingerId, touch.position.x, touch.position.y);
                        if (IsOnLilith(touch.position))
                        {
                            _memory.AddEvent("player.touch", "touched Lilith", detail);
                            _sessionState.AddSceneEvent(new LilithSceneEvent
                            {
                                Kind = SceneEventKind.Touch,
                                Actor = "player",
                                Position = touch.position,
                                Area = GetCharacterHitArea(touch.position),
                                Details = detail
                            });
                        }
                        else
                            NativeEventLog.Trace("input.touch", "game", "player", touch.phase.ToString(), detail);
                    }
                }
                _lastTouch = touches;
            }
        }
        catch
        {
            // Input trace is best effort.
        }
    }

    private void EndLeftGesture(Vector3 mouse)
    {
        float duration = Time.unscaledTime - _leftDownAt;
        Vector2 position = mouse;
        if (_leftDragging)
        {
            _memory.AddEvent("character.drag_end", "the player released Lilith",
                string.Format("start={0:0},{1:0};end={2:0},{3:0};duration_ms={4:0}",
                    _leftDownPosition.x, _leftDownPosition.y, position.x, position.y,
                    duration * 1000f),
                "lilith");
            _sessionState.AddSceneEvent(new LilithSceneEvent
            {
                Kind = SceneEventKind.DragEnd,
                Actor = "player",
                Position = position,
                Duration = duration,
                Area = GetCharacterHitArea(position)
            });
            _leftDragging = false;
            return;
        }

        if (!IsOnLilith(position))
        {
            NativeEventLog.Trace("input.left", "game", "player", "left-clicked",
                string.Format("x={0:0};y={1:0};area=", position.x, position.y));
            return;
        }

        if (duration >= 0.6f)
        {
            _memory.AddEvent("player.long_press", "long-pressed Lilith",
                string.Format("x={0:0};y={1:0};area={2};duration_ms={3:0}",
                    position.x, position.y, GetCharacterHitArea(position), duration * 1000f));
            _sessionState.AddSceneEvent(new LilithSceneEvent
            {
                Kind = SceneEventKind.LongPress,
                Actor = "player",
                Position = position,
                Duration = duration,
                Area = GetCharacterHitArea(position)
            });
        }
        else
        {
            if (Time.unscaledTime - _lastNativeDoubleClickAt <= NativeEventGraceSeconds)
            {
                NativeEventLog.Trace("interaction.merged", "game", "player",
                    "manual click suppressed after native double-click",
                    string.Format("x={0:0};y={1:0}", position.x, position.y));
            }
            else
            {
                _pendingManualClick = position;
                _pendingManualClickAt = Time.unscaledTime;
            }
        }
    }

    private void RecordCharacterTouch(string kind, Vector3 mouse)
    {
        if (RecentNativeHitArea()
            || Time.unscaledTime - _lastNativeDoubleClickAt <= NativeEventGraceSeconds)
        {
            NativeEventLog.Trace("interaction.merged", "game", "player",
                "manual touch fallback suppressed by a native hit/double-click event",
                string.Format("x={0:0};y={1:0}", mouse.x, mouse.y));
            return;
        }
        string area = GetCharacterHitArea(mouse);
        string detail = string.Format("x={0:0};y={1:0};area={2}", mouse.x, mouse.y, area);
        if (IsOnLilith(mouse))
        {
            _memory.AddEvent("player." + kind, "touched Lilith", detail);
            if (!RecentNativeHitArea())
            {
                _memory.AddInteractionMemory(
                    "玩家触碰了莉莉丝的",
                    area,
                    "manual_touch");
            }
            _sessionState.AddSceneEvent(new LilithSceneEvent
            {
                Kind = SceneEventKind.Touch,
                Actor = "player",
                Position = mouse,
                Area = area
            });
        }
        else
            NativeEventLog.Trace("input.left", "game", "player", "left-clicked", detail);
    }

    private void FlushPendingManualClick()
    {
        if (_pendingManualClick == null)
            return;
        if (Time.unscaledTime - _pendingManualClickAt < ManualClickFallbackSeconds)
            return;
        Vector2 position = _pendingManualClick.Value;
        _pendingManualClick = null;
        _pendingManualClickAt = float.NegativeInfinity;
        RecordCharacterTouch("single_click", position);
    }

    private static bool IsOnLilith(Vector2 position)
    {
        try
        {
            return TransparentWindowNew.IsPointOnCharacter(position);
        }
        catch
        {
            return false;
        }
    }

    private bool RecentNativeHitArea()
    {
        return _lastNativeHitArea != CharacterHitAreaType.Unknown
            && Time.unscaledTime - _lastNativeHitAreaAt <= 1f;
    }

    private static string GetCharacterHitArea(Vector2 position)
    {
        try
        {
            if (BridgeController.Instance != null
                && UnityEngine.Time.unscaledTime - BridgeController.Instance._lastNativeHitAreaAt <= 1f
                && BridgeController.Instance._lastNativeHitArea != CharacterHitAreaType.Unknown)
            {
                return BridgeController.Instance._lastNativeHitArea.ToString();
            }
            var interaction = UnityEngine.Object.FindObjectOfType<CharacterInteractionHandler>(true);
            if (interaction == null)
                return IsOnLilith(position) ? "character" : "";
            var overlapMethod = interaction.GetType().GetMethod(
                "OverlapMouseColliders",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            object? colliders = overlapMethod?.Invoke(interaction, null);
            if (colliders == null || GetColliderCount(colliders) == 0)
                return IsOnLilith(position) ? "character" : "";
            var method = interaction.GetType().GetMethod(
                "GetHitArea",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            object? area = method?.Invoke(interaction, new object[] { colliders });
            return area?.ToString() ?? "character";
        }
        catch
        {
            return IsOnLilith(position) ? "character" : "";
        }
    }

    private static int GetColliderCount(object colliders)
    {
        try
        {
            object? count = colliders.GetType().GetProperty("Length")?.GetValue(colliders);
            if (count != null)
                return Convert.ToInt32(count);
        }
        catch
        {
            // Fall through.
        }
        try
        {
            object? count = colliders.GetType().GetMethod("get_Length")?.Invoke(colliders, null);
            return count == null ? 0 : Convert.ToInt32(count);
        }
        catch
        {
            return 0;
        }
    }

    private bool CanShowReplyNow()
    {
        return _queuedReply != null
            && !TemporaryOutputBlocksFinal
            && !_listening
            && !SharedActivityUiBusy
            && !_requestPending
            && !_storyRecallInProgress
            && !_aiSpeechActive
            && !NativeBubblePresenter.HasPendingReply
            && !HasActiveNativeStoryForProactive()
            && !NativeStateInspector.IsSleeping
            && !ActionDirector.NativeBusy(_sessionState);
    }

    [HideFromIl2Cpp]
    internal bool AiDeliveryEditing => _listening || SharedActivityUiBusy;

    [HideFromIl2Cpp]
    internal bool CanResumeAiDelivery() => !AiDeliveryEditing && !_requestPending && !_storyRecallInProgress
        && !NativeStateInspector.IsSleeping;

    private void TracePlaybackDeferred()
    {
        if (_lastPlaybackDeferLogAt != float.NegativeInfinity
            && Time.unscaledTime - _lastPlaybackDeferLogAt < PlaybackDeferLogIntervalSeconds)
            return;
        _lastPlaybackDeferLogAt = Time.unscaledTime;
        string reason =
            _aiSpeechActive ? "ai_speech_active"
            : _sessionState.NativeDialogueActive ? "native_dialogue_active"
            : (_sessionState.PlayerOptionsShowing && !_choiceDirector.IsAiChoiceActive) ? "native_options_showing"
            : _requestPending ? "request_pending"
            : _storyRecallInProgress ? "story_recall_in_progress"
            : _listening ? "player_listening"
            : NativeStateInspector.IsSleeping ? "sleeping"
            : HasActiveNativeStoryForProactive() ? "native_busy"
            : "waiting";
        NativeEventLog.Trace("playback.deferred", "mod", "lilith",
            "AI reply held; native dialogue and current playback take priority",
            "reason=" + reason);
    }

    private static bool HasActiveNativeStory()
    {
        try
        {
            DialogueManager? manager = DialogueManager.instance;
            if (manager != null
                && (manager.IsDialogueActive
                    || manager.IsBusy
                    || manager.IsBusyOrAwaitingResponse))
                return true;
            if (SafeOptionsShowing())
                return true;
            if (CharacterController.instance?.IsDialogueActive == true)
                return true;
        }
        catch
        {
            // If the native state cannot be read, do not force a reply.
            return true;
        }
        return false;
    }

    private static bool IsOverlayActive()
    {
        try
        {
            return TransparentWindowNew.IsKeyboardInputActive
                || TransparentWindowNew.IsCursorOverCharacter;
        }
        catch
        {
            return false;
        }
    }

    internal bool BlocksNativePointerInput => NativeUiInputGate.PointerClaimed || _b1SelectionWindow.IsOpen || _historyWindow.IsOpen || _sharedWindow.BlocksPointer(Input.mousePosition)
        || _choiceDirector.BlocksPointer(Input.mousePosition)
        || _inputField.IsMenuOpen || _inputField.ContainsPointer(Input.mousePosition);



    private void AuthorizeReviewTurn()
    {
        if (ReviewContextModes.Normalize(_config.ReviewContextMode) != ReviewContextModes.Request)
            return;
        _reviewAuthorization.Arm();
        _inputField.RefreshReviewAuthorization(true);
        NativeEventLog.Trace("review.authorized", "mod", "player",
            "review tool authorized for this turn by the visible control");
    }



    private void OpenInput()
    {
        if (_listening || _b1SelectionWindow.IsOpen)
            return;
        CancelStagedAfterbeat("input_opened");
        NotifyPlayerActivityForEmbodiedVerbs("input_opened", isFormalSubmission: false);
        // Every input session starts unauthorized; the visible control arms only
        // this session and the next submitted input consumes it.
        _reviewAuthorization.Reset();
        NativeStateInspector.TrySummonIfHidden("chat");
        NativeStateInspector.NotifyPlayerInteraction();
        if (!_inputField.Show(transform, _config, OnInputSubmitted, CancelInput, SelectThinkingMode, OpenDialogueHistory, AuthorizeReviewTurn, OpenSharedActivity, OpenB1Selection, OpenDeliveredFiles))
        {
            NativeEventLog.Trace("input.open_failed", "mod", "system",
                "native-style TMP input could not be created");
            return;
        }
        _inputField.BindSttToggle(ToggleSttRecording);
        _inputField.BindAttachmentPicker(PickChatAttachmentFromDialog);
        _inputField.BindTtsToggle(ToggleTtsEnabledFromMenu, DescribeTtsMenuLabel);
        RefreshSttUi();
        // Editing pauses the unseen tail; only a formal submission cancels it.
        _listening = true;
        // A click or Enter that opens the input box is not a lingering social
        // touch. Mark this open so the proactive scheduler can exclude the
        // gesture even when its touch event is recorded just before/after.
        _sessionState.MarkInputOpened();
        NativeBubblePresenter.PauseForEditing();
        _ignoreEnterUntil = Time.unscaledTime + 0.35f;
        NotifyDirectCharacterInteraction(120f);
        try
        {
            // Enable native keyboard mode first so WS_EX_NOACTIVATE / click-through styles
            // are lifted before Win32 requests foreground keyboard focus.
            TransparentWindowNew.BeginKeyboardInput();
        }
        catch
        {
            // The native window may already be handling keyboard input.
        }
        NativeInput.BringGameToForeground();
        _inputField.EnsureFocus();
        NativeEventLog.Trace("input.open", "mod", "player",
            "in-game input opened; Enter sends, Esc cancels");
    }

    private void CancelInput()
    {
        CancelSttRecording(restorePrefix: false);
        _reviewAuthorization.Reset();
        _listening = false;
        _ignoreEscapeUntil = Time.unscaledTime + 0.40f;
        OnInputCancelledForEmbodiedVerbs();
        _inputField.Hide();
        // Closing an unsubmitted draft preserves the original request identity.
        ActionExecutor.Clear();
        try
        {
            TransparentWindowNew.EndKeyboardInput();
        }
        catch
        {
            // Ignore.
        }
        NativeEventLog.Trace("input.cancel", "mod", "player", "in-game input closed");
    }

    private void SelectThinkingMode(string mode)
    {
        try
        {
            _config = DialogueProviderOptions.SaveEffort(mode);
            _inputField.RefreshThinkingMode(_config, "");
        }
        catch (Exception error)
        {
            Plugin.PluginLog.LogWarning("Thinking mode could not be saved: " + error.GetType().Name);
            _inputField.RefreshThinkingMode(_config, "未保存，请重选");
        }
    }

    private void OpenDialogueHistory() => OpenReader(false);
    private void OpenDeliveredFiles() => OpenReader(true);
    private void OpenReader(bool files)
    {
        if (!_listening || files && !(_config.EmbodiedVerbsEnabled && _config.EmbodiedCodeEnabled)) return;
        CancelSttRecording(restorePrefix: false);
        try
        {
            var pages = !files && _config.SealedEncounterEnabled
                ? new SharedManuscriptView(new SealedEncounterWorkspace(DataPaths.Root()), _memory) : null;
            var snapshot = files ? new DialogueHistorySnapshot(Array.Empty<DialogueHistoryEntry>(), "", false) : _memory.CaptureDialogueHistory();
            _historyWindow.Show(transform, _inputField.StyleText, snapshot, CloseDialogueHistory, pages, page =>
            {
                if (_inputField.PendingAttachment is { } held && held.Kind != page.Kind) return false;
                _inputField.SetPendingAttachment(page);
                return true;
            }, _config.EmbodiedVerbsEnabled && _config.EmbodiedRoomEnabled ? OpenWorkFromPageAsync : null,
                files ? new DeliveredFileView(_memory) : null);
            _inputField.SuspendForHistory(true);
        }
        catch (Exception error)
        {
            _historyWindow.Hide();
            Plugin.PluginLog.LogWarning("History window unavailable: " + error.GetType().Name);
        }
    }

    private void CloseDialogueHistory()
    {
        _historyWindow.Hide();
        _inputField.RefreshPageHint(_config);
        _inputField.SuspendForHistory(false);
        _ignoreEnterUntil = Time.unscaledTime + .35f;
    }

    private void TickTestInput()
    {
        if (_b1SelectionWindow.IsOpen) return; // Local version review never advances scripted chat.
        if (!_config.TestInputScriptEnabled || !_systemReady)
            return;
        if (!_testInputLoaded)
        {
            LoadTestInput();
            _testInputLoaded = true;
        }
        if (_testInputQueue.Count == 0)
            return;
        if (!ScriptedDialogueInput.CanAdvance(_requestPending, _storyRecallInProgress || _memoryRecallInProgress,
            _queuedReply != null, _aiSpeechActive || NativeBubblePresenter.HasPendingReply, TemporaryOutputBlocksFinal,
            _config.ExperimentalTemporaryExpressions, _activeDialogue?.WorkPrototype != null))
            return;
        if (Time.unscaledTime - _lastTestInputSentAt < _config.TestInputDelaySeconds)
            return;

        string text = _testInputQueue.Dequeue();
        NativeEventLog.Trace(
            "test.input.inject",
            "mod",
            "system",
            text,
            "queue_remaining=" + _testInputQueue.Count);
        InjectPlayerText(text);
    }

    private void LoadTestInput()
    {
        try
        {
            string path = string.IsNullOrWhiteSpace(_config.TestInputScriptFile)
                ? Path.Combine(DataPaths.Root(), "test-input.txt")
                : _config.TestInputScriptFile;
            if (!File.Exists(path))
                return;
            foreach (string line in File.ReadAllLines(path))
            {
                string value = MemoryStore.Clean(line);
                if (value.Length > 0)
                    _testInputQueue.Enqueue(value);
            }
            NativeEventLog.Trace(
                "test.input.loaded",
                "mod",
                "system",
                "scripted input loaded",
                "path=" + path + ";count=" + _testInputQueue.Count);
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("test.input.error", "mod", "system", error.Message);
        }
    }

    [HideFromIl2Cpp]
    private void OnApiResult(ApiResult result)
    {
        CaptureReceivedPublicReply(result);
        // A quiet receipt is terminal for this result object.
        if (result.DeliveryOutcome is "in_game" or "quiet" or "quiet_note" or "quiet_note_queued" or "quiet_note_skipped"
            or "choices" or "choices_note" or "choices_note_queued" or "choices_note_skipped" or "delivery_unknown" or "expression") return;
        result.DialogueRequest?.PreparationTrace?.Finish("api_result");
        if (!IsCurrentDialogue(result.DialogueRequest) || !NativeLinkageAllows(result)) return;
        if (CancelDeliveryForSleep(receivingResult: true)) return;
        if (result.NativeLinkage != null && (result.Error.Length > 0
            || result.Response.Outcome != "accepted"
            || string.IsNullOrWhiteSpace(result.Text) && !result.ExplicitEmptyText))
        {
            FinishNativeLinkage(result, "failed_or_invalid");
            _requestPending = false;
            _proactiveRequest = false;
            _activeProactiveKind = "";
            return; // Never manufacture a local in-character reply to this event.
        }
        NativeBubblePresenter.ObserveGenerated(result);
        FinishTemporaryGeneration(result);
        RecordVisualSupply(result);
        _requestPending = false;
        if (result.Response.Outcome == "cancelled")
        {
            _proactiveRequest = false;
            _activeProactiveKind = "";
            _memory.EndReflectionDelivery(result.SourceUserEventId, result.DialogueRequest?.Id ?? result.RequestId, "cancelled", false);
            return;
        }
        if (result.Error.Length > 0)
        {
            bool wasProactiveError = _proactiveRequest || result.IsProactiveTurn;
            NativeEventLog.Trace(
                "deepseek.error",
                "mod",
                "system",
                PrivacySafety.Redact(result.Error),
                "request_id=" + result.RequestId + ";attempt_id=" + result.Response.AttemptId
                + ";outcome=" + result.Response.Outcome);
            FinishUndeliveredReply(result, wasProactiveError);
            return;
        }
        if (TrySettleExpression(result) || TrySettleProactiveSilence(result)) return;
        if (string.IsNullOrWhiteSpace(result.Text) && !NativeMemoReplySegments.AwaitingSettlement(result))
        {
            if (result.DialogueRequest?.StagedChoicePlan != null)
            {
                bool shown = TryPresentStagedChoices(result, waitForLineDone: TemporaryOutputBlocksFinal);
                SettlePrivateLine(result);
                CommitDeliveredRoomChanges(result);
                _proactiveRequest = false;
                _activeProactiveKind = "";
                result.DeliveryOutcome = shown ? "choices" : "choices_unavailable";
                _memory.EndReflectionDelivery(result.SourceUserEventId, result.DialogueRequest.Id, shown ? "completed" : "not_shown", shown);
                return;
            }
            else
            {
                bool wasProactiveEmpty = _proactiveRequest || result.IsProactiveTurn;
                NativeEventLog.Trace("api.empty", "mod", "system", "model returned empty content");
                if (wasProactiveEmpty)
                {
                    _proactiveRequest = false;
                    _activeProactiveKind = "";
                    _memory.EndReflectionDelivery(result.SourceUserEventId, result.DialogueRequest?.Id ?? result.RequestId, "failed_or_empty", false);
                    return;
                }
                FinishUndeliveredReply(result, false);
                return;
            }
        }

        try
        {
            ProtocolObservation observation = ProtocolMigrationMonitor.Observe(
                result,
                _sessionState,
                _config,
                DesktopArrangePolicy.AllowPropose(_config));
            NativeEventLog.Trace(
                "protocol.observation",
                "mod",
                "system",
                "model reply observed",
                observation.ToDetails());
            if (ProtocolMigrationMonitor.ShouldWriteReport())
                ProtocolMigrationMonitor.TryWriteReport(_config);
        }
        catch
        {
            // Observation must never change behavior or break a reply.
        }

        if (_config.CoherenceGuardEnabled
            && PersonaStateEngine.DetectBodyPartMismatch(
                result,
                _sessionState,
                out string mismatch))
        {
            NativeEventLog.Trace("body_part_mismatch.detected", "mod", "lilith",
                "touch event semantic mismatch detected", "mismatch=" + mismatch);
            if (_config.TouchEventRepairEnabled)
            {
                BridgeConfig requestConfig = result.DialogueRequest?.RequestConfig??_config;
                string originalReply = result.Text;
                string repairRecallQuery = _sessionState.LastUserText;
                IReadOnlyList<MemoryTurn>? repairRecallUsed = null;
                using var mentionRepairScope = _memory.BeginMentionRequest(_currentUserText, !_proactiveRequest);
                string repairContext = ContextBuilder.Build(
                    _memory,
                    _sessionState,
                    _config,
                    list => repairRecallUsed = list);
                _requestPending = true;
                NativeEventLog.Trace("coherence.mismatch", "mod", "lilith",
                    "response mentioned the wrong touch area", mismatch);
                Task.Run(async () =>
                {
                    try
                    {
                        string? repaired = await _client.RepairDialogueAsync(
                            requestConfig,
                            originalReply,
                            mismatch,
                            repairContext,
                            result.DialogueRequest?.Token ?? System.Threading.CancellationToken.None,
                            result.DialogueRequest).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(repaired))
                        {
                            result.Text = MemoryStore.Clean(repaired);
                            _mainThread.Enqueue(() =>
                            {
                                if (!IsCurrentDialogue(result.DialogueRequest) || !NativeLinkageAllows(result)) return;
                                if (repairRecallUsed != null && repairRecallUsed.Count > 0)
                                    _memory.RecordRecall(repairRecallQuery, repairRecallUsed, "dialogue_repair");
                                OnRepairResult(result, true, mismatch);
                            });
                            return;
                        }
                    }
                    catch
                    {
                        // Repair is optional; the original reply is still usable.
                    }
                    _mainThread.Enqueue(() => OnRepairResult(result, false, mismatch));
                });
                return;
            }
            NativeEventLog.Trace("body_part_mismatch.repair_skipped", "mod", "system",
                "touch event repair disabled; original reply preserved", "mismatch=" + mismatch);
        }

        ApplyAiResult(result);
    }

    [HideFromIl2Cpp]
    private void OnRepairResult(ApiResult result, bool repaired, string mismatch)
    {
        CaptureReceivedPublicReply(result);
        if (!IsCurrentDialogue(result.DialogueRequest) || !NativeLinkageAllows(result)) return;
        if (result.NativeLinkage != null && (result.Error.Length > 0
            || result.Response.Outcome != "accepted"
            || string.IsNullOrWhiteSpace(result.Text) && !result.ExplicitEmptyText))
        {
            FinishNativeLinkage(result, "failed_or_invalid");
            _requestPending = false;
            _proactiveRequest = false;
            _activeProactiveKind = "";
            return; // Never manufacture a local in-character reply to this event.
        }
        NativeBubblePresenter.ObserveGenerated(result);
        _requestPending = false;
        ApplyAiResult(result, repaired, mismatch);
    }

    [HideFromIl2Cpp]
    private void ApplyAiResult(ApiResult result, bool repaired = false, string? mismatch = null)
    {
        if (!IsCurrentDialogue(result.DialogueRequest) || !NativeLinkageAllows(result)) return;
        ApiResult requestResult = result;
        result = ApplyReplySafetyFallback(result);
        if (!ReferenceEquals(result, requestResult)) repaired = false;
        if (result == null || string.IsNullOrWhiteSpace(result.Text) && !NativeMemoReplySegments.AwaitingSettlement(result))
        {
            FinishUndeliveredReply(requestResult, _proactiveRequest || requestResult.IsProactiveTurn);
            return;
        }
        result.CopyRequestFrom(requestResult);
        result.CopyResponseFrom(requestResult);
        if (result.ReflectionRequested)
        {
            _memory.MarkReflectionRequested(_reflectionWindow, result);
            _memory.SaveReflectionWindow(_reflectionWindow.DurableSnapshot);
            _memory.TraceReflectionIntentRequest(result, _reflectionWindow.ModelRequestVersion);
            NativeEventLog.Trace("memory.reflection.requested", "lilith", "lilith",
                "she asked for a quiet look back",
                result.ReflectionRequestReason.Length > 0
                    ? result.ReflectionRequestReason
                    : "unstated");
        }
        if (!_memoryRecallInProgress
            && result.MemoryRecalls.Count > 0
            && _config.MemoryHonestRecallEnabled)
        {
            string query = result.MemoryRecalls[0];
            using var mentionRecallScope = _memory.BeginMentionRequest(_currentUserText, !_proactiveRequest);
            using var nativeRecallScope = _memory.BeginNativeDialogueRequest(_currentUserText, !_proactiveRequest, _config, CaptureNativeDialogueAuthorization());
            result.MemoryRecalls.Clear();
            IReadOnlyList<MemoryTurn> candidates = _memory.GetRecallCandidates(
                query,
                _config.MemoryRecallMaxEntries);
            IReadOnlyList<MemoryTurn> requestHistory = _memory.GetRequestHistory(_config);
            IReadOnlyList<MemoryTurn> finalRequestHistory =
                _memory.RevalidateRequestHistory(requestHistory);
            IReadOnlyList<MemoryTurn> suppliedHistory =
                _memory.GetRequestHistorySelection(_config, finalRequestHistory);
            IReadOnlyList<MemoryTurn> experiences = _memory.GetExperienceCandidates(query,9,suppliedHistory.Select(t => t.EventId),
                requestedRole:MemorySemantics.RequestedHistorySpeaker(_currentUserText));
            LegacyRecallDecision recallDecision = LegacyRecallFollowUp.Decide(result, candidates, experiences);
            if (!recallDecision.NeedsGeneration)
                NativeEventLog.Trace("memory.recall.skipped", "mod", "system",
                    "legacy recall has no additional material; accepted reply preserved",
                    "reason=" + recallDecision.Reason + ";entries=" + candidates.Count
                    + ";experiences=" + experiences.Count);
            else
            {
                ApiResult originalResult = result;
                BridgeConfig requestConfig = originalResult.DialogueRequest?.RequestConfig??_config;
                string userText = _currentUserText;
                string recallFollowUpQuery = _sessionState.LastUserText;
                IReadOnlyList<MemoryTurn>? recallFollowUpUsed = null;
                using var memoCapture = new NativeMemoCapture(enabled: requestConfig.MemoWriteEnabled && requestConfig.MemoAnnotationEnabled);
                using var paperCapture = MethodRuntimeEvidence.Begin(true);
                string expandedContext = ContextBuilder.Build(
                        _memory,
                        _sessionState,
                        _config,
                        list => recallFollowUpUsed = list,
                        imageAttached: false, includeVisionStatus: originalResult.DialogueRequest == null,
                        requestHistory: finalRequestHistory);
                expandedContext += Environment.NewLine + _sessionState.VisualSupply.Describe(suppliedHistory);
                var suppliedIds = new HashSet<string>((recallFollowUpUsed ?? Array.Empty<MemoryTurn>()).Select(t => t.EventId));
                var extraFacts = candidates.Where(t => t.EventId.Length == 0 || !suppliedIds.Contains(t.EventId)).ToList();
                var extraExperiences = experiences.Where(t => !suppliedIds.Contains(t.EventId)).ToList();
                string supplementContext = MemorySemantics.BuildRecallContext(extraFacts)
                    + Environment.NewLine + MemoryStore.BuildExperienceContext(extraExperiences);
                if (candidates.Count == 0 && experiences.Count == 0)
                    supplementContext += "\n[本次检索结果] 没有找到与本次检索词相关的额外记录；这不证明事情从未发生。请根据已有记录回答，不要承诺稍后再查。";
                expandedContext += Environment.NewLine+supplementContext;
                var extraSources=extraFacts.Concat(extraExperiences).Select(t=>t.Copy()).ToArray();
                var supplementSources=_memory.CapturePaperSources(extraSources,Array.Empty<LilithSceneEvent>(),userText,!_proactiveRequest);
                var supplement=new RecallSupplement("memory_recall",supplementContext,extraSources,supplementSources,
                    ()=>_memory.RecallSupplementPermitted(supplementSources));
                if(!TryBindRecallSupplement(originalResult,supplement))return;
                recallFollowUpUsed = (recallFollowUpUsed ?? Array.Empty<MemoryTurn>()).Concat(extraFacts).Concat(extraExperiences).ToList();
                _memoryRecallInProgress = true;
                _requestPending = true;
                NativeEventLog.Trace(
                    "memory.recall.request",
                    "mod",
                    "system",
                    "Lilith requested a more precise memory recall",
                    "query=" + PrivacySafety.Redact(query)
                    + ";entries=" + candidates.Count);
                NativeMemoTarget? memoTarget = memoCapture.Target;
                PaperSourceSnapshot paperSources = _memory.CapturePaperSources(
                    paperCapture.Sources.Concat(_memory.GetRequestHistorySelection(requestConfig, finalRequestHistory)).Concat(recallFollowUpUsed ?? Array.Empty<MemoryTurn>()), _sessionState.RecentEvents, userText, !_proactiveRequest);
                Task.Run(async () =>
                {
                    try
                    {
                        ApiResult recalled = await SendRecallFollowUpAsync(requestConfig, userText,
                            expandedContext, finalRequestHistory, originalResult, paperSources, memoTarget,
                            "memory_recall",supplement).ConfigureAwait(false);
                        recalled.MemoryRecalls.Clear();
                        _mainThread.Enqueue(() =>
                        {
                            if (!IsCurrentDialogue(originalResult.DialogueRequest) || !NativeLinkageAllows(originalResult)) return;
                            if (recallFollowUpUsed != null && recallFollowUpUsed.Count > 0 && recalled.Error.Length == 0)
                                for (int i=0; i<recalled.SuccessfulModelRequests; i++)
                                    _memory.RecordRecall(recallFollowUpQuery, recallFollowUpUsed, "memory_recall");
                            OnMemoryRecallResult(recalled, originalResult, query);
                        });
                    }
                    catch (Exception error)
                    {
                        _mainThread.Enqueue(() => OnMemoryRecallResult(
                            new ApiResult { Error = error.Message },
                            originalResult,
                            query));
                    }
                });
                return;
            }
        }
        if (!_storyRecallInProgress
            && result.StoryRecalls.Count > 0
            && !_proactiveRequest
            && PreviousStoryArchive.CanSupply(_config))
        {
            string query = result.StoryRecalls[0];
            using var mentionStoryScope = _memory.BeginMentionRequest(_currentUserText, !_proactiveRequest);
            using var nativeStoryScope = _memory.BeginNativeDialogueRequest(_currentUserText, !_proactiveRequest, _config, CaptureNativeDialogueAuthorization());
            ApiResult originalResult = result;
            result.StoryRecalls.Clear();
            StoryRecallResult recall = PreviousStoryArchive.Recall(query, _config, _currentUserText);
            if (recall.Found)
            {
                BridgeConfig requestConfig = originalResult.DialogueRequest?.RequestConfig??_config;
                string userText = _currentUserText;
                string storyRecallQuery = _sessionState.LastUserText;
                IReadOnlyList<MemoryTurn>? storyRecallUsed = null;
                IReadOnlyList<MemoryTurn> requestHistory = _memory.GetRequestHistory(requestConfig);
                IReadOnlyList<MemoryTurn> finalRequestHistory =
                    _memory.RevalidateRequestHistory(requestHistory);
                using var memoCapture = new NativeMemoCapture(enabled: requestConfig.MemoWriteEnabled && requestConfig.MemoAnnotationEnabled);
                using var paperCapture = MethodRuntimeEvidence.Begin(true);
                string expandedContext = ContextBuilder.Build(
                        _memory,
                        _sessionState,
                        _config,
                        list => storyRecallUsed = list,
                        imageAttached: false, includeVisionStatus: originalResult.DialogueRequest == null,
                        requestHistory: finalRequestHistory)
                    + Environment.NewLine
                    + Environment.NewLine
                    + PreviousStoryArchive.BuildRecallContext(recall, _config);
                expandedContext += Environment.NewLine + _sessionState.VisualSupply.Describe(
                    _memory.GetRequestHistorySelection(requestConfig, finalRequestHistory));
                _storyRecallInProgress = true;
                _requestPending = true;
                NativeEventLog.Trace("story.recall.request", "mod", "system",
                    "Lilith requested a full story-archive recall",
                    "query=" + query + ";chars=" + recall.Content.Length);
                NativeMemoTarget? memoTarget = memoCapture.Target;
                PaperSourceSnapshot paperSources = _memory.CapturePaperSources(
                    paperCapture.Sources.Concat(_memory.GetRequestHistorySelection(requestConfig, finalRequestHistory)).Concat(storyRecallUsed ?? Array.Empty<MemoryTurn>()), _sessionState.RecentEvents, userText, !_proactiveRequest);
                var storyCheck=PreviousStoryArchive.CaptureSupplyPermission(_config,recall.Content);
                var supplement=new RecallSupplement("story_recall",recall.Content,Array.Empty<MemoryTurn>(),
                    _memory.CapturePaperSources(Array.Empty<MemoryTurn>(),Array.Empty<LilithSceneEvent>(),userText,true),
                    ()=>storyCheck?.Invoke()==true);
                if(!TryBindRecallSupplement(originalResult,supplement))return;
                Task.Run(async () =>
                {
                    try
                    {
                        ApiResult recalled = await SendRecallFollowUpAsync(requestConfig, userText,
                            expandedContext, finalRequestHistory, originalResult, paperSources, memoTarget,
                            "story_recall",supplement).ConfigureAwait(false);
                        recalled.StoryRecalls.Clear();
                        _mainThread.Enqueue(() =>
                        {
                            if (!IsCurrentDialogue(originalResult.DialogueRequest) || !NativeLinkageAllows(originalResult)) return;
                            if (storyRecallUsed != null && storyRecallUsed.Count > 0 && recalled.Error.Length == 0)
                                for (int i=0; i<recalled.SuccessfulModelRequests; i++)
                                    _memory.RecordRecall(storyRecallQuery, storyRecallUsed, "story_recall");
                            OnStoryRecallResult(recalled, originalResult, query);
                        });
                    }
                    catch (Exception error)
                    {
                        _mainThread.Enqueue(() => OnStoryRecallResult(
                            new ApiResult { Error = error.Message },
                            originalResult,
                            query));
                    }
                });
                return;
            }
            NativeEventLog.Trace("story.recall.not_found", "mod", "system",
                "story archive recall returned no usable excerpt", query);
        }

        if (repaired)
        {
            NativeEventLog.Trace("coherence.repaired", "mod", "lilith",
                "touch area repaired",
                mismatch + " => " + result.Text);
        }
        ActionDirector.ApplyFallback(result, _currentUserText, "", _config, _sessionState);
        if (PersonaStateEngine.RepairsAction(result, _sessionState, _config, out string actionReason))
        {
            NativeEventLog.Trace("coherence.action", "mod", "lilith",
                "response action repaired for current pose", actionReason);
        }
        // Keep request control restrictions at the final handoff as well as in
        // the client, without judging or replacing ordinary public wording.
        DeepSeekClient.ClearHistoricalRequestControls(result);
        result.EnforceMemoryOperationOutcome();
        if (result.ClaimBoundary?.RequiresSourceCheck == true)
        {
            NativeEventLog.Trace("player_claim.boundary", "mod", "system",
                "player memory claim supplied with candidate utterances",
                "outcome=" + result.ClaimBoundaryOutcome
                    + ";claim_len=" + result.ClaimBoundary.Claim.Length
                    // Source metadata is diagnostic; it is not a public-wording verdict;
                    // reply length is only an expression diagnostic.
                    + ";reply_chars=" + result.Text.Length);
        }
        // Last text boundary before the display queue: the delivery record's
        // generated full text and deterministic segment range are fixed here.
        // Earlier observations (including the pre-repair text) stay diagnostic.
        NativeBubblePresenter.SyncGeneratedDelivery(result);
        if (_config.B1ContinuityEnabled && _config.B1ForegroundInlineWriteEnabled && result.DialogueRequest is { B1Packet: not null } b1Owner)
        {
            // Commit may revoke and clear the active packet after a live
            // configuration change. Keep only its stable audit identity here.
            string b1StepId = b1Owner.B1Packet.Id;
            B1Commit retained = _memory.CommitB1(b1Owner, result, () => IsCurrentDialogue(b1Owner));
            NativeEventLog.Trace("b1.commit", "mod", "system", "ordinary reply retention",
                "step=" + b1StepId + ";outcome=" + retained.Outcome + ";version=" + retained.Version);
        }
        if (result.NativeLinkage == null && !result.IsLocalFallback && !result.SelectionCurrent())
        {
            _proactiveRequest = false;
            _activeProactiveKind = "";
            return;
        } // Reply-attached paper/widget/desk/memory effects settle on first actual display in OnAiBubbleShown.
        _proactiveRequest = false;
        _activeProactiveKind = "";
        QueueGeneratedReply(result);
        _queuedReplyBlockedByStory = HasActiveNativeStory();
        if (result.LatencyMs >= 6000)
            NotifySensoryHostEvent("cloud_stall", result.LatencyMs.ToString());
        // The provider belongs to this attempt. Settings can change while a
        // reply is in flight, and the client class also handles ChatGPT.
        NativeEventLog.Trace("model.reply", result.Response.Provider, "lilith", result.Text,
            $"request_id={result.RequestId};attempt_id={result.Response.AttemptId};" +
            $"response_model={result.Response.ResponseModel};" +
            $"response_outcome={result.Response.Outcome};" +
            $"latency_ms={result.LatencyMs};prompt_tokens={result.PromptTokens};" +
            $"completion_tokens={result.CompletionTokens};" +
            $"cache_hit={result.PromptCacheHitTokens};cache_miss={result.PromptCacheMissTokens}");
    }

    [HideFromIl2Cpp]
    private void OnStoryRecallResult(
        ApiResult recalledResult,
        ApiResult fallbackResult,
        string query)
    {
        CaptureReceivedPublicReply(recalledResult);
        if (!IsCurrentDialogue(fallbackResult.DialogueRequest)) return;
        if(recalledResult!=null&&TransportFailurePresentation.HandlesReplyFailure(recalledResult))
        {NativeBubblePresenter.CancelUndispatched(fallbackResult,"cancelled","recall_failed");recalledResult.CopyRequestFrom(fallbackResult);_storyRecallInProgress=false;_requestPending=false;OnApiResult(recalledResult);return;}
        if(!NativeLinkageAllows(fallbackResult))return;
        if (recalledResult != null)
        {
            NativeBubblePresenter.ObserveGenerated(recalledResult);
            RecordVisualSupply(recalledResult);
        }
        _storyRecallInProgress = false;
        _requestPending = false;
        if (recalledResult == null
            || recalledResult.Error.Length > 0
            || string.IsNullOrWhiteSpace(recalledResult.Text) && !NativeMemoReplySegments.AwaitingSettlement(recalledResult))
        {
            NativeEventLog.Trace("story.recall.fallback", "mod", "system",
                "story recall regeneration failed; fallback to original reply",
                "query=" + query + ";error=" + (recalledResult?.Error ?? "empty"));
            ApplyAiResult(fallbackResult);
            return;
        }
        NativeEventLog.Trace("story.recall.done", "mod", "lilith",
            "Lilith used the full story archive and answered naturally",
            "query=" + query + ";text=" + recalledResult.Text);
        NativeBubblePresenter.CancelUndispatched(fallbackResult,
            "superseded", "replaced_by_story_recall_answer");
        ApplyAiResult(recalledResult);
    }

    [HideFromIl2Cpp]
    private void OnMemoryRecallResult(
        ApiResult recalledResult,
        ApiResult fallbackResult,
        string query)
    {
        CaptureReceivedPublicReply(recalledResult);
        if (!IsCurrentDialogue(fallbackResult.DialogueRequest)) return;
        if(recalledResult!=null&&TransportFailurePresentation.HandlesReplyFailure(recalledResult))
        {NativeBubblePresenter.CancelUndispatched(fallbackResult,"cancelled","recall_failed");recalledResult.CopyRequestFrom(fallbackResult);_memoryRecallInProgress=false;_requestPending=false;OnApiResult(recalledResult);return;}
        if(!NativeLinkageAllows(fallbackResult))return;
        if (recalledResult != null)
        {
            NativeBubblePresenter.ObserveGenerated(recalledResult);
            RecordVisualSupply(recalledResult);
        }
        _memoryRecallInProgress = false;
        _requestPending = false;
        if (recalledResult == null
            || recalledResult.Error.Length > 0
            || string.IsNullOrWhiteSpace(recalledResult.Text) && !NativeMemoReplySegments.AwaitingSettlement(recalledResult))
        {
            NativeEventLog.Trace(
                "memory.recall.fallback",
                "mod",
                "system",
                "memory recall regeneration failed; fallback to original reply",
                "query=" + PrivacySafety.Redact(query)
                + ";error=" + (recalledResult?.Error ?? "empty"));
            ApplyAiResult(fallbackResult);
            return;
        }
        NativeEventLog.Trace(
            "memory.recall.done",
            "mod",
            "lilith",
            "Lilith used the recalled memory and answered naturally",
            "query=" + PrivacySafety.Redact(query) + ";text=" + recalledResult.Text);
        foreach (MemoryPatch patch in fallbackResult.AutonomousMemoryPatches)
        {
            if (!recalledResult.AutonomousMemoryPatches.Any(item =>
                    string.Equals(item.Text, patch.Text, StringComparison.Ordinal)
                    && string.Equals(item.Action, patch.Action, StringComparison.Ordinal)))
            {
                recalledResult.AutonomousMemoryPatches.Add(patch);
            }
        }
        foreach (string text in fallbackResult.AutonomousMemories)
        {
            if (!recalledResult.AutonomousMemories.Contains(text, StringComparer.Ordinal))
                recalledResult.AutonomousMemories.Add(text);
        }
        foreach (string text in fallbackResult.AutonomousMemoryRemovals)
        {
            if (!recalledResult.AutonomousMemoryRemovals.Contains(text, StringComparer.Ordinal))
                recalledResult.AutonomousMemoryRemovals.Add(text);
        }
        NativeBubblePresenter.CancelUndispatched(fallbackResult,
            "superseded", "replaced_by_recall_answer");
        ApplyAiResult(recalledResult);
    }

    [HideFromIl2Cpp]
    private void HandleDesktopArrangeIntent(ApiResult result)
    {
        string intent = (result.DesktopArrange ?? "").Trim().ToLowerInvariant();
        if (intent.Length == 0)
            return;

        switch (intent)
        {
            case "propose":
                if (!_config.DesktopArrangeEnabled)
                {
                    NativeEventLog.Trace("desktop_arrange.disabled", "mod", "system",
                        "desktop arrange proposal ignored because feature is disabled");
                    return;
                }
                if (!DesktopArrangePolicy.AllowPropose(_config))
                {
                    DesktopArrangeEvaluation policy = DesktopArrangePolicy.Evaluate(_config);
                    NativeEventLog.Trace("desktop_arrange.proposal_denied", "mod", "system",
                        "desktop arrange proposal ignored by program policy",
                        policy.Describe());
                    return;
                }
                if (Time.unscaledTime - _lastDesktopArrangeProposalAt
                    < _config.DesktopArrangeProposalCooldownSeconds)
                {
                    NativeEventLog.Trace("desktop_arrange.cooldown", "mod", "system",
                        "desktop arrange proposal ignored by cooldown");
                    return;
                }
                _lastDesktopArrangeProposalAt = Time.unscaledTime;
                _desktopArrangeProposePending = true;
                _desktopArrangeProposalAt = Time.unscaledTime;
                NativeEventLog.Trace("desktop_arrange.propose", "mod", "lilith",
                    "Lilith proposed to arrange desktop icons");
                break;

            case "confirm":
            case "execute":
                if (!_config.DesktopArrangeEnabled)
                {
                    NativeEventLog.Trace("desktop_arrange.disabled", "mod", "system",
                        "desktop arrange request ignored because feature is disabled");
                    return;
                }
                _desktopArrangeProposePending = false;
                _desktopArrangeExecutePending = true;
                NativeEventLog.Trace("desktop_arrange.confirmed", "mod", "system",
                    "desktop arrange confirmed",
                    "intent=" + intent);
                break;

            case "cancel":
                _desktopArrangeProposePending = false;
                _desktopArrangeExecutePending = false;
                NativeEventLog.Trace("desktop_arrange.cancel", "mod", "system",
                    "desktop arrange cancelled");
                break;

            case "undo":
                _desktopArrangeProposePending = false;
                _desktopArrangeExecutePending = false;
                _desktopArrangeUndoPending = true;
                NativeEventLog.Trace("desktop_arrange.undo_request", "mod", "system",
                    "desktop arrange undo requested");
                break;
        }
    }

    [HideFromIl2Cpp]
    private void ApplyAutonomousMemory(ApiResult result)
    {
        // Counters describe this reply only; a previous turn's totals must never
        // leak into the delivery-time extraction gate.
        result.MainModelCandidateCount = 0;
        result.MainModelCandidateWrites = 0;
        if (result.IsMemoryOperation || result.IsLocalFallback || !_config.AutonomousMemoryEnabled)
            return;

        int candidates = 0;
        int writes = 0;
        foreach (MemoryPatch patch in result.AutonomousMemoryPatches)
        {
            candidates++;
            RuntimeProposalResult candidateResult = SubmitMainModelPatch(patch);
            if (candidateResult.WriteSucceeded)
                writes++;
            NativeEventLog.Trace("memory.phase2.main_model_candidate", "model", "lilith",
                "main model proposal routed to candidate pipeline",
                patch.Action + ";" + patch.Text
                + ";state=" + candidateResult.State
                + ";decision=" + candidateResult.Decision
                + ";reason=" + candidateResult.Reason
                + ";write_succeeded=" + candidateResult.WriteSucceeded);
        }

        foreach (string text in result.AutonomousMemoryRemovals)
        {
            // Removals are not main-model writes; they stay the auxiliary pass's
            // work at the existing legacy boundary and are counted separately.
            _runtimeMemory.LegacySink.Capture("main_model_forget", text);
            NativeEventLog.Trace("memory.phase2.legacy_forget_audit", "model", "lilith",
                "main model forget captured as legacy audit only; not applied",
                text);
        }

        foreach (string text in result.AutonomousMemories)
        {
            candidates++;
            RuntimeProposalResult candidateResult = SubmitMainModelText(text);
            if (candidateResult.WriteSucceeded)
                writes++;
            NativeEventLog.Trace("memory.phase2.main_model_candidate", "model", "lilith",
                "main model remember routed to candidate pipeline",
                text + ";state=" + candidateResult.State
                + ";decision=" + candidateResult.Decision
                + ";reason=" + candidateResult.Reason
                + ";write_succeeded=" + candidateResult.WriteSucceeded);
        }

        result.MainModelCandidateCount = candidates;
        result.MainModelCandidateWrites = writes;
    }

    [HideFromIl2Cpp]
    private RuntimeProposalResult SubmitMainModelPatch(MemoryPatch patch)
    {
        return _runtimeMemory.Submit(new RuntimeProposal
        {
            Source = "main_model",
            ProposedText = patch.Text,
            RawText = patch.Text,
            RawAction = patch.Action,
            SourceQuote = "",
            EvidenceSource = "assistant",
            CategoryHint = patch.Category,
            Importance = patch.Importance,
            Strength = patch.Strength,
            PolicyStatus = "unconfigured",
            Hints = new[]
            {
                "possible_temporary",
                "assistant_derived"
            }
        });
    }

    [HideFromIl2Cpp]
    private RuntimeProposalResult SubmitMainModelText(string text)
    {
        return _runtimeMemory.Submit(new RuntimeProposal
        {
            Source = "main_model",
            ProposedText = text,
            RawText = text,
            RawAction = "save",
            SourceQuote = "",
            EvidenceSource = "assistant",
            CategoryHint = "event",
            PolicyStatus = "unconfigured",
            Hints = new[]
            {
                "possible_temporary",
                "assistant_derived"
            }
        });
    }

    [HideFromIl2Cpp]
    private void TryScheduleAutonomousMemoryExtraction(ApiResult result)
    {
        BridgeConfig requestConfig = _config;
        AutonomousExtractionDecision decision = AutonomousExtractionPolicy.Evaluate(
            requestConfig.AutonomousMemoryEnabled, requestConfig.MemoryUserWriteEnabled,
            result.SourceUserEventId.Length > 0, result.MainModelCandidateWrites,
            result.AutonomousMemoryRemovals.Count, requestConfig.AutonomousMemoryExtractEveryTurn);
        if (!decision.ShouldSchedule) return;

        NaturalMemoryRequest? request = _memory.CaptureNaturalMemoryRequest(
            result.SourceUserEventId, result.SourceUserText, applyPreGate: requestConfig.NaturalMemoryPreGateEnabled);
        if (request == null) return;
        // Only report scheduled work after permission checks and local filtering.
        NativeEventLog.Trace("memory.phase2.aux_extraction_gate", "mod", "system",
            "delivery-time auxiliary extraction scheduled",
            "candidates=" + result.MainModelCandidateCount + ";writes=" + result.MainModelCandidateWrites
            + ";removals=" + result.AutonomousMemoryRemovals.Count + ";" + decision.Describe()
            + ";pre_gate=" + requestConfig.NaturalMemoryPreGateEnabled);
        System.Threading.Interlocked.Increment(ref _sharedActivityAuxRequests);
        Task.Run(async () =>
        {
            try
            {
            string? raw = await _client.DecideNaturalMemoryAsync(requestConfig, request,
                System.Threading.CancellationToken.None).ConfigureAwait(false);
            NaturalMemoryDecision? operation = NaturalMemory.Parse(raw);
            _mainThread.Enqueue(() =>
            {
                NaturalMemoryResult applied = _memory.ApplyNaturalMemoryDecision(request,
                    _config.MemoryUserWriteEnabled && _config.AutonomousMemoryEnabled
                        && _config.AutonomousMemoryExtractEveryTurn ? operation : null, _runtimeMemory);
                if (applied.Applied && applied.Reason == "source_suppressed")
                    _sessionState.SuppressSources(_memory.IsExperienceSuppressed);
                NativeEventLog.Trace("memory.natural.settled", "mod", "system", "auxiliary natural memory decision settled",
                    "action=" + (operation?.Action ?? "none") + ";applied=" + applied.Applied + ";reason=" + applied.Reason);
            });
            }
            finally { System.Threading.Interlocked.Decrement(ref _sharedActivityAuxRequests); }
        });
    }
    /// <summary>
    /// Observation only (0.3.94). Records when the player asks her to confirm
    /// something he says he once said, and whether his own archived words support
    /// it. It never touches the request, the prompt or the reply — whether she
    /// confirmed or denied is judged later, offline, against the same turn.
    /// Rationale and the rules it respects: PRJL-PLAYER-CLAIM-OBSERVATION-20260919.md.
    /// </summary>
    private void ObservePlayerClaim(string text, string userEventId = "")
    {
        try
        {
            string claim = MemorySemantics.ExtractPlayerClaim(text);
            if (claim.Length == 0)
                return;
            (double best, int matches) = _memory.MeasurePlayerClaimSupport(claim, text);
            bool supported = matches > 0;
            NativeEventLog.Trace("player_claim.observed", "mod", "system",
                supported
                    ? "player memory claim is supported by his own words"
                    : "player memory claim has no supporting words",
                "verdict=" + (supported ? "supported" : "unsupported")
                    + ";best=" + best.ToString("0.00")
                    + ";matches=" + matches
                    + ";form=" + MemorySemantics.DescribePlayerClaimForm(text)
                    + ";claim_len=" + claim.Length
                    + ";claim=" + PrivacySafety.Redact(claim));
            // Observation phase (2026-09-20): the read-only bypass. Numbers and ids
            // only — the claim text stays out of the file — and the offline tool
            // compares this rule (H) with the frozen NLI pipeline (I) and OR.
            // Off unless claim_observation_enabled is set; failure is swallowed in
            // TryRecord so nothing here can reach the reply path.
            if (_config.ClaimObservationEnabled)
            {
                long startedAt = PortCompat.TickCount64;
                bool requiresCheck = matches == 0;
                ClaimObservation.TryRecord(
                    enabled: true,
                    root: DataPaths.Root(),
                    eventId: userEventId,
                    form: MemorySemantics.DescribePlayerClaimForm(text),
                    claimLength: claim.Length,
                    best: best,
                    matches: matches,
                    requiresCheck: requiresCheck,
                    elapsedMs: PortCompat.TickCount64 - startedAt);
            }
        }
        catch
        {
            // Observation must never affect the reply.
        }
    }

    /// <summary>
    /// The fixed 15-minute throttle was removed on 2026-09-19: it made reflection a
    /// schedule rather than a response, and it is what let the same evening be
    /// thought about again and again. What remains is a short floor that only stops
    /// back-to-back runs — whether she reflects at all is still decided by new
    /// material, being idle, and not being busy.
    /// </summary>
    private const float ReflectionAntiThrashSeconds = 60f;

    private float EffectiveReflectionGapSeconds() =>
        Math.Min(Math.Max(0f, _config.ReflectionIntervalSeconds), ReflectionAntiThrashSeconds);

    private void TryScheduleReflection()
    {
        RefreshReflectionCadence();
        TickReflectionContinuation();
        if (SharedActivityRunning || SharedActivityUiBusy || AwaitingChatGesture(RuntimeClock())) return;
        if (!_config.ReflectionEnabled || !_systemReady || !_reflectionWindow.InitializationSucceeded)
            return;
        // This purpose recovers locally, without provider admission or resend.
        if (_reflectionWindow.Snapshot.Work is { Purpose: ReflectionWorkPurpose.ExplicitRevisit } revisit)
        {
            if (_reflectionInProgress || !ReflectionMayPrepare() || ReflectionClock() < _nextReflectionPreparationAt
                || !ReflectionMayApply(revisit.Result)) return;
            _memory.ResumeExplicitRevisit(_reflectionWindow, out _);
            _nextReflectionPreparationAt = ReflectionClock() + ReflectionPreparationRetrySeconds;
            return;
        }
        if(!_client.CanStartOpenAIBackground(_config,"reflection"))return;
        // Foreground preparation gets its short critical segment first; drafts,
        // network wait and ordinary display do not invalidate a source window.
        if (_reflectionInProgress || !ReflectionMayPrepare())
            return;

        bool testTrigger = _config.ReflectionTestTrigger && !_lastReflectionTestTrigger;
        if (!testTrigger && (ReflectionClock() < _nextReflectionPreparationAt
            || ReflectionClock() < _nextReflectionAt && !_reflectionDialogueMayBypassCooldown))
            return;
        if (NativeStateInspector.IsNativeQuietForMod())
            return;

        double? nativeIdleObservation = _config.ReflectionOnlyWhenIdle
            ? NativeStateInspector.TryReflectionInteractionIdleSeconds()
            : double.PositiveInfinity;
        double idleSeconds = nativeIdleObservation ?? 0; // legacy failure/recovery behavior
        if (_reflectionWindow.Snapshot.Work is { } recovery)
        {
            // Frozen work keeps its original cooldown/retry route. A newly
            // delivered dialogue cannot turn it into a second fresh request.
            if (!testTrigger && ReflectionClock() < _nextReflectionAt) return;
            _reflectionDialogueMayBypassCooldown = false;
            if (idleSeconds < _config.ReflectionMinIdleSeconds || !ReflectionMayApply(recovery.Result)) return;
            if (recovery.Result != null || ReflectionWindow.AllChainsCompleted(recovery.Progress))
            {
                _nextReflectionAt = ReflectionClock() + EffectiveReflectionGapSeconds();
                _memory.ResumeReflectionWork(_reflectionWindow, out string recoveryReason, out ReflectionChainOutcome? recoveryChains);
                CompleteResumedReflectionCadence(recovery.Request.RequestId, recoveryReason, recoveryChains, localRecovery: true);
                NativeEventLog.Trace("memory.reflection.recovered", "mod", "system", "reflection recovery checked without model call",
                    "work=" + recovery.Request.RequestId + ";reason=" + recoveryReason + ";pending=" + (_reflectionWindow.Snapshot.Work != null));
            }
            else if (_config.HasModelConnection && !string.IsNullOrWhiteSpace(_config.ReflectionModel))
            {
                if (!testTrigger && !_reflectionCadence.RetryDue(ReflectionClock(), recovery.Request.RequestId)) return;
                if (_config.ReflectionRetryBudgetEnabled && WaitForReflectionRetryBudget()) return;
                if (!QueueReflectionPreparation(new(recovery.Window, false, MemoryStore.CountReflectionDialogueLines(recovery.Window)), recovery))
                    _memory.CancelReflectionWork(_reflectionWindow);
            }
            return;
        }
        if (_memory.ReadB1ReflectionJournal()?.Work is {} b1Recovery)
        {
            if (!testTrigger && ReflectionClock() < _nextReflectionAt) return;
            _reflectionDialogueMayBypassCooldown = false;
            if (idleSeconds < _config.ReflectionMinIdleSeconds || !B1ReflectionMayApply()) return;
            var recoveryWindow = _memory.B1ReflectionRecoveryWindow(b1Recovery);
            QueueReflectionPreparation(new(recoveryWindow, false, MemoryStore.CountReflectionDialogueLines(recoveryWindow)));
            return;
        }
        if (OrdinaryReflectionDeferred(testTrigger)) return;
        if (_memory.B1ReflectionOpportunityAlreadyUsed(_reflectionWindow)) return;
        if (!_config.HasModelConnection || string.IsNullOrWhiteSpace(_config.ReflectionModel)) return;
        // The configured prototype evaluates disjoint lanes independently.
        // Explicit requests/tests keep the original branch and its exceptions.
        if (!testTrigger && !_reflectionWindow.ModelRequested && ReflectionDialogueOpportunity.Enabled(_config))
        {
            // Replacing silence pacing must not turn a missing native clock's
            // old fallback zero into an additional ordinary opportunity.
            if (!nativeIdleObservation.HasValue) return;
            TryScheduleIndependentReflectionLanes(idleSeconds);
            return;
        }
        if (!testTrigger && !ReflectionProgressiveProbeDue()) return;
        // Only local positive soft waits are cached. Work/recovery, native and
        // provider gates above remain authoritative; preparation rechecks sources.
        if (!testTrigger && !_reflectionDialogueOpportunityWait.ProbeDue(_config,
            ReflectionDialogueOpportunityScope, _memory.ReflectionMaterialGeneration,
            _reflectionWindow.ModelRequestVersion, _reflectionWindow.ModelRequested, ReflectionClock())) return;
        var selection = InspectReflectionCadence(testTrigger);
        if (selection == null) return;
        IReadOnlyList<MemoryTurn> pendingWindow = selection.History;
        int newDialogueLines = MemoryStore.CountReflectionDialogueLines(pendingWindow);
        bool currentDialogue = CurrentDialogueReflection(selection);
        // Choose the material after preserving the existing opportunity floor.
        // A smaller recent prefix may use a pause already earned by pending old
        // exchanges; it does not create another timer, request or concurrency slot.
        int schedulingDialogueLines = newDialogueLines;
        bool incompleteOpportunity = pendingWindow.Any(t => t.Role == "user" && !t.ReflectionExchangeComplete)
            || pendingWindow.FirstOrDefault()?.Role == "assistant";
        bool resumedOpportunity = _memory.HasResumedReflectionExchange(pendingWindow);
        int budgetOpportunityLines = selection.BudgetLimited ? selection.AvailableDialogueLines : 0;
        if (selection.Recent && newDialogueLines > 0)
        {
            var oldOpportunity = _memory.SelectPendingReflectionHistory(_reflectionWindow.InputId,
                _reflectionWindow.Snapshot.RecentConsumed);
            schedulingDialogueLines = Math.Max(schedulingDialogueLines,
                MemoryStore.CountReflectionDialogueLines(oldOpportunity.History));
            incompleteOpportunity |= oldOpportunity.History.Any(t => t.Role == "user" && !t.ReflectionExchangeComplete)
                || oldOpportunity.History.FirstOrDefault()?.Role == "assistant";
            resumedOpportunity |= _memory.HasResumedReflectionExchange(oldOpportunity.History);
            if (oldOpportunity.BudgetLimited) budgetOpportunityLines = Math.Max(budgetOpportunityLines, oldOpportunity.AvailableDialogueLines);
        }
        bool resumedPending = _memory.HasResumedReflectionExchange(pendingWindow);
        bool significantChange = _memory.MeasureMemoryActivity() != _reflectionWindow.FactActivity;
        // Scheduling no longer consumes novelty; do not copy and compare the
        // entire experience archive on every eligible frame for an unused value.
        const bool novelMaterial = false;
        bool requestedByModel = _reflectionWindow.ModelRequested;
        // Only new ordinary old-material opportunities use the real mod
        // activity fact. Frozen Work and B1 recovery have already returned above.
        double? dialogueIdleSeconds = _reflectionActivityObservation.DialogueIdleSeconds(ReflectionClock());
        double ordinaryIdleSeconds = RuntimeDirector.ReflectionSelectionIdleSeconds(
            _config, false, false, idleSeconds, dialogueIdleSeconds);
        double selectionIdleSeconds = RuntimeDirector.ReflectionSelectionIdleSeconds(
            _config, currentDialogue, requestedByModel, idleSeconds, dialogueIdleSeconds);
        var dialogueOpportunity = ReflectionDialogueOpportunity.Evaluate(_config, selection,
            _reflectionWindow.Snapshot, _memory.ReviewSessionIdentity, currentDialogue,
            requestedByModel, DateTimeOffset.UtcNow);
        if (!testTrigger && dialogueOpportunity.RemainingSeconds > 0)
        {
            float until = ReflectionClock() + dialogueOpportunity.RemainingSeconds;
            _reflectionDialogueOpportunityWait.Wait(_config, ReflectionDialogueOpportunityScope,
                _memory.ReflectionMaterialGeneration, _reflectionWindow.ModelRequestVersion, until);
            TraceReflectionScheduleWait(dialogueOpportunity.WaitReason, until, selection);
            return;
        }
        if (!testTrigger && !RuntimeDirector.ShouldReflect(
                _config,
                _systemReady,
                false, // Foreground preparation was checked above; HTTP wait is not a source invalidation.
                false,
                false, // A draft/input window does not own reflection's delivered-source window.
                _annotationInProgress,
                _noteSupplementInProgress,
                _reflectionInProgress,
                selectionIdleSeconds,
                schedulingDialogueLines,
                significantChange,
                novelMaterial,
                requestedByModel,
                resumedOpportunity,
                incompleteOpportunity,
                budgetOpportunityLines,
                currentDialogue,
                dialogueOpportunity.WindowQualified))
            return;

        if (!testTrigger && !currentDialogue && !requestedByModel && !_reflectionProgressiveCadence.Due(ReflectionClock()))
        {
            TraceReflectionScheduleWait("progressive_old_material", _reflectionProgressiveCadence.NextAt, selection);
            return;
        }
        if (!testTrigger && !ReflectionOpportunityDue(currentDialogue, requestedByModel))
        {
            TraceReflectionScheduleWait("ordinary_cooldown", _nextReflectionAt, selection);
            return;
        }

        string latestInput = pendingWindow.LastOrDefault()?.EventId ?? "";
        if (latestInput.Length == 0)
            return;
        if (!testTrigger && !selection.Recent && latestInput == _reflectionWindow.InputId)
            return;
        // Fair service changes only the material of this already admitted pass.
        // Re-running the opportunity floor on a smaller old prefix would leave
        // both lanes stuck; skipping the floor before selection would add calls.
        // Preserve bounded old-material service when its lane is due. It must
        // not take away a timely dialogue's opportunity during an old-lane wait.
        // Switching an admitted current opportunity to old material also
        // requires the old lane's real idle fact, without reapplying its floor.
        if (testTrigger || RuntimeDirector.ReflectionIdleOpportunity(_config, ordinaryIdleSeconds, significantChange)
            && _reflectionProgressiveCadence.Due(ReflectionClock()) && ReflectionClock() >= _nextReflectionAt)
            selection = _memory.BalancePendingReflectionHistory(_reflectionWindow.Snapshot, selection);
        pendingWindow = selection.History;
        newDialogueLines = MemoryStore.CountReflectionDialogueLines(pendingWindow);
        currentDialogue = CurrentDialogueReflection(selection);
        resumedPending = _memory.HasResumedReflectionExchange(pendingWindow);
        selectionIdleSeconds = RuntimeDirector.ReflectionSelectionIdleSeconds(
            _config, currentDialogue, requestedByModel, idleSeconds, dialogueIdleSeconds);
        string trigger = RuntimeDirector.DescribeReflectionTrigger(
            _config, selectionIdleSeconds, significantChange, novelMaterial, requestedByModel);
        if (!QueueReflectionPreparation(selection))
            return;
        _lastReflectionTestTrigger = testTrigger || _lastReflectionTestTrigger;
        _reflectionDialogueOpportunityWait.Clear();
        _lastReflectionScheduleWait = "";
        _reflectionScheduleWaitProgressive = false;
        NativeEventLog.Trace("memory.reflection.start", "mod", "system",
            "Lilith started a quiet reflection",
            "entries=" + _memory.CountAutonomousMemoriesReadOnly()
            + ";test=" + testTrigger
            + ";trigger=" + trigger
            + ";new_turns=" + newDialogueLines
            + ";source_fragments=" + pendingWindow.Count
            + ";selection_lane=" + (selection.Recent ? "recent" : "backlog")
            + ";scheduling_reason=" + (requestedByModel ? "model_request" : currentDialogue ? "current_dialogue_pause" : "progressive_old_material")
            + ";current_dialogue=" + currentDialogue
            + ";dialogue_opportunity_prototype=" + dialogueOpportunity.Applies
            + ";admitted_current_window_reason=" + dialogueOpportunity.WindowReason
            + ";admitted_current_window_age_known=" + dialogueOpportunity.AgeKnown
            + ";progressive_step=" + _reflectionProgressiveCadence.Step
            + ";progressive_remaining_seconds=" + _reflectionProgressiveCadence.Remaining(ReflectionClock()).ToString("F3", System.Globalization.CultureInfo.InvariantCulture)
            + ";resumed_pending=" + resumedPending
            + ";budget_limited=" + selection.BudgetLimited
            + ";available_new_turns=" + selection.AvailableDialogueLines
            + ";admission_idle_seconds=" + selectionIdleSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)
            + ";admission_idle_source=" + (testTrigger ? "test_bypass" : requestedByModel ? "model_request"
                : !_config.ReflectionOnlyWhenIdle ? "idle_gate_disabled"
                : !currentDialogue && dialogueIdleSeconds.HasValue ? "native_and_mod_activity" : "native")
            + ReflectionActivityEvidence());
    }

    [HideFromIl2Cpp]
    private void OnReflectionResult(ReflectionResult? result, ReflectionRequestSnapshot snapshot,
        bool workRetired = false)
    {
        // True completion/failure earns the existing bounded cooldown. UI
        // activity and deferred steps never reset an already earned chance.
        _nextReflectionAt = ReflectionClock() + EffectiveReflectionGapSeconds();
        _reflectionInProgress = false;
        if (result == null)
        {
            bool retained = workRetired ? _reflectionWindow.Snapshot.Work != null : _reflectionWindow.EndPass(null);
            CompleteReflectionCadenceAttempt(false, true);
            ReflectionIntentTrace.Emit(() => ReflectionIntentTrace.Outcome(snapshot, null, null, "no_usable_result", _reflectionWindow.Snapshot.Work != null));
            NativeEventLog.Trace("memory.reflection.empty", "mod", "system",
                "reflection returned no usable result", "window_retained=" + retained + ";work_retired=" + workRetired);
            return;
        }
        // The ordinary response owner has already saved this result. Local
        // save deferral must keep that owner/value, without earning a failure
        // or opening a new model request. Artifact/coverage recovery is unchanged.
        _memory.ResumeReflectionWork(_reflectionWindow, out string reason, out ReflectionChainOutcome? recoveredChains);
        CompleteResumedReflectionCadence(snapshot.RequestId, reason, recoveredChains, localRecovery: false);
        if (recoveredChains == null) return;
        ReflectionChainOutcome chains = recoveredChains;
        bool saved = chains.NoteReason == "saved" || chains.NoteReason == "settled"
            || chains.LessonReason == "lesson_saved" || chains.LessonReason == "settled"
            || chains.ReadingReason == "reading_saved";
        bool windowRetained = _reflectionWindow.Snapshot.Work != null;
        string cursorReason = ReflectionWindow.CompletionReason(reason, chains);
        NativeEventLog.Trace("memory.reflection.done", "mod", "lilith",
            "reflection reviewed",
            "saved=" + saved + ";reason=" + reason + ";cursor_reason=" + cursorReason + ";window_retained=" + windowRetained);
        if (windowRetained)
        {
            NativeEventLog.Trace("memory.reflection.retained", "mod", "system",
                "reflection window kept for a later pass", "reason=" + reason);
        }
        // One pass can propose up to three artifacts. The aggregate reason cannot
        // tell "no lesson was offered" from "the lesson was refused", so the three
        // chains are reported separately. Nothing here decides anything.
        NativeEventLog.Trace("memory.reflection.chains", "mod", "lilith",
            "reflection per-chain outcome", chains.Describe());
    }

    private float _nextDreamAfterCoverageAt;

    [HideFromIl2Cpp]
    private DayTaskSnapshot? BeginDayTask()
    {
        float now = RuntimeClock();
        if (_dayTaskInProgress || now < _nextDreamAt) return null;
        DayTaskSnapshot? snapshot = _memory.CaptureDayTask();
        if (snapshot == null) return null;

        // Reserve the ordinary interval even if the request fails or its result is rejected.
        // Only a committed coverage receipt earns the shorter catch-up interval.
        float interval = Math.Max(60f, _config.MemoryDreamIntervalSeconds);
        _nextDreamAt = now + interval;
        _nextDreamAfterCoverageAt = _memory.CountUncoveredDayEvents() > 96
            ? now + Math.Min(interval, 240f) : _nextDreamAt;
        _dayTaskInProgress = true;
        return snapshot;
    }

    private void TryConsolidateDream()
    {
        if (SharedActivityRunning || SharedActivityUiBusy) return;
        if (_dayTaskInProgress
            || !RuntimeDirector.ShouldConsolidateDream(
                _config,
                _systemReady,
                _requestPending,
                _queuedReply != null,
                _listening,
                _aiSpeechActive,
                _memoryRecallInProgress,
                _storyRecallInProgress,
                NativeStateInspector.TimeSinceLastInteractionSeconds))
            return;
        DayTaskSnapshot? snapshot = BeginDayTask();
        if (snapshot == null) return;
        BridgeConfig requestConfig = _config;
        NativeEventLog.Trace("memory.day_task.start", "mod", "system",
            "Lilith started organising the day",
            "window=" + snapshot.Evidence.Count);
        Task.Run(async () =>
        {
            try
            {
                DayTaskResult? result = await _client.RunDayTaskAsync(
                    requestConfig,
                    snapshot.Source,
                    System.Threading.CancellationToken.None, snapshot.SelectionGeneration).ConfigureAwait(false);
                _mainThread.Enqueue(() => OnDayTaskResult(result, snapshot));
            }
            catch (Exception error)
            {
                _mainThread.Enqueue(() =>
                {
                    _dayTaskInProgress = false;
                    NativeEventLog.Trace("memory.day_task.error", "mod", "system",
                        error.GetType().Name + ": " + error.Message);
                });
            }
        });
    }

    [HideFromIl2Cpp]
    private void OnDayTaskResult(DayTaskResult? result, DayTaskSnapshot snapshot)
    {
        _dayTaskInProgress = false;
        if (result == null)
        {
            bool fallback = _memory.CreateDreamForDay(DateTimeOffset.Now.Date);
            NativeEventLog.Trace("memory.day_task.empty", "mod", "system",
                "day pass returned nothing", "local_fallback=" + fallback);
            return;
        }
        bool saved = _memory.ApplyDayTask(result, snapshot, out string reason);
        // A valid empty answer records coverage without creating an artifact.
        if (saved || reason == "no_new_artifact")
            _nextDreamAt = _nextDreamAfterCoverageAt;
        NativeEventLog.Trace("memory.day_task.done", "mod", "lilith",
            "day pass reviewed", "saved=" + saved + ";reason=" + reason);
    }

    private void TickDesktopArrange()
    {
        if (_desktopArrangeInspectPending)
        {
            _desktopArrangeInspectPending = false;
            DesktopArrangeResult inspect = DesktopArrangeService.Inspect(_config);
            NativeEventLog.Trace(
                inspect.Ok ? "desktop_arrange.inspect" : "desktop_arrange.inspect_error",
                "mod", "system",
                inspect.Ok ? "desktop icon read-only inspection" : "desktop icon inspection failed",
                inspect.Error.Length > 0
                    ? inspect.Error
                    : "icons=" + inspect.Before?.IconCount
                    + ";dry_run=" + inspect.DryRun);
            return;
        }

        if (_desktopArrangeProposePending
            && Time.unscaledTime - _desktopArrangeProposalAt
                > _config.DesktopArrangeProposalExpirySeconds)
        {
            _desktopArrangeProposePending = false;
            NativeEventLog.Trace("desktop_arrange.expired", "mod", "system",
                "desktop arrange proposal expired without confirmation");
        }

        if (_desktopArrangeExecutePending && DesktopArrangeAllowed())
        {
            _desktopArrangeExecutePending = false;
            TryRunDesktopArrange();
        }

        if (_desktopArrangeUndoPending && DesktopArrangeAllowed())
        {
            _desktopArrangeUndoPending = false;
            TryUndoDesktopArrange();
        }
    }

    private bool DesktopArrangeAllowed()
    {
        return _config.DesktopArrangeEnabled
            && !NativeStateInspector.IsSleeping
            && !NativeStateInspector.IsNativeQuietForMod()
            && !_listening
            && !_requestPending
            && _queuedReply == null
            && !_desktopArrangeOperationPending;
    }

    private void TryRunDesktopArrange()
    {
        _desktopArrangeOperationPending = true;
        BridgeConfig requestConfig = _config;
        Task.Run(() =>
        {
            try
            {
                DesktopArrangeResult result = DesktopArrangeService.Arrange(requestConfig);
                _mainThread.Enqueue(() => OnDesktopArrangeResult(result, false));
            }
            catch (Exception error)
            {
                _mainThread.Enqueue(() =>
                {
                    _desktopArrangeOperationPending = false;
                    NativeEventLog.Trace("desktop_arrange.error", "mod", "system",
                        error.GetType().Name + ": " + error.Message);
                });
            }
        });
    }

    private void TryUndoDesktopArrange()
    {
        if (_lastDesktopArrangeSnapshot == null)
        {
            NativeEventLog.Trace("desktop_arrange.undo_skip", "mod", "system",
                "no desktop arrange undo snapshot available");
            return;
        }
        _desktopArrangeOperationPending = true;
        DesktopArrangeSnapshot snapshot = _lastDesktopArrangeSnapshot;
        Task.Run(() =>
        {
            try
            {
                bool ok = DesktopArrangeService.Undo(snapshot, out string error);
                _mainThread.Enqueue(() => OnDesktopArrangeResult(
                    ok ? new DesktopArrangeResult { Ok = true } : new DesktopArrangeResult { Error = error },
                    true));
            }
            catch (Exception exception)
            {
                _mainThread.Enqueue(() =>
                {
                    _desktopArrangeOperationPending = false;
                    NativeEventLog.Trace("desktop_arrange.undo_error", "mod", "system",
                        exception.GetType().Name + ": " + exception.Message);
                });
            }
        });
    }

    [HideFromIl2Cpp]
    private void OnDesktopArrangeResult(DesktopArrangeResult result, bool undo)
    {
        _desktopArrangeOperationPending = false;
        if (undo)
        {
            if (!result.Ok)
            {
                NativeEventLog.Trace("desktop_arrange.undo_error", "mod", "system",
                    result.Error);
                return;
            }
            _lastDesktopArrangeSnapshot = null;
            NativeEventLog.Trace("desktop_arrange.undo_done", "mod", "system",
                "desktop icon layout restored");
            return;
        }

        if (!result.Ok)
        {
            NativeEventLog.Trace("desktop_arrange.error", "mod", "system", result.Error);
            return;
        }
        if (result.DryRun)
        {
            NativeEventLog.Trace("desktop_arrange.dry_run", "mod", "system",
                "desktop arrange dry run completed",
                "icons=" + result.Before?.IconCount
                + ";method=" + result.Method
                + ";targets=" + result.After?.Positions.Count);
            return;
        }
        _lastDesktopArrangeSnapshot = result.Before;
        NativeEventLog.Trace("desktop_arrange.done", "mod", "lilith",
            "desktop icons arranged",
            "icons=" + result.Before?.IconCount
            + ";targets=" + result.After?.Positions.Count
            + ";method=" + result.Method
            + ";detail=" + result.Detail
            + ";undo_available=" + (_lastDesktopArrangeSnapshot != null));
    }

    private void DrainMain()
    {
        if (_afterRecovery is { } next)
        {
            _afterRecovery = null;
            _mainThread.Enqueue(next);
        }
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (_mainThread.TryDequeue(out Action? action))
        {
            try
            {
                action();
            }
            catch (Exception error)
            {
                Plugin.PluginLog.LogWarning(error.GetType().Name + ": " + error.Message);
            }
            // An owner callback can immediately schedule the next validation.
            // Leave queued work in FIFO order after an expensive pending frame.
            if (_requestPending && System.Diagnostics.Stopwatch.GetTimestamp() - started
                    >= System.Diagnostics.Stopwatch.Frequency / 125) break;
        }
    }

    private static string ResolveNativeSpeaker(DialogueNode node)
    {
        string speaker = node.speaker ?? "";
        if (speaker.IndexOf("lilith", StringComparison.OrdinalIgnoreCase) >= 0
            || speaker.IndexOf("\u8389\u8389\u4e1d", StringComparison.Ordinal) >= 0)
            return "lilith";
        if (!string.IsNullOrWhiteSpace(node.playerLineInteraction)
            || (node.playerLineOptions != null && node.playerLineOptions.Count > 0))
            return "player";
        if (!string.IsNullOrWhiteSpace(speaker))
            return speaker;
        // An empty speaker used to mean "game", which dropped her own opening
        // lines from history: "又见面啦~想我了吗？" was captured but never archived
        // in three sessions on 2026-09-24/25. Every empty-speaker node in that
        // telemetry was her line (4/4), and the game routes narration elsewhere,
        // so an unnamed speaker here is Lilith. Named speakers keep their name and
        // stay out of her history unless they are her or the player.
        return "lilith";
    }

    private static bool IsSnackDialogueNode(DialogueNode node)
    {
        if (node == null)
            return false;
        if (node.id >= 861000 && node.id < 862000)
            return true;
        string text = node.text ?? "";
        return text.Contains("蛋糕", StringComparison.Ordinal)
            || text.Contains("草莓", StringComparison.Ordinal)
            || text.Contains("奶油", StringComparison.Ordinal)
            || text.Contains("甜点", StringComparison.Ordinal)
            || text.Contains("红茶", StringComparison.Ordinal)
            || text.Contains("点心", StringComparison.Ordinal)
            || text.Contains("甜", StringComparison.Ordinal);
    }

    private static bool IsInterestingAction(LilithActionType action)
    {
        return action is not (
            LilithActionType.None or
            LilithActionType.Idle or
            LilithActionType.Blink or
            LilithActionType.Walk or
            LilithActionType.WalkEnd or
            LilithActionType.Drag or
            LilithActionType.Intro or
            LilithActionType.StandUp);
    }

    private static string DescribeAction(LilithActionType action)
    {
        return action switch
        {
            LilithActionType.RubHead => "head rub",
            LilithActionType.RubFace => "face rub",
            LilithActionType.RubEyes => "rubbing eyes",
            LilithActionType.BesidePat => "patting beside the player",
            LilithActionType.Blush => "blushing",
            LilithActionType.ShyGiggle => "shy giggle",
            LilithActionType.Flirt => "flirting",
            LilithActionType.HugAsk => "asking for a hug",
            LilithActionType.Pout => "pouting",
            LilithActionType.Yawn => "yawning",
            LilithActionType.SmallYawn => "small yawn",
            LilithActionType.PerkYawn => "perky yawn",
            LilithActionType.Stretch => "stretching",
            LilithActionType.SneezeTiny => "sneezing",
            LilithActionType.Sleep => "sleeping",
            LilithActionType.PillowLie => "lying down",
            LilithActionType.Drowsy => "drowsy",
            LilithActionType.DrowsySlump => "drowsy slump",
            LilithActionType.HappyHop => "happy hop",
            LilithActionType.MagicCast => "magic",
            LilithActionType.CakeUp => "cake up",
            LilithActionType.Music => "music",
            LilithActionType.LookAround => "looking around",
            LilithActionType.TiltHead => "head tilt",
            LilithActionType.Turnhead => "turning head",
            LilithActionType.ScreenPeek => "peeking at the screen",
            LilithActionType.SecretHide => "secret hide",
            LilithActionType.Hide => "hiding",
            LilithActionType.Think => "thinking",
            LilithActionType.Confuse => "confused",
            LilithActionType.FakeCry => "fake crying",
            LilithActionType.FakeAngry => "fake angry",
            LilithActionType.Tsundere => "tsundere",
            LilithActionType.Tense => "tense",
            LilithActionType.Snap => "snapping fingers",
            LilithActionType.Arrange => "arranging",
            LilithActionType.Clap => "clapping",
            LilithActionType.FakeWronged => "feeling wronged",
            _ => action.ToString()
        };
    }
}
