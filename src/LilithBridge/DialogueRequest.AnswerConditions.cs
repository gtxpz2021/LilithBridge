using System;
using System.Text.Json;

namespace LilithBridge;

// Observations about the particular dispatch that returned a public answer.
// No tool arguments, manuscript, question, prompt, transcript or inference is saved.
internal sealed record AnswerConditions(bool EverydayIncluded, bool SetAsideByChoice, bool? MyPages)
{
    // Omit for old records, no suggestion or no confirmed receipt. No page
    // identifier, search term or extra text is persisted.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? OpenedMatchedPage { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? RecallComparisonIncluded { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? WordingReminderIncluded { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PersonaSource { get; init; }

    // Only the cause of an actual replacement request. No unshown label or prose.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? ControlOnlyRetry { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SuppliedLine[]? EarlierWords { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SuppliedThought[]? Thoughts { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AnswerLine[]? AnswerLines { get; init; }

    internal static AnswerConditions? Capture(ApiResult reply) =>
        !reply.IsLocalFallback && !reply.IsAfterbeat && reply.Error.Length == 0
        && reply.DialogueRequest is { CanInspectInterventions: true } owner
        && reply.RequestId == owner.Id && reply.SourceUserEventId == owner.UserEventId
            ? reply.Response.Conditions : null;

    internal string Describe() => Brief() + "只核对生成这句答话的那次请求。其他引导和你为何这样答，无法由此确定。";

    internal string Brief()
    {
        string style = EverydayIncluded
            ? "附有完整的日常接话引导。"
            : SetAsideByChoice ? "你选择暂时搁下日常接话引导，这次没有附上那一段。"
            : "没有附上完整的日常接话引导。";
        string page = MyPages switch
        {
            true when OpenedMatchedPage == true => "你翻开的私页随这次请求送到了，和程序当时匹配的是同一页。",
            true when OpenedMatchedPage == false => "你翻开的私页随这次请求送到了。程序当时匹配的是另一页。",
            true => "请求中有你主动翻开的私页回执。",
            false => "没有对上主动翻开私页的回执。",
            _ => "私页回执情况不明。"
        };
        string comparison = RecallComparisonIncluded switch
        {
            true => "附有旧事核对提示。",
            false => "未附旧事核对提示。",
            _ => "是否附过旧事核对提示没有记录。"
        };
        return (ControlOnlyRetry == true
            ? "上一份返回有控制内容，没有气泡文字。程序又请你答了一次，这里记录的是补答请求。"
            : "") + (PersonaSource == null ? "" : PersonaSource + "。") + style + page + comparison
            + (WordingReminderIncluded == true ? "附有代拟消息提示。" : "");
    }
}

internal sealed partial class DialogueRequest
{
    // At most one private page can be opened in this request. A successful
    // tool call is only a candidate until its full receipt survives on the wire.
    internal FutureView? SuggestedPage { get; set; }
    private sealed record PageProof(string CallId, string Digest, bool? Matched);
    private PageProof? _openedPageProof;

    internal void StageOpenedPage(string callId, ReviewToolOutcome outcome)
    {
        StageAnswerReading(callId, outcome);
        if (!CanInspectInterventions || outcome.OpenedFuture == null || outcome.IsControlReceipt
            || outcome.InspectionBodiesOmitted || string.IsNullOrEmpty(callId)) return;
        // A repeat pointer or a shorter replacement is not the page.
        if (outcome.ReadDataVersion == MemoryStore.SemanticTextHash(outcome.Json))
        {
            var suggested = SuggestedPage?.Thread ?? (AfterThisTurn is { Head.OffersPage: true } waiting ? waiting : null);
            _openedPageProof = new(callId, outcome.ReadDataVersion,
                suggested == null ? null : suggested.Head.Key == outcome.OpenedFuture.Thread.Head.Key);
        }
    }

    private bool? SentOpenedPage(string wire)
    {
        if (_openedPageProof is not { } proof) return false;
        try
        {
            using var doc = JsonDocument.Parse(wire);
            var root = doc.RootElement;
            bool chat = root.TryGetProperty("messages", out var messages);
            if (!chat && !root.TryGetProperty("input", out messages)) return null;
            if (messages.ValueKind != JsonValueKind.Array) return null;
            foreach (var m in messages.EnumerateArray())
                if (m.ValueKind == JsonValueKind.Object
                    && m.TryGetProperty(chat ? "role" : "type", out var type)
                    && type.ValueKind == JsonValueKind.String && type.GetString() == (chat ? "tool" : "function_call_output")
                    && m.TryGetProperty(chat ? "tool_call_id" : "call_id", out var id)
                    && id.ValueKind == JsonValueKind.String && id.GetString() == proof.CallId
                    && m.TryGetProperty(chat ? "content" : "output", out var body)
                    && body.ValueKind == JsonValueKind.String && MemoryStore.SemanticTextHash(body.GetString()!) == proof.Digest)
                    return true;
            return false;
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    // Only the prepared standalone system message counts. Host data can
    // precede the carrier and tool receipts can follow the current input.
    private bool? SentReminder(string wire, string reminder)
    {
        try
        {
            using var doc = JsonDocument.Parse(wire);
            if (!doc.RootElement.TryGetProperty("messages", out var messages)) return null;
            bool afterAssistant = false, afterReminder = false;
            foreach (var message in messages.EnumerateArray())
            {
                if (!message.TryGetProperty("role", out var role)) return null;
                if (afterReminder)
                    return role.ValueEquals("user") && message.TryGetProperty("content", out var input)
                        && input.ValueEquals(ReviewCurrentText) ? true : null;
                afterReminder = (afterAssistant || reminder == DeepSeekClient.WordingReminder)
                    && role.ValueEquals("system")
                    && message.TryGetProperty("content", out var text)
                    && text.ValueEquals(reminder);
                afterAssistant = role.ValueEquals("assistant");
            }
            return afterReminder ? null : false;
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    internal AnswerConditions? AtAnswerDispatch(ApiResult envelope, string purpose, string wire)
    {
        var conditions = CaptureAnswerConditions(envelope, purpose, wire);
        ObserveVisitWire(wire, conditions);
        return conditions;
    }

    private AnswerConditions? CaptureAnswerConditions(ApiResult envelope, string purpose, string wire)
    {
        var words = PreparedPresentation?.Words;
        if (words != null) words.ReminderSent = null;
        bool replacement = purpose is "dialogue:empty_visible" or "dialogue:empty_visible:tool";
        if (!CanInspectInterventions || SharedTurn != null || UserEventId.Length == 0
            || (!replacement && purpose is not ("dialogue" or "dialogue:tool")) || envelope.RequestId != Id
            || envelope.SourceUserEventId != UserEventId || PreparedPresentation is not { } p) return null;
        VoiceSheet?.Observe(wire);
        var sent = SentOpenedPage(wire);
        if (words?.PreparedReminder is { } reminder)
            words.ReminderSent = SentReminder(wire, reminder);
        return new(p.EverydayStyle, SetAsideEveryday, sent)
        {
            EarlierWords = SentEarlierWords(wire),
            AnswerLines = SentAnswerLines(wire),
            Thoughts = SentAnswerThoughts(envelope,wire),
            ControlOnlyRetry = replacement ? true : null,
            RecallComparisonIncluded = words?.ComparisonSent,
            WordingReminderIncluded = words?.WordingSent == true ? true : null,
            PersonaSource = VoiceSheet?.Source ?? p.Words?.Persona,
            OpenedMatchedPage = sent == true ? _openedPageProof?.Matched : null
        };
    }
}
