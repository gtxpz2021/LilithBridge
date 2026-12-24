using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// A private retrieval key for the exchange leading into a short answer.
// It grants no ability to present a turn or to infer a revision from it.
internal sealed record FollowUpKey(string QuestionWire, string QuestionKey, string QuestionVersion,
    string AnswerId, string AnswerVersion);

internal sealed partial class MemoryStore
{
    private static bool IsQuestionExchange(LogicalDialogueUnit first, LogicalDialogueUnit prompt, LogicalDialogueUnit reply)
    {
        return first.Role == "user" && first.Origin == "user" && first.SessionId.Length > 0
            && prompt.Role == "assistant" && prompt.Origin == "model" && prompt.IsMessage
            && !prompt.HasGaps && prompt.HeadKnown && prompt.SourceEventId == first.AnchorEventId
            && prompt.Text.Length <= 220 && (prompt.Text.Contains('？') || prompt.Text.Contains('?'))
            && reply.Role == "user" && reply.Origin == "user" && reply.Text.Length is >= 2 and <= 240
            && first.SessionId == prompt.SessionId && prompt.SessionId == reply.SessionId
            && first.Timestamp <= prompt.Timestamp && prompt.Timestamp <= reply.Timestamp
            && (reply.Timestamp - prompt.Timestamp).TotalMinutes <= 5;
    }

    private static Dictionary<string,FollowUpKey> FollowUpKeys(LogicalDialogueCatalog catalog,
        HashSet<string> generatedOwners, IReadOnlyList<GeneratedReplySnapshot> generated)
    {
        var keys = new Dictionary<string,FollowUpKey>(StringComparer.Ordinal);
        var links = generated.Where(g => generatedOwners.Contains(g.LogicalOwnerKey))
            .ToLookup(g => g.LogicalOwnerKey, StringComparer.Ordinal);
        var list = catalog.Units;
        for (int i = 0; i + 2 < list.Count; ++i)
        {
            var first = list[i];
            if (first.Role != "user") continue;
            var q = list[i + 1];
            var answer = list[i + 2];
            if (!IsQuestionExchange(first, q, answer)) continue;
            string wire = SemanticWireCodec.EncodeExperienceId(q.Key);
            if (generatedOwners.Contains(q.Key))
            {
                // A generated but undelivered question cannot be the cue.
                var identical = links[q.Key].FirstOrDefault(g => g.BodyText == q.Text);
                if (identical == null) continue;
                wire = SemanticWireCodec.Encode("generated_reply", "generated/" + identical.Key);
            }
            keys[first.AnchorEventId] = new(wire, q.Key, q.VersionFingerprint,
                answer.AnchorEventId, answer.VersionFingerprint);
        }
        return keys;
    }

    private static (LogicalDialogueUnit Prompt, LogicalDialogueUnit Reply)? FollowUpIn(
        LogicalDialogueCatalog catalog, LogicalDialogueUnit first, FollowUpKey key)
    {
        var list = catalog.Units;
        for (int i = 0; i + 2 < list.Count; ++i)
        {
            if (list[i].Key != first.Key) continue;
            var q = list[i+1];
            var answer = list[i+2];
            if (q.Key == key.QuestionKey && q.VersionFingerprint == key.QuestionVersion
                && answer.AnchorEventId == key.AnswerId && answer.VersionFingerprint == key.AnswerVersion
                && IsQuestionExchange(first, q, answer)) return (q, answer);
            break;
        }
        return null;
    }
}
