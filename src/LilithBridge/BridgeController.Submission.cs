using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
namespace LilithBridge;
internal sealed partial class BridgeController
{
    private void SubmitRequest(string text, string extraContext = "",
        string userEventId = "",
        bool reviewAuthorized = false, VisionImage? attachedImage = null, bool autonomousImpulse = false,
        PocketDiscovery? suppliedDiscovery = null,
        PendingCraftReveal? suppliedCraftReveal = null, ManuscriptExcerpt? submittedPage = null, CellInput? submittedFile = null,
        PlayerSubmission? submission = null)
    {
        if (_requestPending || _storyRecallInProgress)
        {
            if (userEventId.Length > 0) _memory.EndUnstartedReflectionDelivery(userEventId);
            NativeEventLog.Trace("meta.proactive.pending_blocked", "mod", "system",
                "proactive request skipped because another request is pending");
            return;
        }
        if (_proactiveRequest)
        {
            _activeDialogue?.Dispose();
            _activeDialogue = null;
        }
        _pendingProactiveReason = null;
        string proactiveRecallQuery = _pendingProactiveRecallQuery;
        _pendingProactiveRecallQuery = "";
        _requestPending = true;
        _currentUserText = text;
        PersonaDecisionHint decision = PersonaStateEngine.Evaluate(_sessionState, _config);
        PersonaStateEngine.ApplyMoment(_sessionState, decision);
        _sessionState.TickRelationshipEvolution();
        _sessionState.PendingIntent = "";
        if (PrivacySafety.IsCrisis(text))
        {
            _sessionState.Mood = MoodKind.Caring;
            _sessionState.MoodReason = "player_crisis_support";
            extraContext += "[安全优先] 玩家可能正在经历强烈痛苦或危险。先认真倾听并陪伴眼前的人，不玩设定、不评判、不催促；如果需要，鼓励联系可信任的人或心理援助热线。";
        }
        if (!_proactiveRequest && text.Length > 0)
        {
            _sessionState.ConversationTopic = text.Length > 24 ? text[..24] + "…" : text;
            _sessionState.ConversationTopicEventId = userEventId;
        }
        // Ordinary turns search with what the player just said. A proactive turn
        // may continue that topic only while the conversation is still warm, or
        // when its own reason names an unfinished topic; after a longer gap it
        // must not inherit the finished topic. Recent history stays in the
        // request either way, so she can always continue the immediate exchange.
        (string recallQuery, string recallQuerySource) = RuntimeDirector.ChooseRecallQuery(
            _proactiveRequest,
            proactiveRecallQuery,
            _sessionState.LastUserText,
            _config.ProactiveWarmContinuationSeconds,
            NativeStateInspector.TimeSinceLastInteractionSeconds);
        BridgeConfig requestConfig = _config;
        SensorySnapshot sensorySnapshot = !_proactiveRequest && requestConfig.SensoryEnabled
            ? _sensoryClient.CaptureRequestSnapshot(requestConfig)
            : SensorySnapshot.Empty;
        SensoryRoutingHint? sensoryHint = sensorySnapshot.Available && sensorySnapshot.RecommendedEffort != "off"
            ? new SensoryRoutingHint(sensorySnapshot.RecommendedEffort, sensorySnapshot.RecommendedEffortReason)
            : null;
        DialogueRequest? dialogueRequest = !_proactiveRequest
            ? BeginDialogueRequest(requestConfig, userEventId, text, reviewAuthorized: reviewAuthorized, sensoryHint: sensoryHint)
            : autonomousImpulse ? BeginAutonomousImpulseRequest(requestConfig, text)
            : BeginOrdinaryParticipation(requestConfig, text);
        if (!_proactiveRequest && dialogueRequest != null) dialogueRequest.Submission = submission;
        // Quiet review should see the same delivered editions and inbox
        // receipts as the current context, not a second view loaded from disk.
        if (dialogueRequest is { PersonalTime: true, ScopedParticipationRead: true }
            && _activeProactiveKind is "quiet_presence" or "mid_session_linger" or "reflection_idea" or "open_time")
            dialogueRequest.PaperTraces = _paperTraces;
        if (dialogueRequest != null && !_proactiveRequest && _lastTurnConsumedChoiceFeedback.Length > 0)
        {
            dialogueRequest.ConsumedChoiceFeedback = _lastTurnConsumedChoiceFeedback;
            dialogueRequest.ConsumedChoiceKind = _lastTurnChoiceKind;
            _lastTurnConsumedChoiceFeedback = "";
        }
        if (dialogueRequest != null && sensorySnapshot.Available && sensorySnapshot.TailText.Length > 0)
        {
            dialogueRequest.SensoryTailText = sensorySnapshot.TailText;
            dialogueRequest.SensoryConsumedSeq = sensorySnapshot.MaxBufferSeq;
        }
        if (dialogueRequest != null && !_proactiveRequest && submittedFile != null)
            dialogueRequest.SubmittedFile = submittedFile;
        if (dialogueRequest != null && !_proactiveRequest && submittedPage != null)
        {
            extraContext += submittedPage.Bind(dialogueRequest)
                ? submittedPage.Context(submittedPage.GestureOnly)
                : "\n[玩家指向的稿页现已不可用，未带入引文]";
        }
        BindPreparationObservation(dialogueRequest);
        dialogueRequest?.SamplePreparingUpdate();
        void BindCarry(TemporaryWorkCarry? recovered)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var carry = PreparationTiming.Run("input.recover_public", () => CaptureTemporaryCarry(dialogueRequest, recovered));
            if (dialogueRequest != null) dialogueRequest.RecoveryMs = (int)watch.ElapsedMilliseconds;
            if (carry.Context.Length > 0) extraContext += Environment.NewLine + carry.Context;
        }
        long submissionGeneration=_conversationGeneration;
        if(!_proactiveRequest&&requestConfig.SemanticRecallEnabled&&dialogueRequest!=null&&userEventId.Length>0)
        {
            QueueSemanticDialogue(dialogueRequest,submissionGeneration,recallQuery,
                recovered=>
                {
                    BindCarry(recovered);
                    void Next() => QueueContextRelevance(dialogueRequest,submissionGeneration,recallQuery,requestConfig,
                        ()=>ContinueSubmittedRequest(text,extraContext,userEventId,requestConfig,dialogueRequest,recallQuery,recallQuerySource,submissionGeneration,attachedImage,suppliedDiscovery,suppliedCraftReveal));
                    if (dialogueRequest.RecoveryMs >= 8 && !SemanticWorkerTestMode)
                        DeferAfterRecovery(dialogueRequest, submissionGeneration, Next);
                    else Next();
                });
            return;
        }
        if (dialogueRequest != null && CanReadParticipationInBackground(dialogueRequest, requestConfig))
        {
            var owner = dialogueRequest;
            var store = _memory;
            // MarkDispatchedOpportunity must see the line actually bound
            // by PrivateLineForTurn. A cancelled read never spends the slot.
            owner.ParticipationPrepared = static () => { };
            var kind = _activeProactiveKind;
            var settled = _temporaryExpressions.SettledVersions;
            var input = owner.ReviewCurrentText; // Never a synthetic player query.
            var token = owner.Token;
            long stamp = store.ContextMutationStamp;
            Task.Run(() =>
            {
                if (token.IsCancellationRequested) return;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                var measurement = new ArchiveRecoveryMeasurement();
                TemporaryWorkCarry? recovered = null;
                try
                {
                    using var scope = SourcePermissionScope.Enter();
                    recovered = store.RecoverPublicExpressionCarryMeasured(requestConfig, input, null, settled, token, measurement);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    NativeEventLog.Trace("work.expression.recovery_unavailable", "mod", "system",
                        "refresh on owner", error.GetType().Name);
                }
                int archiveMs = (int)elapsed.ElapsedMilliseconds;
                _mainThread.Enqueue(() =>
                {
                    if (_endingSession || _semanticDestroyed || submissionGeneration != _conversationGeneration
                        || !IsCurrentDialogue(owner)) return;
                    if (!ReferenceEquals(store, _memory) || owner.ReviewSessionIdentity != store.ReviewSessionIdentity
                        || owner.ReviewDataRoot != DataPaths.Root() || !ParticipationStillPending(kind, requestConfig))
                    { CancelPendingDialogue(); return; }
                    owner.ArchiveRecoveryMs = archiveMs;
                    owner.ArchiveRecovery = measurement;
                    // Recovery reads only. The live temporary entries and their
                    // permission chain are bound once, on the game thread.
                    BindCarry(stamp == store.ContextMutationStamp ? recovered : null);
                    ContinueSubmittedRequest(text, extraContext, userEventId, requestConfig, owner, recallQuery,
                        recallQuerySource, submissionGeneration, attachedImage, suppliedDiscovery, suppliedCraftReveal);
                });
            });
            return;
        }
        BindCarry(null);
        if(!_proactiveRequest&&requestConfig.ContextRelevanceEnabled&&dialogueRequest!=null)
            QueueContextRelevance(dialogueRequest,submissionGeneration,recallQuery,requestConfig,
                ()=>ContinueSubmittedRequest(text,extraContext,userEventId,requestConfig,dialogueRequest,recallQuery,recallQuerySource,submissionGeneration,attachedImage,suppliedDiscovery,suppliedCraftReveal));
        else ContinueSubmittedRequest(text,extraContext,userEventId,requestConfig,dialogueRequest,recallQuery,recallQuerySource,submissionGeneration,attachedImage,suppliedDiscovery,suppliedCraftReveal);
    }

    private void WhenParticipationPrepared(Action commit)
    {
        if (_activeDialogue is { ParticipationPrepared: not null } owner)
            owner.ParticipationPrepared += commit;
        else commit();
    }

    private bool ParticipationStillPending(string kind, BridgeConfig initial) =>
        _requestPending && _proactiveRequest && _activeProactiveKind == kind && NativeAttemptForRequest == null
        && _config.ProactiveEnabled && _config.EmbodiedVerbsEnabled
        && (!initial.EmbodiedIdleLifeEnabled || _config.EmbodiedIdleLifeEnabled);

    // Timed native interjections and one-use invitations have live
    // callbacks of their own. Only detached participation reads can move.
    private bool CanReadParticipationInBackground(DialogueRequest owner, BridgeConfig config) =>
        _proactiveRequest && config.RuntimeContextCleanupEnabled && owner.IsAutonomousImpulse
        && NativeAttemptForRequest == null && owner.SharedTurn == null && !owner.ReturningToCraft
        && (owner.IsOrdinaryParticipation || _activeProactiveKind is "open_time"
            or "reflection_idea" or "mid_session_linger");

    // Keep source and Unity access on the owner. A long recovery should not
    // run context composition in the same Update. No callback can outlive
    // its original player turn, even if another submission wins between frames.
    private Action? _afterRecovery;
    private void DeferAfterRecovery(DialogueRequest owner, long generation, Action next)
    {
        var store = _memory;
        _afterRecovery = () =>
        {
            if (_endingSession || _semanticDestroyed || owner.IsCancelled
                || generation != _conversationGeneration || !IsCurrentDialogue(owner)) return;
            if (!ReferenceEquals(store, _memory) || owner.ReviewSessionIdentity != store.ReviewSessionIdentity
                || owner.ReviewDataRoot != DataPaths.Root()) { CancelPendingDialogue(); return; }
            using var timing = PreparationTiming.Use(owner.PreparationTrace);
            next();
        };
    }

    private void ContinueSubmittedRequest(string text,string extraContext,string userEventId,BridgeConfig requestConfig,
        DialogueRequest? dialogueRequest,string recallQuery,string recallQuerySource,long submissionGeneration,
        VisionImage? attachedImage = null, PocketDiscovery? suppliedDiscovery = null, PendingCraftReveal? suppliedCraftReveal = null,
        bool forceInline = false)
    {
        using var preparationCompose=PreparationTiming.MeasureOn(dialogueRequest?.PreparationTrace,"request.compose");
        var semanticComposeWatch=System.Diagnostics.Stopwatch.StartNew();
        var ownerWatch = System.Diagnostics.Stopwatch.StartNew();
        var store = _memory;
        var sourceStamp = store.ContextMutationStamp;
        if(!IsCurrentDialogue(dialogueRequest)||submissionGeneration!=_conversationGeneration)return;
        var semanticTrace=dialogueRequest?.SemanticMaterial!=null?new SemanticRecallTrace():null;
        using var experienceMatching = _memory.BeginExperienceMatchingPreparation();
        using var mentionScope = _memory.BeginMentionRequest(text, !_proactiveRequest);
        var nativeDialogueAuthorization = CaptureNativeDialogueAuthorization();
        using var nativeDialogueScope = _memory.BeginNativeDialogueRequest(text, !_proactiveRequest, _config,
            nativeDialogueAuthorization);
        IReadOnlyList<MemoryTurn>? recallUsed = null;
        // Screens are requested by the dialogue model within the same user turn.
        // Explicit player-attached images from the chat box travel directly here.
        VisionImage? vision = attachedImage;
        IReadOnlyList<MemoryTurn> requestHistory = _proactiveRequest
            ? _memory.GetProactiveRequestHistory(requestConfig, 12)
            : _memory.GetRequestHistory(requestConfig);
        // Final permitted list for this request. The window may have been captured
        // before a withdrawal or a request-scope read rule changed; re-check it once
        // here so the context build, the supplied-material report and the client
        // payload all describe the same records.
        IReadOnlyList<MemoryTurn> finalRequestHistory =
            _memory.RevalidateRequestHistory(requestHistory);
        // Local buffer per Build call: one request may build more than once, and
        // the two chains must never be joined. Correlation stays here.
        var reflectionObservations = new List<ReflectionProjectionObservation>();
        var footprint = new List<MemoryTurn>();
        using var b1Capture = B1Continuity.BeginCapture(footprint);
        using var methodRuntime = MethodRuntimeEvidence.Begin(true);
        using var memoCapture = new NativeMemoCapture(enabled: requestConfig.MemoWriteEnabled && requestConfig.MemoAnnotationEnabled);
        dialogueRequest?.BeginInitialExperiencePreparation();
        PreparePlacementForDialogueTurn();
        CapturePendingRoomDeliverySnapshot(
            out PendingRoomChangeBatch? pendingRoomBatch,
            out string consumedStageLine,
            out PocketDiscovery? consumedPocketDiscovery,
            out PendingCraftReveal? consumedCraftReveal, suppliedDiscovery);
        long consumedStageSeq = PeekCurrentStageInteractionSeq();
        if (_proactiveRequest && suppliedCraftReveal != null)
            consumedCraftReveal = suppliedCraftReveal;
        if (dialogueRequest != null)
        {
            dialogueRequest.PendingRoomChanges = pendingRoomBatch;
            dialogueRequest.ConsumedStageInteractionLine = consumedStageLine;
            dialogueRequest.ConsumedStageInteractionSeq = consumedStageSeq;
            dialogueRequest.ConsumedPocketDiscovery = consumedPocketDiscovery;
            dialogueRequest.ConsumedCraftReveal = consumedCraftReveal;
        }
        var initialRoomSnapshot = new RoomDeliverySnapshot(
            pendingRoomBatch, consumedStageLine, consumedStageSeq, consumedPocketDiscovery, consumedCraftReveal);
        // Capture the live room once. No Unity calls, live widget enumeration or
        // owner mutation belong to the archive reader. Bind its receipts only
        // when the same submission is still current on the game thread.
        var playerDirected = !_proactiveRequest;
        string participationKind = playerDirected ? "" : _activeProactiveKind;
        var environment = SemanticEnvironmentForTests;
        var hasImage = vision is { DataUrl.Length: > 0 };
        var reviewAuthorized = dialogueRequest?.ReviewAuthorizedTurn == true;
        var sourceEnvelope = dialogueRequest?.SourceEnvelope == true;
        var semantic = dialogueRequest?.SemanticMaterial?.Result;
        var carried = dialogueRequest?.CarriedExpressionsIn(extraContext);
        var bindings = new List<Action<DialogueRequest>>();
        DateTime requestTime = DateTime.Now;
        int? archiveMs = null;

        (string, ThoughtRecallBoundary, ClaimRecallBoundary, PaperSourceSnapshot) ReadArchive(SessionState view)
        {
            using var matching = store.BeginExperienceMatchingPreparation();
            string context;
            using (store.BeginDeferredSparkScope())
                context = ContextBuilder.BuildForSubmission(
                dialogueRequest, participationKind,
                store,
                view,
                requestConfig,
                list => recallUsed = list,
                environment: environment,
                allowReflectionChatProjection: playerDirected,
                reviewAuthorized: reviewAuthorized,
                recallQueryOverride: recallQuery,
                imageAttached: hasImage, requestTime: requestTime,
                onReflectionProjectionObservation: reflectionObservations.Add,
                playerDirected: playerDirected, requestHistory: finalRequestHistory,
                includeVisionStatus: dialogueRequest == null,
                semanticRecall: semantic, semanticTrace: semanticTrace,
                sourceEnvelopeForRequest: sourceEnvelope,
                onSceneBodyReferences: dialogueRequest == null ? null : (block, refs) =>
                    bindings.Add(owner => owner.BindSceneBodyReferences(block, refs)),
                onRecallBoundary: dialogueRequest == null ? null : (body, decision) =>
                    bindings.Add(owner => owner.BindRecallBoundary(body, decision)),
                onContextBodySources: dialogueRequest == null ? null : (sources) =>
                    bindings.Add(owner => owner.BindContextSourceBodies(sources)),
                carriedExpressions: carried,
                onGeneratedReplyMaterial: dialogueRequest == null ? null : material =>
                    bindings.Add(owner => owner.BindGeneratedReplyMaterial(store,material,recallQuery,requestConfig)));
            ThoughtRecallBoundary thoughtBoundary = store.CaptureThoughtRecallBoundary(text,
                requestConfig.ReflectionEnabled,semantic);
            // Every recognized historical-claim question carries original source
            // candidates. Similarity selects material but never establishes support.
            ClaimRecallBoundary claimBoundary = store.CaptureClaimBoundary(text);
            PaperSourceSnapshot paperSources = store.CapturePaperSources(
                methodRuntime.Sources.Concat(store.GetRequestHistorySelection(requestConfig, finalRequestHistory)).Concat(claimBoundary.Sources),
                view.RecentEvents, text, playerDirected);
            return (context, thoughtBoundary, claimBoundary, paperSources);
        }

        if (dialogueRequest != null && requestConfig.RuntimeContextCleanupEnabled && !forceInline
            && (playerDirected || CanReadParticipationInBackground(dialogueRequest, requestConfig)))
        {
            var owner = dialogueRequest;
            var view = ContextBuilder.CaptureSubmissionView(store, _sessionState, requestConfig, recallQuery, hasImage, environment, owner, playerDirected, participationKind);
            RefreshPlacementAfterDialogueTurn();
            var resume = store.CaptureRequestReadScopes();
            ownerWatch.Stop();
            Task.Run(() =>
            {
                if (owner.IsCancelled) return;
                (string, ThoughtRecallBoundary, ClaimRecallBoundary, PaperSourceSnapshot) reading = default;
                string failed = "";
                try
                {
                    using var timing = PreparationTiming.MeasureOn(owner.PreparationTrace, "ctx.archive_background");
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    reading = ReadArchive(view);
                    archiveMs = (int)watch.ElapsedMilliseconds;
                }
                catch (Exception error) { failed = error.GetType().Name; }
                _mainThread.Enqueue(() =>
                {
                    if (_endingSession || _semanticDestroyed || owner.IsCancelled ||
                        submissionGeneration != _conversationGeneration || !IsCurrentDialogue(owner)) return;
                    if (!ReferenceEquals(store, _memory) || owner.ReviewSessionIdentity != store.ReviewSessionIdentity
                        || owner.ReviewDataRoot != DataPaths.Root()
                        || !playerDirected && !ParticipationStillPending(participationKind, requestConfig))
                    { CancelPendingDialogue(); return; }
                    using var timing = PreparationTiming.Use(owner.PreparationTrace);
                    if (failed.Length > 0 || store.ContextMutationStamp != sourceStamp)
                    {
                        // This read had no commit. A withdrawal or a crossing write
                        // gets one fresh assembly under the current permissions.
                        NativeEventLog.Trace("context.rebuild", "mod", "system", "refresh before dispatch",
                            failed.Length == 0 ? "source_changed" : failed);
                        ContinueSubmittedRequest(text, extraContext, userEventId, requestConfig, owner,
                            recallQuery, recallQuerySource, submissionGeneration, attachedImage, suppliedDiscovery,
                            suppliedCraftReveal, forceInline: true);
                        return;
                    }
                    ownerWatch.Start();
                    using var finalStage = PreparationTiming.Measure("ctx.owner_finish");
                    using var reads = resume();
                    using var matching = store.BeginExperienceMatchingPreparation();
                    Complete(reading, () => { matching.Dispose(); reads.Dispose(); });
                });
            });
            return;
        }

        var inline = ReadArchive(_sessionState);
        RefreshPlacementAfterDialogueTurn();
        Complete(inline, () =>
        {
            experienceMatching.Dispose();
            nativeDialogueScope.Dispose();
            mentionScope.Dispose();
        });

        void Complete((string, ThoughtRecallBoundary, ClaimRecallBoundary, PaperSourceSnapshot) reading, Action releaseScopes)
        {
            var (context, thoughtBoundary, claimBoundary, paperSources) = reading;
            if (dialogueRequest != null)
            {
                dialogueRequest.B1HostFootprint.AddRange(footprint);
                foreach (var bind in bindings) bind(dialogueRequest);
            }
            context += Environment.NewLine + _sessionState.VisualSupply.Describe(
                _memory.GetRequestHistorySelection(requestConfig, finalRequestHistory));
            if (dialogueRequest != null)
            {
                dialogueRequest.SuppliedSparkNoteId = reflectionObservations
                    .FirstOrDefault(o => o.NoteAddedToProjection && string.Equals(o.SupplyReason, "associative_spark", StringComparison.Ordinal))
                    ?.NoteId ?? "";
            }
            try
            {
                ReflectionProjectionTrace.Write(
                    userEventId.Length > 0 ? userEventId : "request-" + Guid.NewGuid().ToString("N"),
                    reflectionObservations,
                    context);
            }
            catch
            {
                // Observation is a bypass; it never changes what the chat receives.
            }
            if (!_proactiveRequest && userEventId.Length > 0 && _desktopArrangeProposePending
                && RuntimeClock() - _desktopArrangeProposalAt
                    <= _config.DesktopArrangeProposalExpirySeconds)
            {
                extraContext = "先前提过桌面整理。如果玩家同意整理，就在自然回复里附带 <desktop_arrange:confirm>；如果拒绝，附加 <desktop_arrange:cancel>；如果话题已经换掉，什么标签都不要加。" + extraContext;
            }
            NativeEventLog.Trace("context.preview", "mod", "system",
                "context preview",
                context.Length > 2400 ? context[..2400] : context);
            if (!string.IsNullOrWhiteSpace(extraContext))
            {
                string contextLabel = _proactiveRequest
                    ? ""
                    : "[程序自动观察] ";
                context += Environment.NewLine + contextLabel + extraContext;
            }
            if(dialogueRequest!=null)
            {
                context += PrivateLineForTurn(dialogueRequest);
                dialogueRequest.MethodRuntimeTracked=methodRuntime.Available&&dialogueRequest.PublicExpressionExtraContextTracked(extraContext);
                dialogueRequest.MethodRuntimeSources=methodRuntime.Sources;
                dialogueRequest.MemoAnnotationTarget=memoCapture.Target;
            }
            // The automatic story-archive recall that used to be appended here now
            // travels inside ContextBuilder.Build's single material selection
            // (ContextMaterialSelection): it is one decision with the story block the
            // request already carries, so this old bypass would append a second copy.
            // The explicit, model-requested story recall below is a different path and
            // remains unchanged.
            NativeEventLog.Trace("deepseek.request", "mod", "system",
                "request started",
                (vision?.DataUrl.Length > 0 ? "vision=yes" : "vision=no")
                    + ";proactive=" + _proactiveRequest
                    + ";recall_query_source=" + recallQuerySource);
            ObservePlayerClaim(text, userEventId);
            long conversationGeneration = submissionGeneration;
            NativeLinkageAttempt? nativeAttempt = NativeAttemptForRequest;
            string requestPurpose = _proactiveRequest ? "proactive" : "dialogue";
            if (claimBoundary.Sources.Count > 0)
                recallUsed = (recallUsed ?? Array.Empty<MemoryTurn>()).Concat(claimBoundary.Sources)
                    .GroupBy(t => t.EventId).Select(g => g.First()).ToList();
            dialogueRequest?.ReplaceSuppliedReflections(recallUsed);
            dialogueRequest?.PrepareRecalledInitialExperience(_memory,text,recallQuery,context,finalRequestHistory,
                recallUsed??Array.Empty<MemoryTurn>(),semanticTrace);
            context+=dialogueRequest?.InitialExperiencePreparationNote??"";
            if(dialogueRequest?.SemanticMaterial!=null)
                BindSemanticMaterial(dialogueRequest,conversationGeneration,recallQuery,requestConfig,extraContext,
                    context,finalRequestHistory,semanticTrace!,recallUsed??Array.Empty<MemoryTurn>(),thoughtBoundary,claimBoundary,paperSources,initialRoomSnapshot);
            LastRequestComposeMs=semanticComposeWatch.Elapsed.TotalMilliseconds;
            if (dialogueRequest != null)
            {
                dialogueRequest.ComposeMs = (int)LastRequestComposeMs;
                dialogueRequest.ArchiveComposeMs = archiveMs;
                dialogueRequest.OwnerComposeMs = (int)(ownerWatch.Elapsed.TotalMilliseconds);
            }
            ParticipationSnapshot? participationSnapshot = _proactiveRequest
                ? _sessionState.CaptureParticipationSnapshot() : null;
            SharedActivitySupply? sharedSupply = _proactiveRequest ? null
                : CaptureSharedActivitySupply(dialogueRequest?.Id ?? Guid.NewGuid().ToString("N"));
            NativeMemoTarget? memoTarget = memoCapture.Target;
            // Release request compose scopes before Task.Run captures ExecutionContext
            // so the sender never carries this turn's read policies into carry-chain
            // checks or background refreshes.
            releaseScopes();
            bool isProactiveSubmission = _proactiveRequest;
            string proactiveSubmissionKind = _activeProactiveKind;
            Task.Run(async () =>
            {
                if (submissionGeneration != _conversationGeneration) return;
                var images = vision is { DataUrl.Length: > 0 }
                    ? new List<VisionImage> { vision }
                    : null;
                ApiResult result;
                try
                {
                    result = await _client.SendAsync(
                        requestConfig,
                        text,
                        context,
                        images,
                        nativeAttempt?.Cancellation.Token ?? System.Threading.CancellationToken.None,
                        finalRequestHistory, thoughtBoundary: thoughtBoundary,
                        claimBoundary: claimBoundary, requestPurpose: requestPurpose,
                        dialogueRequest: dialogueRequest, historyOwner: _memory,
                        participationSnapshot: participationSnapshot, requestId: sharedSupply?.RequestId,
                        sharedActivitySupply: sharedSupply, requestSourcePermission: dialogueRequest?.WorkCarryPermission,
                        proactiveContinuityQuery: requestPurpose == "proactive" ? recallQuery : null).ConfigureAwait(false);
                }
                finally { ReturnSharedTurn(dialogueRequest); }
                SubmittedMaterialBinding.Apply(result, dialogueRequest, paperSources, memoTarget, initialRoomSnapshot);
                result.IsProactiveTurn = isProactiveSubmission;
                result.ProactiveCandidateKind = proactiveSubmissionKind;
                result.NativeLinkage = nativeAttempt;
                result.ConversationGeneration = conversationGeneration;
                result.Response.Tail?.Post(result);
                _mainThread.Enqueue(() =>
                {
                    result.Response.Tail?.Mark(result, "started");
                    if (!IsCurrentDialogue(dialogueRequest) || !NativeLinkageAllows(result)) return;
                    if (dialogueRequest != null && result.Error.Length == 0 && !result.IsLocalFallback)
                        _memory.CompleteRecentReflections(dialogueRequest);
                    if(result.Error.Length==0 && dialogueRequest?.SensoryConsumedSeq > 0)
                        _sensoryClient.AcknowledgeConsumed(requestConfig, dialogueRequest.SensoryConsumedSeq);
                    if(result.Error.Length==0&&dialogueRequest?.SemanticMaterial is { } materialState)
                    {
                        _memory.RecordRecallBatch(recallQuery, materialState.HttpAudit
                            .Where(a => a.Outcome.StartsWith("accepted", StringComparison.Ordinal))
                            .Select(a => _memory.ResolveSemanticAudit(a.Sources)), "main_chat");
                    }
                    else if (recallUsed != null && recallUsed.Count > 0 && result.Error.Length == 0 && result.SuccessfulModelRequests > 0)
                        _memory.RecordRecallBatch(recallQuery, Enumerable.Repeat(recallUsed, result.SuccessfulModelRequests), "main_chat");
                    OnApiResult(result);
                });
            });
            if (isProactiveSubmission && dialogueRequest?.ParticipationPrepared is { } commit)
            {
                dialogueRequest.ParticipationPrepared = null;
                commit();
            }
        }
    }

}
