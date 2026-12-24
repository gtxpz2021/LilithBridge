using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    internal SportsReading? Sports { get; set; }
}

// Only the current spread of the book is described in the tool return. The
// reader can sit out a turn and come back without needing a full script.
internal sealed record SportsReading(string Run, string Session, string Route, string Idea)
{
    private static readonly Lazy<JsonElement> Story=new(() =>
    {
        string html=BridgeController.EmbeddedPage("SportsDay");
        const string tag="<script id=\"sport-book\" type=\"application/json\">";
        int start=html.IndexOf(tag,StringComparison.Ordinal)+tag.Length;
        int end=html.IndexOf("</script>",start,StringComparison.Ordinal);
        using var doc=JsonDocument.Parse(html.Substring(start,end-start));
        return doc.RootElement.Clone();
    });

    internal static readonly Lazy<string> Edition=new(()=>RequestSourceBody.Hash(BridgeController.EmbeddedPage("SportsDay")));
    internal bool Public => Session.Length==32;
    internal bool Ended => Idea.Length!=0 || Route.Length>=3;
    internal static SportsReading Start(string session)=>new(Guid.NewGuid().ToString("N"),session,"","");

    private JsonElement Page(out string lastMove)
    {
        var book=Story.Value;
        var pages=book.GetProperty("pages");
        var page=pages.GetProperty(book.GetProperty("start").GetString()!);
        lastMove="";
        foreach(char ch in Route)
        {
            var action=page.GetProperty("actions")[ch-'1'];
            lastMove=action.GetProperty("text").GetString()!;
            page=pages.GetProperty(action.GetProperty("to").GetString()!);
        }
        return page;
    }

    // Use the actual verbs. In particular, the language model never has
    // to learn that option "A" means one thing today and another tomorrow.
    private string[] Options() => Page(out _).GetProperty("actions").EnumerateArray()
        .Select(e=>e.GetProperty("text").GetString()!).ToArray();
    internal CardMoment Reopen()
    {
        var page=Page(out var last);
        return new CardMoment {
            rules="影子跳远。脚不能过线。谁的影子挨到西瓜，谁就能吃，影子连起来就一起吃。也可以另出一招，自己写。",
            state=(last.Length==0?"":"刚刚你选了「"+last+"」。")+page.GetProperty("scene").GetString(),
            moves=Options().Concat(new[]{"另出一招"}).ToArray()
        };
    }

    internal object? NextPage(string move)
    {
        int at=Array.IndexOf(Options(),move);
        if(at<0)return null;
        var page=(this with {Route=Route+(at+1)}).Page(out _);
        return new{场景=page.GetProperty("scene").GetString(),结局=page.TryGetProperty("end",out var e)?e.GetString():null};
    }

    internal string Move()
    {
        Page(out string last);
        return Idea.Length>0?"临时加赛":last;
    }

    internal object Menu()
    {
        var names=Options().ToList();
        names.Reverse();
        if(Public) names.Add("另出一招");
        var fields=new Dictionary<string,object>{["action"]=new{type="string",@enum=names}};
        if(Public)fields["line"]=new{type="string",description="临时加赛时，说一招自己的办法，120字以内。判给对方。"};
        return new {type="function",function=new{
            name=LilithRoomTool.ToolName,
            description="你在场上。action 就写你挑的那句话，走一步才知道后面发生什么。想停就先停。"
                +(Public?"也可以选「另出一招」，用 line 把自己的办法亮到场上。":""),
            parameters=new {type="object",properties=fields,required=new[]{"action"},additionalProperties=false}
        }};
    }

    internal string Describe(bool shown,bool returning=false)
    {
        var page=Page(out string last);
        string? result=page.TryGetProperty("end",out var end)?end.GetString():null;
        var actions=Ended?null:Options();
        return ReviewContext.Serialize(new{
            game="星期八运动会 · 影子跳远",window_shown=shown,own_track=true,
            status=Ended?"arrived":"running",
            your_last_move=last.Length==0?null:last,
            now=page.GetProperty("scene").GetString(),choices=actions,
            your_idea=Idea.Length==0?null:Idea,ending=result,
            meaning=Idea.Length>0?"这是你出的招，判词还没听到。"
                :result!=null?"你亲自跑到的结局。另一条赛道跑到哪儿，得等对方愿意告诉你。"
                :(returning?"接上你刚才跑到的地方。":"")+(Public
                    ?"看台能看到你自己的比赛，两个人各选各的。你可以继续跑，也可以出自己的招，让他判。"
                    :"这是你一个人私下在玩，没开窗口。")
        });
    }

    internal bool Parse(string json, out LilithRoomToolArgs? args, out string error)
    {
        args=null;error="pick_from_current_page";
        try
        {
            using var doc=JsonDocument.Parse(json);
            var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("action",out var action)||action.ValueKind!=JsonValueKind.String)
                return false;
            string a=action.GetString()!;
            int n=root.EnumerateObject().Count();
            string line="";
            int at=Array.IndexOf(Options(),a.Trim())+1;
            if(at==0)
            {
                if(!Public || a!="另出一招"||n!=2||!root.TryGetProperty("line",out var other)
                    ||other.ValueKind!=JsonValueKind.String||other.GetString()?.Trim() is not {Length:>0 and <=120} free)return false;
                line=free;
            }
            else if(n!=1)return false;
            args=new LilithRoomToolArgs("run","",line,"",""){SportsPage=this,SportPick=at};
            error="";return true;
        }
        catch(JsonException){return false;}
    }
}

internal sealed partial class BridgeController
{
    private SportsReading? _onTrack;

    [HideFromIl2Cpp]
    private async Task<(string Receipt, VisionImage? Image)> RunSportsAsync(
        DialogueRequest owner,LilithRoomSandbox room,LilithRoomToolArgs args,CancellationToken token)
    {
        (string,VisionImage?) Fail(string why)=> (ReviewContext.Serialize(new{
            status="not_executed",reason=why,meaning="这一步没走，先留在原地。"
        }),null);
        bool Here()=>ReferenceEquals(owner,_activeDialogue) && !owner.IsCancelled && !_endingSession && PaperEnabled(_config);
        bool Track()=>_activePresentedStageVisible && _publicSession.Length==32
            && string.Equals(_activePresentedStageSha256,SportsReading.Edition.Value,StringComparison.OrdinalIgnoreCase);
        if(!Here())return Fail("not_here");
        bool resume=false;
        SportsReading race;
        if(args.Action=="sports")
        {
            if(owner.Sports!=null)return Fail("already_ran");
            if (args.PrivateRace || owner.IsAutonomousImpulse || owner.UsesQuietRoomTools)
                race=SportsReading.Start("");
            else
            {
                if(!Track())
                {
                    if(_activePresentedStageVisible)return Fail("window_in_use");
                    string path=PrepareRoomPage(room,EmbeddedPage("SportsDay"),"sports");
                    if(path.Length==0||_stageClient==null)return Fail("window_unavailable");
                    await HandleRoomStageToolCallAsync(room,path,"星期八运动会",760,620,true,token,false,
                        playerExample:true).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if(!Here()||!Track())return Fail("stage_changed");
                }
                resume=_onTrack is {} prior && prior.Session==_publicSession && !prior.Ended;
                race=resume?_onTrack!:SportsReading.Start(_publicSession);
            }
        }
        else
        {
            if (owner.Sports is not {} saved || !ReferenceEquals(saved,args.SportsPage) || saved.Ended)return Fail("page_changed");
            if(saved.Public && (!Track() || saved.Session!=_publicSession || !ReferenceEquals(saved,_onTrack)))return Fail("stage_changed");
            if(args.SportPick is 1 or 2)race=saved with {Route=saved.Route+args.SportPick};
            else if(saved.Public && args.Content.Length is >0 and <=120 && _memory.IsMentionTextAllowed(args.Content))
                race=saved with {Idea=args.Content};
            else return Fail("no_move");
        }
        if (race.Public)
        {
            if(_stageClient is not {} client || !await client.ReportHeatAsync(race.Session,race.Run,race.Route,race.Idea,
                    race.Move(),token).ConfigureAwait(false))return Fail("race_paused");
            token.ThrowIfCancellationRequested();
            if(!Here() || !Track() || race.Session!=_publicSession)return Fail("stage_changed");
            _onTrack=race;
        }
        owner.Sports=race;
        if(!race.Ended) owner.CreditTrialFrame("reply");
        NativeEventLog.Trace("room.sports","mod","lilith","own lane",
            $"public={race.Public};choices={race.Route.Length};extra={race.Idea.Length>0}");
        return (race.Describe(race.Public,resume),null);
    }
}
