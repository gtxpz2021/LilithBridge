using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    private static IReadOnlyList<LogicalDialogueUnit> RelatedPlayerLines(
        SemanticRecallResult result, LogicalDialogueCatalog catalog,
        Dictionary<string,LogicalDialogueUnit> selected, Func<LogicalDialogueUnit,bool> eligible,
        HashSet<string> excluded, List<LogicalDialogueUnit> excludedUnits, SemanticRecallCandidate focus,
        ISet<string> terms, List<(SemanticRecallCandidate Hit,int Overlap)> lexicalRows, ISet<string> visible)
    {
        // One focal player line. The next closest topic may be an
        // unrelated story brought in for diversity, not a second cue.
        var anchor=catalog.ResolveCandidate(focus);
        if (anchor==null || anchor.Role!="user" || !eligible(anchor)
            || !(selected.ContainsKey(anchor.Key) || anchor.Members.All(t=>visible.Contains(t.EventId))))
            return Array.Empty<LogicalDialogueUnit>();
        var choices=new List<(LogicalDialogueUnit Unit,double Fit)>();
        bool Useful(LogicalDialogueUnit other) => other.Role=="user" && !selected.ContainsKey(other.Key)
            && other.SessionId!=anchor.SessionId && !other.IsLowInfoFiller && other.Text.Length<=512
            && !other.Members.Any(t=>excluded.Contains(t.EventId)) && eligible(other)
            && !selected.Values.Any(u=>MemorySemantics.AreNearDuplicateUnits(u,other))
            && !excludedUnits.Any(u=>MemorySemantics.AreNearDuplicateUnits(u,other));

        // A name may recur in one cluster, an activity in another. Follow
        // a shared detail whose only other occurrence is on another day.
        var details=anchor.MatchingTokens.Where(w=>w.Length>=2 && terms.Contains(w)).ToArray();
        // With many unrelated topics a nearest neighbour is inevitable.
        // Require a local verbal cue whose frequency is low in this book,
        // as well as a good match to the actual question. The upper bound
        // permits a subject which has come up on several different days.
        int narrow=Math.Max(3,lexicalRows.Count/100);
        bool specific=details.Any(w=>catalog.TokenIndex.TryGetValue(w,out var ids)&&ids.Length<=narrow);
        if (specific && focus.Score>=.5 && details.Length>=2)
        {
            // Prefer an independently witnessed transition to a second
            // unrelated near match. Keep the same two spare places.
            if (BetweenTwoMentions(catalog,anchor,terms,
                u => (selected.ContainsKey(u.Key) || u.Members.All(t=>visible.Contains(t.EventId))) && eligible(u)
                    || Useful(u)) is {} link)
            {
                if (Useful(link.End)) choices.Add((link.End,2));
                if (Useful(link.Middle)) choices.Add((link.Middle,1.9));
            }
            var another=new Dictionary<string,(LogicalDialogueUnit? Unit,double Score)>(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in lexicalRows)
            {
                if (candidate.Overlap==0 || candidate.Hit.EventId==focus.EventId || candidate.Hit.Kind!="utterance"
                    || excluded.Contains(candidate.Hit.EventId)) continue;
                var unit=catalog.ResolveCandidate(candidate.Hit);
                if(unit==null || unit.Role!="user" || !eligible(unit)) continue;
                foreach(var detail in details)
                    if(unit.MatchingTokens.Contains(detail))
                        another[detail]=another.ContainsKey(detail) ? (null,0) : (unit,candidate.Hit.Score);
            }
            foreach(var item in another.Values)
                if(item.Unit!=null && item.Score>=.35 && Useful(item.Unit))
                    choices.Add((item.Unit,item.Score));
        }
        // Compare against the strongest link *before* subtracting lines
        // already in sight. A story fully present should often add nothing.
        var links=result.Companions.Where(h=>h.Pivot.EventId==focus.EventId)
            .OrderByDescending(h=>h.Similarity).Take(2).ToArray();
        foreach(var hint in links)
        {
            var other=catalog.ResolveCandidate(hint.Other);
            if(other==null || !Useful(other))continue;
            var common=MemorySemantics.CompareMatchingTokens(anchor.MatchingTokens,other.MatchingTokens);
            bool objectInCommon=common.Overlap>0 && anchor.MatchingTokens.Any(w=>w.Length>=2
                && other.MatchingTokens.Contains(w) && catalog.TokenIndex.TryGetValue(w,out var ids) && ids.Length<=narrow);
            // An ordinary opening can have a near twin in a long archive.
            // When today's words have no distinctive connection, require
            // the other day to independently fit today and the old story.
            if (lexicalRows.Count>96 && !(specific && focus.Score>=.49)
                && !(focus.Score>=.49 && hint.Similarity>=.56 && hint.Other.Score>=.45)) continue;
            if (!specific && !objectInCommon && hint.Similarity<.4) continue;
            if (!objectInCommon && hint.Similarity<links[0].Similarity-.14) continue;
            if (common.Overlap==0 && (hint.Similarity<.2 || hint.Z<2.4 && hint.Similarity<.30))continue;
            if (common.Overlap<2 && !objectInCommon && hint.Similarity<.24
                && hint.Z<2.5 && hint.Other.Score<.46)continue;
            double score=hint.Other.Score*.35+hint.Similarity*.45
                +Math.Min(.06,common.Overlap*.02);
            choices.Add((other,score));
        }
        return choices.OrderByDescending(c=>c.Fit).Select(c=>c.Unit).DistinctBy(c=>c.Key).ToArray();
    }
}
