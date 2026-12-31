using System;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    internal bool QuietExpressionTime { get; init; }
    internal bool CanRespondWithExpression => RequestConfig.ActionCapabilityEnabled && !IsCancelled
        && SharedTurn == null && StagedChoicePlan == null
        && !DeliveryCompleted && !SettledWithoutReply
        && (IsAutonomousImpulse ? PersonalTime && QuietExpressionTime : UserEventId.Length > 0);
}

internal sealed partial class ApiResult
{
    // A request to dispatch one native expression. Never words, a draft or a speech receipt.
    internal string StandaloneEmotion { get; set; } = "";
}

internal sealed partial class DeepSeekClient
{
    private static readonly string[] StandaloneNames = RuntimeProtocol.EmotionNames.Split('/');

    // Require the whole original frame, before stripping any action, note or prose.
    // An emotion that happened to survive sanitization cannot authorize a silent turn.
    private static string ReadStandaloneEmotion(ApiResult reply, string raw, string userText)
    {
        if (reply.Error.Length != 0 || reply.Response.Outcome != "accepted" || reply.Text.Length != 0
            || reply.Emotion.Length == 0 || reply.Emotion == "neutral" || reply.FinalPublicDraft?.Selected == true
            || reply.IsAfterbeat || reply.IsLocalFallback || reply.MemoConfirmationProvided
            || reply.NoteSupplement.Count != 0 || reply.Actions.Count != 0 || reply.Action.Length != 0) return "";
        string frame = raw.Trim();
        if (frame.Length > 128 || frame.Length == 0
            || LooksLikeReadAloudRequest(userText) && userText.Contains(frame, StringComparison.Ordinal)) return "";
        string? value;
        if (frame[0] == '{')
        {
            try
            {
                using var doc = JsonDocument.Parse(frame);
                var obj = doc.RootElement;
                if (obj.EnumerateObject().Count() != 2 || !obj.TryGetProperty("text", out var body)
                    || body.ValueKind != JsonValueKind.String || body.GetString() != ""
                    || !obj.TryGetProperty("emotion", out var emotion) || emotion.ValueKind != JsonValueKind.String) return "";
                value = emotion.GetString();
            }
            catch (JsonException) { return ""; }
        }
        else
        {
            var tag = Regex.Match(frame, @"^<emotion:\s*([a-zA-Z0-9_]+)\s*>$", RegexOptions.CultureInvariant);
            if (!tag.Success) return "";
            value = tag.Groups[1].Value;
        }
        if (value != reply.Emotion) return "";
        string name = ActionCatalog.NormalizeEmotion(value);
        return StandaloneNames.Contains(name, StringComparer.Ordinal) ? name : "";
    }
}

internal sealed partial class BridgeController
{
    internal Func<string, bool>? ExpressEmotionForTests = null;
    [HideFromIl2Cpp]
    internal bool TrySettleExpression(ApiResult result)
    {
        if (result.StandaloneEmotion.Length == 0 || result.DeliveryOutcome.Length != 0 || result.Text.Length != 0
            || result.Response.Outcome != "accepted" || result.Error.Length > 0 || result.NativeLinkage != null
            || !_config.ActionCapabilityEnabled || TemporaryOutputBlocksFinal || result.SendPermission is { Allowed: false }
            || result.DialogueRequest is not { CanRespondWithExpression: true } owner || !IsCurrentDialogue(owner)
            || owner.Id != result.RequestId || owner.UserEventId != result.SourceUserEventId
            || owner.IsAutonomousImpulse != _proactiveRequest || !result.RequestSourcesPermitted()) return false;
        bool attempted = false;
        bool sent = result.TryUseSelection(() =>
        {
            attempted = true;
            return ExpressEmotionForTests?.Invoke(result.StandaloneEmotion)
                ?? ActionExecutor.TryStandaloneEmotion(result.StandaloneEmotion);
        });
        if (!sent)
        {
            if (attempted)
            {
                _memory.RememberUnspoken(result, _config, ObservationEnd.Unconfirmed);
                _memory.FinishInterruptedObservation(result, _config);
            }
            return false;
        }
        if (_proactiveRequest) return TrySettleProactiveSilence(result);
        result.DeliveryOutcome = "expression";
        owner.SettledWithoutReply = true;
        _requestPending = false;
        _currentUserText = "";
        _sessionState.PendingIntent = "";
        _sessionState.MarkOpeningHandled();
        _memory.EndReflectionDelivery(result.SourceUserEventId, owner.Id, "expression_submitted", false);
        _memory.RememberUnspoken(result, _config, ObservationEnd.Submitted);
        SettlePrivateLine(result);
        CommitDeliveredRoomChanges(result);
        NativeEventLog.Trace("dialogue.expression", "mod", "system", "native expression dispatched without speech",
            "request_id=" + result.RequestId);
        return true;
    }
}
