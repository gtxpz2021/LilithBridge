using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LilithBridge;

internal interface IContextEnvironment
{
    string DescribeNativeState();
    int DesktopIconCount();
    string BuildNativeMemo();
    string BuildActionCapability(string pose, string clothing);
    string ReadClothing();
}

internal sealed partial class MemoryStore
{
    // Check the same read boundary as ReadDeliveredPapers. Do not open a
    // paper, spend a review call or infer permission from the inbox state.
    internal bool CanReviewPapers(string query, BridgeConfig config)
    {
        lock (_experienceLock) return ChatHistoryReadAllowed(query, config, out _);
    }

    // Match ReadDayArtifacts' access checks without opening or rotating a page.
    internal bool CanReviewDayArtifacts(BridgeConfig config)
    {
        lock (_experienceLock)
            return _dreamsEnabled && config.MemoryDreamsEnabled && ChatHistoryReadAllowed("", config, out _)
                && (!_listLoadStates.TryGetValue("v4-native-dreams.json", out var load) || load != ListLoadState.ReadFailed);
    }
}

internal static class ContextBuilder
{
    internal const string ConsolidationHeader = "[你离线时对这段日子的整理：归拢，不是新事实]";
    private static string FactIdentity(MemoryTurn turn) => turn.RecallId.Length > 0 ? "recall:" + turn.RecallId
        : turn.EventId.Length > 0 ? "event:" + turn.EventId : "text:" + turn.Text.ToLowerInvariant();

    // A strict copy of a player message isn't a second historical fact.
    // Fold only the same received event, never similar wording, independent
    // repetitions, a correction, or a record carrying further evidence.
    internal static bool AlreadyInConversation(MemoryTurn fact, IReadOnlyList<MemoryTurn> history,
        string currentId, bool includeEarlier)
    {
        if (fact.NaturalMemoryReadContext.Length > 0 || fact.Validity is "corrected" or "inferred") return false;
        bool raw = fact.Role == "user" && fact.Origin == "user" && fact.Kind == "chat";
        bool copy = fact.Origin == "authority_mapping" && fact.Kind == "autonomous"
            && fact.Validity == "user_reported" && fact.Revision == 1 && fact.Evidence == fact.Text
            && fact.SourceEventIds is { Length: 1 } && fact.SourceEventIds[0] == fact.SourceEventId;
        if (!raw && !copy) return false;
        string id = raw ? fact.EventId : fact.SourceEventId;
        return id.Length > 0 && (id == currentId || includeEarlier)
            && history.Any(t => t.EventId == id && t.Text == fact.Text && t.Role == "user"
                && t.Kind == "chat" && t.Origin == "user" && t.DeliveryState == "received");
    }

    private static IReadOnlyList<MemoryTurn> DistinctRecall(MemoryStore memory, SessionState state, BridgeConfig config,
        IReadOnlyList<MemoryTurn> recalled, IReadOnlyList<MemoryTurn> suppliedHistory, bool fold)
    {
        // On-demand turns can still narrow the projected window.
        bool includeEarlier = fold && !string.Equals(config.HistoryArrangementMode, "ondemand_older", StringComparison.OrdinalIgnoreCase);
        return memory.FilterMentionSupply(recalled).Where(t => !IsHistorySummary(t)
            && !(fold && AlreadyInConversation(t, suppliedHistory, state.LastUserEventId, includeEarlier))).ToArray();
    }

    // Old 44-character summaries remain stored as historical artifacts, but are
    // not silently replayed as a replacement for raw dialogue. Explicitly enabled
    // auxiliary extracts use the new whole-message producer only.
    private static bool IsHistorySummary(MemoryTurn turn) => turn.Kind is "conversation.summary" or "conversation.extractive"
        || turn.Origin is "compressor" or "history_extract";
    private static IReadOnlyList<MemoryTurn> HistoryAuxiliaries(MemoryStore memory, BridgeConfig config)
        => config.MemoryCompressionEnabled && config.HistoryCompactionMode == "auxiliary_extracts"
            ? memory.FilterMentionSupply(memory.GetSummaryMemories(80))
                .Where(t => t.Kind == "conversation.summary" && t.Origin == "history_extract").TakeLast(2).ToArray()
            : Array.Empty<MemoryTurn>();
    private static string HistoryAuxiliaryRecord(MemoryTurn turn) => System.Text.Json.JsonSerializer.Serialize(new
    {
        record_id = turn.EventId, kind = turn.Kind, origin = turn.Origin, at = turn.Timestamp,
        SourceEventIds = turn.SourceEventIds,
        source_index_qualification = "batch_provenance_not_sentence_support;not_all_source_bodies_supplied",
        text = turn.Text
    }, DialogueMaterialEnvelope.DataJson);
    /// <summary>
    /// Whether this request actually carries a desktop image. The caller knows
    /// (it decides the capture); a null value keeps the old vague line for
    /// callers that do not. The line matters: with only "may be attached",
    /// nothing in the request contradicts an imagined "I saw it". Player text
    /// and the assistant's own earlier claims are not visual observations.
    /// </summary>
    private static void AppendVisionLine(StringBuilder builder, BridgeConfig config, bool? imageAttached)
    {
        if (!config.VisionEnabled || !config.MetaAutoVision)
            return;
        builder.AppendLine(imageAttached switch
        {
            true => "[视觉状态] 本次请求已附带桌面画面；画面里的莉莉丝就是你本人，只描述确实看清的部分。",
            false => "[视觉状态] 本次未附带屏幕截图（也没有摄像头）；画面细节凭玩家文字描述聊起即可，不对未见的画面细节凭空臆测。",
            _ => "[视觉状态] 本次请求可能附带桌面画面；画面里的莉莉丝就是你本人。"
        });
    }

    /// <summary>
    /// The player's real clock. It is the authority behind real_phase; the game
    /// world has its own clock (game_hour/game_night), so the line says which one
    /// each field belongs to instead of leaving two bare "hour"/"phase" fields to
    /// be read as one time source.
    /// </summary>
    internal static void AppendRealTimeLine(StringBuilder builder, DateTime? requestTime = null) =>
        builder.AppendLine("[now] " + (requestTime ?? DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss")
            + "（玩家电脑的真实时间，real_phase 由它推出；游戏内时间见 game_hour/game_night，两者可以不一致）");

    // Return selection metadata only. Successful request lifecycles own ledger writes.
    private static void PublishSupplied(BridgeConfig config, IReadOnlyList<MemoryTurn> supplied,
        Action<IReadOnlyList<MemoryTurn>>? onRecall)
    {
        B1Continuity.Observe(supplied);
        MethodRuntimeEvidence.Observe(supplied);
        if (!config.MemoryHonestRecallEnabled || supplied.Count == 0) return;
        try
        {
            onRecall?.Invoke(supplied.GroupBy(t => t.EventId.Length > 0 ? t.EventId : t.Text)
                .Select(g => g.First().Copy()).ToList());
        }
        catch
        {
            // A diagnostic callback must not break context composition.
        }
    }
    public static string Build(
        MemoryStore memory,
        SessionState state,
        BridgeConfig config,
        Action<IReadOnlyList<MemoryTurn>>? onRecall = null,
        IContextEnvironment? environment = null,
        IRecallSource? recallSource = null,
        bool attributionIsolation = false,
        bool allowReflectionChatProjection = false,
        bool gateStoryArchiveByRelevance = false,
        string? recallQueryOverride = null,
        bool? imageAttached = null,
        Action<ReflectionProjectionObservation>? onReflectionProjectionObservation = null,
        IReadOnlyList<MemoryTurn>? experienceSelection = null,
        DateTime? requestTime = null,
        bool playerDirected = true,
        IReadOnlyList<MemoryTurn>? requestHistory = null,
        bool includeVisionStatus = true,
        Action<string>? onMaterialSelection = null,
        NativeDialogueAuthorization? nativeDialogueAuthorization = null,
        SemanticRecallResult? semanticRecall = null,
        SemanticRecallTrace? semanticTrace = null,
        bool sourceEnvelopeForRequest = false,
        Action<string, IReadOnlyList<RequestSourceBody>>? onSceneBodyReferences = null,
        Action<ExperienceBodyView>? onContextBodySources = null,
        Action<GeneratedReplyMaterial>? onGeneratedReplyMaterial = null,
        bool reviewAuthorized = false,
        Action<string, string>? onRecallBoundary = null,
        IReadOnlyList<GeneratedReplySnapshot>? carriedExpressions = null)
        => BuildForSubmission(null, "", memory, state, config, onRecall, environment, recallSource, attributionIsolation,
            allowReflectionChatProjection, gateStoryArchiveByRelevance, recallQueryOverride, imageAttached,
            onReflectionProjectionObservation, experienceSelection, requestTime, playerDirected, requestHistory,
            includeVisionStatus, onMaterialSelection, nativeDialogueAuthorization, semanticRecall, semanticTrace,
            sourceEnvelopeForRequest, onSceneBodyReferences, onContextBodySources, onGeneratedReplyMaterial,
            reviewAuthorized, onRecallBoundary, carriedExpressions);

    private static bool? PaperReader(DialogueRequest? owner, MemoryStore memory, SessionState state,
        BridgeConfig config, string query, bool playerDirected, string kind)
    {
        if (owner is not { ReviewToolEnabled: true, NativeTools: true, CanStartReviewRead: true,
                SharedTurn: null, AtOldTurn: null, PaperTraces: not null }
            || owner.IsAutonomousImpulse == playerDirected || playerDirected && owner.ReviewCurrentText != query
            // A recent topic can still be warm. It never grants a private
            // interval access to history in the name of the previous speaker.
            || !playerDirected && (kind is not ("quiet_presence" or "mid_session_linger" or "reflection_idea" or "open_time")
                || !owner.PersonalTime || !owner.ScopedParticipationRead || owner.ReviewCurrentText.Length != 0
                || MemorySemantics.DeclinesArchiveRecall(query))
            || state.CapturedView == null && !ReferenceEquals(owner.PaperTraces, state.PaperTraces)
            || !ReferenceEquals(owner.ReviewStore, memory) || owner.ReviewSessionIdentity != memory.ReviewSessionIdentity
            || owner.ReviewDataRoot != DataPaths.Root() || owner.ReviewConfigRoot != config.DataDirectory
            || owner.MethodCapability?.Permits(owner.MethodCapabilityGeneration) != true
            || !memory.CanReviewPapers(owner.ReviewCurrentText, config)) return null;
        return owner.RequestConfig.ReviewContextSlimSchema;
    }

    // Background annotations and papers also set playerDirected=false. Only
    // an actual quiet interval with a working reader can defer this material.
    internal static string BuildForSubmission(
        DialogueRequest? participant, string participationKind,
        MemoryStore memory, SessionState state, BridgeConfig config,
        Action<IReadOnlyList<MemoryTurn>>? onRecall = null,
        IContextEnvironment? environment = null, IRecallSource? recallSource = null,
        bool attributionIsolation = false, bool allowReflectionChatProjection = false,
        bool gateStoryArchiveByRelevance = false, string? recallQueryOverride = null,
        bool? imageAttached = null, Action<ReflectionProjectionObservation>? onReflectionProjectionObservation = null,
        IReadOnlyList<MemoryTurn>? experienceSelection = null, DateTime? requestTime = null,
        bool playerDirected = true, IReadOnlyList<MemoryTurn>? requestHistory = null,
        bool includeVisionStatus = true, Action<string>? onMaterialSelection = null,
        NativeDialogueAuthorization? nativeDialogueAuthorization = null,
        SemanticRecallResult? semanticRecall = null, SemanticRecallTrace? semanticTrace = null,
        bool sourceEnvelopeForRequest = false,
        Action<string, IReadOnlyList<RequestSourceBody>>? onSceneBodyReferences = null,
        Action<ExperienceBodyView>? onContextBodySources = null, Action<GeneratedReplyMaterial>? onGeneratedReplyMaterial = null,
        bool reviewAuthorized = false, Action<string, string>? onRecallBoundary = null,
        IReadOnlyList<GeneratedReplySnapshot>? carriedExpressions = null)
    {
        string retrievalQuery = recallQueryOverride ?? state.LastUserText;
        bool? paperReader = PaperReader(participant, memory, state, config, retrievalQuery, playerDirected, participationKind);
        bool deferDays = !playerDirected && string.IsNullOrWhiteSpace(retrievalQuery)
            && participationKind is "quiet_presence" or "mid_session_linger" or "open_time"
            && participant is { PersonalTime: true, SharedTurn: null, ScopedParticipationRead: true,
                ReviewToolEnabled: true, CanStartReviewRead: true, NativeTools: true, ReviewCurrentText.Length: 0 }
            && ReferenceEquals(participant.ReviewStore, memory) && participant.ReviewSessionIdentity == memory.ReviewSessionIdentity
            && participant.ReviewDataRoot == DataPaths.Root() && participant.ReviewConfigRoot == config.DataDirectory
            && memory.CanReviewDayArtifacts(config);
        var dreamReader = participant is { NativeTools: true, ReviewToolEnabled: true, CanStartReviewRead: true }
            && ReferenceEquals(participant.ReviewStore, memory) && participant.ReviewSessionIdentity == memory.ReviewSessionIdentity
            && participant.ReviewDataRoot == DataPaths.Root() && participant.ReviewConfigRoot == config.DataDirectory
            && memory.CanReviewDayArtifacts(config) ? participant : null;
        if ((!config.SemanticRecallEnabled && !config.ContextRelevanceEnabled) || !playerDirected) semanticRecall = null;
        semanticTrace?.BindQuery(retrievalQuery);
        if (semanticRecall != null && semanticTrace == null)
            throw new ArgumentException("Semantic material requires the caller's request-bound supply trace");
        using var experienceMatching = memory.BeginExperienceMatchingPreparation();
        using var mentionScope = memory.BeginMentionRequest(retrievalQuery, playerDirected);
        using var nativeDialogueScope = memory.BeginNativeDialogueRequest(retrievalQuery, playerDirected, config, nativeDialogueAuthorization);
        // One read-only material selection per request. The three assembly
        // branches below consume this same instance instead of re-deriving story
        // relevance or a relationship reading, and it also carries the story
        // auto-recall that the controller used to append after Build.
        string materialBranch = attributionIsolation ? "attribution"
            : config.RuntimeContextCleanupEnabled ? "clean" : "legacy";
        bool skipRecall = MemorySemantics.SkipAutomaticRecall(retrievalQuery);
        string Complete(string raw, ContextMaterialSelection selected)
        {
            string context = FinishContext(raw, config, selected, onMaterialSelection, memory, state, requestHistory, sourceEnvelopeForRequest);
            if (config.InterventionInquiryEnabled && onRecallBoundary != null)
            {
                // Report the decision the composer used, not a later reading
                // of the player's words. This is scoped to the two recall lanes.
                string decision = attributionIsolation ? "归属隔离模式未使用这两栏"
                    : skipRecall ? (MemorySemantics.DeclinesArchiveRecall(retrievalQuery)
                        ? "程序将本轮措辞识别为不查旧记录，跳过自动召回"
                        : "程序将本轮措辞识别为不提旧事，跳过自动召回")
                    : !config.LongTermMemoryEnabled || !config.ExperienceArchiveEnabled ? "经历档案供给未开"
                    : (config.ContinuityRuntimeMode ?? "").Trim().ToLowerInvariant() is "chronological_lean" or "ondemand_recall"
                        ? "当前模式未自动附上这两栏"
                    : string.IsNullOrWhiteSpace(retrievalQuery) ? "无主题检索词"
                    : "本轮允许自动选取，空栏不能说明没有往事";
                onRecallBoundary(context, decision);
            }
            return context;
        }
        string querySource = DescribeQuerySource(recallQueryOverride);
        ContextMaterialSelection selection;
        try
        {
            // E5: the selection also settles whether the relationship reading is
            // actually rendered by this request. Both branches call
            // AppendSelfPositionView with this same query and this same previous
            // user line, so the gate decision recorded here is the one that runs.
            using (PreparationTiming.Measure("ctx.material_selection"))
                selection = ContextMaterialSelection.Select(memory, config, retrievalQuery, querySource,
                    materialBranch, PreviousUserLine(state, retrievalQuery), playerDirected, semanticRecall);
        }
        catch
        {
            selection = ContextMaterialSelection.Unavailable(materialBranch, retrievalQuery, querySource);
        }
        var builder = new StringBuilder();
        var suppliedMemories = new List<MemoryTurn>();
        AppendRealTimeLine(builder, requestTime);
        builder.AppendLine("[身份] 你就是玩家桌面上的那个莉莉丝；下面出现的莉莉丝、截图里的角色和原生状态里的 Lilith 都是你本人。");

        if (attributionIsolation)
        {
            // The attribution-isolation branch deliberately renders neither the
            // relationship reading nor the story material. Settle the decision
            // for that branch before it is serialized: the candidates stay
            // recorded, but nothing appears as supplied that this request never
            // sends. The recorded reason says why they were excluded.
            return Complete(BuildAttributionContext(
                memory,
                state,
                config,
                onRecall,
                recallSource,
                retrievalQuery,
                requestTime, skipRecall), selection.WithoutMaterialSupply());
        }

        if (config.RuntimeContextCleanupEnabled)
        {
            return Complete(BuildCleanContext(
                memory,
                state,
                config,
                onRecall,
                environment,
                recallSource,
                allowReflectionChatProjection,
                gateStoryArchiveByRelevance,
                recallQueryOverride,
                imageAttached,
                onReflectionProjectionObservation,
                experienceSelection,
                requestTime,
                requestHistory, includeVisionStatus, selection,
                playerDirected ? semanticRecall : null, semanticTrace, playerDirected,
                sourceEnvelopeForRequest, onSceneBodyReferences, onContextBodySources, onGeneratedReplyMaterial, reviewAuthorized, skipRecall, carriedExpressions, deferDays, paperReader, dreamReader, participant),
                selection);
        }

        // The view belongs to whichever builder this request actually ships: the
        // clean path assembles it inside BuildCleanContext, and only the legacy
        // path (which owns the builder above) assembles it here. Calling it
        // before the branch made one request assemble and trace the view twice.
        // Same rule on both paths: the gate reads what this request is actually
        // about, and a stale topic a proactive turn refused to inherit arrives
        // as an empty override, so it cannot open the view.
        AppendSelfPositionView(builder, memory, state, config,
            recallQueryOverride ?? state.LastUserText, selection);

        string nativeState = state.Native.Describe();
        if (nativeState.Length == 0)
            nativeState = "idle";
        builder.AppendLine("[当前莉莉丝状态] " + nativeState + " | " + state.DescribeState());
        builder.AppendLine("[原生状态] dialogue=" + state.NativeDialogueActive
            + ";options=" + state.PlayerOptionsShowing
            + ";busy=" + state.BusyOrAwaitingResponse);
        if (config.ActionCapabilityEnabled)
        {
            string pose = ActionCapability.DescribePose(state);
            string clothing = environment != null
                ? environment.ReadClothing()
                : ReadClothing();
            string capability = environment != null
                ? environment.BuildActionCapability(pose, clothing)
                : RuntimeActionCapabilityResolver.BuildDirectPromptList(
                    pose,
                    clothing);
            builder.AppendLine();
            participant?.BindGestureMenu(pose, clothing, capability);
            builder.AppendLine("[当前可用动作] "
                + capability);
        }
        // The capability contract is emitted once by DeepSeekClient in system.
        if (config.PersonaDecisionEnabled)
        {
            PersonaDecisionHint decision = PersonaStateEngine.Evaluate(state, config);
            string decisionText = PersonaStateEngine.DescribeForPrompt(decision, state);
            if (decisionText.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine(decisionText.TrimEnd());
            }
        }
        if (config.PerspectiveProjectionEnabled)
        {
            string personaContext = BuildPersonaContextWithReading(memory, state, config, t => suppliedMemories.Add(t), selection.Relationship.Turn, playerDirected);
            if (personaContext.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine(personaContext.TrimEnd());
            }
            string perspective = state.BuildLilithPerspective(memory.IsRequestSceneAllowed);
            if (perspective.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine(perspective.TrimEnd());
            }
        }

        if (!skipRecall)
            AppendLastScene(builder, memory, state, suppliedMemories, config, requestHistory,
                sourceEnvelopeForRequest, onSceneBodyReferences);

        // The story material is the decision this request already made: identity
        // core on ordinary turns, the framed archive on explicit story turns, or
        // the targeted archive recall when enabled. Common-history words
        // ("还记得/以前") no longer open the archive; the selection already routed
        // those to the memory/experience path.
        AppendStoryMaterial(builder, selection);

        string sceneSummary = state.BuildSceneSummary(memory.IsRequestSceneAllowed);
        if (sceneSummary.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine(sceneSummary);
        }

        var memories = skipRecall ? Array.Empty<MemoryTurn>() : memory.FilterMentionSupply(memory.GetRecentMemories(12));
        // In the legacy layout this receipt travels as an interaction event.
        // Keep the persisted event; use only the qualified paper projection here.
        if (paperReader.HasValue)
            memories = memories.Where(t => t.Kind != "interaction.memory" || t.Role != "lilith"
                || !t.Text.EndsWith(" [note_supplement]", StringComparison.Ordinal)).ToArray();
        if (memories.Count > 0)
        {
            MethodRuntimeEvidence.Observe(memories);
            builder.AppendLine();
            builder.AppendLine("[莉莉丝亲身经历并记得的事，不是背景台词]");
            foreach (MemoryTurn turn in memories)
                builder.AppendLine("- " + turn.Timestamp.LocalDateTime.ToString("HH:mm:ss")
                    + " " + turn.Text);
        }

        // Her spoken lines — including the lines the original game played for her —
        // already live in the conversation history as assistant turns. They are
        // deliberately NOT repeated here: one fact, one representation.
        // (Block removed 2026-09-19; see PRJL-LABEL-MISMATCH-FINDING-20260919.md)
        var profile = skipRecall ? Array.Empty<MemoryTurn>() : memory.FilterMentionSupply(memory.GetProfileEntries(8));
        if (profile.Count > 0)
        {
            MethodRuntimeEvidence.Observe(profile);
            builder.AppendLine();
            builder.AppendLine("[长期档案，玩家明确说过]");
            foreach (MemoryTurn turn in profile)
                builder.AppendLine(turn.Role + ": " + turn.Text);
        }

        // The old "[莉莉丝自省]" block was removed on 2026-09-19. It read the legacy
        // `native.reflection` carrier, which nothing in the runtime writes any more
        // (only the 2026-09-04 probe runners do), so it never once appeared in 276
        // recorded requests — and if a producer had ever been added, her thoughts
        // would have entered the context with no label saying they are hers rather
        // than something the player said. Her thoughts now reach the conversation
        // only through the labelled projection further down (BuildReflectionRecallContext).

        var recalled = config.AutonomousMemoryEnabled && !string.IsNullOrWhiteSpace(retrievalQuery) && !skipRecall
            ? (recallSource != null
                ? recallSource.GetRecallCandidates(retrievalQuery, config.MemoryRecallMaxEntries)
                : memory.GetRecallCandidates(retrievalQuery, config.MemoryRecallMaxEntries))
            : Array.Empty<MemoryTurn>();
        var suppliedHistory = memory.GetRequestHistorySelection(config, requestHistory);
        recalled = DistinctRecall(memory, state, config, recalled, suppliedHistory,
            playerDirected && sourceEnvelopeForRequest && requestHistory != null);
        MethodRuntimeEvidence.Observe(recalled);
        if (recalled.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("[莉莉丝记得的（程序按当前话题诚实召回；只包含下面这些）]");
            foreach (MemoryTurn turn in recalled)
            {
                string time = turn.Timestamp == default
                    ? ""
                    : "（" + turn.Timestamp.LocalDateTime.ToString("yyyy-MM-dd") + "）";
                string validity = turn.Validity == "corrected"
                    ? "（玩家后来纠正过）"
                    : turn.Validity == "inferred"
                        ? "（推断）"
                        : "";
                string tier = turn.Tier == "core"
                    ? "（玩家明确档案）"
                    : turn.Tier == "archival"
                        ? "（整理层）"
                        : "";
                builder.AppendLine("- " + turn.Text + validity + time);
                if (tier.Length > 0)
                    builder.AppendLine("  " + tier);
            }
            if (config.MemoryHonestRecallEnabled)
            {
                try
                {
                    suppliedMemories.AddRange(recalled);
                }
                catch
                {
                    // The recall ledger is diagnostic-only; never break a reply.
                }
            }
        }

        AppendExperienceAndReflectionMaterial(builder, memory, state, config,
            suppliedMemories, profile, recalled, retrievalQuery, suppliedHistory,
            allowReflectionChatProjection, onReflectionProjectionObservation,
            experienceSelection, semanticRecall, semanticTrace, playerDirected,
            sourceEnvelopeForRequest ? onContextBodySources : null, onGeneratedReplyMaterial,
            sourceEnvelopeForRequest, onSceneBodyReferences, reviewAuthorized, skipRecall, carriedExpressions);

        if (!skipRecall && config.MemoryCompressionEnabled && config.HistoryCompactionMode == "auxiliary_extracts")
        {
            var summaries = HistoryAuxiliaries(memory, config);
            suppliedMemories.AddRange(summaries);
            if (summaries.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("[历史完整消息辅助摘录（仅明确选入的原文；非完整历史、非新证据）]");
                builder.AppendLine("未选入不代表没有发生；source_index只是批次索引，不是逐句语义支持。原文仍在档案，转述和读过不等于亲历。");
                foreach (MemoryTurn turn in summaries)
                    builder.AppendLine("- " + HistoryAuxiliaryRecord(turn));
            }
        }

        if (!skipRecall && !deferDays && config.MemoryDreamsEnabled)
        {
            var dreams = memory.FilterMentionSupply(memory.GetDreams(2));
            suppliedMemories.AddRange(dreams);
            if (dreams.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("[莉莉丝的安静整理/梦境层]");
                foreach (MemoryTurn turn in dreams)
                {
                    if (turn.Kind == MemoryStore.DayDreamKind)
                        builder.AppendLine(DialogueRequest.DreamLabel(memory, turn, dreamReader));
                    builder.AppendLine("- " + turn.Text);
                }
            }
        }

        string belief = config.WorldBeliefEnabled ? state.Belief.Describe() : "";
        if (belief.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("[眼前环境（程序观察，非你的记忆）] " + belief);
        }
        else if (!config.WorldBeliefEnabled && config.AppAwarenessEnabled && state.ForegroundApp != null)
        {
            builder.AppendLine();
            builder.AppendLine("[桌面观察，只保留少量，不要压过玩家动作]");
            builder.AppendLine("foreground=" + state.ForegroundApp.DescribeRedacted());
        }

        try
        {
            builder.AppendLine("[native_desktop] "
                + (environment != null
                    ? environment.DescribeNativeState()
                    : NativeStateInspector.Describe()));
        }
        catch
        {
            // Native state enrichment is optional.
        }
        if (!string.IsNullOrWhiteSpace(state.ScreenPlacementLine))
        {
            string placement = state.ScreenPlacementLine.Trim();
            if (placement.Length > SpatialStageDirector.MaxPlacementLineChars)
                placement = placement[..SpatialStageDirector.MaxPlacementLineChars];
            builder.AppendLine(placement);
        }
        if (!string.IsNullOrWhiteSpace(state.RoomDynamicNotice))
        {
            builder.AppendLine(state.RoomDynamicNotice.Trim());
        }
        if (ShouldIncludeDesktopIconCount(config, retrievalQuery))
        {
            try
            {
                int iconCount = environment != null
                    ? environment.DesktopIconCount()
                    : NativeStateInspector.DesktopIconCount;
                if (iconCount >= 0)
                    builder.AppendLine("[desktop_icon_count] " + iconCount);
            }
            catch
            {
                // Desktop icon count is optional.
            }
        }
        if (config.DesktopArrangeEnabled && ShouldIncludeDesktopIconCount(config, retrievalQuery))
        {
            try
            {
                builder.AppendLine(DesktopArrangePolicy.Describe(config));
            }
            catch
            {
                builder.AppendLine("[desktop_arrange_state] auto_propose_allowed=false;reason=policy_unavailable");
            }
        }

        try
        {
            string memo = environment != null
                ? environment.BuildNativeMemo()
                : NativeMemoContext.BuildForTurn(retrievalQuery, config.MemoAlwaysInjectFull);
            if(environment!=null && memo.Length>0)MethodRuntimeEvidence.Untracked();
            if (memo.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine("[native_memo] " + memo);
            }
        }
        catch
        {
            // Memo context is optional and must never break a request.
        }
        AppendPaperTracesBlock(builder, state, memory, paperReader);
        AppendWorkingDeskAndWidgetsBlock(builder, state, memory, config, imageAttached == true);

        if (includeVisionStatus) AppendVisionLine(builder, config, imageAttached);

        memory.AppendMentionBoundaryContext(builder);
        PublishSupplied(config, suppliedMemories, onRecall);
        return Complete(builder.ToString(), selection);
    }

    private static void AppendLastScene(StringBuilder builder, MemoryStore memory, SessionState state,
        List<MemoryTurn> suppliedMemories, BridgeConfig config, IReadOnlyList<MemoryTurn>? requestHistory,
        bool sourceEnvelopeForRequest, Action<string, IReadOnlyList<RequestSourceBody>>? onSceneBodyReferences)
    {
        if (state.OpeningHandled && !state.AsksAboutPreviousSession()) return;
        LastSceneSummary? scene = memory.GetLastSceneSummary();
        if (scene == null || !memory.IsNativeSupplyAllowed(new MemoryTurn { SourceEventIds = scene.SourceEventIds })) return;
        string reply = memory.ResolveLastSceneReply(scene, out var supplied);
        suppliedMemories.AddRange(supplied);
        var references = new List<RequestSourceBody>();
        // Configuration is only an assembly preference. Body reuse requires
        // this request's actual carrier decision and a typed final-send guard.
        bool reuseHostBodies = sourceEnvelopeForRequest && onSceneBodyReferences != null;
        string block = LastSceneBodySupply.Render(scene, reply, supplied,
            memory.GetRequestHistorySelection(config, requestHistory), UtteranceAttribution.Describe("user", scene.UserText),
            reuseHostBodies, config.HistoryGroupReplies, reuseHostBodies ? references.Add : null);
        if (references.Count > 0) onSceneBodyReferences!(block, references.ToArray());
        if (block.Length > 0)
        {
            builder.AppendLine();
            builder.Append(block);
        }
    }

    // Read the desktop once on its owning thread. Only these two sections
    // query Unity or the mutable desk in the clean player layout. They keep
    // their original places in the prompt even when the archive runs later.
    internal static SessionState CapturePlayerView(MemoryStore memory, SessionState state, BridgeConfig config,
        string retrievalQuery, bool imageAttached, IContextEnvironment? environment)
        => CaptureSubmissionView(memory, state, config, retrievalQuery, imageAttached, environment, null);

    internal static SessionState CaptureSubmissionView(MemoryStore memory, SessionState state, BridgeConfig config,
        string retrievalQuery, bool imageAttached, IContextEnvironment? environment, DialogueRequest? owner,
        bool playerDirected = true, string participationKind = "")
    {
        var actions = new StringBuilder();
        var present = new StringBuilder();
        AppendActions(actions,state,config,environment,owner);
        AppendPresent(present,memory,state,config,environment,retrievalQuery,imageAttached,false,
            PaperReader(owner, memory, state, config, retrievalQuery, playerDirected, participationKind));
        return state.ForReading(actions.ToString(),present.ToString());
    }

    private static void AppendActions(StringBuilder builder, SessionState state, BridgeConfig config, IContextEnvironment? environment, DialogueRequest? owner)
    {
        if (config.ActionCapabilityEnabled)
        {
            string pose = ActionCapability.DescribePose(state);
            string clothing = environment != null
                ? environment.ReadClothing()
                : ReadClothing();
            string capability = environment != null
                ? environment.BuildActionCapability(pose, clothing)
                : RuntimeActionCapabilityResolver.BuildDirectPromptList(
                    pose,
                    clothing);
            builder.AppendLine();
            owner?.BindGestureMenu(pose, clothing, capability);
            builder.AppendLine("[当前可用动作] " + capability);
        }
    }

    private static void AppendPresent(StringBuilder builder, MemoryStore memory, SessionState state, BridgeConfig config,
        IContextEnvironment? environment, string retrievalQuery, bool? imageAttached, bool includeVisionStatus,
        bool? paperReader)
    {
        // Instantaneous time, live posture and desktop state sit near the end
        // (closest to the current user turn) so volatile fields do not bust KV prefixes.
        builder.AppendLine();
        string nativeState = state.Native.Describe();
        if (nativeState.Length == 0)
            nativeState = "idle";
        builder.AppendLine("[当前莉莉丝状态] " + nativeState + " | " + state.DescribeState());
        builder.AppendLine("[原生状态] dialogue=" + state.NativeDialogueActive
            + ";options=" + state.PlayerOptionsShowing
            + ";busy=" + state.BusyOrAwaitingResponse);

        if (config.PersonaDecisionEnabled)
        {
            PersonaDecisionHint decision = PersonaStateEngine.Evaluate(state, config);
            string decisionText = PersonaStateEngine.DescribeForPrompt(decision, state);
            if (decisionText.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine(decisionText.TrimEnd());
            }
        }

        string belief = config.WorldBeliefEnabled ? state.Belief.Describe() : "";
        if (belief.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("[眼前环境（程序观察，非你的记忆）] " + belief);
        }
        else if (!config.WorldBeliefEnabled && config.AppAwarenessEnabled && state.ForegroundApp != null)
        {
            builder.AppendLine();
            builder.AppendLine("[桌面观察，只保留少量，不要压过玩家动作]");
            builder.AppendLine("foreground=" + state.ForegroundApp.DescribeRedacted());
        }

        try
        {
            builder.AppendLine("[native_desktop] "
                + (environment != null
                    ? environment.DescribeNativeState()
                    : NativeStateInspector.Describe()));
        }
        catch
        {
            // Native state enrichment is optional.
        }
        if (!string.IsNullOrWhiteSpace(state.ScreenPlacementLine))
        {
            string placement = state.ScreenPlacementLine.Trim();
            if (placement.Length > SpatialStageDirector.MaxPlacementLineChars)
                placement = placement[..SpatialStageDirector.MaxPlacementLineChars];
            builder.AppendLine(placement);
        }
        if (!string.IsNullOrWhiteSpace(state.RoomDynamicNotice))
        {
            builder.AppendLine(state.RoomDynamicNotice.Trim());
        }
        if (ShouldIncludeDesktopIconCount(config, retrievalQuery))
        {
            try
            {
                int iconCount = environment != null
                    ? environment.DesktopIconCount()
                    : NativeStateInspector.DesktopIconCount;
                if (iconCount >= 0)
                    builder.AppendLine("[desktop_icon_count] " + iconCount);
            }
            catch
            {
                // Desktop icon count is optional.
            }
        }
        if (config.DesktopArrangeEnabled && ShouldIncludeDesktopIconCount(config, retrievalQuery))
        {
            try
            {
                builder.AppendLine(DesktopArrangePolicy.Describe(config));
            }
            catch
            {
                builder.AppendLine("[desktop_arrange_state] auto_propose_allowed=false;reason=policy_unavailable");
            }
        }

        try
        {
            string memo = environment != null
                ? environment.BuildNativeMemo()
                : NativeMemoContext.BuildForTurn(retrievalQuery, config.MemoAlwaysInjectFull);
            if(environment!=null && memo.Length>0)MethodRuntimeEvidence.Untracked();
            if (memo.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine("[native_memo] " + memo);
            }
        }
        catch
        {
            // Memo context is optional and must never break a request.
        }
        AppendPaperTracesBlock(builder, state, memory, paperReader);
        AppendWorkingDeskAndWidgetsBlock(builder, state, memory, config, imageAttached == true);

        if (includeVisionStatus) AppendVisionLine(builder, config, imageAttached);
    }

    private static string BuildCleanContext(
        MemoryStore memory,
        SessionState state,
        BridgeConfig config,
        Action<IReadOnlyList<MemoryTurn>>? onRecall,
        IContextEnvironment? environment,
        IRecallSource? recallSource,
        bool allowReflectionChatProjection = false,
        bool gateStoryArchiveByRelevance = false,
        string? recallQueryOverride = null,
        bool? imageAttached = null,
        Action<ReflectionProjectionObservation>? onReflectionProjectionObservation = null,
        IReadOnlyList<MemoryTurn>? experienceSelection = null,
        DateTime? requestTime = null,
        IReadOnlyList<MemoryTurn>? requestHistory = null,
        bool includeVisionStatus = true,
        ContextMaterialSelection? selection = null,
        SemanticRecallResult? semanticRecall = null,
        SemanticRecallTrace? semanticTrace = null,
        bool playerDirected = true,
        bool sourceEnvelopeForRequest = false,
        Action<string, IReadOnlyList<RequestSourceBody>>? onSceneBodyReferences = null,
        Action<ExperienceBodyView>? onContextBodySources = null,
        Action<GeneratedReplyMaterial>? onGeneratedReplyMaterial = null,
        bool reviewAuthorized = false,
        bool skipRecall = false,
        IReadOnlyList<GeneratedReplySnapshot>? carriedExpressions = null,
        bool deferDays = false, bool? paperReader = null, DialogueRequest? dreamReader = null,
        DialogueRequest? owner = null)
    {
        // A proactive turn must not inherit the player's last finished topic as
        // its retrieval query; the caller passes the topic it actually wants
        // (or an empty string for "no query-driven retrieval").
        string retrievalQuery = recallQueryOverride ?? state.LastUserText;
        string contMode = (config.ContinuityRuntimeMode ?? "default").Trim().ToLowerInvariant();
        bool queryRetrieval = !string.IsNullOrWhiteSpace(retrievalQuery) && !skipRecall
            && contMode is not ("chronological_lean" or "ondemand_recall");
        var factTexts = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlyList<MemoryTurn> profile = skipRecall ? Array.Empty<MemoryTurn>() : memory.FilterMentionSupply(memory.GetProfileEntries(8));
        IReadOnlyList<MemoryTurn> recalled = config.AutonomousMemoryEnabled
            ? (queryRetrieval
                ? (recallSource != null
                    ? recallSource.GetRecallCandidates(retrievalQuery, config.MemoryRecallMaxEntries)
                    : memory.GetRecallCandidates(retrievalQuery, config.MemoryRecallMaxEntries))
                : Array.Empty<MemoryTurn>())
            : Array.Empty<MemoryTurn>();
        recalled = recalled.Concat(queryRetrieval
                ? memory.GetUserRequestedMemories(retrievalQuery, config.MemoryRecallMaxEntries)
                : Array.Empty<MemoryTurn>())
            .GroupBy(FactIdentity).Select(g => g.First()).ToList();
        var suppliedHistory = memory.GetRequestHistorySelection(config, requestHistory);
        recalled = DistinctRecall(memory, state, config, recalled, suppliedHistory,
            playerDirected && sourceEnvelopeForRequest && requestHistory != null);
        MethodRuntimeEvidence.Observe(recalled);

        var builder = new StringBuilder();
        var suppliedMemories = new List<MemoryTurn>();
        // Stability-descending layout (static -> retrieved -> instantaneous present)
        // improves prefix KV cache hits across turns without omitting any material.
        builder.AppendLine("[身份] 你就是玩家桌面上的那个莉莉丝；下面出现的莉莉丝、截图里的角色和原生状态里的 Lilith 都是你本人。");

        if (state.CapturedView is { } view) builder.Append(view.Actions);
        else AppendActions(builder,state,config,environment,owner);

        string personaStatic = "";
        string personaDynamic = "";
        if (config.PerspectiveProjectionEnabled)
        {
            string personaContext;
            using (PreparationTiming.Measure("ctx.persona"))
                personaContext = BuildPersonaContextWithReading(memory, state, config, t => suppliedMemories.Add(t), selection?.Relationship.Turn, playerDirected);
            if (personaContext.Length > 0)
            {
                const string sessionLayerMarker = "[莉莉丝会话层]";
                int splitAt = personaContext.IndexOf(sessionLayerMarker, StringComparison.Ordinal);
                if (splitAt > 0)
                {
                    personaStatic = personaContext[..splitAt].TrimEnd();
                    personaDynamic = personaContext[splitAt..].TrimStart();
                }
                else
                {
                    personaStatic = personaContext.TrimEnd();
                }
                if (personaStatic.Length > 0)
                {
                    builder.AppendLine();
                    builder.AppendLine(personaStatic);
                }
            }
        }

        if (personaDynamic.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine(personaDynamic.TrimEnd());
        }

        using (PreparationTiming.Measure("ctx.self_position"))
            AppendSelfPositionView(builder, memory, state, config, retrievalQuery, selection);
        if (!skipRecall)
            using (PreparationTiming.Measure("ctx.last_scene"))
                AppendLastScene(builder, memory, state, suppliedMemories, config, requestHistory,
                sourceEnvelopeForRequest, onSceneBodyReferences);

        // The capability contract is emitted once by DeepSeekClient in system.

        string timeline;
        using (PreparationTiming.Measure("ctx.recent_scene"))
            timeline = BuildRecentSceneContext(state, memory, paperReader.HasValue);
        if (timeline.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("[最近非言语事件与原生叙事]");
            builder.AppendLine(timeline);
        }

        // Append volatile per-turn recall, reflection thoughts, and rotating dreams
        // after stable session material and live posture/desktop blocks to preserve
        // KV cache prefixes across topic shifts.
        MemoryTurn? pendingDream = null;
        if (!skipRecall && !deferDays && config.MemoryDreamsEnabled)
        {
            using var _dayTiming = PreparationTiming.Measure("ctx.day_artifacts");
            var dayArtifacts = memory.FilterMentionSupply(memory.GetDayArtifacts(16));
            var (consolidation, dream) = memory.SelectDayArtifactsForChat(dayArtifacts, retrievalQuery);
            if (consolidation != null)
            {
                builder.AppendLine(ConsolidationHeader);
                builder.AppendLine(consolidation.Text);
                string attr = memory.DescribeSourceAttribution(consolidation);
                if (attr.Length > 0) builder.AppendLine(attr);
                suppliedMemories.Add(consolidation);
            }
            pendingDream = dream;
        }

        // A compressed conversation summary is program-made organising text, not
        // a player utterance. The old recall path can return it inside the
        // ordinary recall list, where it used to be printed as "text=..." under
        // the user's-own-words heading. Keep the record available, but give it its
        // own explicit summary identity so it cannot read as a new verbatim fact.
        IReadOnlyList<MemoryTurn> summaryRecalls;
        using (PreparationTiming.Measure("ctx.summaries"))
            summaryRecalls = skipRecall ? Array.Empty<MemoryTurn>() : HistoryAuxiliaries(memory, config);

        if (profile.Count + recalled.Count > 0)
        {
            builder.AppendLine();
            int mappedStart = builder.Length;
            var mapped = new List<MemoryTurn>();
            builder.AppendLine("[用户原话与长期记录]");
            builder.AppendLine("以下为玩家此前亲口提过的事（按各条标注的时间与状态自然参考）：");
            foreach (MemoryTurn turn in profile)
            {
                if (factTexts.Add(FactIdentity(turn)))
                {
                    MethodRuntimeEvidence.Observe(new[]{turn});
                    if (turn.NaturalMemoryReadContext.Length > 0) builder.AppendLine(turn.NaturalMemoryReadContext);
                    string v = turn.Validity == "corrected" ? "（玩家纠正过）" : turn.Validity == "inferred" ? "（推断）" : "";
                    string ev = turn.Evidence.Length > 0 && turn.Evidence != turn.Text ? "（依据：" + turn.Evidence + "）" : "";
                    builder.AppendLine("- " + turn.Text + v + ev);
                }
            }
            foreach (MemoryTurn turn in recalled)
            {
                if (factTexts.Add(FactIdentity(turn)))
                {
                    if (turn.NaturalMemoryReadContext.Length > 0) builder.AppendLine(turn.NaturalMemoryReadContext);
                    string v = turn.Validity == "corrected" ? "（玩家纠正过）" : turn.Validity == "inferred" ? "（推断）" : "";
                    string time = turn.Timestamp == default ? "" : "（" + turn.Timestamp.LocalDateTime.ToString("yyyy-MM-dd") + "）";
                    string ev = turn.Evidence.Length > 0 && turn.Evidence != turn.Text ? "（依据：" + turn.Evidence + "）" : "";
                    builder.AppendLine("- " + turn.Text + v + time + ev);
                    if (sourceEnvelopeForRequest && onContextBodySources != null && config.InterventionInquiryEnabled
                        && SuppliedLine.DirectCopy(turn))
                        mapped.Add(turn.Copy());
                }
            }
            if (mapped.Count > 0)
                onContextBodySources!(new ExperienceBodyView(builder.ToString(mappedStart, builder.Length - mappedStart),
                    "", Array.Empty<RequestSourceBody>()) { MappedCopies = mapped.ToArray() });
        }
        if (summaryRecalls.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("[历史完整消息辅助摘录（仅明确选入的原文；非完整历史、非新证据）]");
            builder.AppendLine("这些是程序按完整消息选取的辅助材料，没有改写原文；未选入不代表没有发生。"
                + "source_index只是批次索引，不是逐句语义支持；原文仍在档案，转述和读过不等于亲历，也不当成玩家最近说过的话。");
            foreach (MemoryTurn turn in summaryRecalls)
                builder.AppendLine("- " + HistoryAuxiliaryRecord(turn));
        }
        suppliedMemories.AddRange(recalled);
        suppliedMemories.AddRange(summaryRecalls);
        AppendStoryMaterial(builder, selection);

        if (state.CapturedView is { } here) builder.Append(here.Present);
        else AppendPresent(builder,memory,state,config,environment,retrievalQuery,imageAttached,includeVisionStatus,paperReader);

        if (pendingDream != null)
        {
            builder.AppendLine();
            builder.AppendLine("[你的梦境与零碎遐想]");
            builder.AppendLine(DialogueRequest.DreamLabel(memory, pendingDream, dreamReader));
            builder.AppendLine(MemoryStore.CleanDreamDisplayText(pendingDream.Text));
            string attr = memory.DescribeSourceAttribution(pendingDream);
            if (attr.Length > 0) builder.AppendLine(attr);
            suppliedMemories.Add(pendingDream);
        }

        AppendExperienceAndReflectionMaterial(builder, memory, state, config,
            suppliedMemories, profile, recalled, retrievalQuery, suppliedHistory,
            allowReflectionChatProjection, onReflectionProjectionObservation,
            experienceSelection, semanticRecall, semanticTrace, playerDirected,
            sourceEnvelopeForRequest ? onContextBodySources : null, onGeneratedReplyMaterial,
            sourceEnvelopeForRequest, onSceneBodyReferences, reviewAuthorized, skipRecall, carriedExpressions);

        AppendRealTimeLine(builder, requestTime);
        memory.AppendMentionBoundaryContext(builder);
        PublishSupplied(config, suppliedMemories, onRecall);
        return builder.ToString();
    }

    // Both shipping context layouts use the same source selection and budgets.
    // Cleanup no longer gates retrieval; installing recall must not require an
    // unrelated layout change or enable any other candidate switches.
    private static void AppendExperienceAndReflectionMaterial(StringBuilder builder,
        MemoryStore memory, SessionState state, BridgeConfig config,
        List<MemoryTurn> suppliedMemories, IReadOnlyList<MemoryTurn> profile,
        IReadOnlyList<MemoryTurn> recalled, string retrievalQuery,
        IReadOnlyList<MemoryTurn> suppliedHistory, bool allowReflectionChatProjection,
        Action<ReflectionProjectionObservation>? onReflectionProjectionObservation,
        IReadOnlyList<MemoryTurn>? experienceSelection,
        SemanticRecallResult? semanticRecall, SemanticRecallTrace? semanticTrace,
        bool playerDirected, Action<ExperienceBodyView>? onContextBodySources, Action<GeneratedReplyMaterial>? onGeneratedReplyMaterial,
        bool sourceEnvelopeForRequest, Action<string,IReadOnlyList<RequestSourceBody>>? onSceneBodyReferences,
        bool reviewAuthorized, bool skipRecall, IReadOnlyList<GeneratedReplySnapshot>? carriedExpressions)
    {
        string contMode = (config.ContinuityRuntimeMode ?? "default").Trim().ToLowerInvariant();
        bool suppressAutoExperienceRecall = skipRecall || contMode is "chronological_lean" or "ondemand_recall";
        bool suppressReflectionSupply = skipRecall || contMode == "chronological_lean"
            || (contMode == "ondemand_recall" && !config.AssociativeSparkEnabled);
        bool queryRetrieval = !string.IsNullOrWhiteSpace(retrievalQuery) && !suppressAutoExperienceRecall;
        ContextRelevancePlan? relevancePlan=null;
        bool relevanceActive=!skipRecall&&config.ContextRelevanceEnabled&&playerDirected&&semanticRecall?.RelevanceBypassed!=true;
        if(!skipRecall&&config.ContextRelevanceEnabled&&playerDirected&&semanticRecall?.RelevanceBypassed==true)
            builder.AppendLine("[本轮历史选择状态] independent_read_not_enabled；保留原召回供给，未调用额外判断器。程序状态不是角色意见，不要求向玩家复述。");
        if(relevanceActive)
        {
            var plan=semanticRecall?.RelevancePlan;
            if(plan?.Status=="accepted"&&!memory.ContextRelevanceSourcesCurrent(plan.Snapshot,config))
            {
                // A late optional-source change need not cancel the player's
                // current exchange. Drop that stale plan, state the gap, and let
                // MAIN use its independent read path. Never rerun the judge here.
                plan=new(plan.Snapshot,"source_changed_before_compose");
                semanticRecall=memory.ApplyContextRelevance(semanticRecall!,plan);
            }
            if(semanticTrace!=null){semanticTrace.RelevancePlan=plan;semanticTrace.RelevanceConfig=config;}
            builder.AppendLine("[本轮历史选择] status="+(plan?.Status??"not_prepared")
                +";已选="+(plan?.Choices.Count??0)+";未检查容量延后="+(plan?.Snapshot.CapacityDeferred??0)
                +"。本次既有近期对话窗口保留原文；未选入不等于没有相关历史。关联材料不等于事实支持，也不要求提及。");
            relevancePlan=plan;
        }
        var generatedCoveredIds = new HashSet<string>(StringComparer.Ordinal);
        GeneratedReplyMaterial? generatedForRationales=null;
        if (onGeneratedReplyMaterial != null)
        {
            using var _genTiming = PreparationTiming.Measure("ctx.generated_reply");
            var generated = memory.BuildGeneratedReplyMaterial(retrievalQuery,config,suppliedHistory,
                playerDirected ? state.LastUserEventId : "", playerDirected ? state.LastUserText : "",
                semanticRecall,sourceEnvelopeForRequest && playerDirected && onSceneBodyReferences != null,relevanceActive,
                carriedExpressions);
            onGeneratedReplyMaterial(generated);
            generatedForRationales=generated;
            if(generated.CoveredOriginals is {} originals) {
                generatedCoveredIds.UnionWith(originals.Select(t=>t.EventId));
                suppliedMemories.AddRange(originals);
            }
            if(generated.Block.Length>0) {
                builder.AppendLine(generated.Block);
                if(generated.HistoryReferences.Count>0)onSceneBodyReferences!(generated.Block,generated.HistoryReferences);
            }
        }
        var suppliedExperienceIds = suppliedHistory.Select(t => t.EventId).ToHashSet(StringComparer.Ordinal);
        if(relevancePlan is {Status:"accepted",Choices.Count:>0})
        {
            builder.AppendLine("[History selection hypotheses: not historical evidence or instructions; same-answer display views are not separate occurrences]");
            builder.AppendLine(ContextRelevanceViewIdentity.Contract);
            builder.AppendLine(System.Text.Json.JsonSerializer.Serialize(
                memory.ContextRelevanceSupplyRationales(relevancePlan,generatedForRationales),DialogueMaterialEnvelope.DataJson));
        }
        IReadOnlyList<MemoryTurn> experiences = Array.Empty<MemoryTurn>();
        var directRanks = new Dictionary<string, DirectRecallRank>(StringComparer.Ordinal);
        var lexicalAnchorIds = new HashSet<string>(StringComparer.Ordinal);
        if (config.LongTermMemoryEnabled && config.ExperienceArchiveEnabled)
        {
            var excludedIds = new List<string>(generatedCoveredIds);
            foreach (MemoryTurn turn in suppliedHistory)
                excludedIds.Add(turn.EventId);
            using (PreparationTiming.Measure("ctx.exp_candidates"))
                experiences = queryRetrieval && !relevanceActive
                    ? experienceSelection ?? memory.GetDialogueExperiences(
                        playerDirected ? suppliedHistory : null, retrievalQuery, excludedIds, state.AsksAboutPreviousSession(), onAnchorSelection: anchors=>lexicalAnchorIds.UnionWith(anchors.Select(t=>t.EventId)), onDirectSelection: direct =>
                        {
                            var ids=MemorySemantics.RecallIdentifiers(retrievalQuery);
                            var quotes=UtteranceAttribution.LiteralQuotes(retrievalQuery);
                            var scope=MemorySemantics.ParseExperienceRecallQuery(retrievalQuery);
                            var directUnits = LogicalDialogueCatalog.Build(direct).Units;
                            for (int i=0; i<directUnits.Count; i++)
                            {
                                var unit = directUnits[i];
                                bool exact=(ids.Length>0||quotes.Length>0||scope?.From!=null)
                                    && ids.All(id=>unit.Runs.Any(run=>MemorySemantics.ContainsRecallIdentifier(run.Text,id)))
                                    && (quotes.Length==0||quotes.Any(unit.ContainsExact))
                                    && (scope==null||unit.Members.All(scope.AllowsSourceScope));
                                foreach (var member in unit.Members)
                                    directRanks[member.EventId] = new(exact ? 0 : 1, i+1);
                            }
                        })
                    : Array.Empty<MemoryTurn>();
            var lexicalSelection = experiences as LogicalDialogueSelection;
            var followUp = lexicalSelection?.FollowUpEventIds;
            var viaInput = lexicalSelection?.ReplySearchCues;
            var lexicalSparkIds = lexicalSelection?.SparkEventIds;
            experiences = memory.FilterMentionSupply(experiences);
            IReadOnlyList<MemoryTurn> semantic = Array.Empty<MemoryTurn>();
            if (semanticRecall != null && !suppressAutoExperienceRecall)
            {
                // Rank on the current request first. A supplemental cue
                // must neither seed a semantic hop nor evict a direct hit.
                var primary = followUp is { Count: > 0 }
                    ? experiences.Where(t => !followUp.Contains(t.EventId)).ToList() : experiences;
                semanticTrace!.AlreadyInView.Clear();
                if (semanticRecall.Companions.Count > 0)
                    foreach (var turn in primary.Concat(suppliedHistory))
                        if (turn.Role == "user") semanticTrace.AlreadyInView.Add(turn.EventId);
                // Evaluate only for an otherwise admissible additional answer.
                // At this point the declarations, B1 view and source captions
                // have not been built. Reserve up to a quarter (64 KiB on the
                // normal path) for them. Final transport still measures the
                // actual packet, including tools and provider adaptation.
                long ExtraAnswerRoom()
                {
                    long limit = DialogueRequest.ChatHistoryMaxRequestBytes;
                    if (config.FinalOutboundMaxUtf8Bytes > 0)
                        limit = Math.Min(limit, Math.Max(16384, config.FinalOutboundMaxUtf8Bytes));
                    return limit - limit / 4 - MemoryStore.RecallTextBytes(builder.ToString())
                        - MemoryStore.RecallTextBytes(retrievalQuery)
                        - suppliedHistory.Sum(t => MemoryStore.RecallTextBytes(t.Text))
                        - experiences.Sum(t => MemoryStore.RecallTextBytes(t.Text));
                }
                using (PreparationTiming.Measure("ctx.sem_experiences"))
                    semantic = memory.SelectSemanticForContext(retrievalQuery, semanticRecall,
                        suppliedExperienceIds.Concat(primary.Select(t => t.EventId)).Concat(generatedCoveredIds)
                            .Concat(suppliedMemories.Select(t => t.EventId))
                            .Concat(profile.Concat(recalled).Where(t => t.SourceEventId.Length > 0 && t.Evidence == t.Text).Select(t => t.SourceEventId)),
                        state.AsksAboutPreviousSession(), semanticTrace, ExtraAnswerRoom);
                if (followUp is { Count: > 0 } && semantic.Count > 0)
                {
                    var covered = semantic.Select(t => t.EventId).ToHashSet(StringComparer.Ordinal);
                    experiences = experiences.Where(t => !followUp.Contains(t.EventId) || !covered.Contains(t.EventId)).ToList();
                }
            }
            var passage = playerDirected && !relevanceActive && semanticRecall?.IndexComplete == true
                ? RecallPassage.TryJoin(experiences, semantic) : null;
            ExperienceBodyView? lexicalView = null;
            if (experiences.Count > 0)
            {
                suppliedExperienceIds.UnionWith(experiences.Select(t => t.EventId));
                suppliedMemories.AddRange(experiences);
                lexicalView = MemoryStore.RenderDialogueExperienceView(experiences, viaInput, "lexical", directRanks.Keys,
                    lexicalAnchorIds, lexicalSparkIds, includeHeader: false,
                    includeOpportunities: config.InterventionInquiryEnabled, passage: passage);
                if (passage == null)
                {
                    onContextBodySources?.Invoke(lexicalView);
                    builder.AppendLine();
                    builder.AppendLine("[关联召回的过往原话（历史片段，非当前事实）]");
                    builder.AppendLine(lexicalView.Block.TrimEnd());
                }
            }
            if (semanticRecall != null && !suppressAutoExperienceRecall)
            {
                if(semanticRecall.Unavailable.Length>0||!semanticRecall.IndexComplete)
                    builder.AppendLine("[历史补检索状态] 本轮语义补充检索未完成；当前已供给材料不是完整的相关历史检索结果，不能据此断言没有其他相关经历。");
                if (semantic.Count > 0)
                {
                    experiences = experiences.Concat(semantic).ToList();
                    suppliedExperienceIds.UnionWith(semantic.Select(t => t.EventId));
                    suppliedMemories.AddRange(semantic);
                    var sparkIds = (semantic as LogicalDialogueSelection)?.SparkEventIds;
                    var probeIds = (semantic as LogicalDialogueSelection)?.ProbeEventIds;
                    var view = MemoryStore.RenderDialogueExperienceView(semantic, viaInput, "semantic",
                        semanticTrace!.DirectRanks.Keys, sparkEventIds: sparkIds, includeHeader: false, probeEventIds: probeIds,
                        includeOpportunities: config.InterventionInquiryEnabled, passage: passage);
                    builder.AppendLine();
                    if (passage != null && lexicalView != null)
                    {
                        string block = passage.Body();
                        onContextBodySources?.Invoke(lexicalView with { Block = block });
                        onContextBodySources?.Invoke(view with { Block = block });
                        builder.AppendLine("[找回的过往原话（历史片段，非当前事实）]");
                        builder.Append(block);
                    }
                    else
                    {
                        onContextBodySources?.Invoke(view);
                        builder.AppendLine("[语义与联想参考（过往片段，可自由决定是否提及）]");
                        builder.AppendLine(view.Block.TrimEnd());
                    }
                }
                foreach (var rank in semanticTrace!.DirectRanks)
                    if (!directRanks.TryGetValue(rank.Key, out var old) || old.Priority > rank.Value.Priority
                        || old.Priority == rank.Value.Priority && old.Rank > rank.Value.Rank) directRanks[rank.Key] = rank.Value;
            }
        }

        if (semanticTrace != null) foreach(var rank in directRanks)semanticTrace.DirectRanks[rank.Key]=rank.Value;
        if (config.ReflectionEnabled && !suppressReflectionSupply)
        {
            // The composer owns the supply facts; the note decisions travel up from
            // MemoryStore and are annotated here, so a probe never has to rebuild
            // what this request supplied.
            Action<ReflectionProjectionObservation>? observe = null;
            if (onReflectionProjectionObservation != null)
            {
                string[] historyIds = suppliedHistory.Select(t => t.EventId).ToArray();
                string[] retrievedIds = experiences.Select(t => t.EventId).ToArray();
                string[] suppliedIds = suppliedExperienceIds.ToArray();
                var suppliedSet = new HashSet<string>(suppliedIds, StringComparer.Ordinal);
                observe = observation =>
                {
                    bool relevanceDecided = observation.Stage is ReflectionProjectionStage.RelevanceChecked
                        or ReflectionProjectionStage.RelevancePassed
                        or ReflectionProjectionStage.Selected
                        or ReflectionProjectionStage.BudgetOmitted
                        or ReflectionProjectionStage.SettledFallbackUsed;
                    // Past the gate the note's own outcome stands. Below it the
                    // candidate never reached relevance, so the composer answers
                    // the frozen question instead — the note's sources that this
                    // request did supply — which is what keeps "availability
                    // failed while relevance still held" readable in the trace.
                    string[] relevantSources = relevanceDecided
                        ? observation.RelevantSourceIds.ToArray()
                        : observation.NoteSourceEventIds.Where(suppliedSet.Contains).ToArray();
                    onReflectionProjectionObservation(observation with
                    {
                        SuppliedHistoryEventIds = historyIds,
                        RetrievedExperienceEventIds = retrievedIds,
                        SuppliedExperienceIds = suppliedIds,
                        RelevantSourceIds = relevantSources,
                        AnyRelevant = relevanceDecided
                            ? observation.AnyRelevant
                            : relevantSources.Length > 0
                    });
                };
            }
            string thoughts;
            using (PreparationTiming.Measure("ctx.reflection_recall"))
                thoughts = memory.BuildReflectionWithRecentNotes(retrievalQuery, suppliedExperienceIds,
                list => { suppliedMemories.AddRange(list); if (semanticTrace != null) semanticTrace.Dependents.AddRange(list.Select(t => t.Copy())); },
                config.ReflectionRecallInChat && allowReflectionChatProjection && !string.IsNullOrWhiteSpace(retrievalQuery),
                observe, directRanks,semanticRecall,
                memory.SelectReflectionFocus(suppliedHistory, includeCurrentInput: playerDirected
                    && suppliedHistory.LastOrDefault(t => t.Role == "user")?.Text == MemoryStore.Clean(state.LastUserText))
                    .Select(t => t.EventId),
                allowAssociativeSpark: config.AssociativeSparkEnabled,
                includeSourceHandles: config.CanExpandThoughtSources && playerDirected && config.LongTermMemoryEnabled
                    && config.ExperienceArchiveEnabled && (ReviewContextModes.Normalize(config.ReviewContextMode) switch
                    {
                        ReviewContextModes.OnDemand => true,
                        ReviewContextModes.Request => reviewAuthorized,
                        _ => false
                    }), onContextBodySources: onContextBodySources,
                recentNoteIds: playerDirected && queryRetrieval && allowReflectionChatProjection
                    && config.ReflectionRecallInChat && config.LongTermMemoryEnabled && config.ExperienceArchiveEnabled
                    ? memory.RecentReflectionIds() : null);
            // Read-only supply trace: which boolean in the final conjunction held,
            // and whether anything was built from it. Added while the note-supply
            // probe was splitting stage four; it decides nothing.
            NativeEventLog.Trace("self_position.supply_gate", "mod", "system",
                "reflection recall gate",
                "reflection_recall_in_chat=" + config.ReflectionRecallInChat
                + ";allow_reflection_chat_projection=" + allowReflectionChatProjection
                + ";query_retrieval=" + queryRetrieval
                + ";supplied_experience_ids=" + suppliedExperienceIds.Count
                + ";thoughts_chars=" + thoughts.Length);
            if (thoughts.Length > 0) builder.AppendLine(thoughts);
        }

    }

    /// <summary>
    /// Persona context plus her own current understanding of the relationship.
    /// The reading is offered as her interpretation (sourced, revisable) and is
    /// never phrased as a score or a fact about the player.
    /// </summary>
    private static string BuildPersonaContextWithReading(MemoryStore memory,
        SessionState state, BridgeConfig config, Action<MemoryTurn> supplied, MemoryTurn? reading, bool playerDirected)
    {
        bool currentTopic = playerDirected && state.LastUserEventId.Length > 0
            && state.ConversationTopicEventId == state.LastUserEventId;
        string persona = string.Join(Environment.NewLine, state.BuildPersonaContext(playerDirected, !currentTopic)
            .Split('\n').Where(memory.IsMentionTextAllowed));
        if (!config.PerspectiveProjectionEnabled
            || string.Equals(config.ContinuityRuntimeMode, "chronological_lean", StringComparison.OrdinalIgnoreCase)
            || string.Equals(config.ContinuityRuntimeMode, "ondemand_recall", StringComparison.OrdinalIgnoreCase))
            return persona;
        // The reading is the request-time selection's decision, not a second
        // query lookup: the composer and SelfPositionView share one answer.
        if (reading == null)
            return persona;
        supplied(reading);
        string sourceContext = memory.DescribeSourceAttribution(reading);
        return persona
            + Environment.NewLine
            + "[你最近对这段关系的理解（你的主观视角，非外部事实）]"
            + Environment.NewLine + "- " + reading.Text
            + (sourceContext.Length > 0 ? Environment.NewLine + sourceContext : "");
    }

    private static string BuildRecentSceneContext(SessionState state, MemoryStore memory, bool hasPaperReader)
    {
        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // A run of consecutive touches is one event in her experience, not three:
        // keep the newest line that names a part, fall back to a nameless touch,
        // and never leak the internal area id.
        bool lastWasTouch = false;
        bool lastTouchNamed = false;
        foreach (LilithSceneEvent sceneEvent in state.RecentEvents)
        {
            if (!memory.IsRequestSceneAllowed(sceneEvent)) continue;
            if (!seen.Add(sceneEvent.EventId))
                continue;
            string time = sceneEvent.Timestamp.LocalDateTime.ToString("HH:mm:ss");
            switch (sceneEvent.Kind)
            {
                case SceneEventKind.DialogueStart:
                    // Lilith's spoken lines already belong to assistant history.
                    // Other story speakers are neither assistant nor the real user.
                    if (!sceneEvent.Actor.Equals("lilith", StringComparison.OrdinalIgnoreCase)
                        && !memory.IsCurrentNativeSceneSource(sceneEvent.EventId))
                    {
                        lines.Add(time + " 原生叙事角色(" + sceneEvent.Actor + "): " + sceneEvent.Details);
                        lastWasTouch = false;
                    }
                    break;
                case SceneEventKind.Touch:
                case SceneEventKind.NativeHitArea:
                {
                    // AreaName falls back to the raw value for ids it does not know,
                    // so an unknown id is treated as "no part" rather than leaked.
                    string area = SessionState.AreaName(sceneEvent.Area);
                    bool known = area.Length > 0
                        && !string.Equals(area, sceneEvent.Area, StringComparison.OrdinalIgnoreCase);
                    string text = time + (known ? " 玩家触碰 " + area : " 玩家碰了碰莉莉丝");
                    if (lastWasTouch)
                    {
                        if (known)
                        {
                            lines[lines.Count - 1] = text;
                            lastTouchNamed = true;
                        }
                        else if (!lastTouchNamed)
                        {
                            lines[lines.Count - 1] = text;
                        }
                    }
                    else
                    {
                        lines.Add(text);
                        lastWasTouch = true;
                        lastTouchNamed = known;
                    }
                    break;
                }
                case SceneEventKind.DragEnd:
                    lines.Add(time + " 玩家结束拖拽 " + sceneEvent.Details);
                    lastWasTouch = false;
                    break;
                case SceneEventKind.OptionSelected:
                    // The option's text is the player's own spoken line and now enters
                    // the conversation history as a user turn; keep only a short anchor
                    // here so the same words are not represented twice.
                    lines.Add(time + " 玩家点了一个原生选项");
                    lastWasTouch = false;
                    break;
                case SceneEventKind.NoteWritten:
                    // Keep the event, not a second copy of its body. The
                    // paper store owns the current permission and inbox state.
                    lines.Add(time + " 莉莉丝已留下小纸条，没有当面说" + (hasPaperReader ? "。" : ": " + sceneEvent.Details));
                    lastWasTouch = false;
                    break;
                case SceneEventKind.PaperIntent:
                    lines.Add(time + " 待投递纸条意图，尚未留下: " + sceneEvent.Details);
                    lastWasTouch = false;
                    break;
            }
        }
        return string.Join("\n", lines);
    }

    private static string BuildAttributionContext(
        MemoryStore memory,
        SessionState state,
        BridgeConfig config,
        Action<IReadOnlyList<MemoryTurn>>? onRecall,
        IRecallSource? recallSource,
        string retrievalQuery,
        DateTime? requestTime, bool skipRecall)
    {
        var builder = new StringBuilder();
        var suppliedMemories = new List<MemoryTurn>();
        AppendRealTimeLine(builder, requestTime);
        builder.AppendLine("[身份] 你就是玩家桌面上的那个莉莉丝；下面出现的莉莉丝、截图里的角色和原生状态里的 Lilith 都是你本人。");
        builder.AppendLine("[当前莉莉丝状态] " + state.DescribeState());

        IReadOnlyList<MemoryTurn> recalled = !skipRecall && config.AutonomousMemoryEnabled && !string.IsNullOrWhiteSpace(retrievalQuery)
            ? (recallSource != null
                ? recallSource.GetRecallCandidates(retrievalQuery, config.MemoryRecallMaxEntries)
                : memory.GetRecallCandidates(retrievalQuery, config.MemoryRecallMaxEntries))
            : Array.Empty<MemoryTurn>();
        recalled = memory.FilterMentionSupply(recalled);
        MethodRuntimeEvidence.Observe(recalled);

        if (recalled.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("[莉莉丝记得的（程序按当前话题诚实召回；只包含下面这些）]");
            foreach (MemoryTurn turn in recalled)
            {
                string time = turn.Timestamp == default
                    ? ""
                    : "（" + turn.Timestamp.LocalDateTime.ToString("yyyy-MM-dd") + "）";
                builder.AppendLine("- " + turn.Text + time);
            }
            if (config.MemoryHonestRecallEnabled)
            {
                try
                {
                    suppliedMemories.AddRange(recalled);
                }
                catch
                {
                    // The recall ledger is diagnostic-only; never break a reply.
                }
            }
        }

        builder.AppendLine();
        memory.AppendMentionBoundaryContext(builder);
        PublishSupplied(config, suppliedMemories, onRecall);
        return builder.ToString();
    }

    /// <summary>
    /// Request-time self-position material for identity questions only: assembled
    /// from read-only owners, it persists nothing, and a turn the narrow gate
    /// does not recognise is unchanged down to the byte. A failure here is
    /// swallowed — the view is optional material, never a requirement.
    /// </summary>
    private static void AppendSelfPositionView(StringBuilder builder, MemoryStore memory,
        SessionState state, BridgeConfig config, string currentLine,
        ContextMaterialSelection? selection = null)
    {
        if (!config.SelfPositionViewEnabled)
            return;
        if (!SelfPositionGate.ShouldSupply(currentLine, PreviousUserLine(state, currentLine)))
            return;
        try
        {
            // The assembler receives the request-time selection, so the shared
            // authorship line and the composer block quote the same reading.
            SelfPositionInputs inputs = SelfPositionViewAssembler.Read(config, state, memory, currentLine,
                selection?.Relationship, selection?.StoryIdentityCore);
            SelfPositionView view = SelfPositionViewAssembler.Assemble(inputs, DateTimeOffset.Now);
            // The same selected version is printed verbatim by the perspective
            // block below. Keep this view's interpretation identity and purpose,
            // without quoting a transformed copy of its body a second time.
            if (config.PerspectiveProjectionEnabled && selection?.Relationship.Turn is { } reading
                && inputs.RelationshipReading is { } selfReading && selfReading.EventId == reading.EventId
                && selfReading.Text == reading.Text)
                view = view with { Fields = view.Fields.Select(field => field.Name == "shared_authorship"
                    ? field with { Text = "共同经历以本轮实际供给为限；你自己的关系理解正文见[你最近对这段关系的理解]" }
                    : field).ToArray() };
            bool hasSubstance = view.Fields.Any(f =>
                f.Name is "origin" or "shared_authorship" or "continuity"
                && f.Status != SelfPositionStatus.Absent && f.Text.Length > 0);
            if (!hasSubstance)
                return;
            string block = SelfPositionViewFormatter.Render(view).TrimEnd();
            if (block.Length == 0)
                return;
            NativeEventLog.Trace("self_position.view", "mod", "system",
                "request-time self position view",
                "fields=" + string.Join(",", view.Fields.Select(f => f.Name + ":" + f.Status))
                + ";chars=" + block.Length);
            builder.AppendLine();
            builder.AppendLine(block);
        }
        catch
        {
            // Optional material: it must never break a request.
        }
    }

    /// <summary>
    /// The player's line before the one this request is about, taken from the
    /// session's own scene events. It exists only so the gate's cross-sentence
    /// binding can see a target in the previous sentence and a predicate in this
    /// one.
    /// </summary>
    private static string PreviousUserLine(SessionState state, string currentLine)
    {
        string previous = "";
        foreach (LilithSceneEvent sceneEvent in state.RecentEvents)
        {
            if (sceneEvent.Kind != SceneEventKind.UserInput)
                continue;
            string details = sceneEvent.Details ?? "";
            if (details == currentLine)
                continue;
            previous = details;
        }
        return previous;
    }

    private static string DescribeQuerySource(string? recallQueryOverride) =>
        recallQueryOverride == null
            ? "last_user_text"
            : string.IsNullOrWhiteSpace(recallQueryOverride) ? "explicit_empty" : "recall_query_override";

    /// <summary>
    /// Appends the story material the selection chose: the identity core on
    /// ordinary turns, the framed archive (with navigation) on explicit story
    /// turns, or the targeted archive recall when that was selected. At most one
    /// story material reaches the request; the old controller-side auto-recall
    /// append is gone.
    /// </summary>
    private static void AppendStoryMaterial(StringBuilder builder, ContextMaterialSelection? selection)
    {
        if (selection == null || selection.Story.Block.Length == 0)
            return;
        if(selection.Story.Mode!=ContextMaterialSelection.IdentityCoreMode)MethodRuntimeEvidence.Untracked();
        builder.AppendLine();
        builder.AppendLine(selection.Story.Block.TrimEnd());
        if (selection.Story.Mode == ContextMaterialSelection.FullArchiveMode)
        {
            builder.AppendLine();
            builder.AppendLine(PreviousStoryArchive.BuildNavigation());
        }
    }

    /// <summary>
    /// Publishes the one selection with the request diagnostics and hands the
    /// serialized result to the caller (the harness reads the same JSON the dump
    /// carries). Publication is diagnostic only and never changes the context.
    /// </summary>
    private static string FinishContext(string context, BridgeConfig config,
        ContextMaterialSelection selection, Action<string>? onMaterialSelection,
        MemoryStore memory, SessionState state, IReadOnlyList<MemoryTurn>? requestHistory,
        bool sourceEnvelopeForRequest = false)
    {
        context += memory.DescribeCurrentNativeSources(requestHistory ?? memory.GetRequestHistory(config),
            omitDuplicateBodies: sourceEnvelopeForRequest);
        context += memory.DescribeCurrentNativeScenes(state.RecentEvents);
        string json = selection.ToJson();
        try
        {
            onMaterialSelection?.Invoke(json);
        }
        catch
        {
            // A diagnostic callback must not break context composition.
        }
        PromptDumpSink.PublishMaterialSelection(config, json, context);
        return context;
    }

    private static void AppendPaperTracesBlock(StringBuilder builder, SessionState state, MemoryStore memory, bool? paperReader)
    {
        try
        {
            if (state.PaperTraces == null) return;
            state.PaperTraces.SyncReadFromNativeTicks(NativeNoteSupplement.TryReadNativeLastReadTicks());
            string block = state.PaperTraces.BuildForTurn(memory, 3, paperReader);
            if (block.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine(block);
            }
        }
        catch
        {
            // Optional desk paper memory; never break request composition.
        }
    }

    private static void AppendWorkingDeskAndWidgetsBlock(StringBuilder builder, SessionState state, MemoryStore memory, BridgeConfig config, bool imageAttached)
    {
        try
        {
            string actions = state.WorkingDesk.RecentActionBlock(config);
            if (actions.Length > 0) builder.AppendLine().AppendLine(actions);
            string programs = state.WorkingDesk.ProgramBlock(config, memory);
            if (programs.Length > 0) builder.AppendLine().AppendLine(programs);
            string desk = state.WorkingDesk.BuildContextBlock(memory, imageAttached);
            if (desk.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine(desk);
            }
            if (config.EmbodiedVerbsEnabled && config.EmbodiedRoomEnabled)
            {
                string lookups = state.WorkingDesk.BuildRoomLookupBlock(memory);
                if (lookups.Length > 0)
                {
                    builder.AppendLine();
                    builder.AppendLine(lookups);
                }
            }
        }
        catch
        {
            // Optional session working desk; never break request composition.
        }
        try
        {
            string widgets = NativeWidgetBridge.BuildActiveWidgetSummary();
            if (widgets.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine(widgets);
            }
        }
        catch
        {
            // Optional native widget readout; never break request composition.
        }
    }

    private static bool ShouldIncludeDesktopIconCount(BridgeConfig config, string? _)
    {
        return config.DesktopArrangeEnabled && DesktopArrangePolicy.AllowPropose(config);
    }

    private static string ReadClothing()
    {
        try
        {
            var stateManager = UnityEngine.Object.FindObjectOfType<LilithStateManager>(true);
            return stateManager?.ClothingState.ToString() ?? "casual";
        }
        catch
        {
            // Clothing is optional; resolver defaults to the current catalog.
            return "casual";
        }
    }
}
