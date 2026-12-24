namespace LilithBridge;

internal sealed partial class BridgeController
{
    private void FinishUndeliveredReply(ApiResult result, bool proactive)
    {
        if (result.DialogueRequest is { } finished) finished.SettledWithoutReply = true;
        _proactiveRequest = false;
        _activeProactiveKind = "";
        _memory.EndReflectionDelivery(result.SourceUserEventId, result.DialogueRequest?.Id ?? result.RequestId, "failed", false);
        NativeEventLog.Trace(proactive ? "api.proactive_error_suppressed" : result.Response.Outcome == "empty_visible_reply"
            ? "api.empty_reply_notice" : "api.transport_notice", "mod", "system", "reply failed; no character fallback",
            "request_id=" + result.RequestId + ";attempt_id=" + result.Response.AttemptId
            + ";transport_retry_count=" + result.PreviousTransportAttempts.Count + ";further_retry=false");
        if (proactive)
        {
            if (ReturnUnseenLine(result))
                NativeEventLog.Trace("continuity.self_line", "mod", "system", "no_first_response;eligible_after_cooldown");
            return;
        }
        string retryDraft = TransportFailurePresentation.Draft(result, _currentUserText);
        if (result.DialogueRequest is { ConsumedChoiceFeedback.Length: > 0 } failed)
            StageChoiceFeedbackForRetry(failed.ConsumedChoiceFeedback, retryDraft, failed.ConsumedChoiceKind);
        if (result.DialogueRequest?.SelectedManuscript is { } page && !_listening && !_historyWindow.IsOpen
            && !_inputField.HasPendingAttachment && result.DialogueRequest.SelectedPagePermitted())
        {
            _inputField.SetPendingAttachment(page.Attachment());
            if (page.GestureOnly && retryDraft == ManuscriptExcerpt.Gesture) retryDraft = "";
        }
        _inputField.StageReplyFailure(retryDraft, _listening || _historyWindow.IsOpen,
            TransportFailurePresentation.NoticeFor(result));
        if (!_historyWindow.IsOpen && NativeInput.IsGameForeground() && CanOpenReplyWindow()) OpenInput();
    }

    // Text-only policy shared by ordinary generation and result expression.
    // The caller retains request/response identity and applies operation facts
    // afterwards. Never re-enter ApplyAiResult from a result continuation.
    private ApiResult ApplyReplySafetyFallback(ApiResult result)
    {
        if (!_config.SafetyFallbackEnabled || !PrivacySafety.IsCrisis(result?.Text))
            return result!;
        NativeEventLog.Trace("safety.local_guard", "mod", "system",
            "crisis phrasing in reply replaced by a local supportive line");
        return new ApiResult
        {
            IsLocalFallback = true,
            Text = PrivacySafety.LocalSupportReply(),
            Emotion = "emoji_calm_1",
            LatencyMs = result?.LatencyMs ?? 0
        };
    }
}
