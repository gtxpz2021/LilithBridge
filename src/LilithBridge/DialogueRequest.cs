using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

// Numbers only. Published by the worker continuation and consumed once by local telemetry.
internal sealed class ArchiveRecoveryMeasurement
{
    internal int? LockWaitMs;
    internal int? VersionMapBuilds;
}

// Owned by one ordinary user request. Never persisted as character state.
internal sealed record DialogueGeneration(bool Thinking, string Effort, int MaxTokens)
{
    public string Selection { get; init; } = "configured_mode";
    public static string Normalize(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "low" => "low", "high" => "high", _ => "off"
    };

    public static DialogueGeneration Capture(BridgeConfig config, string? userText = null,
        string? modeOverride = null, string purpose = "dialogue", bool hasImages = false)
        => Capture(config, userText, modeOverride, purpose, hasImages, null);

    public static DialogueGeneration Capture(BridgeConfig config, string? userText,
        string? modeOverride, string purpose, bool hasImages, SensoryRoutingHint? sensoryHint)
    {
        if (config.IsOpenAI)
            return new(config.OpenAIReasoningEffort != "none", config.OpenAIReasoningEffort,
                config.OpenAIMaxOutputTokens) { Selection = "openai_manual" };
        string mode = Normalize(config.DialogueThinkingMode);
        if (purpose == "ordinary_participation")
        {
            bool thinking = config.DialogueAutoThinkingEnabled || mode != "off" || config.ThinkingEnabled;
            int budget = thinking ? Math.Clamp(config.DialogueThinkingMaxTokens, Math.Clamp(config.MaxTokens, 1024, 2048), DeepSeekModels.MaxThinkingTokens) : config.MaxTokens;
            return new(thinking, thinking ? (mode == "high" ? "high" : "low") : "off", budget)
                { Selection = "ordinary_participation" };
        }
        string selection = "configured_mode";
        if (!string.IsNullOrWhiteSpace(modeOverride))
        {
            string requested = modeOverride.Trim().ToLowerInvariant();
            if (requested is not ("off" or "low" or "high"))
                throw new ArgumentException("Request mode override must be off, low or high", nameof(modeOverride));
            mode = requested; selection = "manual_override";
        }
        else if (config.DialogueAutoThinkingEnabled && purpose == "dialogue" && !string.IsNullOrWhiteSpace(userText))
        {
            (mode, selection) = RouteAutoDialogueThinking(userText!, hasImages);
            if (sensoryHint != null && config.SensoryAutoThinkingNudgeEnabled
                && selection == "auto_v2_casual_off"
                && sensoryHint.RecommendedEffort is "low" or "high")
            {
                mode = "low";
                selection = "auto_v2_sensory_" + sensoryHint.RecommendedEffort;
            }
        }

        int maxTokens = mode switch
        {
            "off" => Math.Clamp(config.MaxTokens, 256, 2048),
            "low" when selection.StartsWith("auto_", StringComparison.Ordinal) =>
                Math.Clamp(Math.Min(config.DialogueThinkingMaxTokens, 3072), 1024, 3072),
            _ => Math.Clamp(config.DialogueThinkingMaxTokens, 256, DeepSeekModels.MaxThinkingTokens)
        };
        return new(mode != "off", mode, maxTokens) { Selection = selection };
    }

    private static (string Mode, string Selection) RouteAutoDialogueThinking(string userText, bool hasImages)
    {
        string trimmed = userText.Trim();
        string compact = trimmed.TrimEnd('。', '！', '!', '.', '～', '~', '？', '?', ' ', '\r', '\n');

        if (compact is "晚安" or "再见" or "先这样" or "先到这里" or "今天就到这儿"
            or "明天再聊" or "谢谢" or "好" or "好的" or "嗯")
            return ("off", "auto_v2_close_or_ack");

        if (ExplicitDeepRequest(trimmed))
            return ("high", "auto_v2_explicit_deep");

        if (hasImages || ContainsAny(trimmed,
            "看看屏幕", "看下屏幕", "看看桌面", "看下桌面", "帮我看下", "帮我看看", "截屏", "截图"))
            return ("high", "auto_v2_visual_or_screen");

        if (ContainsAny(trimmed,
            "什么是真实", "存在的意义", "存在意义", "你会离开吗", "真假", "自由意志", "主体性", "灵魂",
            "上次我们", "以前说过", "还记得", "前作", "第一作", "原版台词", "反思", "架构", "代码", "报错", "bug",
            "怎么回事", "为什么会这样", "怎么改", "崩了", "撑不住", "绝望", "自杀", "不想活", "帮我理一理"))
            return ("high", "auto_v2_deep_topic");

        int qMarks = trimmed.Count(c => c is '?' or '？');
        if (compact.Length >= 55 || qMarks >= 2
            || (compact.Length >= 28 && ContainsAny(trimmed, "为什么", "凭什么", "怎么看", "到底", "是不是")))
            return ("high", "auto_v2_complex_query");

        if (ContainsAny(trimmed,
            "心情很差", "心情不好", "好难受", "很难受", "委屈", "难过", "焦虑", "失眠", "睡不着",
            "迷茫", "失落", "压抑", "不想说话", "你是谁", "记忆", "笔记", "日记", "昨天", "前天", "上次", "以前", "那次"))
            return ("low", "auto_v2_delicate_or_recall");

        if (compact.Length <= 18)
            return ("off", "auto_v2_casual_off");

        return ("low", "auto_v2_moderate_low");
    }

    private static bool ContainsAny(string text, params string[] cues)
    {
        foreach (string cue in cues)
        {
            if (text.Contains(cue, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool ExplicitDeepRequest(string text)
    {
        // Local qualification only: quoted wording is data, and negation ends
        // at the current clause. Do not change the routing vocabulary/budgets.
        string requestText = UnquotedRequestText(text);
        foreach (string phrase in new[] { "仔细想想", "认真推敲", "深入分析", "详细权衡", "深想一下" })
        {
            int start = 0;
            while (start < text.Length)
            {
                int index = requestText.IndexOf(phrase, start, StringComparison.Ordinal);
                if (index < 0) break;
                int clauseStart = index;
                while (clauseStart > 0 && "。！？!?；;，,.\r\n".IndexOf(requestText[clauseStart - 1]) < 0)
                    clauseStart--;
                string prefix = requestText.Substring(clauseStart, index - clauseStart);
                bool negated = new[] { "不用", "不必", "不要", "别", "不是要", "不想" }.Any(prefix.Contains);
                if (!negated) return true;
                start = index + phrase.Length;
            }
        }
        return false;
    }

    private static string UnquotedRequestText(string text)
    {
        var result = text.ToCharArray();
        var closing = new Stack<char>();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool apostrophe = c == '\'' && i > 0 && i + 1 < text.Length
                && text[i - 1] <= 127 && char.IsLetter(text[i - 1])
                && text[i + 1] <= 127 && char.IsLetter(text[i + 1]);
            bool escaped = i > 0 && text[i - 1] == '\\';
            if (!apostrophe && !escaped && closing.Count > 0 && c == closing.Peek())
            { closing.Pop(); result[i] = ' '; continue; }
            char end = c switch { '“' => '”', '‘' => '’', '「' => '」', '『' => '』', '"' => '"', '\'' => '\'', '`' => '`', _ => '\0' };
            if (!apostrophe && !escaped && end != '\0')
            { closing.Push(end); result[i] = ' '; continue; }
            if (closing.Count > 0) result[i] = ' ';
        }
        return new string(result);
    }
}

internal sealed partial class DialogueRequest : IDisposable
{
    private readonly object _b1Ownership = new();
    internal bool IsAutonomousImpulse { get; init; }
    internal bool IsOrdinaryParticipation { get; init; }
    internal Action? ParticipationPrepared;
    internal bool IsEmbodiedParticipation { get; init; }
    internal bool IsOwnInquiry { get; init; }
    internal ConversationPageAnchor? EarlierConversation { get; set; }
    internal ConversationWindowEdge? HistoryEdge { get; set; }
    internal DraftConversationRead? MoreDraft { get; set; }
    internal PreviousReplyReceipt? PreviousReply { get; set; }
    private bool _previousReplyRequested;
    internal bool MayOfferPreviousReply => ReviewHttpLeft > 1 && CanFinishPreviousReply && !CanStartReviewRead;
    internal bool CanFinishPreviousReply => PreviousReply != null && !_previousReplyRequested
        && CanReadPreviousConversation && (ReviewBudget?.Calls ?? ReviewCalls) == ReviewContext.MaxCallsPerTurn;
    internal bool CanReadPreviousConversation => ReviewToolEnabled && RequestConfig.PreviousSessionOnDemandEnabled
        && RequestConfig.LongTermMemoryEnabled && RequestConfig.ExperienceArchiveEnabled
        && (!IsAutonomousImpulse || ScopedParticipationRead && ReviewCurrentText.Length == 0)
        && !MemorySemantics.DeclinesArchiveRecall(ReviewCurrentText);
    internal bool CanReadDraftConversation => CanReadPreviousConversation && SupportsPrivateLine
        && DraftAtHand is { WaitForPlayer: false } line
        && line.When == (IsAutonomousImpulse ? "quiet" : "next_exchange")
        && (line.Origin.Length > 0 || line.OriginRequest.Length > 0
            || line.ReflectionBasis?.Records.Any(r => r.Kind == "utterance") == true
            || line.Dependencies?.Any(d => d.Kind == "utterance" && d.Fingerprint.Length == 64) == true);
    internal bool ScopedParticipationRead => IsAutonomousImpulse
        && (IsOrdinaryParticipation || IsEmbodiedParticipation)
        && RequestConfig.ProactiveScopedReadEnabled && UserEventId.Length == 0
        && !ReviewAuthorizedTurn && !IsCancelled
        && ReviewContextModes.Normalize(RequestConfig.ReviewContextMode) == ReviewContextModes.OnDemand;
    internal StagePollResult? SharedTurn { get; set; }
    internal int SharedFrame { get; set; }
    internal bool PaperAtHand { get; set; }
    internal Dictionary<string,string>? GameChoices { get; set; }
    internal bool GameWriting { get; set; }
    internal bool AnsweredInGame { get; set; }
    // null means an unmarked page. An empty menu is still a marked game.
    internal Dictionary<string, (int X, int Y)>? SharedMoves { get; set; }
    internal bool SharedFinished { get; set; }
    internal bool QuietStageBusy { get; init; }
    internal bool IsUnpromptedQuiet { get; init; }
    internal bool UsesQuietRoomTools => IsOrdinaryParticipation || IsUnpromptedQuiet;
    internal SessionState.LineSlot? LineAtStart { get; set; }
    internal SessionState.PrivateLine? StagedLine { get; set; }
    internal bool ReplacementDeclined { get; set; }
    internal ReviewLastContinuation? OwnContinuation { get; set; }
    internal Func<bool>? PrivateLinePermission { get; set; }
    internal List<PrivateLineDependency> PrivateLineToolDependencies { get; } = new();
    internal SealedEncounterWorkspace? EncounterWorkspace { get; set; }
    // Holding a title is not proof this particular text was seen.
    internal Dictionary<string, string> DraftsInHand { get; } = new(StringComparer.Ordinal);
    internal bool HandedOverPage { get; set; }
    internal ManuscriptExcerpt? SelectedManuscript { get; set; }
    internal bool SelectedPagePermitted() => SelectedManuscript is not { } selection
        || RequestConfig.SealedEncounterEnabled && ReviewStore != null && EncounterWorkspace != null
            && selection.Position.Resolve(EncounterWorkspace, ReviewStore)?.Excerpt == selection.Excerpt;
    internal bool CanHandOverPage => CanUseEncounterText && !IsUnpromptedQuiet && !HandedOverPage
        && SharedTurn == null && ReviewStore != null && DraftsInHand.Count > 0;
    internal Dictionary<string, DaySourceDependency> ThoughtSourceHandles { get; } = new(StringComparer.OrdinalIgnoreCase);
    // An already-admitted, self-authored quiet turn can handle its own
    // manuscripts. It never inherits access to sealed correspondence.
    internal bool PersonalTime { get; init; }
    internal bool ReturningToCraft { get; init; }
    internal bool LeftCraftToReturnTo { get; set; }
    internal bool CanAskForCraftReturn => PersonalTime && IsAutonomousImpulse && !ReturningToCraft
        && SharedTurn == null && !IsCancelled && RequestConfig.ProactiveEnabled
        && RequestConfig.EmbodiedIdleLifeEnabled && RequestConfig.EmbodiedRoomEnabled;
    internal bool OwnDraftTurn => PersonalTime && ScopedParticipationRead
        && SupportsPrivateLine && SharedTurn == null && ReviewStore != null && (LineAtStart?.Value == null
            || LineAtStart.Value is { When: "quiet", WaitForPlayer: false } && PrivateLinePermission != null);
    internal bool CanUseEncounterText => !IsCancelled && (!IsAutonomousImpulse || OwnDraftTurn)
        && RequestConfig.SealedEncounterEnabled && EncounterWorkspace != null;
    // Only the particular edition chosen for this line or page is offered.
    // Other provenance dependencies are not reading invitations.
    internal PrivateLineDependency? KeptEdition
    {
        get
        {
            if (!CanUseEncounterText) return null;
            // A matching topic alone never offers a manuscript. She must
            // first open the private page and still hold its source permission.
            if (Future is { Via: "unfold_now" or "after_talk", Thread.Head.KeptDraft: { } edition } page
                && FuturePermission != null && page.ForReading.Dependencies?.Contains(edition) == true)
                return edition;
            return IsAutonomousImpulse && PrivateLinePermission != null
                && LineAtStart?.Value is { When: "quiet", WaitForPlayer: false,
                    ChosenDraft: { Kind: "encounter_draft" } selected } line
                && line.Dependencies?.Contains(selected) == true ? selected : null;
        }
    }
    internal bool AcceptsEncounterAction(string action) => CanUseEncounterText
        && (action == "read_kept" ? KeptEdition != null
            : action == "share_draft" ? CanHandOverPage
            : !IsAutonomousImpulse || action is "read_draft" or "list_state" or "write_draft");
    internal bool CanObserveTurn => CanInspectInterventions
        || IsAutonomousImpulse && RequestConfig.InterventionInquiryEnabled && CanCompute;
    internal bool CanInspectInterventions => !IsCancelled && !IsAutonomousImpulse
        && RequestConfig.InterventionInquiryEnabled;
    internal bool SupportsPrivateLine => RequestConfig.EmbodiedVerbsEnabled
        && (!IsAutonomousImpulse || (RequestConfig.EmbodiedIdleLifeEnabled && (IsOrdinaryParticipation || IsEmbodiedParticipation)));
    internal bool CanLeaveLine => CanWriteFuture || LineAtStart != null && StagedLine == null && !IsCancelled
        && SupportsPrivateLine;
    internal bool RecoveredUnknownTool { get; set; }
    internal bool RetriedPrivateMarkup { get; set; }
    internal Func<LilithChoicePlan, string>? PresentChoicesHandler { get; set; }
    // Only this turn's host may attach a table. No game, file or network access is supplied here.
    internal Func<string,string>? TogetherAct { get; set; }
    internal int TogetherCallsThisTurn { get; set; }
    internal bool TogetherAvailable => TogetherAct != null && TogetherCallsThisTurn < 5
        && !_disposed && !IsCancelled && RequestConfig.ModelProvider == "deepseek"
        && SharedTurn == null && AtOldTurn == null && !IsEmbodiedParticipation
        && (!IsAutonomousImpulse || IsOrdinaryParticipation);
    internal Func<int, string, bool, string>? ScheduleAmbushHandler { get; set; }
    internal Func<WebForageArgs, CancellationToken, Task<string>>? WebForageHandler { get; set; }
    internal Func<StageActArgs, CancellationToken, Task<string>>? StageActHandler { get; set; }
    internal Func<string?, string>? RoomReadHandler { get; set; }
    internal Func<string, string, string>? RoomWriteHandler { get; set; }
    internal Func<string, CancellationToken, Task<(string Receipt, VisionImage? Preview)>>? RoomPreviewHandler { get; set; }
    internal Func<string, string, int, int, CancellationToken, Task<(string Receipt, VisionImage? Preview)>>? RoomPresentHandler { get; set; }
    internal Func<WorkbenchDelegateArgs, CancellationToken, Task<string>>? WorkbenchDelegateHandler { get; set; }
    internal Func<LilithRoomToolArgs, CancellationToken, Task<(string Receipt, VisionImage? Image)>>? UnifiedRoomHandler { get; set; }
    internal LilithChoicePlan? StagedChoicePlan { get; set; }
    internal string ConsumedChoiceFeedback { get; set; } = "";
    internal ChoiceOutcomeKind ConsumedChoiceKind { get; set; }
    internal string SuppliedSparkNoteId { get; set; } = "";
    internal PendingRoomChangeBatch? PendingRoomChanges { get; set; }
    internal string ConsumedStageInteractionLine { get; set; } = "";
    internal long ConsumedStageInteractionSeq { get; set; }
    internal PocketDiscovery? ConsumedPocketDiscovery { get; set; }
    internal PendingCraftReveal? ConsumedCraftReveal { get; set; }
    internal bool PresentChoicesCalledThisTurn { get; set; }
    internal bool ScheduleAmbushCalledThisTurn { get; set; }
    internal int WebForageCallsThisTurn { get; set; }
    // A later lookup cannot overwrite an earlier source in the same request.
    internal List<DraftWebExcerpt> WebExcerpts { get; } = new();
    internal bool StageActCalledThisTurn { get; set; }
    internal int RoomCallsThisTurn { get; set; }
    // A validated private frame buys back its own slot, never a second public action.
    // The review process still counts all HTTP attempts and never gains
    // another review call. A verified edition can be acted upon even when
    // earlier lookups used most of this turn. No credit for a directory.
    internal bool HasObjectInHand { get; set; }
    // Leave a working interval for applying a verified program even if it
    // took several lookups to discover it. Opening more programs cannot stack it.
    internal bool HasProgramInHand { get; set; }
    internal bool HasPlacedPage { get; set; }
    private int ObjectCredits => HasProgramInHand ? MaxHttpAttempts : HasObjectInHand ? 2 : 0;
    // A new execution, including an actual runtime error, earns a chance to
    // use what came back. Reading a directory or repeating the same source,
    // arguments and material does not extend the turn.
    private readonly HashSet<string> _executions = new(StringComparer.Ordinal);
    internal int ExecutionCredits => _executions.Count;
    internal void ObserveCodeExecution(string packet)
    {
        if (!CanCompute || ExecutionCredits >= 8 || ExecutionCredits >= HttpAttempts) return;
        _executions.Add(PersonaSourceDiagnostics.ComputeSha256Hex(packet));
    }
    private int _bodyRepair;
    internal bool ReserveBodyRepair()
    {
        if (_bodyRepair != 0 || HttpAttempts == 0 || IsCancelled || RetriedPrivateMarkup) return false;
        _bodyRepair = 1;
        return true;
    }
    // Once a real result (including an authenticated earlier edition) is
    // in hand, allow a comparison and a disposition. More reads cannot stack it.
    private int ActionCredits => TrialCredits + ObjectCredits + ExecutionCredits + _bodyRepair
        + (CodeResults.Count > 0 ? 2 : 0);
    private int ReviewHttpLeft => ReviewBudget?.RemainingHttp ?? Math.Max(0, MaxHttpAttempts - HttpAttempts);
    internal const int MaxTrialCredits = 8;
    internal int TrialCredits { get; private set; }
    private bool _trialStartCredited, _trialWaitCredited;
    private int _paperSketchCredits;
    internal int RemainingRoomCalls => Math.Max(0, 4 + TrialCredits + (HasObjectInHand ? 1 : 0) + (HasPlacedPage ? 1 : 0) - RoomCallsThisTurn);
    internal bool RoomBudgetSpent => RemainingRoomCalls == 0;
    internal bool HasParkedTrial { get; set; }
    internal TrialRehearsal? Rehearsal { get; set; }
    internal bool TrialControlsAvailable { get; set; }
    internal int ExtraPrivatePresses { get; set; }
    internal bool HasRepeatTarget { get; set; }
    internal int RepeatLimit => HasRepeatTarget ? Math.Min(12, 32 - ExtraPrivatePresses) : 0;
    internal void CreditTrialFrame(string op)
    {
        if (IsCancelled || !RequestConfig.EmbodiedRoomTrialEnabled || TrialCredits >= MaxTrialCredits
            || TrialCredits >= RoomCallsThisTurn || TrialCredits >= HttpAttempts) return;
        if (op is "start" or "resume") { if (_trialStartCredited) return; _trialStartCredited = true; }
        else if (op == "sketch") { if (_paperSketchCredits>=2) return; _paperSketchCredits++; }
        else if (op == "wait") { if (_trialWaitCredited) return; _trialWaitCredited = true; }
        else if (op is not ("click" or "double_click" or "drag" or "reply")) return;
        TrialCredits++;
    }
    private int TurnHttpLimit => MaxHttpAttempts + ActionCredits;
    internal bool WorkbenchCalledThisTurn { get; set; }
    internal bool HasEmbodiedVerbHandlers => TogetherAvailable || PresentChoicesHandler != null || ScheduleAmbushHandler != null
        || WebForageHandler != null || StageActHandler != null
        || UnifiedRoomHandler != null || CellHandler != null
        || RoomReadHandler != null || RoomWriteHandler != null
        || RoomPreviewHandler != null || RoomPresentHandler != null
        || WorkbenchDelegateHandler != null;
    internal bool DeliveryCompleted { get; set; }
    internal bool SettledWithoutReply { get; set; }
    // Local elapsed times only. Update gaps include other work and time spent
    // outside the game. Never treat them as model latency or a rendered FPS.
    internal int? RecoveryMs, ArchiveRecoveryMs, SemanticBasisMs, ArchiveBasisMs, ComposeMs, ArchiveComposeMs, OwnerComposeMs, ValidationMs;
    internal ArchiveRecoveryMeasurement? ArchiveRecovery;
    internal int MaxPreparingUpdateGapMs, MaxPendingUpdateGapMs;
    internal int ValidationChecks, ValidationTotalMs;
    private long _lastPreparingUpdate;
    internal void SamplePreparingUpdate()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_lastPreparingUpdate != 0)
        {
            int gap = (int)((now - _lastPreparingUpdate) * 1000L / System.Diagnostics.Stopwatch.Frequency);
            if (HttpAttempts == 0) MaxPreparingUpdateGapMs = Math.Max(MaxPreparingUpdateGapMs, gap);
            MaxPendingUpdateGapMs = Math.Max(MaxPendingUpdateGapMs, gap);
        }
        _lastPreparingUpdate = now;
    }
    internal NativeMemoTarget? MemoAnnotationTarget { get; set; }
    internal B1Packet? B1Packet { get; set; }
    internal PreparationTiming? PreparationTrace {get;set;}
    internal SessionReadMethodOwner? MethodOwner {get;set;}
    internal MethodOffer? MethodHttpOffer {get;set;}
    internal bool MethodRuntimeTracked {get;set;}
    internal bool MethodBaseTrackingAvailable {get;set;}
    internal int MethodMaterialRevision {get;set;}
    internal MemoryTurn[] MethodBaseSources {get;set;} = Array.Empty<MemoryTurn>();
    internal MemoryTurn[] MethodRuntimeSources {get;set;} = Array.Empty<MemoryTurn>();
    internal string[] ReflectionTargetOfferedEventIds {get;set;} = Array.Empty<string>();
    internal ReflectionReasonBasis? ReflectionReasonBasis {get;set;}
    internal Dictionary<string,string> ReflectionTargetOfferedAliases {get;} = new(StringComparer.Ordinal);
    internal string[] StagedReflectionTargetIds {get;set;} = Array.Empty<string>();
    internal ReflectionReasonBasis? StagedReflectionReasonBasis {get;set;}
    internal string[] ReflectionToolTargetIds {get;set;} = Array.Empty<string>();
    internal ReflectionReasonBasis? ReflectionToolReasonBasis {get;set;}
    internal ReflectionReasonBasis? ReflectionProtocolReasonBasis {get;set;}
    internal static ReflectionReasonBasis? MergeReflectionBases(params ReflectionReasonBasis?[] bases)
    {
        var present = bases.Where(b => b != null).Cast<ReflectionReasonBasis>().ToArray();
        var generated=present.SelectMany(b=>b.GeneratedSources??Array.Empty<PublicExpressionGeneratedSource>()).Distinct().ToArray();
        return present.Length == 0 ? null : new(present.SelectMany(b => b.Dependencies).Distinct().ToArray(), present.All(b => b.Complete),generated.Length==0?null:generated);
    }
    internal void CommitReflectionPurposeInput()
    {
        ReflectionTargetOfferedEventIds = StagedReflectionTargetIds.Concat(ReflectionToolTargetIds).Distinct(StringComparer.Ordinal).ToArray();
        ReflectionReasonBasis = MergeReflectionBases(StagedReflectionReasonBasis, ReflectionToolReasonBasis, ReflectionProtocolReasonBasis);
    }
    internal void RetainReflectionProtocolBasis() => ReflectionProtocolReasonBasis = MergeReflectionBases(ReflectionProtocolReasonBasis, ReflectionReasonBasis);

    private readonly object _suppliedReflectionsLock = new();
    private MemoryTurn[] _suppliedReflections = Array.Empty<MemoryTurn>();
    internal void ReplaceSuppliedReflections(IEnumerable<MemoryTurn>? turns)
    {
        var filtered = (turns ?? Array.Empty<MemoryTurn>())
            .Where(t => t != null && t.EventId.Length > 0 && t.Kind is "reflection.note" or "reflection.lesson")
            .GroupBy(t => t.EventId, StringComparer.Ordinal)
            .Select(g => g.First().Copy())
            .ToArray();
        lock (_suppliedReflectionsLock) _suppliedReflections = filtered;
    }
    internal MemoryTurn[] SnapshotSuppliedReflections()
    {
        lock (_suppliedReflectionsLock) return _suppliedReflections;
    }

    internal List<MethodSource> ReviewDerivedMethodSources {get;} = new();
    private bool _reviewDerivationUntracked;
    internal bool ReviewDerivationUntracked {get => _reviewDerivationUntracked || PreparingWorkMaterial; private set => _reviewDerivationUntracked=value;}
    internal bool RegisterReviewDerivation(ReviewToolOutcome outcome)
    {
        if(outcome.IsControlReceipt)return true;
        var sources=outcome.DerivedMethodSources??Array.Empty<MethodSource>();
        if(sources.Length>0 && ReviewStore?.MethodSourcesPermitted(sources,this)!=true)return false;
        ReviewDerivedMethodSources.AddRange(sources);
        if(!outcome.MethodSourcesTracked)ReviewDerivationUntracked=true;
        return true;
    }
    // Only an actual read extends this particular path. Another alias or
    // regular search may return to an earlier turning point.
    private readonly Dictionary<string, string[]> _clueOrigins = new(StringComparer.Ordinal);
    internal ArchiveClue NextArchiveClue(string alias, LogicalDialogueUnit source) =>
        new(source.Key, source.VersionFingerprint, _clueOrigins.GetValueOrDefault(alias) ?? Array.Empty<string>());

    internal bool RegisterReviewOutcome(ReviewToolOutcome outcome,Action register)
    {
        lock(_b1Ownership)
        {
            bool Apply()
            {
                if(IsCancelled||_disposed||!RegisterReviewDerivation(outcome)
                    ||!RegisterReviewSupply(outcome.SourceRecords,outcome.SourceViews,outcome.SourceVersions))return false;
                if(outcome.SourceSnapshot is {} historySnapshot && (historySnapshot.HasChatHistory || historySnapshot.HasExactB1 || historySnapshot.HasLogicalMessage))
                {ChatHistorySnapshots.Add(historySnapshot);ChatHistoryBudgetActive |= historySnapshot.HasChatHistory || historySnapshot.HasExactB1;}
                RememberPaperRead(outcome);
                if (CanLeaveLine) outcome.ObservePointedSources(this);
                if (outcome.ExperienceTraversal is { Graph.ShownOnly: true } traversal
                    && !outcome.IsControlReceipt && !outcome.InspectionBodiesOmitted)
                    BindVisibleTraversalReferences(traversal, outcome.Json);
                if (outcome.OpenedTrail?.Citations is { } page && !outcome.IsControlReceipt && !outcome.InspectionBodiesOmitted)
                    BindCitationReferences(page, outcome.Json);
                if (outcome.OpenedTrail is { Places.Length: > 0 } opened && outcome.Json == opened.Json
                    && !outcome.IsControlReceipt && !outcome.InspectionBodiesOmitted)
                    RegisterVisibleArchiveUnits(opened.Places.Select(place => (place.Unit, place.Alias)));
                if (outcome.LogicalMessage is { ReplySettings: { } replies } own && !outcome.IsControlReceipt
                    && !outcome.InspectionBodiesOmitted && outcome.Json == own.Json)
                {
                    RememberReplyFocus(own, replies);
                    RegisterVisibleArchiveUnits(replies.Select((r, i) => (r.ArchiveRef, Page: own.Pages[2*i+1]))
                        .Where(t => t.ArchiveRef != null && t.Page.BodyIncluded && t.Page.Text == t.Page.Unit.Text
                            && outcome.Json.Contains(t.ArchiveRef, StringComparison.Ordinal))
                        .Select(t => (t.Page.Unit, t.ArchiveRef!)));
                }
                if (outcome.LogicalMessage is { Then: { } scene } heard && !outcome.IsControlReceipt
                    && !outcome.InspectionBodiesOmitted && heard.Pages.All(p => p.BodyIncluded)
                    && (scene.EarlierAlias != null || scene.LaterAlias != null) && outcome.Json == heard.Json)
                {
                    if (scene.EarlierAlias != null) RegisterVisibleArchiveUnit(heard.Pages[0].Unit, scene.EarlierAlias);
                    if (scene.LaterAlias != null) RegisterVisibleArchiveUnit(heard.Pages[^1].Unit, scene.LaterAlias);
                }
                if (outcome.ContextDiscovery is { Clue: { } clue, ShortRefs: { } refs } matches
                    && !outcome.IsControlReceipt && !outcome.InspectionBodiesOmitted && outcome.Json == matches.Json)
                {
                    RegisterVisibleArchiveUnits(matches.Items.Where(m => m.Unit != null && m.Offset == 0
                        && m.Text == m.Unit.Text && refs.ContainsKey(m.Reference)).Select(m => (m.Unit!, refs[m.Reference])));
                    var visited = clue.Ancestors.Append(clue.Reference).ToArray();
                    foreach (var alias in refs.Values) _clueOrigins[alias] = visited;
                }
                register();return true;
            }
            return outcome.SourceSnapshot is { } snapshot?snapshot.TryUse(Apply):Apply();
        }
    }
    internal List<MethodSource> MethodProtocolSources {get;} = new();
    internal long? MethodProtocolEpoch {get;set;}
    internal bool MethodProtocolUntracked {get;set;}
    internal MethodCapabilityOwner? MethodCapability {get;}
    internal long MethodCapabilityGeneration {get;}
    internal object CommitMethod(Func<object> commit)
    { lock(_b1Ownership) return IsCancelled ? SessionReadMethodOwner.Error("cancelled")
        : MethodCapability?.WithBoundary(commit) ?? commit(); }
    internal NativeReadContextDiagnostic B1CaptureReadContext { get; set; } = new(false,false,false,0,0);
    internal B1FailureDiagnostic? B1FirstFailure { get; set; }
    internal List<MemoryTurn> B1HostFootprint { get; } = new();
    internal SemanticRequestMaterial? SemanticMaterial { get; set; }
    internal bool PendingPayloadIncludesB1 { get; set; }
    private readonly BridgeConfig _b1Config;
    // Request reading configuration, never a cached permission verdict. The
    // store rebuilds the current native window and validates sources at commit.
    internal BridgeConfig B1ReadConfig => _b1Config;
    // A result expression belongs to the original main-model request, even if
    // the controller has since published a different configuration object.
    internal BridgeConfig RequestConfig => _b1Config;
    private readonly B1CapabilityOwner? _b1CapabilityOwner;
    private readonly long _b1CapabilityGeneration;
    private readonly bool _b1InitiallyEnabled;
    internal bool B1Participates
    {
        get { lock (_b1Ownership) return _b1InitiallyEnabled || B1Packet != null
            || B1WasSupplied || B1RetiredPackets.Count > 0; }
    }
    internal bool B1CanWrite
    {
        get
        {
            if (IsAutonomousImpulse) return false;
            if (B1DisabledForRequest) return false;
            if (!_b1InitiallyEnabled || !B1CapabilityOwner.Enabled(_b1Config)
                || _b1CapabilityOwner?.Permits(_b1CapabilityGeneration) == false)
            { DisableB1("disabled_by_configuration"); return false; }
            return true;
        }
    }
    internal bool B1DisabledForRequest { get; private set; }
    internal string B1UnavailableReason { get; private set; } = "";
    internal bool B1WasSupplied { get; private set; }
    // Retired supply remains an audit/permission footprint. It is never reused
    // as active context or a new short-reference map after local degradation.
    internal List<B1Packet> B1RetiredPackets { get; } = new();
    internal bool HasB1AuditPacket(string step)
    {
        lock (_b1Ownership) return B1Packet?.Id == step || B1RetiredPackets.Any(p => p.Id == step);
    }
    internal void MarkB1Supplied() => B1WasSupplied = true;
    internal void DisableB1(string reason)
    {
        lock (_b1Ownership)
        {
            B1DisabledForRequest = true;
            if (B1UnavailableReason.Length == 0) B1UnavailableReason = reason;
            if (B1Packet != null) B1RetiredPackets.Add(B1Packet);
            B1Packet = null;
            ReadableB1 = null;
            ReadableB1SourcePermission = null;
        }
    }
    internal B1Commit WithB1Ownership(Func<B1Commit> commit)
    {
        lock (_b1Ownership) return IsCancelled || _disposed ? new(false, "owner_cancelled")
            : _b1CapabilityOwner == null ? commit() : _b1CapabilityOwner.WithBoundary(commit);
    }
    public RequestWaitStatus WaitStatus { get; } = new();
    internal bool StoryToolEnabled => !IsAutonomousImpulse && !IsCancelled && PreviousStoryArchive.CanSupply(RequestConfig)
        && PreviousStoryArchive.IsAvailable(RequestConfig);
    // A supplied work excerpt retains its live source/consent guard across every
    // continuation belonging to this request, including legacy recall paths.
    internal List<Func<bool>> StorySupplyChecks { get; } = new();
    internal void AddStorySupply(Func<bool> permission)
    {
        StorySupplyChecks.Add(permission);
        ReviewDerivationUntracked = true;
    }
    internal bool StorySupplyPermitted() => StorySupplyChecks.All(check => check());
    private int _memoResultContinuationStarted;
    internal bool TryBeginMemoResultContinuation() => !IsCancelled
        && Interlocked.CompareExchange(ref _memoResultContinuationStarted, 1, 0) == 0;
    public const string ScreenRequest = "<screen:request>";
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string UserEventId { get; }
    public DialogueGeneration Generation { get; }
    public int ReviewNoteMaxTokens { get; }
    private readonly bool _nativeToolsInitiallyEnabled;
    // Unlike individual offers, this route remains native for the entire request.
    internal bool NativeTranscriptGuaranteed => _nativeToolsInitiallyEnabled;
    public bool NativeTools => CanLeaveLine || CanUseEncounterText || CanInspectInterventions || _nativeToolsInitiallyEnabled || ScreenshotNative || CanStopReview || HasEmbodiedVerbHandlers;
    // This is the selected carrier, not permission to capture. Vision and the
    // one-attempt/cancellation guards still live in CanRequestScreen.
    public bool ScreenshotNative { get; private set; }
    public string ReviewMode { get; }
    internal ReviewHandoff? ReviewHandoff {get;set;}
    internal ReviewProcess? ReviewBudget {get;set;}
    internal bool ReviewHandoffSupplied {get;set;}
    internal List<string> ReviewSuppliedText {get;}=new();
    internal List<string> ReviewControlReceipts {get;}=new();
    internal string ReviewDataRoot {get;set;}="";
    internal string ReviewConfigRoot {get;set;}="";
    internal string ReviewSessionIdentity {get;set;}="";
    internal MemoryStore? ReviewStore {get;set;}
    internal PaperTraceStore? PaperTraces {get;set;}
    private string _reviewCurrentText = "";
    private bool _reviewDeclined;
    internal string ReviewCurrentText
    {
        get => _reviewCurrentText;
        set { _reviewCurrentText = value; _reviewDeclined = MemorySemantics.DeclinesArchiveRecall(value); }
    }
    // Only the fitted, registered return can establish supply. Neither a tool
    // attempt nor a successful HTTP response establishes a hit or understanding.
    internal LookupReceipt Lookup { get; private set; }
    internal void NoteLookup(ReviewToolOutcome outcome)
    {
        if (outcome.IsControlReceipt || (Lookup & LookupReceipt.Material) != 0) return;
        bool supplied = !outcome.InspectionBodiesOmitted && (
            outcome.OpenedFuture != null || outcome.OpenedTrail != null
            || outcome.LogicalMessage is { Status: "ok", PendingRead.IncludeOriginal: true }
            || outcome.LogicalMessage?.Pages.Any(p => p.BodyIncluded && p.Text.Length > 0) == true
            || outcome.ContextDiscovery?.Items.Any(i => i.Text.Length > 0) == true
            || outcome.GeneratedReply is { BodyText.Length: > 0 }
            || outcome.SourceViews?.Any(v => v.Text.Length > 0) == true
            || outcome.ThoughtRead?.Items.Any(i => i.Text.Length > 0) == true
            || outcome.DayArtifacts?.Items.Any(i => i.Text.Length > 0) == true
            || outcome.ChatHistory?.Items.Any(i => i.BodyIncluded && i.Text.Length > 0) == true
            || outcome.PaperRead?.Items.Any(i => i.Text.Length > 0) == true
            || outcome.RevisitRead?.Items.Any(i => i.Text.Length > 0) == true
            || outcome.B1Directory?.Items.Any(i => i.Text.Length > 0) == true
            || outcome.LegacyArchive?.Records.Any(i => i.Text.Length > 0) == true
            || outcome.ExperienceTraversal is { Entries.Count: > 0 } page
                && page.EntryStart < page.Graph.Nodes.Count && page.OffsetStart < page.Graph.Nodes[page.EntryStart].Body.Length);
        Lookup = (Lookup & ~LookupReceipt.Requested) | (supplied ? LookupReceipt.Material : LookupReceipt.Requested);
    }
    internal void NoteEncounter(LookupReceipt evidence) => Lookup |= evidence;
    internal bool ReviewSourcesPermitted(bool includeChatHistory=true)=>ReviewStore?.ReviewOutboundPermitted(this)!=false
        && (!includeChatHistory || ChatHistorySupplyPermitted());
    // A zero-record result can still supply its question or note. Actual supply,
    // rather than the number of original source records, owns revalidation.
    internal bool HasReviewSupply => ReviewHandoffSupplied || ReviewSuppliedText.Count > 0
        || ReviewSourceRecords.Count > 0;
    internal bool ReviewSupplyPermitted(bool includeChatHistory=true) => !HasReviewSupply
        || (ReviewToolEnabled && ReviewStore != null && ReviewSourcesPermitted(includeChatHistory));
    internal string HandoffContext {get;set;} = "";
    internal bool JoinReviewProcess(ReviewProcess process) => process.Join(this);
    internal Task<ReviewToolOutcome> StartReview(Func<Task<ReviewToolOutcome>> start)
    { lock(_b1Ownership) { Token.ThrowIfCancellationRequested(); return start(); } }
    internal ReviewProcess? WithReviewOwnership(Func<ReviewProcess?> start)
    {lock(_b1Ownership)return IsCancelled||_disposed?null:start();}
    // Called with owner ownership held, before taking a process/source lock.
    // Resolve live config/work checks now; publish only after the old grant and
    // every source are revalidated under their existing boundaries.
    internal (bool Required,Func<Func<bool>,bool> Commit) PrepareReviewReplacement(ReviewProcess previous,ReviewProcess next)
    {
        var original=ChatHistorySnapshots.ToArray();
        if(!original.Any(s=>s.UsesOperation(previous)))return(false,use=>use());
        var replacement=ReviewSourceSnapshot.ForReplacement(original,this,previous,next);
        var prepared=ReviewSourceSnapshot.PrepareUseMany(original);
        return(true,use=>prepared(()=>
        {
            if(IsCancelled||_disposed||!ChatHistorySnapshots.SequenceEqual(original))return false;
            next.InheritSources(replacement);
            if(!use())return false;
            ChatHistorySnapshots.Clear();
            if(replacement!=null)ChatHistorySnapshots.Add(replacement);
            return true;
        }));
    }
    public bool ReviewAuthorizedTurn { get; }
    public int ReviewCalls { get; private set; }
    public int ReconsiderCalls { get; private set; }
    public int ReviewRejectedCalls { get; private set; }
    public Dictionary<string, MemoryTurn> ReviewSourceRecords { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, List<ReviewMaterialView>> ReviewSourceViews { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> ReviewSourceVersions { get; } = new(StringComparer.Ordinal);
    // Only the original excerpts that enter a main-model tool message qualify.
    // Selection, a failed call with no returned records, temporary notes and
    // prior reasoning do not become selectable B1 source bodies here.
    internal bool RegisterReviewSupply(IReadOnlyList<MemoryTurn>? records, IReadOnlyList<ReviewMaterialView>? views,
        IReadOnlyList<DaySourceDependency>? versions)
    {
        lock (_b1Ownership)
        {
            if (IsCancelled || _disposed) return false;
            if (records == null || views == null) return true;
            if (views.Count > 0 && versions == null) return false;
            var selected = new Dictionary<string, MemoryTurn>(StringComparer.Ordinal);
            foreach (var turn in records)
            {
                string id = ReviewContext.ShortId(turn);
                if (selected.TryGetValue(id, out var duplicate) && duplicate.EventId != turn.EventId) return false;
                selected[id] = turn;
            }
            foreach (var view in views)
            {
                if (!selected.TryGetValue(view.Id, out var turn)) return false;
                string? version = versions!.FirstOrDefault(v => v.Kind == "utterance" && v.EventId == turn.EventId)?.Fingerprint;
                if (string.IsNullOrEmpty(version) || ReviewSourceVersions.TryGetValue(view.Id, out var previous) && previous != version) return false;
                string text = view.RawTextPreserved ? turn.Text : ReviewContext.Clean(turn.Text);
                if (view.TotalChars != text.Length || view.Offset < 0 || view.Offset > text.Length
                    || view.Text.Length > text.Length - view.Offset
                    || text.Substring(view.Offset, view.Text.Length) != view.Text) return false;
                if (ReviewSourceRecords.TryGetValue(view.Id, out var old)
                    && (old.EventId != turn.EventId || old.Text != turn.Text || old.Revision != turn.Revision
                        || old.Role != turn.Role || old.Origin != turn.Origin || old.DeliveryState != turn.DeliveryState)) return false;
            }
            foreach (var view in views)
            {
                if (!ReviewSourceRecords.ContainsKey(view.Id)) ReviewSourceRecords.Add(view.Id, selected[view.Id].Copy());
                ReviewSourceVersions[view.Id] = versions!.Single(v => v.Kind == "utterance" && v.EventId == selected[view.Id].EventId).Fingerprint;
                if (!ReviewSourceViews.TryGetValue(view.Id, out var supplied))
                    ReviewSourceViews.Add(view.Id, supplied = new());
                if (!supplied.Contains(view)) supplied.Add(view);
            }
            return true;
        }
    }
    // Set only when the review tool actually supplied eligible past provider reasoning
    // for this turn; the historical-thought boundary may then be relaxed for this turn.
    internal bool ReviewPriorThoughtSupplied { get; private set; }
    internal void MarkReviewPriorThoughtSupplied() => ReviewPriorThoughtSupplied = true;
    internal void ResetReviewPriorThoughtSupply() => ReviewPriorThoughtSupplied = false;
    public bool ReviewToolEnabled
    {
        get
        {
            if (_reviewDeclined || IsAutonomousImpulse && !ScopedParticipationRead)
                return false;
            string mode = ReviewContextModes.Normalize((ReviewHandoff?.Config(this) ?? _b1Config).ReviewContextMode);
            return mode != ReviewContextModes.Off && (mode == ReviewContextModes.OnDemand || ReviewAuthorizedTurn);
        }
    }
    internal string ReviewControlOperationId => !IsCancelled && ReviewStore!=null
        ? ReviewHandoff?.Cancellable(this,ReviewStore)?.Id??"" : "";
    internal bool CanStopReview => ReviewControlOperationId.Length>0;
    internal string ReviewResultOperationId
    {
        get
        {
            if (IsCancelled || !ReviewToolEnabled || ReviewStore == null) return "";
            var process = ReviewHandoff?.Find(this, ReviewStore);
            return process?.HasPermittedCompletedResult(ReviewStore, this) == true ? process.Id : "";
        }
    }
    public bool AnyNativeToolAvailable => CanLeaveLine || CanUseEncounterText || CanInspectInterventions || (ScreenshotNative && CanRequestScreen) || ReviewToolEnabled || CanStopReview || HasEmbodiedVerbHandlers;
    internal int RemainingHttpAttempts => Math.Min(TurnHttpLimit - HttpAttempts,
        ReviewBudget?.RemainingForMain(ActionCredits) ?? TurnHttpLimit);
    internal bool CanChooseNativeTool => RemainingHttpAttempts>1 && ReviewBudget?.AllowsNewSteps!=false;
    internal bool CanExecuteNativeTool => RemainingHttpAttempts>0 && ReviewBudget?.AllowsNewSteps!=false;
    public bool SourceEnvelope { get; private set; }
    public string SensoryTailText { get; set; } = "";
    public int SensoryConsumedSeq { get; set; }
    public CancellationToken Token { get; }
    public bool IsCancelled => Token.IsCancellationRequested;
    public bool ScreenRequested { get; private set; }
    public VisionImage? Frame { get; private set; }
    public bool FrameAccepted { get; private set; }
    public int HttpAttempts { get; private set; }
    // Null unless the native trial or isolated harness explicitly attaches it.
    internal DialogueWorkSession? WorkPrototype { get; set; }
    internal Func<bool>? WorkCarryPermission { get; set; }
    internal CarryPermissionChain? WorkCarryChain { get; set; }
    internal string[] CarriedTemporaryOperationIds { get; set; } = Array.Empty<string>();
    // Includes screenshot continuation and existing boundary/recall retries.
    public const int MaxHttpAttempts = 6;
    private readonly CancellationTokenSource _cancellation = new();
    private bool _disposed;
    private readonly Func<CancellationToken, Task<VisionImage>>? _capture;

    public DialogueRequest(BridgeConfig config, string userEventId,
        Func<CancellationToken, Task<VisionImage>>? capture = null, string? userText = null,
        string? modeOverride = null, string purpose = "dialogue", bool reviewAuthorized = false)
        : this(config, userEventId, capture, userText, modeOverride, purpose, reviewAuthorized, null) { }

    public DialogueRequest(BridgeConfig config, string userEventId,
        Func<CancellationToken, Task<VisionImage>>? capture, string? userText,
        string? modeOverride, string purpose, bool reviewAuthorized,
        SensoryRoutingHint? sensoryHint)
    {
        _b1Config = config;
        MethodCapability = config.MethodCapabilityOwner;
        // A request consumes a published configuration generation. Constructing
        // it must never publish a stale snapshot back into the live capability.
        MethodCapabilityGeneration = config.MethodCapabilityGeneration;
        _b1CapabilityOwner = config.B1CapabilityOwner;
        _b1CapabilityGeneration = config.B1CapabilityGeneration;
        _b1InitiallyEnabled = B1CapabilityOwner.Enabled(config);
        Token = _cancellation.Token;
        Generation = DialogueGeneration.Capture(config, userText, modeOverride, purpose, false, sensoryHint);
        ReviewNoteMaxTokens = Generation.Thinking && config.ReviewThinkingMaxTokens > 0
            ? Math.Clamp(config.ReviewThinkingMaxTokens, 256, DeepSeekModels.MaxThinkingTokens)
            : Math.Min(config.MaxTokens, 600);
        ReviewMode = ReviewContextModes.Normalize(config.ReviewContextMode);
        ReviewAuthorizedTurn = reviewAuthorized;
        ReviewCurrentText = userText ?? "";
        _nativeToolsInitiallyEnabled = config.DialogueNativeToolsEnabled || config.ExperimentalTemporaryExpressions || ReviewToolEnabled || config.SessionReadMethodsEnabled;
        ScreenshotNative = _nativeToolsInitiallyEnabled;
        // Historical speech has no authentic reasoning/tool transcript. Supply it
        // as attributed data rather than fabricating assistant protocol messages.
        SourceEnvelope = config.DialogueSourceEnvelopeEnabled || ScreenshotNative;
        UserEventId = userEventId;
        _capture = config.VisionEnabled && DeepSeekModels.AllowsImages(config) ? capture : null;
    }

    internal void SelectNativeCarrier()
    {
        // A stop-only handoff can become available after construction. Select
        // its carrier before building prompts and keep it for this transaction,
        // even if the old operation ends while the HTTP is in flight.
        if (!NativeTools) return;
        ScreenshotNative = true;
        SourceEnvelope = true;
    }

    public bool ScreenToolDeclared => !IsAutonomousImpulse && _capture != null && !IsCancelled;
    public bool CanRequestScreen => ScreenToolDeclared && !ScreenRequested;

    public bool TryBeginHttp(bool reviewExecution=false)
    {
        Token.ThrowIfCancellationRequested();
        if (HttpAttempts >= TurnHttpLimit) return false;
        if (ReviewBudget is { } process && !(reviewExecution
            ? process.BeginHttp(true) : process.BeginMainHttp(ActionCredits))) return false;
        HttpAttempts++;
        return true;
    }

    public async Task RequestScreenAsync()
    {
        Token.ThrowIfCancellationRequested();
        if (!CanRequestScreen) throw new InvalidOperationException("Screen request is unavailable.");
        ScreenRequested = true; // Failed capture also consumes the single attempt.
        try { Frame = await _capture!(Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { Frame = new VisionImage { CaptureOutcome = "capture_failed" }; }
        Token.ThrowIfCancellationRequested();
    }

    internal void ObserveModelResponse(bool imageAttached, ApiResponseDiagnostic response)
    {
        if (response.WebSocket == null) ObserveResponse(imageAttached, response.HttpStatus);
        else if (imageAttached && response.TerminalEvent == "response.completed") FrameAccepted = true;
    }

    public void ObserveResponse(bool imageAttached, int httpStatus)
    {
        if (imageAttached && httpStatus == 200) FrameAccepted = true;
    }

    public string ScreenContract()
    {
        if (ScreenshotNative)
            return !CanRequestScreen ? "[画面能力] 此次不能新申请截图。根据已经供给的材料继续交流；没有图时不假装看见。"
                : "[画面能力] 真需要看眼前的屏幕时可以看一次，对方不想让你看就别看。看完接着聊，没看清的地方留着。";
        if (CanRequestScreen)
            return "[可申请的画面] 本轮可以申请一次当前桌面截图。只有回答确实需要当前画面时才申请；"
                + "根据正在进行的交流理解‘这张’等指代，不按单个词触发。讨论截图机制、抽象看法，或玩家表示不要看时，不申请。"
                + "需要时本次只输出 " + ScreenRequest + "，不要附台词、动作或其他指令。程序取得画面或失败结果后会让你继续回答同一个问题；"
                + "申请不代表已经看见，也不需要让玩家重复问题。";
        return "[画面申请边界] 本次不能再次申请截图。只按实际供给回答；"
            + "画面不可用时可以自然说明，不要假装取得了画面，也不要求玩家重复整段问题。";
    }

    public string ApplyVisualContext(string context)
    {
        // ContextBuilder omits its own vision line for this request. Never
        // remove similarly labelled text from user records or retrieved material.
        var result = new StringBuilder(context).AppendLine();
        if (ScreenshotNative && ScreenToolDeclared && !ScreenRequested)
        {
            result.AppendLine("[视觉状态·请求开始时] 此时尚未附图；仅在玩家确实指向当前屏幕视觉画面时才调用 capture_current_screen"
                + "（顺承前文抽象话题、典故或隐喻感慨时无需取图）。历史描述不是当前图像，取得画面不等于理解正确。");
            return result.ToString().TrimEnd();
        }
        if (Frame is { DataUrl.Length: > 0 })
            result.AppendLine("[视觉状态] 应你刚才的申请，本次已附带新取得的桌面画面；截图时间="
                + Frame.CapturedAt.ToString("O")
                + "。这是取图时的画面，不保证与玩家发话时完全相同；画面里的莉莉丝是你本人。"
                + "继续回答原问题，只描述确实看清的部分。");
        else if (ScreenRequested)
            result.AppendLine("[视觉状态] 应你刚才的申请，程序尝试取图但没有取得可用画面；结果="
                + (Frame?.CaptureOutcome ?? "capture_failed")
                + "。本次没有图，不沿用旧图，不把失败说成已经看见。继续原来的交流。");
        else if (!ScreenToolDeclared && !CanRequestScreen)
            result.AppendLine("[视觉状态] 本次未启用屏幕截图（也没有摄像头），无实时桌面画面可申请；仅按文字、已附图片和已标明来源的历史交流，不对未见画面细节臆测。");
        else
            result.AppendLine("[视觉状态] 本次尚未附图，没有摄像头画面。需要看当前桌面时按本轮能力申请；"
                + "否则按文字和已标明来源的历史交流，不把先前描述当作当前画面。");
        return result.ToString().TrimEnd();
    }

    public VisualSupplyReceipt Receipt() => new(UserEventId,
        FrameAccepted ? "attached" : Frame is { DataUrl.Length: > 0 } ? "unconfirmed"
        : ScreenRequested ? "capture_unavailable" : "no_image",
        Frame?.CapturedAt ?? default, Frame?.Sha256 ?? "");

    public string ReviewContract() => ReviewToolEnabled
        ? ReviewContext.Contract(ReviewStore?.HasLegacyArchive == true, RequestConfig.ReviewContextSlimSchema,
            CanStartReviewRead && CanReadPreviousConversation)
        : CanStopReview ? "[已有回看操作的停止能力] 仅可用 review_context(mode=stop, operation_id="
            +ReviewControlOperationId+") 停止已有操作；不需要重新授权读取，不提供原材料，也不能read/reconsider/take。可继续普通回应。" : "";

    /// <summary>Per-user-turn review budget; every accepted tool call counts, even when it fails.</summary>
    public bool TryAcceptReviewCall(bool reconsider, out string rejection, ReviewToolArgs? step = null)
    {
        if (!ReviewToolEnabled || IsCancelled) { rejection = "disabled"; return false; }
        // A page found by the last read can still be opened once. No new
        // search, handoff, note, or extra HTTP allowance is granted here.
        bool received = !reconsider && step is { Mode: "read", IncludePriorThought: false, Offset: 0 }
            && step.OperationId.Length == 0 && step.SourceRefs.Count == 1
            && step.SourceRefs[0].Equals("#received", StringComparison.OrdinalIgnoreCase);
        bool located = !reconsider && CanFinishLocatedReview(step);
        bool finish = located || received && CanFinishPreviousReply || !reconsider && CanFinishReading(step);
        if (ReviewBudget is { } process)
        {
            if (!process.Accept(reconsider, out rejection, finish)) { ReviewRejectedCalls++; return false; }
            _previousReplyRequested |= received && PreviousReply != null;
            if (located && _locatedReview?.Earlier is {} pageStart) EarlierConversation = pageStart;
            ReviewCalls++;if(reconsider)ReconsiderCalls++;return true;
        }
        if (ReviewCalls >= ReadLimit && !finish)
        { ReviewRejectedCalls++; rejection = "limit_calls"; return false; }
        if (reconsider && ReconsiderCalls >= ReviewContext.MaxReconsiderPerTurn)
        { ReviewRejectedCalls++; rejection = "limit_reconsider"; return false; }
        // A read needs one HTTP for the continuation, a reconsider needs two
        // (review note plus continuation). Both share the existing attempt cap.
        int neededHttp = reconsider ? 2 : 1;
        if (HttpAttempts + neededHttp > MaxHttpAttempts)
        { ReviewRejectedCalls++; rejection = "http_budget"; return false; }
        _previousReplyRequested |= received && PreviousReply != null;
        if (located && _locatedReview?.Earlier is {} anchor) EarlierConversation = anchor;
        ReviewCalls++;
        if (reconsider) ReconsiderCalls++;
        rejection = "";
        return true;
    }

    public void Cancel() { lock (_b1Ownership) { ParticipationPrepared = null; WaitStatus.Complete(); if (!_disposed) _cancellation.Cancel(); } }
    public void Dispose()
    {
        lock (_b1Ownership)
        {
            if (_disposed) return;
            ParticipationPrepared = null;
            WaitStatus.Complete();
            _cancellation.Cancel();
            _cancellation.Dispose();
            _recallBase = _recallBoundary = "";
            VisibleArchiveCarrier = null;
            _mappedBlocks.Clear();
            ClearEarlierWords();
            PreparedPresentation = null;
            OpenedSpeech = null;
            _disposed = true;
        }
    }
}

internal sealed record VisualSupplyReceipt(string UserEventId, string Outcome,
    DateTimeOffset CapturedAt, string Sha256);

// Short-lived receipt cache; entries qualify only supplied original user events.
// No images or descriptions are stored here. Restart clears this cache.
internal sealed class VisualSupplyLedger
{
    private readonly Dictionary<string, VisualSupplyReceipt> _entries = new();
    public void Record(VisualSupplyReceipt receipt)
    {
        if (string.IsNullOrEmpty(receipt.UserEventId)) return;
        _entries[receipt.UserEventId] = receipt;
        while (_entries.Count > 64) _entries.Remove(_entries.Keys.First());
    }

    public string Describe(IReadOnlyList<MemoryTurn> supplied)
    {
        var matching = supplied.Where(t => t.Role == "user" && _entries.ContainsKey(t.EventId)).TakeLast(12).ToList();
        var visualTurns = matching.Where(t => _entries[t.EventId].Outcome != "no_image").TakeLast(6).ToList();
        if (visualTurns.Count == 0) return "";
        var b = new StringBuilder("[历史画面供给回执]\n以下只列出近期有取图或附图请求的发言供给，不证明看懂或记得细节，旧图本身没有在本次重新提供；其余已记录近期轮次均未附图，更早或未记录轮次情况未知。\n");
        foreach (var turn in visualTurns)
        {
            var receipt = _entries[turn.EventId];
            string text = turn.Text.Replace("\r", " ").Replace("\n", " ");
            if (text.Length > 80) text = text[..80] + "…";
            string outcome = receipt.Outcome switch
            {
                "attached" => "该轮附图请求已获接口响应；不等于视觉判断正确",
                "capture_unavailable" => "该轮取图未取得可用画面",
                "unconfirmed" => "该轮有取图，但附图请求是否被接收未确认",
                _ => "该轮未附图"
            };
            b.AppendLine("玩家原话（仅作对应线索）：" + System.Text.Json.JsonSerializer.Serialize(text, DialogueMaterialEnvelope.DataJson)
                + "；供给：" + outcome + "。");
        }
        return b.ToString();
    }
}
