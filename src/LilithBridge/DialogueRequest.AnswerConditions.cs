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
    public string? PersonaSource { get; init; }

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
        return (PersonaSource == null ? "" : PersonaSource + "。") + style + page;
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

    internal AnswerConditions? AtAnswerDispatch(ApiResult envelope, string purpose, string wire)
    {
        if (!CanInspectInterventions || SharedTurn != null || UserEventId.Length == 0
            || purpose is not ("dialogue" or "dialogue:tool") || envelope.RequestId != Id
            || envelope.SourceUserEventId != UserEventId || PreparedPresentation is not { } p) return null;
        var sent = SentOpenedPage(wire);
        return new(p.EverydayStyle, SetAsideEveryday, sent)
        {
            PersonaSource = p.Words?.Persona,
            OpenedMatchedPage = sent == true ? _openedPageProof?.Matched : null
        };
    }
}
