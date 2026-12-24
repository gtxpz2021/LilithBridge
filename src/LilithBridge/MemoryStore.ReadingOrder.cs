using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    private static Dictionary<string, double> OrderForReading(ISet<string> terms, LogicalDialogueCatalog catalog,
        IEnumerable<(ContextDiscoveryItem Item, SemanticRecallCandidate? Hit, double Lexical)> ranked, SemanticRecallResult? sem)
    {
        // Avoid awarding a good lexical rank to an unrelated record simply
        // because its ID sorts early among the thousands of tied zeroes.
        var corpus = Math.Max(2, catalog.Units.Count);
        var words = terms.Where(w => w.Length > 1)
            .Select(w => (Word: w, Weight: catalog.TokenIndex.TryGetValue(w, out var ids)
                ? Math.Log((corpus + 1.0) / (ids.Length + .5)) : Math.Log(corpus))).ToArray();
        var order = new Dictionary<string, double>(StringComparer.Ordinal);
        var people = new Dictionary<string, (LogicalDialogueUnit Unit, double Score, SemanticRecallCandidate? Hit)>(StringComparer.Ordinal);
        var answers = new List<(string Key, string Parent, double Score)>();
        foreach (var (item, hit, lexical) in ranked)
        {
            double weighted = 0;
            if (lexical > 0)
            {
                var here = item.Unit?.MatchingTokens ?? item.Generated!.MatchingTokens;
                foreach (var token in words)
                    if (here.Contains(token.Word)) weighted += token.Weight;
            }
            double clues = .22 * weighted / (weighted + 9) + .065 * lexical;
            double direct = (hit?.Score ?? 0) + clues;
            // Searching with and without the retrieval instruction can
            // surface quite different recollections. Reuse the second view
            // the running worker already supplies for distinctive passages.
            if (hit != null && sem != null && sem.DocSims.TryGetValue(hit.EventId, out var sim)
                && sem.DocQuantiles.TryGetValue(hit.EventId, out var q) && q >= .96)
                direct += Math.Min(.13, Math.Max(0, .6 * (sim - .12))) * Math.Min(1, (q - .96) / .035);
            if (hit != null && sem?.ReadingMatches is { } own && own.TryGetValue(hit.EventId,out double z))
                direct += Math.Max(0, Math.Min(.105, .048 * (z - 1.7)));
            order.Add(item.Reference, direct);
            if (item.Unit is { Role: "user", Origin: "user" } unit)
                people[unit.AnchorEventId] = (unit, direct, hit);
            else if (item.Unit is {Role:"assistant", Origin:"model", Text.Length: <= 220} && item.SourceQuestion is {} source)
                answers.Add((item.Reference,source.AnchorEventId,direct));
        }

        // A short answer often names neither its subject nor the speaker
        // who asked. Only follow the witnessed question -> displayed reply,
        // never reverse this link or let a model response sponsor a memory.
        foreach (var a in answers)
            if (people.TryGetValue(a.Parent,out var prompt) && prompt.Score > a.Score)
                order[a.Key] = Math.Max(a.Score,.8*prompt.Score+.2*a.Score-.035);

        if (sem == null) return order;
        // Give a middle date its place between two independently matched
        // lines. Read only original scores, never use additions as evidence.
        foreach (var seed in people.Values.Where(p=>p.Hit?.Score >= .5).OrderByDescending(p=>p.Score).Take(3))
        {
            if (BetweenTwoMentions(catalog,seed.Unit,terms,u=>people.ContainsKey(u.AnchorEventId)) is not {} link) continue;
            order[link.End.Key] = Math.Max(order[link.End.Key], seed.Score-.035);
            order[link.Middle.Key] = Math.Max(order[link.Middle.Key], seed.Score-.05);
            break;
        }
        // Both endpoints must match current qualifications and versions.
        // Only original, independent scores can introduce a neighbour.
        // A close second date gets a chance even if it doesn't repeat a name.
        foreach (var pair in sem.Companions)
        {
            if (!people.TryGetValue(pair.Pivot.EventId, out var pivot)
                || !people.TryGetValue(pair.Other.EventId, out var other)
                || pivot.Hit != pair.Pivot || other.Hit != pair.Other) continue;
            if (pair.Z < 2 || pair.Similarity < .25) continue;
            bool detail = other.Unit.MatchingTokens.Any(w => w.Length >= 2 && pivot.Unit.MatchingTokens.Contains(w)
                && catalog.TokenIndex.TryGetValue(w,out var ix) && ix.Length <= Math.Max(3,corpus / 160));
            bool supported = sem.ReadingMatches is {} readings
                && readings.GetValueOrDefault(pair.Pivot.EventId) > 2 && readings.GetValueOrDefault(pair.Other.EventId) > 2;
            // Give the two dates a place together if a rare detail recurs
            // or both stood out on the second reading. Max, never a vote
            // per repetition. Neither of these new values can propagate.
            if (!detail && !supported && pair.Similarity < .31) continue;
            double strength = Math.Min(1, (pair.Similarity - .22) / .26 + (detail || supported ? .5 : 0))
                * Math.Min(1, pair.Z / 3);
            double direct = Math.Max(pivot.Score,other.Score);
            double joint = direct + (detail || supported ? .09 * strength : 0);
            double related = joint - .18 * (1 - strength) - .012;
            foreach (var part in new[]{pivot,other})
            {
                string key = part.Unit.Key;
                order[key] = Math.Max(order[key],part.Score == direct ? joint : related);
            }
        }
        return order;
    }
}
