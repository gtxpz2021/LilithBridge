using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class DeepSeekClient
{
    // One assistant message, one offer, a result for every id in the original
    // order. These are independent questions, not concurrent edits to a turn.
    // Only the normal parser can join or reserve a review; never do it twice.
    private static bool Observation(PendingNativeCall call) => call.Error.Length == 0 && call is
        { Kind: NativeToolKind.LilithRoom, RoomTool.Action: "inspect" }
        or { Kind: NativeToolKind.EncounterText, EncounterText.Action: "list_state" or "read_draft" or "read_kept" }
        or { Kind: NativeToolKind.InspectInterventions, Intervention.Action: "query_facts" or "query_objections" or "bubble_view" }
        or { Kind: NativeToolKind.Code, Code.Action: "list" or "read" or "look" };

    private static PendingNativeCall[]? ReadAlongside(JsonElement calls, JsonElement message, DialogueRequest owner,
        NativeToolOffer offer, out int main)
    {
        main = 0;
        if (calls.GetArrayLength() < 2 || !owner.RequestConfig.ReadOnlyToolBatchEnabled
            || !owner.CanExecuteNativeTool) return null;

        bool SingleReview(JsonElement item, bool draftOnly = false)
        {
            var fn = item.GetProperty("function");
            return fn.GetProperty("name").GetString() == ReviewContext.ToolName
                && offer.Review && owner.ReviewToolEnabled
                && ParseReviewArguments(fn.GetProperty("arguments").GetString()!, owner, out var args, out _)
                && args is { Mode: "read" or "discover" or "message" or "history", OperationId.Length: 0 }
                && (!draftOnly || args is { Mode: "read", SourceRefs.Count: 1, IncludePriorThought: false, Offset: 0 }
                    && args.SourceRefs[0].Equals("draft_context", StringComparison.OrdinalIgnoreCase));
        }

        // A review consumes the existing review allowance. It can share one
        // response only with a fixed, non-referential view of the same turn.
        static bool Fixed(PendingNativeCall? probe) => probe is
            { Kind: NativeToolKind.InspectInterventions } or
            { EncounterText.Action: "list_state" } or { Code.Action: "list" } or
            { Code: { Action: "read", Command: "#activity" or "#turn" or "#actions" or CellStudies.Art } }
            || probe?.Code is { Action: "read" } code && (code.Command.StartsWith("out/", StringComparison.Ordinal)
                || code.Command.StartsWith("#made",StringComparison.Ordinal)
                || code.Command.StartsWith("shelf/", StringComparison.Ordinal));

        PendingNativeCall? Candidate(JsonElement item)
        {
            string id = item.GetProperty("id").GetString()!;
            var fn = item.GetProperty("function");
            string args = fn.GetProperty("arguments").GetString()!;
            switch (fn.GetProperty("name").GetString())
            {
                case SystemInterventionInspector.ToolName when offer.InspectInterventions:
                    if (SystemInterventionInspector.TryParse(args, out _) is { } query
                        && (query.Action == "trace_words" ? owner.CanTraceWords
                            : owner.CanInspectInterventions && (query.Action is "query_facts" or "query_objections"
                                || query.Action=="bubble_view" && BubbleTrial.For(owner)!=null)))
                        return new(NativeToolKind.InspectInterventions, id, message, Intervention: query);
                    break;
                case LilithCode.Name when offer.Code && owner.CanCompute:
                    // No guessed handles acquired from a sibling's return value.
                    if (LilithCode.Parse(args, out _) is { Action: "list" or "read" or "look" } code
                        && (code.Action == "list" || code.Action == "look" && owner.Near || code.Command is "#activity" or "#turn" or "#actions" or CellStudies.Art or MixContour.Key or "#attachment" or "#page"
                            || owner.CodeResults.Contains(code.Command) || owner.HasFrameRef(code.Command)
                            || owner.HasHeldEdition(code.Command) || code.Command is "#web1" or "#web2"
                            || owner.IsWordInput(code.Command) || owner.LetterKeys.Contains(code.Command) || owner.ReadingKeys.Contains(code.Command) || owner.HasPointerKey(code.Command)
                            || !code.Command.StartsWith("#", StringComparison.Ordinal)))
                        return new(NativeToolKind.Code, id, message, Code: code);
                    break;
                case LilithRoomTool.ToolName when offer.LilithRoom && owner.UnifiedRoomHandler != null:
                    if (owner.SharedTurn == null && LilithRoomTool.TryParseForTurn(owner, args, out var room, out _)
                        && room is { Action: "inspect" })
                        return new(NativeToolKind.LilithRoom, id, message, RoomTool: room);
                    break;
                case EncounterTextTool.ToolName when offer.EncounterText && owner.CanUseEncounterText:
                    if (EncounterTextTool.TryParse(args, out _) is { Action: "list_state" or "read_draft" or "read_kept" } book
                        && owner.AcceptsEncounterAction(book.Action))
                        return new(NativeToolKind.EncounterText, id, message, EncounterText: book);
                    break;
            }
            return null;
        }

        // Both reads point at the same line already in hand. Neither can name
        // a result of the other. Keep history, web clippings and writes separate.
        if (calls.GetArrayLength() == 2 && owner.KeptEdition != null && owner.CanReadDraftConversation)
        {
            int page = calls[0].GetProperty("function").GetProperty("name").GetString() == EncounterTextTool.ToolName ? 0 : 1;
            if (Candidate(calls[page]) is { EncounterText: { Action: "read_kept", WithWeb: false } } kept
                && SingleReview(calls[1 - page], draftOnly: true))
            {
                main = 1 - page;
                return new[] { kept };
            }
        }

        // Validate the prefix against this offer, before any results land.
        // Stop at the first dependent call, mutation, or second review.
        // Bound one response independently of the total HTTP allowance.
        const int maxReads = 6;
        var reads = new List<PendingNativeCall>();
        bool reviewing = false;
        int previews = 0;
        for (int i = 0; i < Math.Min(calls.GetArrayLength(), maxReads); ++i)
        {
            if (Candidate(calls[i]) is { } item && (!reviewing || Fixed(item)))
            {
                // Directory metadata may share the exchange. Do not multiply
                // the per-response allowance for full-size inline media.
                if (item.Kind == NativeToolKind.LilithRoom && ++previews > 2) break;
                reads.Add(item);
            }
            else if (!reviewing && reads.All(Fixed) && SingleReview(calls[i]))
            {
                main = i;
                reviewing = true;
            }
            else break;
        }
        if (!reviewing && reads.Count != 0) reads.RemoveAt(0); // parsed as primary
        return reads.Count == 0 ? null : reads.ToArray();
    }

    private static IEnumerable<(PendingNativeCall Call, RejectedToolCall? Denied)> InModelOrder(PendingNativeCall main)
    {
        if (main.Alongside == null && main.RejectedExtras == null)
        {
            yield return (main, null);
            yield break;
        }
        int denied = 0;
        foreach (var raw in main.AssistantMessage.GetProperty("tool_calls").EnumerateArray())
        {
            var id = raw.GetProperty("id").GetString();
            if (main.Kind != NativeToolKind.RejectAll && main.Id == id) yield return (main, null);
            else if (main.Alongside?.FirstOrDefault(c => id == c.Id) is { } other) yield return (other, null);
            else if (main.RejectedExtras is { } refused && denied < refused.Count && refused[denied].Id == id)
                yield return (main, refused[denied++]);
            else throw new InvalidOperationException("Unaccounted tool call");
        }
    }
}
