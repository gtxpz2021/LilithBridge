using System;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

// Bound at the point that renders the host's menu. Quoted text, a user's
// invented list and the animation catalog alone cannot authorize a gesture.
internal sealed record GestureMenu(string Pose, string Clothing, string Direct, string Line)
{
    internal bool Offers(string name) => Direct.Split(',').Any(x => x.Trim() == name);
}

internal sealed partial class DialogueRequest
{
    internal GestureMenu? GestureMenu { get; private set; }
    internal void BindGestureMenu(string pose, string clothing, string list)
    {
        int split = list.IndexOf('（');
        GestureMenu = new(pose, clothing, split < 0 ? list : list[..split], "[当前可用动作] " + list);
    }
    internal bool QuietReserved { get; set; }
    internal bool CanChooseQuiet => !IsCancelled && !QuietReserved && !DeliveryCompleted && !SettledWithoutReply
        && SharedTurn == null && StagedChoicePlan == null
        && (IsAutonomousImpulse ? PersonalTime : UserEventId.Length != 0);
}

internal sealed record QuietDecision(GestureMenu? Menu = null, string Name = "", string Rejection = "")
{
    internal bool Reserved { get; set; }
    internal string Outcome { get; set; } = "quiet";
}

internal sealed partial class ApiResult
{
    // Only attached to this final response, never copied to continuations.
    internal QuietDecision? QuietDecision { get; set; }
}

internal sealed partial class DeepSeekClient
{
    private static QuietDecision? ReadQuietDecision(ApiResult reply, string raw, string userText, GestureMenu? menu)
    {
        if (reply.Error.Length != 0 || reply.Response.Outcome != "accepted" || reply.IsLocalFallback
            || reply.IsAfterbeat || reply.FinalPublicDraft?.Selected == true || reply.MemoConfirmationProvided
            || NativeMemoReplySegments.AwaitingSettlement(reply)) return null;
        string frame = raw.Trim();
        if (frame.Length == 0 || LooksLikeReadAloudRequest(userText) && userText.Contains(frame, StringComparison.Ordinal))
            return null;
        bool action = reply.Action.Length != 0 || reply.Actions.Count > 0
            || frame.StartsWith("<action", StringComparison.OrdinalIgnoreCase);
        // A broken stand-alone opening tag is not a line of dialogue. Leave all
        // actual words, including quoted syntax and refusals, on the speech path.
        if (reply.Text.Length != 0)
        {
            if (frame.Length > 128 || !Regex.IsMatch(frame, @"(?i)^<\s*actions?\s*(?:[:=]\s*[a-z0-9_ -]*)?>?$",
                RegexOptions.CultureInvariant)) return null;
            reply.Text = "";
            return new(Rejection: "malformed_action");
        }
        string? name = null;
        if (frame[0] == '{')
        {
            try
            {
                using var doc = JsonDocument.Parse(frame);
                var obj = doc.RootElement;
                int count = obj.EnumerateObject().Count();
                bool empty = obj.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                    && text.GetString() == "" && reply.ExplicitEmptyText;
                if (empty && count == 1) return new();
                if (obj.TryGetProperty("action", out var field))
                {
                    action = true;
                    if (empty && count == 2 && field.ValueKind == JsonValueKind.String) name = field.GetString();
                }
                // Existing expression and paper channels have their own validators.
                else if (!action && reply.ExplicitEmptyText && !obj.TryGetProperty("emotion", out _)
                    && reply.NoteSupplement.Count == 0) return new(Rejection: "invalid_quiet_frame");
            }
            catch (JsonException)
            {
                if (reply.ExplicitEmptyText || action) return new(Rejection: "malformed_frame");
            }
        }
        else if (action && frame.Length <= 128)
        {
            var match = Regex.Match(frame, @"^<action:\s*([a-z][a-z0-9_]*)\s*>$", RegexOptions.CultureInvariant);
            if (match.Success) name = match.Groups[1].Value;
        }
        if (!action) return null;
        if (name == null || name.Length == 0 || name.Length > 64 || name != reply.Action
            || reply.Actions.Count != 0 || reply.NoteSupplement.Count != 0 || reply.Voice.Length != 0
            || reply.Animation.Length != 0 || reply.Emotion is not ("" or "neutral"))
            return new(Rejection: "mixed_or_invalid_action");
        if (menu == null || !menu.Offers(name)) return new(Rejection: "not_offered");
        if (!ActionCatalog.TryParseAllowedAction(name, out var parsed) || !ActionExecutor.IsQuietGesture(parsed))
            return new(Rejection: "not_a_gesture");
        return new(menu, name);
    }
}

internal sealed partial class BridgeController
{
    internal Func<string, bool>? QuietGestureForTests = null;

    [HideFromIl2Cpp]
    private bool TrySettleQuietDecision(ApiResult result)
    {
        if (result.QuietDecision is not { } decision || result.NativeLinkage != null
            || result.DialogueRequest is not { } owner) return false;
        if (decision.Reserved || owner.QuietReserved) return true;
        if (!owner.CanChooseQuiet || !IsCurrentDialogue(owner) || owner.Id != result.RequestId
            || owner.UserEventId != result.SourceUserEventId || owner.IsAutonomousImpulse != _proactiveRequest
            || result.Text.Length != 0 || result.Response.Outcome != "accepted" || result.Error.Length != 0
            || result.DeliveryOutcome.Length != 0) return false;

        // Reserve before entering the native boundary, including a synchronous
        // callback or an exception after it started. No queue or second attempt.
        decision.Reserved = owner.QuietReserved = true;
        string reason = decision.Rejection;
        if (reason.Length != 0) decision.Outcome = "quiet_rejected";
        else if (decision.Menu is { } menu)
        {
            bool entered = false;
            string Dispatch()
            {
                if (!IsCurrentDialogue(owner) || _endingSession || !MatchesConversationGeneration(result)
                    || result.SendPermission is { Allowed: false }) return "cancelled";
                if (!_config.ActionCapabilityEnabled || !owner.RequestConfig.ActionCapabilityEnabled) return "disabled";
                if (TemporaryOutputBlocksFinal || _listening || _aiSpeechActive || NativeBubblePresenter.HasPendingReply
                    || ActionDirector.NativeBusy(_sessionState)) return "busy";
                if (result.Action != decision.Name || !ActionCatalog.TryParseAllowedAction(decision.Name, out var action)
                    || !ActionExecutor.IsQuietGesture(action) || !ReferenceEquals(owner.GestureMenu, menu)) return "changed";
                if (ActionCapability.DescribePose(_sessionState) != menu.Pose || !ActionCapability.IsPoseSafe(action, _sessionState))
                    return "pose_changed";
                if (PersonaStateEngine.RepairsAction(new ApiResult { Action = decision.Name }, _sessionState, _config, out _))
                    return "coherence_guard";
                var cap = RuntimeActionCapabilityResolver.Resolve(action, menu.Pose, menu.Clothing);
                if (cap.Availability != ActionAvailability.Direct || string.IsNullOrEmpty(cap.NativeAnimation))
                    return "unavailable";
                if (!ActionExecutor.HasQuietMapping(menu, action, cap.NativeAnimation!)) return "live_mapping_unavailable";
                if (QuietGestureForTests is { } endpoint)
                {
                    entered = true;
                    return endpoint(decision.Name) ? "submitted" : "declined";
                }
                return ActionExecutor.SubmitQuietGesture(menu, action, cap.NativeAnimation!, () => entered = true);
            }
            try
            {
                bool allowed = result.TryUseSelection(() =>
                {
                    // The selection layer handles I/O errors as permission failures.
                    // Preserve the actual effect boundary even if the endpoint throws.
                    try { reason = Dispatch(); }
                    catch { reason = entered ? "unconfirmed" : "unavailable"; }
                    return true;
                });
                if (!allowed) reason = entered ? "unconfirmed" : "selection_changed";
            }
            catch { reason = entered ? "unconfirmed" : "unavailable"; }
            decision.Outcome = reason == "submitted" ? "quiet_action_submitted"
                : reason == "unconfirmed" ? "quiet_action_unconfirmed" : "quiet_action_skipped";
        }
        bool current = IsCurrentDialogue(owner) && MatchesConversationGeneration(result);
        NativeEventLog.Trace("dialogue.quiet_result", "mod", "system", "nonverbal response boundary",
            "request_id=" + owner.Id + ";attempt_id=" + result.Response.AttemptId
            + ";outcome=" + decision.Outcome + ";reason=" + reason + ";action=" + decision.Name
            + ";current=" + current);
        if (!current) return true;
        if (decision.Rejection.Length == 0 && _proactiveRequest && TrySettleProactiveSilence(result)) return true;
        result.DeliveryOutcome = decision.Outcome;
        owner.SettledWithoutReply = true;
        _requestPending = _proactiveRequest = false;
        _activeProactiveKind = "";
        _currentUserText = "";
        _sessionState.PendingIntent = "";
        _sessionState.MarkOpeningHandled();
        _memory.EndReflectionDelivery(owner.UserEventId, owner.Id, decision.Rejection.Length == 0 ? decision.Outcome : "failed", false);
        if (decision.Rejection.Length == 0)
        {
            SettlePrivateLine(result);
            CommitDeliveredRoomChanges(result);
        }
        return true;
    }
}
