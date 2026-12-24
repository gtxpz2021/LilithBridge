using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

internal sealed partial class BridgeController
{
    private static readonly Lazy<string> SunRoomHash = new(()=>RequestSourceBody.Hash(EmbeddedPage("SunWindow")));
    private static bool OnWindowSill(string hash) => hash.Length==64
        && string.Equals(hash,SunRoomHash.Value,StringComparison.OrdinalIgnoreCase);
    private sealed record LivePrint(string Session,string Paper,string Root)
    {
        internal int Confirmed;
        internal string LastId="";
        internal long Sent=-1;
    }
    private volatile LivePrint? _onWindowSill;

    // A viewer follows just one physical sheet. A new sheet does not
    // become public merely because the previous one was being shown.
    [HideFromIl2Cpp]
    private async Task<(string Receipt,VisionImage? Image)> OfferSunprint(DialogueRequest owner,
        LilithRoomSandbox room,CancellationToken token)
    {
        (string,VisionImage?) Fail(string why)=>(ReviewContext.Serialize(new{status="not_executed",
            window_shown=false,meaning=why}),null);
        bool Active()=>ReferenceEquals(owner,_activeDialogue)&&!owner.IsCancelled&&owner.CanShowSill
            && PaperEnabled(_config)&&WindowLight.Enabled(_config)&&!_endingSession;
        if(!Active())return Fail("窗边还没摆纸。");
        string root=DataPaths.Root();
        var files=new CellFiles(root,_memory.IsMentionTextAllowed);
        var sheet=files.ReadWindow();
        if(sheet==null || !_memory.IsMentionTextAllowed(sheet.Rule))return Fail("现在拿不到那张纸。");
        if(_stageClient is not {} stage)return Fail("桌角没开。");
        if(_activePresentedStageVisible){
            if(_onWindowSill is {} showing && showing.Paper==sheet.Surface && showing.Session==_publicSession)
                return (ReviewContext.Serialize(new{window_shown=true,meaning="这张纸已经在眼前。sun 能看现在晒成什么样了。"}),null);
            return Fail("桌角还放着另一件作品。");
        }
        string path=PrepareRoomPage(room,EmbeddedPage("SunWindow"),"sill");
        if(path.Length==0 || !Active())return Fail("窗台还没准备好。");
        var result=await HandleRoomStageToolCallAsync(room,path,"一起晒蓝",760,620,true,token,false,
            playerExample:true).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if(!Active()||stage!=_stageClient||!_activePresentedStageVisible||path!=_activePresentedStagePath
            || !OnWindowSill(_activePresentedStageSha256)||_publicSession.Length!=32)return result;
        var view=new LivePrint(_publicSession,sheet.Surface,root);
        _onWindowSill=view;
        bool lit=await Illuminate(stage,view,sheet,token).ConfigureAwait(false);
        return (ReviewContext.Serialize(new{window_shown=true,shown_paper=lit,
            meaning=!lit?"窗开了，纸还没送到。":sheet.Fixed?"定影的那张已经放在两个人眼前。"
            :"纸摆上了。对方能放一件东西挡光，拿开也会留下晒过的痕迹。你可以用 sun 看这张纸或换自己的影子。"}),null);
    }

    private async Task<bool> Illuminate(LilithStageClient client,LivePrint view,
        Sunprint p,CancellationToken token)
    {
        if(_onWindowSill!=view || client!=_stageClient || _publicSession!=view.Session
            || p.Surface!=view.Paper || !_activePresentedStageVisible || _endingSession
            || !WindowLight.Enabled(_config) || !PaperEnabled(_config) || !_memory.IsMentionTextAllowed(p.Rule))
            return false;
        long ms=p.Age(_windowLight);
        if(view.LastId==p.Id && view.Sent==ms)return true;
        var item=p.Visitor;
        var frame=JsonSerializer.Serialize(new {
            blue=p.Pixels(ms),shade=p.Cast(ms),elapsed=(p.Total+ms)/1000,period=p.Duration,since=ms/1000,
            @fixed=p.Fixed,kind=item?.Kind??"",x=item?.X??0,y=item?.Y??0,veil=item?.Mask??""
        });
        if(!await client.SendSunlight(view.Session,frame,view.Confirmed,token).ConfigureAwait(false))return false;
        view.Sent=ms;view.LastId=p.Id;
        return true;
    }

    // Called on the existing *background* stage poll. Moving a cut-out
    // is physical input; no interpretation, chat turn or model wake.
    [HideFromIl2Cpp]
    private async Task ObserveSunprint(LilithStageClient client,StagePollResult poll)
    {
        if(_onWindowSill is not {} view || client!=_stageClient || !poll.StatusKnown
            || poll.Session!=view.Session || !poll.WindowVisible || !OnWindowSill(poll.EntryHash)
            || poll.PresentedPath!=_activePresentedStagePath || _endingSession || DataPaths.Root()!=view.Root
            || !WindowLight.Enabled(_config) || !PaperEnabled(_config))return;
        var files=new CellFiles(view.Root,_memory.IsMentionTextAllowed);
        if(files.ReadWindow() is not {} p || p.Surface!=view.Paper || !_memory.IsMentionTextAllowed(p.Rule))return;
        if(poll.ShadeSeq>view.Confirmed && poll.ShadeMove.Length>0)
        {
            var hand=poll.ShadeMove;
            if(!p.Fixed && hand.Length<=9100)
            {
                using var doc=SafeParseJson(hand);
                var row=doc.RootElement;
                if(row.ValueKind==JsonValueKind.Array && row.GetArrayLength()==4 && row[0].GetString() is {} k
                    && row[1].TryGetInt32(out int x) && row[2].TryGetInt32(out int y) && row[3].GetString() is {} mask)
                {
                    var item=new PaperObject(k,x,y,mask);
                    if(item.Valid() || k.Length==0 && mask.Length==0)
                    {
                        var moved=p.Move(_windowLight,k.Length==0?null:item);
                        if(_onWindowSill!=view || !_activePresentedStageVisible || !files.WriteWindow(p,moved))return;
                        p=moved;
                    }
                }
            }
            view.Confirmed=poll.ShadeSeq;
            view.Sent=-1;
        }
        await Illuminate(client,view,p,CancellationToken.None).ConfigureAwait(false);
    }
}

internal sealed partial class LilithStageClient
{
    internal async Task<bool> SendSunlight(string session,string sheet,int ack,CancellationToken token)
    {
        var body=JsonSerializer.Serialize(new{op="sunlight",session,sheet,ack});
        var result=await SendTrialRequestAsync("/shared",body,"","",true,token).ConfigureAwait(false);
        return result.Status=="sunlit";
    }
}
