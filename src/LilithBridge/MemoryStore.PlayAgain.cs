using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    private bool? _shelf;
    internal bool HasGameShelf => _shelf ??= new GameCardBook(DataPaths.Root()).OnShelf;
    internal bool AtGameShelf => Sports is not { Ended:false }
        && LilithRoomTool.AllowedForTurn(this,"cards") && HasGameShelf;

    internal CardReturn? AtOldTurn { get; set; }
}

internal static class GameCardTool
{
    internal const string Name="game_cards";

    internal static object Menu(DialogueRequest owner)
    {
        if (owner.AtOldTurn is {} page)return page.Menu();
        return new {type="function",function=new{
            name=Name, description="翻你们收下的游戏信笺。先看轮到你的那一刻，能重走一步再对答案，也能直接翻面看结果或找原版。拔河能沿用对方当时的按放重试，风的邮局能用当时的出手换风试飞。先单独翻一张，不开窗。",
            parameters=new{type="object",properties=new{
                query=new{type="string",description="游戏名、记得的一小段或旧信笺的引用，留空翻最近的。"}
            },additionalProperties=false}
        }};
    }

    internal static bool Parse(DialogueRequest owner,string json,out LilithRoomToolArgs? args,out string error)
    {
        args=null;
        error="use_a_fragment";
        if(!owner.AtGameShelf)return false;
        if(owner.AtOldTurn is {} page)return page.Parse(json,out args,out error);
        try
        {
            using var doc=JsonDocument.Parse(json);
            var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)return false;
            bool named=root.TryGetProperty("query",out var q);
            if(root.EnumerateObject().Count()!=(named ? 1:0) || named && q.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))return false;
            string query=named ? q.GetString()?.Trim() ?? "" : "";
            if(query.Length>160){error="shorter_query";return false;}
            args=new LilithRoomToolArgs("front","",query,"","");
            error="";return true;
        }
        catch(JsonException){return false;}
    }
}

// A second attempt at one witnessed decision. No game grant, page script,
// answer key or continuation is made available by the new invitation.
internal sealed record CardReturn(PrivateLineDependency Source,CardMoment Offer,SportsReading? Track)
{
    internal string Query {get;init;}="";
    internal PrivateLineDependency[]? Leads {get;init;}
    internal DeliveryReference? Picture {get;init;}
    internal bool OnlyResult {get;init;}
    internal bool Cloud {get;init;}
    internal bool HasHands {get;init;}
    internal bool CanPull {get;init;}
    internal object Menu()
    {
        var fields=new Dictionary<string,object> {
            ["action"]=new{type="string",@enum=OnlyResult?new[]{"flip","pass"}:
                new[]{Offer.moves.Length>0?"move":"write","flip","pass"}}
        };
        if (Offer.moves.Length>0)
            fields["move"]=new{type="string",@enum=Offer.moves.Reverse().ToArray()};
        if (CanPull)fields["pull"]=new{type="string",description=CloudRope.Method};
        if (Offer.write.Length>0 || Track!=null)
            fields["line"]=new{type="string",description=Track==null?"你今天写的话，至多180字。":"另出一招时写下招数，至多120字。走现成的一步也可以顺口说一句。"};
        return new {type="function",function=new{
            name=GameCardTool.Name,
            description=(OnlyResult?"":(Offer.moves.Length>0?"想走一步填 move。":"")
                +(Offer.write.Length>0?"把你写的话放在 line。":"")+"走完才对答案。")
                +(CanPull?"想自己编招，给拉力式子 pull 和一句 line 就能试，走完才揭开旧局。":"")
                +"想直接看这叠旧结果用 flip，合上用 pass。",
            parameters=new {type="object",properties=fields,additionalProperties=false}
        }};
    }

    internal bool Parse(string json,out LilithRoomToolArgs? args,out string error)
    {
        args=null;
        error="choose_from_the_open_page";
        try
        {
            using var doc=JsonDocument.Parse(json);
            var root=doc.RootElement;
            string Read(string name)=>root.TryGetProperty(name,out var value) && value.ValueKind==JsonValueKind.String
                ? value.GetString()!.Trim() : "";
            if(root.ValueKind!=JsonValueKind.Object)return false;
            string a=Read("action"),move=Read("move"),line=Read("line");
            string rule=Read("pull");
            int count=root.EnumerateObject().Count();
            if(a=="pass" && count==1) args=new LilithRoomToolArgs("fold","","","",""){OldTurn=this};
            else if(a=="flip" && count==1)args=new LilithRoomToolArgs("flip","","","",""){OldTurn=this};
            else if(a is "move" or "write" or "now" or "" && !OnlyResult
                && count==(a.Length>0?1:0)+(move.Length>0?1:0)+(line.Length>0?1:0)+(rule.Length>0?1:0))
            {
                if (CanPull && move.Length==0 && rule.Length>0)move=RopePull.Invent;
                if ((Cloud && move==RopePull.Invent)!=(rule.Length>0)
                    || rule.Length>600 || (rule.Length>0 && !CanPull))
                {error="pick_a_move_or_write_one";return false;}
                if(Track!=null && move=="另出一招" ? line.Length is 0 or >120
                    : line.Length>180 || !Offer.Fits(move,Track!=null?"":line)) {
                    error=move.Length==0 && Offer.moves.Length>0 ? "pick_one_move" : "supply_the_line_for_this_turn";
                    return false;
                }
                args=new LilithRoomToolArgs("today","",line,"",""){OldTurn=this,GameMove=move,Pull=rule.Length>0?rule:null};
            }
            else return false;
            error="";return true;
        }
        catch(JsonException){return false;}
    }
}

internal sealed partial class MemoryStore
{
    private static CardReturn? ReturnTo(SharedGameCard card)
    {
        if (card.moment is { } old) return new(CardSource(card),old,null){Cloud=card.game=="tug",HasHands=CloudRope.ReadHands(card)!=null,
            Picture=card.game=="hunt" ? new DeliveryReference(card.picture!,card.picture_hash!) : null};
        if (card.track is not { } prefix || card.edition!=SportsReading.Edition.Value.ToLowerInvariant())return null;
        var heat=SportsReading.Start("") with {Route=prefix};
        var before=heat.Reopen();
        if(card.line.Length==0 ? !before.moves.Take(2).Contains(card.move) : card.move!="临时加赛")return null;
        return new(CardSource(card),before,heat);
    }

    private void FollowCard(DialogueRequest owner,PrivateLineDependency version)
    {
        if(owner.PrivateLineToolDependencies.Contains(version))return;
        owner.PrivateLineToolDependencies.Add(version);
        owner.AddStorySupply(() =>
        {
            using var current=ForWorkIn(owner);
            return CheckCard(version).Validity==PrivateLineValidity.Valid;
        });
    }

    private string ShowSituation(DialogueRequest owner,CardReturn opened,string title,string at)
    {
        FollowCard(owner,opened.Source);
        if(opened.Cloud)
        {
            if (owner.CanCompute)opened=opened with {CanPull=true};
            else opened=opened with {Offer=new CardMoment{rules=opened.Offer.rules,state=opened.Offer.state,
                write=opened.Offer.write,moves=opened.Offer.moves.Where(m=>m!=RopePull.Invent).ToArray()}};
        }
        bool tucked=opened.CanPull && AtStartLine(owner,atCard:opened.Source)!=null;
        owner.AtOldTurn=opened;
        owner.CreditTrialFrame("reply");
        return ReviewContext.Serialize(new {action="again", status="before_your_move", 游戏=title, 收藏时间=at,
            玩法=opened.Offer.rules, 那一刻=opened.Offer.state,
            可以选=opened.Offer.moves.Length==0?null:opened.Offer.moves,
            可以写=opened.Offer.write.Length==0?null:opened.Offer.write,
            meaning=opened.OnlyResult ? "当时只留了结果，翻面能看。" : "当时轮到你了。"
                +(tucked?"信笺边还夹着你上回私下试的一招，flip 能看到。开拔河它也会跟去。再试新招会换掉它。":"")
                +(opened.HasHands?"那局对方按住和松开的节奏已经留下了。出招以后就能看见原局和同一双手换招后的结果，按放记到哪里就试到哪里。":"")
                +(opened.Offer.moves.Length>0?"move 放你选的那句。":"")
                +(opened.CanPull?"自己编招给 pull 和 line 就能试。":"")
                +(opened.Offer.write.Length!=0?"line 放你写的话。":"")
                +"走完自动对照，想跳到旧答案就翻面。"
        });
    }

    internal string PlayAgain(DialogueRequest owner,LilithRoomToolArgs args)
    {
        using var reading=ForWorkIn(owner);
        string Closed()=>ReviewContext.Serialize(new{action="again",status="closed"});
        if (owner.AtOldTurn is not {} before || !ReferenceEquals(before,args.OldTurn))return Closed();
        owner.AtOldTurn=null;
        if(args.Action=="fold")return Closed();
        if(new GameCardBook(_root).Read(before.Source.Id) is not {} old || before.Source!=CardSource(old)
            || CardAvailable(old).Validity!=PrivateLineValidity.Valid)return Closed();
        if(args.Action=="flip")return ReadGameCards(owner,before.Query,before.Leads,first:before.Source);
        // Reuse the ordinary signed receipt, including the edition and its
        // dependencies. Only this second half counts as having seen a result.
        var past=ReadGameCards(owner,"",null,only:before.Source);
        if(!owner.DeliberateCards.Contains(before.Source.Id))return Closed();
        object? extra=before.Track?.NextPage(args.GameMove) ?? WindTrials(old,args.GameMove)
            ?? CloudRope.Compare(old,args.GameMove,args.SampledPull);
        bool next=extra!=null && before is {Cloud:true,HasHands:true,CanPull:true} && PencilIn(owner,before.Source,args);
        var original=JsonSerializer.Deserialize<JsonElement>(past).GetProperty("cards")[0];
        // The same object can be on both sides of a harbour riddle.
        // Revealing just one side can inadvertently solve the other.
        bool same=old.game=="harbor" && original.TryGetProperty("作品记录",out var record)
            && record.ValueKind==JsonValueKind.Object && record.TryGetProperty("莉莉丝的题签",out var target)
            && target.GetString()==args.GameMove;
        return ReviewContext.Serialize(new{action="again",status="both", 当时=original,
            今天试的这一步=new{选=args.GameMove,写=args.Content,按原版接下去=extra},
            meaning="你先走了今天这一步，现在翻开了当时的信笺。今天的试算没改原件，对方也没在这边出过手。"
                +(next?"这招已经夹在信笺边，下回上场时能拿来用。":"")
                +(same?"你刚猜的物件正好也是你这回出谜的题签。说出猜测就会一并揭底。想让对方再猜一题，架上还有别件。":"")
        });
    }
}
