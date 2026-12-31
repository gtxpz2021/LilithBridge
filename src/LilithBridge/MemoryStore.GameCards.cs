using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    internal HashSet<string> DeliberateCards { get; } = new(StringComparer.Ordinal);
    internal Func<SharedGameCard,string?>? OfferPlayedPage { get; set; }
    internal Func<string, string, object?>? InspectProgramPage { get; set; }
    internal Dictionary<string,OpenGameCard> HeldCards { get; } = new(StringComparer.Ordinal);
    internal string? HoldCard(SharedGameCard card, string fingerprint, object content)
    {
        if (!CanCompute || !RequestConfig.EmbodiedRoomTrialEnabled) return null;
        foreach (var saved in HeldCards)
            if (saved.Value.CardId == card.id && saved.Value.Fingerprint == fingerprint) return saved.Key;
        string name = "#card" + (HeldCards.Count + 1);
        HeldCards.Add(name,new OpenGameCard(card.id,fingerprint,card.work,card.edition,card.move,card.line,
            new CellInput(name,ReviewContext.Serialize(content))) {
                Picture=card.game=="hunt" ? new DeliveryReference(card.picture!,card.picture_hash!) : null });
        return name;
    }
}

internal sealed partial class MemoryStore
{
    private static PrivateLineDependency CardSource(SharedGameCard card) =>
        new("game_card", card.id, RequestSourceBody.Hash(JsonSerializer.Serialize(card)));

    private PrivateLineGuardOutcome CheckCard(PrivateLineDependency source)
    {
        var card = new GameCardBook(_root).Read(source.Id);
        if (card == null || CardSource(card) != source)
            return new(PrivateLineValidity.PermanentlyInvalidated, "game_card_changed");
        return CardAvailable(card);
    }

    private PrivateLineGuardOutcome CardAvailable(SharedGameCard card)
    {
        var at = DateTimeOffset.Parse(card.at, CultureInfo.InvariantCulture);
        lock (_experienceLock)
        {
            IEnumerable<string> visible=new[]{card.work,card.text,card.move,card.line};
            if(card.pull is {} grip)visible=visible.Concat(new[]{grip.rule});
            if(card.sheet is {} cells)visible=visible.Append(cells);
            if(card.picture is {} photo)visible=visible.Append(photo);
            if(card.moment is {} m)visible=visible.Concat(new[]{m.rules,m.state,m.write}).Concat(m.moves);
            foreach (var part in visible)
            {
                if (part.Length == 0) continue;
                if (SuppressedTextMatches(part,at)) return new(PrivateLineValidity.PermanentlyInvalidated,"game_card_withdrawn");
                if (!IsMentionTextAllowed(part)) return new(PrivateLineValidity.TemporarilyWithheld,"game_card_paused");
            }
        }
        return new(PrivateLineValidity.Valid,"ok");
    }

    // Keep the mock flights out of lookup, fragments and the historical
    // record. Only the wind edition writes this appendix, in menu order.
    private const string WindDivider = "\n换风试飞 · 保留第二程的出手和补吹时机\n";

    private static string CardStory(SharedGameCard card)
    {
        int i=card.game=="wind" ? card.text.IndexOf(WindDivider,StringComparison.Ordinal)
            : card.game=="tug" ? card.text.LastIndexOf(CloudRope.Record,StringComparison.Ordinal) : -1;
        return i<0 ? card.text : card.text.Substring(0,i);
    }

    private static object? WindTrials(SharedGameCard card,string move="")
    {
        if(card.game!="wind" || card.moment is not {} moment)return null;
        var offset=card.text.IndexOf(WindDivider,StringComparison.Ordinal);
        if(offset<0)return null;
        var results=card.text.Substring(offset+WindDivider.Length).Split('\n');
        if(results.Length!=3 || results.Length!=moment.moves.Length || results.Any(string.IsNullOrWhiteSpace))return null;
        int picked=Array.IndexOf(moment.moves,move);
        return new {
            试飞="沿用第二程的出手和补吹时机，只换风。原版算出的落点，不算另寄过一封。",
            这次选的风=picked<0 ? null : results[picked],
            其他风=results.Where((_,i)=>i!=picked && moment.moves[i]!=card.move).ToArray()
        };
    }

    // Only a deliberate read, never a bias in recall or a background model job.
    // The game is the witness for its own text; the host is the witness for
    // the exact move and line it actually returned to the page.
    private static string CardWords(SharedGameCard c,bool before) =>
        string.Join("\n",CardTitle(c),c.work,CardStory(c),c.line,c.move,before ? c.moment?.state ?? "" : "");

    private static IEnumerable<string> CardFragments(SharedGameCard card)
    {
        if (card.line.Length>0) yield return card.line;
        if (card.game=="harbor")
        {
            Dictionary<string,string>? row=null;
            try { row=JsonSerializer.Deserialize<Dictionary<string,string>>(card.text); }
            catch(JsonException) { }
            if(row!=null && row.TryGetValue("clue",out var clue) && row.TryGetValue("mine",out var mine)
                && row.TryGetValue("target",out var target))
            {
                yield return clue+" "+mine;
                yield return target+" "+card.line;
            }
            else yield return card.text;
        }
        else
        {
            foreach(var line in CardStory(card).Split(new[]{'\n','\r'},StringSplitOptions.RemoveEmptyEntries))
                yield return line;
        }
        // A riddle or a farewell can contain a whole scene in one phrase.
        foreach(var part in card.line.Split(new[]{'，','。','；','！','？','—'},StringSplitOptions.RemoveEmptyEntries))
            if (part.Length>=7) yield return part;
    }

    internal async Task<string> LookAtGameCardsAsync(DialogueRequest owner, string query,
        Func<SemanticRecallWorker?> workerFor, CancellationToken token,bool again=false,bool front=false)
    {
        string Local()=>ReadGameCards(owner,query,null,again,front);
        var needle=query.Trim();
        bool opening=needle.Length==0 && !owner.IsAutonomousImpulse;
        // Opening the book is the decision. She need not turn the other
        // person's last sentence into a search query as well.
        if (opening) needle=owner.ReviewCurrentText.Trim();
        if (needle.Length<3 || needle.StartsWith("#",StringComparison.Ordinal) || workerFor() is not {Ready:true} worker)
            return Local();
        var options=new List<(PrivateLineDependency source,string[] parts)>();
        try
        {
            using var scope=ForWorkIn(owner);
            if (IsMentionTextAllowed(needle))
            {
                foreach(var card in new GameCardBook(_root).Recent())
                {
                    token.ThrowIfCancellationRequested();
                    if (CardAvailable(card).Validity!=PrivateLineValidity.Valid) continue;
                    if (again && (owner.DeliberateCards.Contains(card.id) || ReturnTo(card)==null))continue;
                    if (!opening && CardWords(card,again||front).IndexOf(needle,StringComparison.OrdinalIgnoreCase)>=0)
                        return Local();
                    // A window, a riddle, or a farewell can stand alone. Compare
                    // actual phrases. The full signed card is what she will see.
                    var fragments=CardFragments(card);
                    if((again || front) && card.moment is {} turn)fragments=fragments.Concat(new[]{turn.state});
                    var parts=fragments.Select(PhraseSearch.Clip).Where(p=>p.Length>=3).Distinct().Take(16).ToArray();
                    if (parts.Length>0) options.Add((CardSource(card),parts));
                    if(options.Count>=32)break;
                }
            }
        }
        catch(OperationCanceledException){throw;}
        catch(Exception){return Local();}
        if(options.Count==0 || opening && options.Count<=4)return Local();
        // Round-robin across tickets. A long story does not crowd out the
        // others. Only one strongest passage per ticket can contribute.
        var all=options.SelectMany(c=>c.parts.Select((part,i)=>(part,i))).OrderBy(p=>p.i).Select(p=>p.part);
        var scores=await PhraseSearch.Score(worker,needle,all,token,passages:true).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (owner.IsCancelled || !owner.RequestConfig.EmbodiedRoomTrialEnabled)
            return ReviewContext.Serialize(new {action="cards",status="unavailable"});
        if (worker!=workerFor() || scores.Count==0) return Local();
        var best=options.Select(c=>(c.source, score:c.parts.Max(p=>scores.TryGetValue(p,out var n)?n:0)))
            .Where(c=>c.score>=.42).OrderByDescending(c=>c.score).Take(3).ToArray();
        var leads=best.Where(c=>c.score>=best[0].score-.065).Select(c=>c.source).ToArray();
        return ReadGameCards(owner,query,opening?leads.Take(2).ToArray():leads,again,front);
    }

    internal string LookAtGameCards(DialogueRequest owner, string query) => ReadGameCards(owner,query,null);

    private string ReadGameCards(DialogueRequest owner, string query, PrivateLineDependency[]? leads,bool again=false,bool front=false,PrivateLineDependency? only=null,PrivateLineDependency? first=null)
    {
        try
        {
            using var reading = ForWorkIn(owner);
            var found = new List<object>();
            var versions = new List<PrivateLineDependency>();
            bool paired = false;
            var pending = owner.CanSeekFuture ? OpenFutureBook()?.Threads.Where(t =>
                !t.Head.Closed && t.Head.After == "card").ToArray() : null;
            string needle = query.Trim();
            var terms = MemorySemantics.MatchingTokens(needle);
            var album = new GameCardBook(_root);
            bool traced = needle.StartsWith("#then",StringComparison.Ordinal);
            IEnumerable<SharedGameCard> Candidates()
            {
                if (!traced) return album.Recent();
                if (!owner.EarlierCards.TryGetValue(needle,out var recorded)) return Array.Empty<SharedGameCard>();
                return recorded.Select(link => FromPlayedPage(link)).OfType<SharedGameCard>();
            }
            var suggested=leads?.Where(v=>CheckCard(v).Validity==PrivateLineValidity.Valid).ToArray();
            IEnumerable<SharedGameCard> Choices()
            {
                if(only!=null)
                    return album.Read(only.Id) is {} kept && only==CardSource(kept)?new[]{kept}:Array.Empty<SharedGameCard>();
                if (suggested==null || suggested.Length==0)
                {
                    if (traced || !again && !front && needle.Length==0)return Candidates();
                    // Recency alone can let "一条" on a new rail ticket
                    // displace an exact quote from an older race. Keep a
                    // literal match ahead of overlap, ties in book order.
                    string clue=needle.Length!=0 ? needle : owner.ReviewCurrentText.Trim();
                    if(clue.Length<2)return Candidates();
                    var tokens=needle.Length==0?MemorySemantics.MatchingTokens(clue):terms;
                    int Fit(SharedGameCard c)
                    {
                        string words=CardWords(c,again||front);
                        if(words.IndexOf(clue,StringComparison.OrdinalIgnoreCase)>=0)return int.MaxValue;
                        return MemorySemantics.MatchingTokens(words)
                            .Where(w=>w.Length>1 && tokens.Contains(w)).Sum(w=>w.Length);
                    }
                    return Candidates().Where(c=>(!again || !owner.DeliberateCards.Contains(c.id) && (c.moment!=null || c.track!=null))
                            && CardAvailable(c).Validity==PrivateLineValidity.Valid)
                        .OrderByDescending(Fit);
                }
                var near=suggested.Select(v=>album.Read(v.Id)).OfType<SharedGameCard>()
                    .Where(c=>suggested.Contains(CardSource(c)));
                if(again||front) return needle.Length==0 ? near.Concat(Candidates()) : near;
                return needle.Length==0
                    ? Candidates().Where(c=>CardAvailable(c).Validity==PrivateLineValidity.Valid).Take(4)
                        .Concat(near).GroupBy(c=>c.id).Select(g=>g.First()) : near;
            }
            var matching=Choices();
            if(first!=null)
            {
                var turned=album.Read(first.Id);
                matching=turned!=null && first==CardSource(turned)
                    ? new[]{turned}.Concat(matching.Where(c=>c.id!=turned.id))
                    : Array.Empty<SharedGameCard>();
            }
            foreach (var card in matching)
            {
                bool harbor = card.game=="harbor";
                string game=CardTitle(card);
                string material=CardWords(card,again||front);
                bool related = suggested?.Any(v=>v.Id==card.id)==true;
                if (first?.Id!=card.id && !related && !traced && needle.Length>0 && material.IndexOf(needle,StringComparison.OrdinalIgnoreCase)<0 &&
                    !MemorySemantics.MatchingTokens(material).Any(w=>w.Length>1 && terms.Contains(w))) continue;
                if (CardAvailable(card).Validity != PrivateLineValidity.Valid) continue;
                string time=DateTimeOffset.Parse(card.at,CultureInfo.InvariantCulture).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                if(front)
                {
                    var frontSide=ReturnTo(card) ?? new CardReturn(CardSource(card),new CardMoment(),null){OnlyResult=true};
                    return ShowSituation(owner,frontSide with {Query=query,Leads=leads},game,time);
                }
                if(again)
                {
                    if(owner.DeliberateCards.Contains(card.id) || ReturnTo(card) is not {} moment)continue;
                    return ShowSituation(owner,moment,game,time);
                }
                object page = CardStory(card);
                var trial=only==null ? WindTrials(card) : null;
                if (harbor)
                {
                    try
                    {
                        var row = JsonSerializer.Deserialize<Dictionary<string,string>>(card.text)!;
                        page = new { 港口=row["port"], 出题情境=row["theme"], 玩家的谜面=row["clue"],
                            玩家的谜底=row["mine"], 莉莉丝的题签=row["target"], 玩家猜了=row["guess"] };
                    }
                    catch (JsonException) { }
                    catch (KeyNotFoundException) { }
                }
                string? play = card.game=="train" && card.text.StartsWith("夜车《差不多到了》经过",StringComparison.Ordinal)
                    && card.text.Contains("乘客下车站「") && card.text.Contains("莉莉丝下车站「")
                    ? "先走完四站各看窗外，最后各自回选一站下车。票背的小事由下车的人写。"
                    : card.game=="hunt" ? "两个人各自看过同一幅画，先藏再找或一起挑一处地方。格子从左上 A1 到右下 L8。"
                    : card.game=="ferry" ? "两位店主各自决定怎样处理客人留下的东西。票尾是处理之后门上留下的规矩，下一次可以改。"
                    : card.game=="tug" ? "左边是对方，右边是你。两人都出力又能让云留在中间，就一起织出彩虹糖。"
                    : card.game=="wind" ? "对方第一程投信捎东西，你给下一程选风并写邮戳，对方再投一次。"
                    : null;
                string? recipe=card.pull?.rule;
                var materialRef=owner.HoldCard(card, CardSource(card).Fingerprint, new {
                    来自="对方在合玩时收下的信笺，作品里的情节和选择。", 游戏=game, 收藏时间=time, 玩法=play,
                    莉莉丝选了=card.move, 莉莉丝写了=card.line, 作品记录=page, 当时的拉力=recipe,
                    收下时的格子=card.sheet
                });
                found.Add(new {
                    游戏=game, 收藏时间=time, 莉莉丝选了=card.move, 莉莉丝写了=card.line, 作品记录=page, 换风试飞=trial, 当时的拉力=recipe,
                    留下的版面=card.sheet!=null && materialRef!=null
                        ? "当时收下的格子可用信笺编号作 run 输入。JSON.parse(files[0].text).收下时的格子 按逗号分隔宽、高、底图、逐行小写36进制格子，每格一位。这是作品保存时的状态，可能在你落笔后又改过。" : null,
                    夹在信边的试招=card.game=="tug" && owner.CanCompute && only==null ? AtStartLine(owner,atCard:CardSource(card)) : null,
                    那幅画=card.game=="hunt" && materialRef!=null ? "#map"+materialRef.Substring(5)+" 是那时的画。工作台可以 read 或放进 inputs，files[0].square(格号) 给方格中心 x、y 和左上 left、top、宽 w 高 h。想在原画里再玩，hunt 的 content 放这个编号。" : null,
                    玩法=play, 线索=related ? "情景相近" : null, 信笺=materialRef, 当时玩的原版=materialRef!=null ? owner.OfferPlayedPage?.Invoke(card) : null
                });
                versions.Add(CardSource(card));
                paired |= pending?.Any(t => LaterCard(card, t.Head)) == true;
                if (found.Count == (needle.Length==0 && suggested?.Length>0 ? 6 : 4)) break;
            }
            if(again)return ReviewContext.Serialize(new {action="again",status="no_turn",
                meaning="这回没找到还能先选后看的那一幕。有些旧票只留下了结果。"});
            if (versions.Count!=0)
            {
                foreach (var v in versions)
                {
                    owner.DeliberateCards.Add(v.Id);
                    if (!owner.PrivateLineToolDependencies.Contains(v)) owner.PrivateLineToolDependencies.Add(v);
                }
                owner.AddStorySupply(() =>
                {
                    using var current = ForWorkIn(owner);
                    return versions.All(v=>CheckCard(v).Validity==PrivateLineValidity.Valid);
                });
            }
            return ReviewContext.Serialize(new {
                action="cards", status="ok", cards=found,
                meaning=found.Count==0 ? "这次没翻到相应的合玩信笺。" :
                    (traced ? "做那一版时你翻过这些旧信笺。游戏里有些细节是你后来才添的。"
                        : needle.Length==0 ? "书摊在最近几页。找别的情景，可以把还记得的片段放在 cards 的 content 里。"
                        : "从对方收下的几局里翻到的。")
                    + (suggested?.Length>0 ? "夹签只标出似曾相识的地方，实际发生的事看票上的原句。" : "")
                    + "这是游戏里几笔留影。署名莉莉丝的是你当时送进游戏的选择和文字。没写下的部分单凭票根就说不准了。"
                    + (owner.HeldCards.Count > 0 ? "可以把信笺或找到的原版放进 lilith_code 的 inputs。信笺是 JSON，原版是那时整份程序。用 read 看原版，source=true 可找当初做它的程序。" : "")
                    + (paired ? "有一页先前扣下的念头可能和它有关，想看的话可以去翻 my_pages。" : "")
            });
        }
        catch (Exception e)
        {
            NativeEventLog.Trace("room.cards","mod","system","game book unavailable",e.GetType().Name);
            return ReviewContext.Serialize(new {action="cards",status="unavailable"});
        }
    }
}
