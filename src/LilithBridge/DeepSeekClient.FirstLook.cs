using System;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    // Kept across local base reconstruction, never sent as a player turn,
    // a public item, a review verdict or a future instruction.
    internal string? FirstLookMaterial { get; set; }
    internal bool BindFirstLookPage(FutureView view, ReviewSourceSnapshot snapshot)
    {
        lock (_b1Ownership)
        {
            if (IsCancelled || _disposed || Future != null) return false;
            TakeFuture(view);
            ChatHistorySnapshots.Add(snapshot);
            return true;
        }
    }
}

internal sealed partial class DeepSeekClient
{
    // Unlike a retrospective "another take", select her page before any
    // generation sees this exchange. The full ordinary packet still follows.
    // No second model, task queue, inferred method, or new HTTP allowance.
    private async Task<ApiResult?> FirstLookAsync(BridgeConfig config, DialogueRequest request,
        ApiResult main, MemoryStore? store, MemoryTurn? input, CancellationToken token)
    {
        if (request.FirstLookMaterial != null || request.HttpAttempts != 0 || request.RemainingHttpAttempts < 2
            || !request.CanSeekFuture || request.IsAutonomousImpulse || request.SharedTurn != null
            || request.ReviewBudget != null || config.IsLocal || config.IsOpenAI
            || store == null || !ReferenceEquals(store, request.ReviewStore)
            || input == null || UtteranceAttribution.GestureKind(input) != null
            || request.OpenFirstLook() is not { } view) return null;

        // A creator's selection notice belongs with the full packet. Never
        // strip it or claim to have separated the answer when it is present.
        CaptureSelection(config, main, store);
        if (main.SelectionSnapshot?.Notice.Length > 0) return null;

        bool Current() => request.CanReadPreviousConversation && !request.IsCancelled
            && request.ViewPermitted?.Invoke(view) == true && store.IsCurrentRequestUserSource(input);
        var snapshot = new ReviewSourceSnapshot(config, request, store, input.Text, Array.Empty<MemoryTurn>(),
            Array.Empty<MethodSource>(), null, checkPage: Current);
        if (!snapshot.IsPermitted()) return null;
        var leaf = view.Thread.Head;
        string direction = config.PersonaPrompt.Trim() + Environment.NewLine
            + "[你先前选的读法 · 仅这一次] 先单看眼前这句，再翻回平常的材料。"
            + "想留给此刻的自己什么，直接写几句。只在本轮传给自己，不进气泡。也可以只回「翻开」。"
            + "下面是你当时的原话，不必照办。\n"
            + ReviewContext.Serialize(new { 当时 = leaf.WrittenAt.ToLocalTime(), 写给自己 = leaf.Text });
        var attempt = new ApiResult();
        attempt.CopyRequestFrom(main);
        string payload = ReviewPairPayload(config, request, direction, input.Text);
        string? answer = await SendCompletionAsync(config, config.Model, payload, "review", "first_look",
            attempt, token, reviewSources: snapshot).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (answer == null) return attempt;
        if (!snapshot.IsPermitted() || !Current() || !request.BindFirstLookPage(view, snapshot))
        {
            attempt.Error = "First reading source changed";
            attempt.Response.Outcome = "review_source_changed";
            return attempt;
        }
        string first = ReviewContext.Truncate(answer.Trim(), ReviewContext.MaxNoteChars);
        bool pass = first is "" or "翻开" or "翻开。" or "「翻开」";
        request.FirstLookMaterial = "[私下 · 刚才先读了眼前这句，现已回到平常的材料] "
            + "先前只带着角色设定和你给自己写的读法。下面是你的文字，没发给对方。"
            + "想查以前聊过什么可用 archive_search，查自己留下的想法用 my_thoughts。"
            + (leaf.KeptDraft != null && request.CanUseEncounterText ? "这页夹的稿可用 encounter_text 的 read_kept 翻。" : "")
            + "\n" + ReviewContext.Serialize(new { 留页时间 = leaf.WrittenAt.ToLocalTime(), 当时写下的 = leaf.Text,
                刚才留给自己的 = pass ? null : first, 直接翻开 = pass });
        return attempt;
    }
}
