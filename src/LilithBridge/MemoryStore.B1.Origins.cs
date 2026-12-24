using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Only the references she actually used. The request's permission
    // footprint is wider and is deliberately not a set of factual sources.
    // Derive this just after ResolveB1 checked every ancestor. No new store.
    private string B1Origins(B1Document doc, B1Entry entry)
    {
        var todo = new Stack<B1Entry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var roots = new HashSet<string>(StringComparer.Ordinal);
        todo.Push(entry);
        while (todo.Count != 0)
        {
            var item = todo.Pop();
            if (!seen.Add(item.Version)) continue;
            foreach (var source in item.Sources.Concat(item.ObjectAnchors))
            {
                if (source.Kind == "b1" && FindB1(doc, source.Version) is { } parent)
                {
                    todo.Push(parent);
                    continue;
                }
                if (source.Kind != "utterance" || B1Turn(source.Kind, source.Version) is not { } actual) continue;
                string role = actual.Role == "user" && actual.Origin == "user" ? "u" : "a";
                roots.Add(role + actual.EventId);
            }
        }
        return string.Join("\u001f", roots.OrderBy(k => k, StringComparer.Ordinal));
    }
}

internal static class B1SourceRelations
{
    internal static IEnumerable<string> InCommon(IEnumerable<B1Material> materials) => materials
        .Where(m => m.Ref.Kind == "b1" && m.OriginKeys.Length != 0)
        .SelectMany(m => m.OriginKeys.Split('\u001f')).Where(k => k[0] == 'u')
        .GroupBy(k => k, StringComparer.Ordinal).Where(g => g.Count() > 1)
        .OrderByDescending(g => g.Count()).Select(g => g.Key.Substring(1));

    // Group repeated use of an exact utterance. Textual resemblance and mere
    // co-occurrence in a packet cannot establish this relationship. No hidden
    // handles, raw text, number of unseen memories, or verdict on the reading.
    internal static string? Describe(B1Packet packet, IReadOnlyDictionary<string,string> local)
    {
        var ideas = packet.Materials.Where(m => m.Ref.Kind == "b1" && m.OriginKeys.Length != 0
            && local.ContainsKey(m.Ref.Key)).ToArray();
        if (ideas.Length < 2) return null;
        var visible = packet.Materials.Where(m => m.Ref.Kind == "utterance" && local.ContainsKey(m.Ref.Key))
            .ToDictionary(m => m.Ref.Version, m => local[m.Ref.Key], StringComparer.Ordinal);
        var groups = ideas.SelectMany(m => m.OriginKeys.Split('\u001f')
                .Select(k => (Key:k, Reference:local[m.Ref.Key])))
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .Select(g => (User:g.Key[0]=='u', Original:visible.GetValueOrDefault(g.Key.Substring(1)),
                Refs:g.Select(e => e.Reference).Distinct().ToArray()))
            .Where(g => g.Refs.Length > 1)
            .OrderByDescending(g => g.Refs.Length).ThenByDescending(g => g.User)
            .ThenByDescending(g => g.Original != null)
            .Select(g => string.Join("、", g.Refs) + (g.User ? " 的来路里有对方说过的同一句话" : " 的来路里有同一段发言")
                + (g.Original == null ? "" : "（见" + g.Original + "）"))
            .Distinct(StringComparer.Ordinal).Take(3).ToArray();
        return groups.Length == 0 ? null : string.Join("。",groups) + "。";
    }
}
