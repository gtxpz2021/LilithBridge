using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// A recipe stores a pointer, never a copy of the ticket. A ticket given
// to the program and a ticket she consulted about that edition are different.
internal sealed record PageCardSource(string Id, string Fingerprint, bool PassedToProgram);
internal sealed record OpenGameCard(string CardId, string Fingerprint, string Path, string Edition,
    string Move, string Line, CellInput Input)
{
    internal DeliveryReference? Picture { get; init; }
}

internal sealed partial class DialogueRequest
{
    internal Dictionary<string,PageCardSource[]> EarlierCards { get; } = new(StringComparer.Ordinal);

    internal PageCardSource[]? GameSources(CellOrigin origin)
    {
        var refs = new List<PageCardSource>();
        foreach (var opened in HeldCards)
        {
            var card = opened.Value;
            bool direct = origin.Sources.Any(s => s.Input == opened.Key && s.Digest == card.Input.InputStamp);
            if (!direct && !origin.Sources.Any(s =>
                string.Equals(s.Input,card.Path,StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Digest,card.Edition,StringComparison.OrdinalIgnoreCase))) continue;
            refs.Add(new(card.CardId,card.Fingerprint,direct));
        }
        return refs.Count == 0 ? null : refs.OrderByDescending(m => m.PassedToProgram).Take(4).ToArray();
    }

    internal object? EarlierLines(CellOrigin origin)
    {
        if (origin.EarlierCards == null || !StorySupplyPermitted()) return null;
        var lines = (from link in origin.EarlierCards
            from item in HeldCards
            where link.Id==item.Value.CardId && link.Fingerprint==item.Value.Fingerprint
            select new { 信笺=item.Key, 莉莉丝选了=item.Value.Move, 莉莉丝写了=item.Value.Line }).ToArray();
        return lines.Length == 0 ? null : new { 那天的原句=lines, 这一版="下面的变化是你今天的创作，故事可以从那里长下去。" };
    }

    internal object? CardTrail(CellOrigin recipe)
    {
        if (recipe.EarlierCards is not { Length: >0 } cards || !CanCompute || ReviewStore == null
            || !RequestConfig.EmbodiedRoomTrialEnabled || MemorySemantics.DeclinesArchiveRecall(ReviewCurrentText)
            || !cards.Any(c => ReviewStore.FromPlayedPage(c)!=null)) return null;
        string key = EarlierCards.FirstOrDefault(kv => kv.Value.SequenceEqual(cards)).Key;
        if (key == null)
        {
            key = "#then" + (EarlierCards.Count + 1);
            EarlierCards.Add(key,cards);
        }
        // A deliberate reading of the exact work can show its original
        // caption alongside the later change. Do not unlock sealed pages by
        // this route. Opening the ticket itself is still a separate act.
        var original = !IsAutonomousImpulse && CanReadPreviousConversation
            ? ReviewStore.OriginalLines(this,cards) : null;
        return new { 那局的信笺原文=original,
            再看="创作这一版时翻过旧信笺。翻到整张用 lilith_room 的 cards，content 填 " + key + "。" };
    }
}

internal sealed partial class MemoryStore
{
    internal object? OriginalLines(DialogueRequest owner, PageCardSource[] source)
    {
        var refs = new List<PrivateLineDependency>();
        var shown = new List<object>();
        foreach (var link in source)
        {
            var card = FromPlayedPage(link);
            if (card == null) continue;
            refs.Add(CardSource(card));
            shown.Add(new {
                收下于 = DateTimeOffset.Parse(card.at,System.Globalization.CultureInfo.InvariantCulture).ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                那局 = CardTitle(card), 莉莉丝当时选了=card.move, 莉莉丝当时写了=card.line,
                后来做这版时 = link.PassedToProgram ? "这张信笺交给了制作程序。" : "莉莉丝翻过这张信笺，程序读的是当时那版游戏。"
            });
        }
        if (refs.Count==0) return null;
        foreach(var dep in refs)
            if (!owner.PrivateLineToolDependencies.Contains(dep)) owner.PrivateLineToolDependencies.Add(dep);
        owner.AddStorySupply(() =>
        {
            using var current = ForWorkIn(owner);
            return refs.All(dep => CheckCard(dep).Validity==PrivateLineValidity.Valid);
        });
        return shown;
    }

    internal SharedGameCard? FromPlayedPage(PageCardSource clue)
    {
        var card = new GameCardBook(_root).Read(clue.Id);
        return card != null && CardSource(card).Fingerprint == clue.Fingerprint
            && CardAvailable(card).Validity == PrivateLineValidity.Valid ? card : null;
    }
}
