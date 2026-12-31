using System;
using System.IO;
using System.Linq;

namespace LilithBridge;

// The question lives for one session. It is never part of the experiment's
// input, the public response record, or the prompts for independent retakes.
internal sealed record AnswerQuestion(SessionState.PrivateLine Note, string Input, string Request)
{
    // Set only on settlement. Never turn a control frame into a dialogue unit.
    internal string InputVersion { get; init; } = "";
    internal string ReplyVersion { get; init; } = "";
    internal ObservationEnd End { get; init; }
    internal string Emotion { get; init; } = "";
    internal AnswerConditions? Conditions { get; init; }
    internal bool HasSpeech => End is ObservationEnd.Displayed or ObservationEnd.Interrupted;

    // Only returned on a private read. An attempted action, displayed text
    // and the player's attention have different sources of evidence.
    internal string Handling => Describe(End, Emotion);
    internal static string Describe(ObservationEnd end, string emotion) => end switch
    {
        ObservationEnd.Submitted => $"只向游戏提交了表情 {emotion}，没有发气泡。画面有没有呈现、对方有没有看见，都无法确定。",
        ObservationEnd.Unconfirmed => $"尝试提交独立表情 {emotion}，程序没有收到提交成功的回执。没有发气泡。",
        ObservationEnd.NoDisplay => "程序没能完成这次回应，没有可核对的气泡显示记录。",
        ObservationEnd.Interrupted => "这次回应中断了。这里只列有显示记录的气泡。",
        _ => "下列气泡有显示记录，无法确定对方是否读过。"
    };
}

internal enum ObservationEnd { Displayed, Interrupted, NoDisplay, Submitted, Unconfirmed }

internal sealed partial class DialogueRequest
{
    internal const string AfterReply = "after_reply";
    internal const string EverydayId = "deepseek_conversation";
    internal bool ExploredReply { get; set; }
    internal bool ReadOwnQuestion { get; set; }
    internal bool SawEveryday { get; set; }
    internal bool SetAsideEveryday { get; private set; }
    internal AnswerQuestion? ObservingReply { get; private set; }
    internal AnswerQuestion? EarlierQuestion { get; private set; }
    internal bool QuestionSettled { get; set; }
    private bool _questionBound;
    private bool _offerLookBack;

    internal bool CanReadAnswerQuestion => CanHearAgain && SupportsPrivateLine && RequestConfig.InterventionInquiryEnabled
        && MemoryStore.ThreadsEnabled(RequestConfig) && ReviewStore != null && ReviewDataRoot == DataPaths.Root()
        && ReviewSessionIdentity == ReviewStore.ReviewSessionIdentity && (IsAutonomousImpulse || UserEventId.Length > 0);
    internal bool CanReflectOnReply => !IsAutonomousImpulse && CanInspectInterventions && CanReadAnswerQuestion;
    internal bool CanAskAfterReply => CanWriteFuture && Future == null
        && LineAtStart?.Value == null && !QuestionSettled
        && (CanReflectOnReply || IsAutonomousImpulse && ExploredReply && CanReadAnswerQuestion)
        // A speaker-specific history turn can inspect its surroundings without
        // binding the pending question. Do not offer to put a second one there.
        && ReviewStore!.QuestionSlotFree();

    // Binding precedes the first request. Retries, semantic refresh and tool
    // continuations use the same decision. It never transfers to a second answer.
    internal string PrepareAnswerQuestion(bool ordinarilyGuided)
    {
        if (!_questionBound)
        {
            _questionBound = true;
            try
            {
                if (ReviewStore != null)
                {
                    (ObservingReply, EarlierQuestion, _offerLookBack) = ReviewStore.BindAnswerQuestion(this);
                    SetAsideEveryday = ordinarilyGuided && ObservingReply?.Note.WithoutEveryday == true;
                }
            }
            catch { /* this optional observation cannot interrupt a conversation */ }
        }
        if (!_offerLookBack || !CanReflectOnReply || !CanStartReviewRead) return "";
        return "\n[私下] 你给自己留过一个问题。想看看程序当时怎么处理了那次回应，可用 review_context 的 "
            + (RequestConfig.ReviewContextSlimSchema ? "scope=back_then、ref=after_reply"
                : "mode=read、source_refs=[\"after_reply\"]") + "。question 写想核对的事，不填 query。";
    }

    // The locator is generic. Never insert the question or its result into a tool
    // definition. A quiet request may locate a previous observation without binding.
    internal bool CanLocateObservation => CanReadAnswerQuestion
        && (EarlierQuestion != null || IsAutonomousImpulse && ReviewStore!.HasObservation);

    internal AnswerQuestion? ReadableObservation()
    {
        if (!CanReadAnswerQuestion || ObservingReply != null) return null;
        // Solitude has no ordinary turn on which to bind a previous observation.
        if (IsAutonomousImpulse) EarlierQuestion ??= ReviewStore!.PeekFinishedQuestion(this);
        return EarlierQuestion is { } old && ReviewStore!.CanOpenAnswerQuestion(old, this) ? old : null;
    }

    internal AnswerQuestion? SelfQuestionFor(LogicalDialogueUnit question, LogicalDialogueUnit reply)
    {
        // Only an explicit read of the matching exchange can attach a
        // completed question in solitude. Never bind the next experiment.
        if (ReadableObservation() is not { HasSpeech: true } old || old.InputVersion != question.VersionFingerprint
            || !ReviewStore!.ObservationMatches(old, reply) || question.SessionId != ReviewSessionIdentity
            || reply.SessionId != ReviewSessionIdentity || question.AnchorEventId != old.Input
            || reply.SourceEventId != old.Input || reply.RequestId != old.Request) return null;
        return old;
    }

    internal bool SelfQuestionStillValid(string text) => CanReadAnswerQuestion && EarlierQuestion is { } old
        && old.Note.Text == text && ReviewStore!.CanOpenAnswerQuestion(old, this);
}

internal sealed partial class MemoryStore
{
    private SessionState.PrivateLine? _nextQuestion;
    private AnswerQuestion? _finishedQuestion;
    private bool _offerFinishedQuestion;

    private bool QuestionReadable(SessionState.PrivateLine line, DialogueRequest owner)
    {
        if (line.OriginSession != _sessionId || !owner.CanReadAnswerQuestion || !ReferenceEquals(owner.ReviewStore,this))
            return false;
        using var mention = ForWorkIn(owner);
        return PrivateSourcesAllowed(line, owner.RequestConfig)
            && PrivateLineSourceGuard.Evaluate(line, this, Path.Combine(_root, "LilithRoom")).Validity == PrivateLineValidity.Valid;
    }

    internal bool QuestionSlotFree()
    {
        lock (_experienceLock) return _nextQuestion == null;
    }

    internal bool HasObservation
    {
        get { lock (_experienceLock) return _finishedQuestion != null; }
    }

    internal AnswerQuestion? PeekFinishedQuestion(DialogueRequest owner)
    {
        lock (_experienceLock)
            return owner.IsAutonomousImpulse && _finishedQuestion is { } old && QuestionReadable(old.Note, owner) ? old : null;
    }

    internal bool CanOpenAnswerQuestion(AnswerQuestion old, DialogueRequest owner)
    {
        lock (_experienceLock)
            return ReferenceEquals(old, _finishedQuestion) && QuestionReadable(old.Note, owner);
    }

    // Called only for a verified ordinary player message. Don't defer a
    // cancelled or ineligible experiment to an unrelated future conversation.
    internal (AnswerQuestion? Active, AnswerQuestion? Earlier, bool Offer) BindAnswerQuestion(DialogueRequest owner)
    {
        if (owner.IsAutonomousImpulse) return (null, null, false);
        lock (_experienceLock)
        {
            var next = _nextQuestion;
            _nextQuestion = null;
            bool offer = _offerFinishedQuestion;
            _offerFinishedQuestion = false;
            if (next != null && next.Origin != owner.UserEventId && QuestionReadable(next, owner))
                return (new(next, owner.UserEventId, owner.Id), null, false);
            if (_finishedQuestion is not { } old || !owner.CanReflectOnReply)
                return (null, null, false);
            if (offer)
            {
                if (!QuestionReadable(old.Note, owner)) return (null, null, false);
                offer = IsLastQuestionExchange(owner, old);
            }
            return (null, old, offer);
        }
    }

    // The no-query hint says "last time". A newer exchange can have occurred
    // without binding a question. Leave the old one available by explicit lookup.
    private bool IsLastQuestionExchange(DialogueRequest owner, AnswerQuestion old)
    {
        if (!ExchangeReadAllowed(owner.ReviewCurrentText, owner.RequestConfig, false)) return false;
        using var mention = ForWorkIn(owner);
        using var native = BeginNativeDialogueRequest(owner.ReviewCurrentText, true, owner.RequestConfig);
        var units = CurrentLogicalMessageCatalog().Units;
        for (int i = units.Count - 1; i >= 0; --i)
        {
            var q = units[i];
            if (q.Role != "user" || q.Origin != "user" || q.AnchorEventId == owner.UserEventId) continue;
            if (q.AnchorEventId != old.Input || q.SessionId != _sessionId || q.VersionFingerprint != old.InputVersion) return false;
            var denied = SuppressedExperienceIds();
            if (!old.HasSpeech)
                return q.Members.All(t => IsConversationRecord(t) && IsRequestHistoryRecordAllowed(t, denied))
                    && (i + 1 == units.Count || units[i + 1].AnchorEventId == owner.UserEventId);
            if (i + 1 >= units.Count) return false;
            var reply = units[i + 1];
            return reply is { IsMessage: true, HeadKnown: true, HasGaps: false, Role: "assistant", Origin: "model" }
                && ObservationMatches(old, reply) && reply.SessionId == _sessionId
                && reply.RequestId == old.Request && reply.SourceEventId == old.Input
                && reply.FirstSequence == q.LastSequence + 1
                && q.Members.Concat(reply.Members).All(t => IsConversationRecord(t) && IsRequestHistoryRecordAllowed(t, denied));
        }
        return false;
    }

    internal void FinishAnswerQuestion(DialogueRequest owner, ApiResult result, BridgeConfig live) =>
        SettleAnswerQuestion(owner, result, live, interrupted: false);

    // A failed native submission or a stopped bubble queue can close the
    // observation privately. Neither can activate a new question.
    internal void FinishInterruptedObservation(ApiResult result, BridgeConfig live)
    {
        if (result.DialogueRequest is { IsAutonomousImpulse: false, ObservingReply: not null } owner
            && result.Response.Outcome == "accepted")
            SettleAnswerQuestion(owner, result, live, interrupted: true);
    }

    private void SettleAnswerQuestion(DialogueRequest owner, ApiResult result, BridgeConfig live, bool interrupted)
    {
        if (owner.QuestionSettled || result.IsAfterbeat || result.IsLocalFallback || owner.IsCancelled || result.Error.Length != 0
            || !ReferenceEquals(result.DialogueRequest, owner) || result.RequestId != owner.Id || result.SourceUserEventId != owner.UserEventId
            || owner.ObservingReply == null && owner.StagedLine?.When != DialogueRequest.AfterReply
                && !(owner.IsAutonomousImpulse && owner.ReadOwnQuestion)) return;
        owner.QuestionSettled = true;
        if (!live.InterventionInquiryEnabled || !ThreadsEnabled(live) || !live.PreviousSessionOnDemandEnabled
            || !owner.CanReadAnswerQuestion || !ReferenceEquals(owner.ReviewStore, this)) return;
        try
        {
            lock (_experienceLock)
            {
                // A private reading can start an observation, never count as its
                // answer. A completed reading needs no second reminder in chat.
                ObservationEnd end = ObservationEnd.Displayed;
                MemoryTurn? shown = null;
                if (owner.IsAutonomousImpulse)
                {
                    if (!owner.ExploredReply || !ExchangeReadAllowed("", live, true)
                        || owner.ObservingReply != null || owner.StagedLine?.WithoutEveryday == true
                        || !owner.DeliveryCompleted && !(result.ExplicitEmptyText && result.Response.Outcome == "accepted")) return;
                    if (owner.ReadOwnQuestion && ReferenceEquals(owner.EarlierQuestion, _finishedQuestion))
                        _offerFinishedQuestion = false;
                }
                else if (result.StandaloneEmotion.Length > 0 && result.Text.Length == 0 && result.Response.Outcome == "accepted")
                {
                    if (interrupted) end = ObservationEnd.Unconfirmed;
                    else if (owner.SettledWithoutReply && result.DeliveryOutcome == "expression") end = ObservationEnd.Submitted;
                    else return;
                }
                else
                {
                    shown = _history.FirstOrDefault(t => t.SessionId == _sessionId && t.Role == "assistant"
                        && t.Origin == "model" && t.DeliveryState == "delivered"
                        && t.SourceEventId == owner.UserEventId && HistoryBoundary.TryReplyBubble(t, out var id, out _)
                        && id == owner.Id);
                    if (interrupted) end = shown != null ? ObservationEnd.Interrupted : ObservationEnd.NoDisplay;
                    else if (shown == null || !owner.DeliveryCompleted) return;
                }
                if (owner.ObservingReply is { } observed)
                {
                    var catalog = CurrentLogicalMessageCatalog();
                    var input = catalog.FindByEvent(observed.Input);
                    var reply = shown == null ? null : catalog.FindByEvent(shown.EventId);
                    if (input is { Origin: "user", Role: "user" } && input.SessionId == _sessionId
                        && input.AnchorEventId == observed.Input && QuestionReadable(observed.Note, owner))
                    {
                        _finishedQuestion = observed with
                        {
                            InputVersion = input.VersionFingerprint, ReplyVersion = reply?.VersionFingerprint ?? "",
                            End = end, Emotion = result.StandaloneEmotion, Conditions = AnswerConditions.Capture(result)
                        };
                        _offerFinishedQuestion = true;
                    }
                }
                // She can leave another question without displacing this receipt
                // until the next observation reaches a terminal outcome.
                if (!interrupted && owner.StagedLine is { When: DialogueRequest.AfterReply } staged)
                {
                    var note = staged with { OriginSession = _sessionId, OriginRequest = owner.Id };
                    if (_nextQuestion == null && QuestionReadable(note, owner)) _nextQuestion = note;
                }
            }
        }
        catch { /* never retry a question on an unrelated answer */ }
    }
}
