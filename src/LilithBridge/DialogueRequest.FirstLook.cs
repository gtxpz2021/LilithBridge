using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    // On another look, a guess in the tool call shouldn't be the only way
    // in. Save ranks from the player's own question, never text or a grant.
    internal SemanticRecallCandidate[] UnseenAtFirst { get; private set; } = Array.Empty<SemanticRecallCandidate>();
    internal void BindFirstLook(SemanticRecallResult? result, SemanticRecallTrace trace)
    {
        UnseenAtFirst = Array.Empty<SemanticRecallCandidate>();
        if (IsAutonomousImpulse || result == null || ReviewStore == null
            || !ReviewStore.SemanticResultMatches(ReviewCurrentText,result,SemanticDomain.Events)) return;
        var seen = trace.Supplied.Concat(trace.AlreadyInView).Append(UserEventId).ToHashSet(StringComparer.Ordinal);
        UnseenAtFirst = result.Candidates.Where(h=>h.Kind=="utterance" && !seen.Contains(h.EventId) && h.Score>=.36)
            .Take(96).ToArray();
    }
}

internal sealed partial class MemoryStore
{
    private static void AnotherWayIn(IReadOnlyList<SemanticRecallCandidate> initial, string spoken,
        ISet<string> terms, LogicalDialogueCatalog catalog, Dictionary<string,double> order)
    {
        if (initial.Count==0 || order.Count<=12) return;
        var original = MemorySemantics.MatchingTokens(spoken);
        if (!terms.Any(s=>s.Length>1 && original.Contains(s))) return;
        // A new tool question still leads. Keep a couple of places for
        // originals near the player's wording, when their meaning has
        // drifted away from the name we're now looking up.
        var quality = order.Values.OrderByDescending(x=>x).Take(12).ToArray();
        if (quality.Length<12) return;
        int used=0, inspected=0;
        foreach (var hit in initial)
        {
            var u=catalog.ResolveCandidate(hit);
            if (u is not {Role:"user", Origin:"user"} || !order.TryGetValue(u.Key,out double score)) continue;
            if (++inspected > 3) break;
            if (score >= quality[9] || u.IsLowInfoFiller) continue;
            order[u.Key]=quality[8];
            if (++used==2)break;
        }
    }
}
