using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Both pools must have passed their own discovery and visibility checks.
    // Keep the first ranked source and one other, dated wording. This creates
    // no correction, relationship, or claim about which statement still holds.
    private static LogicalDialogueUnit? AlternateWording(
        IReadOnlyList<LogicalDialogueUnit> anchors, IReadOnlyList<LogicalDialogueUnit> matches)
    {
        const double coverage = 0.72d;
        // Same optional short-line limit as BetweenTwoMentions. Never shorten
        // a source to make it fit, or treat program gesture markers as speech.
        static bool Speech(LogicalDialogueUnit unit) => !unit.HasGaps && !unit.IsLowInfoFiller
            && (unit.Role == "user" && unit.Origin == "user"
                && unit.Members.All(m => m.DeliveryState == "received" && UtteranceAttribution.GestureKind(m) == null)
                || unit.Role == "assistant" && unit.Origin == "model"
                && unit.Members.All(m => m.DeliveryState == "delivered"));

        foreach (var anchor in anchors)
        {
            if (!Speech(anchor)) continue;
            double needed = anchor.MatchingTokens.Count * coverage;
            LogicalDialogueUnit? latest = null;
            foreach (var other in matches)
            {
                if (other.Text.Length > 512 || other.Text == anchor.Text
                    || other.Role != anchor.Role || other.Origin != anchor.Origin
                    || latest != null && other.Timestamp <= latest.Timestamp) continue;
                // Near-duplicate ranking uses the shorter text as denominator.
                // A bare name could thus win over a later full sentence. Here
                // require the same coverage of the anchor itself as well.
                if (other.MatchingTokens.Count < needed
                    || MemorySemantics.CompareMatchingTokens(anchor.MatchingTokens, other.MatchingTokens).Overlap < needed
                    || !MemorySemantics.AreNearDuplicateUnits(anchor, other, coverage) || !Speech(other)) continue;
                // Lexical and recent history may already have supplied a copy.
                if (anchors.Any(a => a.Text == other.Text && MemorySemantics.AreNearDuplicateUnits(a, other))) continue;
                latest = other;
            }
            if (latest != null) return latest;
        }
        return null;
    }
}
