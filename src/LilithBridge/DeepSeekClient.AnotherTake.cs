using System;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DeepSeekClient
{
    // Reuse the optional single reconsideration. The ordinary request may
    // already have received the rest of the story. This separate call gets
    // no query, tool menu, history, retrieved documents or past answer.
    private async Task<ReviewToolOutcome> AnotherTakeAsync(BridgeConfig config, DialogueRequest request,
        ReviewToolOutcome outcome, HistoryProjectionSummary projection, CancellationToken token, bool withoutPersona)
    {
        if (outcome.LogicalMessage is not { Then: { InputIndex: 0 } scene, ExchangeReply: not null } packet
            || outcome.SourceSnapshot is not {} sources) return outcome;
        var envelope = new ApiResult { RequestId = request.Id, DialogueRequest = request };
        var q = packet.Pages[0].Text;
        string? take = null;
        bool Allowed() => request.CanTakeAgain && (!withoutPersona || request.CanTakePlain && config.InterventionInquiryEnabled)
            && sources.IsPermitted();
        if (q.Length <= 2000 && Allowed())
        {
            string direction = (withoutPersona ? "" : config.PersonaPrompt.Trim() + Environment.NewLine) +
                "这是一次私下的试写。眼前只有对方这一句。按你今天的意思，接一句你想说的话就好。";
            if (HeardThen.Picked(packet.Pages[0].Unit)) direction += "这句是对方点选的，选项由你写。";
            string payload = ReviewPairPayload(config,request,direction,q);
            take = await SendCompletionAsync(config,config.Model,payload,"review","another_take",envelope,
                token,null,null,projection,sources).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (!Allowed())
            return ReviewProcess.Empty("unavailable","source_changed");
        packet = packet with { Then = scene with { Tried=true, WithoutPersona = withoutPersona,
            TrialModel = take != null && config.InterventionInquiryEnabled ? ModelReceipt.Capture(envelope) : null,
            NewTake = take == null ? null : ReviewContext.Truncate(ReviewContext.Clean(take), ReviewContext.MaxNoteChars) } };
        string json = packet.Json;
        return outcome with { Json=json, LogicalMessage=packet, ReadDataVersion=MemoryStore.SemanticTextHash(json),
            ModelRequests=take == null ? 0 : 1, PromptTokens=envelope.PromptTokens, CompletionTokens=envelope.CompletionTokens,
            ReasoningTokens=envelope.ReasoningTokens, PromptCacheHitTokens=envelope.PromptCacheHitTokens,
            PromptCacheMissTokens=envelope.PromptCacheMissTokens };
    }
}
