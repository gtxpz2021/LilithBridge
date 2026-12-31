using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed record LiveTailMessage(string Role, string Content)
{
    internal int TurnCount { get; init; } = 1;
}

internal sealed record HybridTailSplit(
    IReadOnlyList<ProjectedHistoryTurn> EnvelopeHistory,
    IReadOnlyList<ProjectedHistoryTurn> TailTurns)
{
    internal IReadOnlyList<LiveTailMessage> LiveTailMessages { get; } = Coalesce(TailTurns);
    internal string? SeparateDelivery { get; init; }

    // A coalesced assistant slot alone says nothing about who it answered.
    internal bool FollowsDisplayedExchange(MemoryTurn current)
    {
        if (TailTurns.Count < 2 || TailTurns[^2].Role != "user" || TailTurns[^1].Role != "assistant")
            return false;
        var question = TailTurns[^2].Records;
        var answer = TailTurns[^1].Records;
        return question.Count == 1 && question[0] is { Origin: "user", DeliveryState: "received", EventId.Length: > 0 } q
            && q.SessionId.Length > 0 && q.SessionId == current.SessionId
            && answer.Count > 0 && answer.All(r => r is { Origin: "model", DeliveryState: "delivered" }
                && r.SessionId == q.SessionId && r.SourceEventId == q.EventId);
    }

    // Adjacent player submissions can straddle an expression, an interrupted
    // response or a change of mind. A newline inside one submission is different.
    // Keep a single mapping for both B1 locators and local assistant work.
    internal static IReadOnlyList<LiveTailMessage> Coalesce(IEnumerable<ProjectedHistoryTurn> turns)
    {
        var result = new List<LiveTailMessage>();
        foreach (var turn in turns)
        {
            if (result.Count > 0 && turn.Role == "assistant" && result[^1].Role == turn.Role)
                result[^1] = new(turn.Role, result[^1].Content + "\n" + turn.Text) { TurnCount = result[^1].TurnCount + 1 };
            else
                result.Add(new(turn.Role, turn.Text));
        }
        return result;
    }
}

internal sealed partial class DeepSeekClient
{
    private readonly object _liveTailAnchorLock = new();
    private string _unboundTailAnchor = "";

    private HybridTailSplit SplitHybridTail(
        IReadOnlyList<ProjectedHistoryTurn> turns,
        BridgeConfig config,
        MemoryStore? historyOwner,
        bool eligibleContext)
    {
        if (!eligibleContext || turns.Count == 0)
            return new(turns, Array.Empty<ProjectedHistoryTurn>());

        string arrMode = (config.HistoryArrangementMode ?? "hybrid").Trim().ToLowerInvariant();
        // A displayed initiative can be the latest thing she actually said.
        // Keep it in its own assistant slot, never joined to the earlier reply.
        // The source of the opportunity stays outside her utterance.
        if (arrMode == "preserve_turns" && config.InterventionInquiryEnabled
            && IsLiveTailEligibleTurn(turns[^1])
            && UtteranceAttribution.DisplayedOpportunity(turns[^1].Records) is { } opportunity)
        {
            var last = turns[^1];
            var at = last.Records[^1].Timestamp;
            string when = at == default ? "" : at.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + " ";
            return new(turns.Take(turns.Count - 1).ToArray(), new[] { last })
            {
                SeparateDelivery = "[后接第1条] " + when + "你单独说过的原话，已在对话框显示。对方是否看见未知。" + opportunity
            };
        }
        if (turns.Count < 2) return new(turns, Array.Empty<ProjectedHistoryTurn>());

        int eligibleStart = turns.Count;
        // A later initiative must not get spliced into the previous answer as a
        // second paragraph. Keep its scheduling receipt outside assistant text.
        while (eligibleStart > 0 && IsLiveTailEligibleTurn(turns[eligibleStart - 1])
            && !(config.InterventionInquiryEnabled
                && UtteranceAttribution.DisplayedOpportunity(turns[eligibleStart - 1].Records) != null))
            eligibleStart--;

        if (turns.Count - eligibleStart < 2)
            return new(turns, Array.Empty<ProjectedHistoryTurn>());

        if (arrMode == "preserve_turns")
        {
            int startIdx = eligibleStart;
            while (startIdx < turns.Count && turns[startIdx].Role != "user")
                startIdx++;
            if (startIdx < turns.Count && turns.Skip(startIdx + 1).Any(t => t.Role == "assistant"))
            {
                return new(turns.Take(startIdx).ToArray(), turns.Skip(startIdx).ToArray());
            }
        }
        else if (arrMode == "ondemand_older")
        {
            int startIdx = Math.Max(eligibleStart, turns.Count - 4);
            while (startIdx < turns.Count && turns[startIdx].Role != "user")
                startIdx++;
            if (startIdx < turns.Count && turns.Skip(startIdx + 1).Any(t => t.Role == "assistant"))
            {
                return new(Array.Empty<ProjectedHistoryTurn>(), turns.Skip(startIdx).ToArray());
            }
        }

        bool IsValidSplit(int idx)
        {
            if (idx < eligibleStart || idx >= turns.Count) return false;
            if (turns[idx].Role != "user") return false;
            for (int j = idx + 1; j < turns.Count; j++)
                if (turns[j].Role == "assistant") return true;
            return false;
        }

        const int targetTail = 6;
        const int minTail = 4;
        int stride = Math.Max(0, config.PromptCacheHistoryStride);
        int maxTail = stride > 1 ? targetTail + Math.Clamp(stride, 2, 8) : targetTail;

        int PickDefaultSplit()
        {
            int eligibleCount = turns.Count - eligibleStart;
            int best = -1;
            int bestScore = int.MaxValue;
            for (int i = eligibleStart; i < turns.Count; i++)
            {
                if (!IsValidSplit(i)) continue;
                int len = turns.Count - i;
                if (len > maxTail) continue;
                bool meetsMin = len >= minTail || eligibleCount < minTail;
                int score = (meetsMin ? 0 : 1000) + Math.Abs(len - targetTail);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }
            return best;
        }

        static string FirstEventId(ProjectedHistoryTurn entry) =>
            entry.Records.Count > 0 ? entry.Records[0].EventId : entry.Record?.EventId ?? "";

        int splitIdx = -1;
        lock (_liveTailAnchorLock)
        {
            string anchorId = historyOwner != null
                ? historyOwner.GetLiveTailAnchorEventId()
                : _unboundTailAnchor;

            if (stride > 1 && anchorId.Length > 0)
            {
                for (int i = eligibleStart; i < turns.Count; i++)
                {
                    if (FirstEventId(turns[i]) != anchorId) continue;
                    int len = turns.Count - i;
                    bool meetsMin = len >= minTail || turns.Count - eligibleStart < minTail;
                    if (IsValidSplit(i) && len <= maxTail && meetsMin)
                        splitIdx = i;
                    break;
                }
            }

            if (splitIdx < 0)
            {
                splitIdx = PickDefaultSplit();
                if (splitIdx < 0) return new(turns, Array.Empty<ProjectedHistoryTurn>());
                string nextAnchor = FirstEventId(turns[splitIdx]);
                if (historyOwner != null)
                    historyOwner.SetLiveTailAnchorEventId(nextAnchor);
                else
                    _unboundTailAnchor = nextAnchor;
            }
        }

        return new(turns.Take(splitIdx).ToArray(), turns.Skip(splitIdx).ToArray());
    }

    private static bool IsLiveTailEligibleTurn(ProjectedHistoryTurn entry) =>
        entry.Role is "user" or "assistant"
        // A plain role=user message would lose who composed the option.
        && UtteranceAttribution.SingleInputSource(entry.Records) == null
        && !DialogueMaterialEnvelope.IsNativeTurnRecords(entry.Records)
        && !DialogueMaterialEnvelope.IsLocalFallbackTurnRecords(entry.Records)
        && UtteranceAttribution.Reported(entry.Role, entry.Text) == null
        && !(entry.Coverage != null && entry.Coverage.Contains("missing", StringComparison.Ordinal))
        && !string.IsNullOrWhiteSpace(entry.Text)
        && !entry.Text.StartsWith("[程序提供的近期对话与背景", StringComparison.Ordinal)
        && !ContainsB1Context(entry.Text);

    private static void ValidateSceneBodyReferences(DialogueRequest? request, string context,
        IReadOnlyList<RequestSourceBody> actualBodies)
    {
        if (request == null) return;
        foreach (var reference in request.SceneBodyReferencesFor(context))
        {
            var matches = actualBodies.Where(body => body.Qualified && reference.Qualified
                && body.EventId == reference.EventId && body.Kind == reference.Kind
                && body.Text == reference.Text && body.Role == reference.Role
                && body.Origin == reference.Origin && body.DeliveryState == reference.DeliveryState
                && body.Sha256 == reference.Sha256 && body.TextStart == reference.TextStart
                && body.Chars == reference.Chars
                && body.Location.StartsWith("history[", StringComparison.Ordinal)).ToArray();
            if (matches.Length != 1)
                throw new SemanticMaterialException("source_body_reference_changed");
        }
    }

    // Locations are inside the actual source-envelope data message; character
    // ranges are UTF-16, matching the programme's immutable displayed strings.
    // This is deliberately not a map of the wider discovery/permission footprint.
    internal static IReadOnlyList<RequestSourceBody> SourceEnvelopeBodies(
        IEnumerable<ProjectedHistoryTurn> outgoingHistory, MemoryTurn? currentUser,
        string actualCurrentText, bool sourceEnvelope)
    {
        if (!sourceEnvelope) return Array.Empty<RequestSourceBody>();
        var bodies = new List<RequestSourceBody>();
        int index = 0;
        foreach (var entry in outgoingHistory)
        {
            bool current = currentUser != null && entry.Record?.EventId == currentUser.EventId
                && entry.Role == "user" && MemoryStore.Clean(entry.Text) == MemoryStore.Clean(actualCurrentText);
            if (current) continue;
            // Fail closed on a projection that transforms/inserts any text. A
            // reference must resolve to the exact source body, not an approximation.
            if (entry.Text == string.Concat(entry.Records.Select(t => t.Text)))
            {
                int start = 0;
                foreach (var record in entry.Records)
                {
                    bodies.Add(new RequestSourceBody("utterance", record.EventId, record.Text,
                        "history[" + index + "].text", record.Role, record.Origin,
                        record.DeliveryState, start, record.Text.Length)
                    { InputEvidence = UtteranceAttribution.InputEvidence(record) });
                    start += record.Text.Length;
                }
            }
            index++;
        }
        // The source envelope intentionally excludes the current input from its
        // history. Its one complete body is the separate actual user message.
        if (currentUser != null && currentUser.Text == actualCurrentText)
            bodies.Add(new RequestSourceBody("utterance", currentUser.EventId, currentUser.Text,
                "current_input", currentUser.Role, currentUser.Origin,
                currentUser.DeliveryState, 0, currentUser.Text.Length)
            { InputEvidence = UtteranceAttribution.InputEvidence(currentUser) });
        return bodies;
    }
}
