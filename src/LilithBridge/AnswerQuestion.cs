using System;
using System.IO;
using System.Linq;

namespace LilithBridge;

// The question lives for one session. It is never part of the experiment's
// input, the public response record, or the prompts for independent retakes.
internal sealed record AnswerQuestion(SessionState.PrivateLine Note, string Input, string Request);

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
        && LineAtStart?.Value == null && ObservingReply == null && !QuestionSettled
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
        return "\n[私下] 上一次答话前你给自己留过一个问题。想连同当时的话一起翻看，可用 review_context 的 "
            + (RequestConfig.ReviewContextSlimSchema ? "scope=back_then" : "mode=read、source_refs=[\"back_then\"]")
            + "，不填 query。";
    }

    internal string? SelfQuestionFor(LogicalDialogueUnit question, LogicalDialogueUnit reply)
    {
        // Only an explicit read of the matching exchange can attach a
        // completed question in solitude. Never bind the next experiment.
        if (IsAutonomousImpulse && CanReadAnswerQuestion)
            EarlierQuestion ??= ReviewStore!.PeekFinishedQuestion(this, question.AnchorEventId, reply.RequestId);
        if (EarlierQuestion is not { } old || question.SessionId != ReviewSessionIdentity
            || reply.SessionId != ReviewSessionIdentity || question.AnchorEventId != old.Input
            || reply.SourceEventId != old.Input || reply.RequestId != old.Request) return null;
        return SelfQuestionStillValid(old.Note.Text) ? old.Note.Text : null;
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

    internal AnswerQuestion? PeekFinishedQuestion(DialogueRequest owner, string input, string request)
    {
        lock (_experienceLock)
            return owner.IsAutonomousImpulse && _finishedQuestion is { } old && old.Input == input
                && old.Request == request && QuestionReadable(old.Note, owner) ? old : null;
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
            if (q.AnchorEventId != old.Input || q.SessionId != _sessionId || i + 1 >= units.Count) return false;
            var reply = units[i + 1];
            var denied = SuppressedExperienceIds();
            return reply is { IsMessage: true, HeadKnown: true, HasGaps: false, Role: "assistant", Origin: "model" }
                && reply.SessionId == _sessionId && reply.RequestId == old.Request && reply.SourceEventId == old.Input
                && reply.FirstSequence == q.LastSequence + 1
                && q.Members.Concat(reply.Members).All(t => IsConversationRecord(t) && IsRequestHistoryRecordAllowed(t, denied));
        }
        return false;
    }

    internal void FinishAnswerQuestion(DialogueRequest owner, ApiResult result, BridgeConfig live)
    {
        if (owner.QuestionSettled || result.RequestId != owner.Id || result.SourceUserEventId != owner.UserEventId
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
                if (owner.IsAutonomousImpulse)
                {
                    if (!owner.ExploredReply || !ExchangeReadAllowed("", live, true)
                        || owner.ObservingReply != null || owner.StagedLine?.WithoutEveryday == true
                        || !owner.DeliveryCompleted && !(result.ExplicitEmptyText && result.Response.Outcome == "accepted")) return;
                    if (owner.ReadOwnQuestion && ReferenceEquals(owner.EarlierQuestion, _finishedQuestion))
                        _offerFinishedQuestion = false;
                }
                // No choice dialog, unshown draft or failed delivery is an answer.
                else if (!_history.Any(t => t.Role == "assistant" && t.Origin == "model" && t.DeliveryState == "delivered"
                    && t.SourceEventId == owner.UserEventId && HistoryBoundary.TryReplyBubble(t, out var id, out _)
                    && id == owner.Id)) return;
                if (owner.ObservingReply is { } observed)
                {
                    if (!QuestionReadable(observed.Note, owner)) return;
                    _finishedQuestion = observed;
                    _offerFinishedQuestion = true;
                }
                else if (owner.StagedLine is { When: DialogueRequest.AfterReply } staged)
                {
                    var note = staged with { OriginSession = _sessionId, OriginRequest = owner.Id };
                    if (_nextQuestion == null && QuestionReadable(note, owner)) _nextQuestion = note;
                }
            }
        }
        catch { /* never retry a question on an unrelated answer */ }
    }
}
