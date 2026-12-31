using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Il2CppInterop.Runtime.Attributes;
namespace LilithBridge;

// Host-side capability. There is no endpoint on the worker or model side.
// The only executable input accepted by "try" is a live handoff id.
internal sealed partial class BridgeController
{
    private sealed record LocalTrial(string Root, string Id, string Receipt, string[] Lines, int[]? Picks);
    private LocalTrial? _localTrial;
    private const string DemoLines="雨把末班车推走了\n门口留下一把伞\n站台上还站着一个人\n伞尖朝着江边\n她说等下一个晴天\n晴天的车票还没印好";
    private const string DemoCode=@"const a=files[0].text.split(/\r\n|\n|\r/), ids=new Set();
for(let j=1;j<a.length;j++) for(let i=0;i<j;i++){
 const x=a[i].trim(),y=a[j].trim();
 if(x && y && x.slice(-1)===y[0]){ids.add(i);ids.add(j);}
}
return {picks:[...ids].sort((a,b)=>a-b)};";
    private static string[] TrialLines(string text)
    {
        if(text.TrimStart().StartsWith("[",StringComparison.Ordinal))
        {
            try {
                using var d=JsonDocument.Parse(text);
                return d.RootElement.EnumerateArray().Select(v=>v.ValueKind==JsonValueKind.String?v.GetString()!:v.GetRawText()).ToArray();
            }catch(JsonException){}
        }
        return text.Replace("\r\n","\n").Replace('\r','\n').Split('\n');
    }
    private static int[]? TrialPicks(CellResult result,int length)
    {
        if(result.Kind!="json")return null;
        try {
            using var d=JsonDocument.Parse(result.Body);
            var e=d.RootElement;
            if(e.ValueKind!=JsonValueKind.Object || !e.TryGetProperty("picks",out e))return null;
            if(e.ValueKind!=JsonValueKind.Array)return null;
            var a=e.EnumerateArray().Select(v=>v.GetInt32()).ToArray();
            return a.Any(i=>i<0||i>=length)?null:a.Distinct().ToArray();
        }catch{return null;}
    }

    [HideFromIl2Cpp]
    internal async Task<string> TrialDeskAsync(string json,CancellationToken token)
    {
        string Error(string reason)=>ReviewContext.Serialize(new {status="error",reason});
        try {
            token.ThrowIfCancellationRequested();
            string root=DataPaths.Root();
            var store=_memory;
            bool Live()=>!_endingSession && root==DataPaths.Root() && store!=null && ReferenceEquals(_memory,store)
                && _config.EmbodiedVerbsEnabled && _config.EmbodiedCodeEnabled && _config.LongTermMemoryEnabled
                && _config.MemoryDerivedWriteEnabled;
            if(!Live() || store==null)return Error("请先开启工作台、长期记忆和衍生写入。");
            var files=new CellFiles(root,s=>store.IsMentionTextAllowed(s));
            using var d=JsonDocument.Parse(json);
            var op=d.RootElement;
            string Field(string key)=>op.TryGetProperty(key,out var f)?f.GetString()??"":"";
            string action=Field("action"),id=Field("id"),text=Field("text");
            if(action=="list")
                return ReviewContext.Serialize(new{status="ok",items=files.OpenOffers().Where(e=>e.Player).Select(e=>e.Label),files=files.OfferFiles()});
            if(action=="remove")
                return files.StopOffer(id,true)?ReviewContext.Serialize(new{status="ok",id}):Error("这版已经不可用了。");
            if(action=="point")
            {
                var here=_localTrial;
                string receipt=Field("receipt"),note=Field("note");
                int row=op.GetProperty("row").GetInt32();
                if(here==null || here.Root!=root || here.Receipt!=receipt || row<0 || row>=here.Lines.Length)
                    return Error("这次试用已换过，请再试一次。");
                if(note.Length>480 || here.Lines[row].Length>4000)return Error("留言最多 480 字，单行最多 4000 字。");
                var point=new TrialPoint(receipt,row,here.Lines[row],note,here.Picks?.Contains(row));
                if(!files.AmendOffer(here.Id,e=>e.Player && e.Last?.receipt==receipt?
                    e with {Point=point,Pending=true}:null))return Error("这版已撤下或换过。");
                return ReviewContext.Serialize(new{status="ok",receipt,row,point.picked});
            }
            if(action=="sample")text=DemoLines;
            if(text.Length is 0 or > 60000 || text.IndexOf('\0')>=0)return Error("请放 1 到 60000 字。");
            if(action=="put")return files.OfferText(Field("title"),text) is { } name?
                ReviewContext.Serialize(new{status="ok",name}):Error("换个简短文件名，或检查材料权限。");
            var offer=action=="try"?files.GetOffer(id):null;
            bool demo=action=="sample";
            if(demo) {
                var earlier=files.OpenOffers().FirstOrDefault(x=>x.Player && !x.Once && x.Program.Code==DemoCode && x.Program.Modules==null);
                if(earlier!=null)return ReviewContext.Serialize(new{status="ok",id=earlier.Id,text});
            }else if(offer==null || !offer.Player || offer.Once && offer.Used)return Error("这版已经不可用了。");
            _stageClient ??= new LilithStageClient(root,Path.Combine(root,"LilithRoom"));
            var stage=_stageClient;
            string source=demo?DemoCode:CellModule.Body(offer!.Program.Code,offer.Program.Modules);
            var fresh=new CellInput("sample.txt",text);
            var packet=CellSession.ProgramPacket(source,new[]{fresh},null);
            var result=await stage.RunCellAsync(packet,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if(!Live() || !ReferenceEquals(stage,_stageClient))return Error("试用已中断。");
            bool success=result.Kind is "text" or "json";
            if(demo)
            {
                if(!success)return Error("示范运行未成功。");
                var origin=new CellOrigin(DemoCode,"",new[]{new CellSource("#sample",fresh.InputStamp)},"",
                    CellOrigin.Digest(null,result.Body),result.Kind,DateTimeOffset.UtcNow,false);
                var sample=files.PassOffer("借一个字 · 示范","前一句的末字，能接上后面哪一句的开头？每行一句。","player",origin,"");
                return sample==null?Error("示范没有放上。"):ReviewContext.Serialize(new{status="ok",id=sample.Id,text});
            }
            var lines=TrialLines(text);
            var picks=TrialPicks(result,lines.Length);
            string ticket=Guid.NewGuid().ToString("N");
            var report=new TrialReport(ticket,result.Kind,lines.Length,picks?.Length,DateTimeOffset.UtcNow);
            if(!files.AmendOffer(id,e=>e.Version!=offer!.Version || !e.Player || e.Once && e.Used?null:
                e with {Used=e.Used||success,Last=report,Pending=true}))return Error("这版已经换过了。");
            if(!success)return Error("这次没有得到文字或 JSON（"+result.Kind+"）。没用掉一次机会。");
            _localTrial=new LocalTrial(root,id,ticket,lines,picks);
            return ReviewContext.Serialize(new {status="ok",receipt=ticket,kind=result.Kind,value=result.Body,
                picks=picks??Array.Empty<int>(),declared=picks!=null,rows=lines,version=offer!.Version});
        }catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch{return Error("未完成，请核对试用材料、权限或工作台。");}
    }
}

