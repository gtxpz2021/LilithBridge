using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Collections.Generic;
namespace LilithBridge;

// Each handoff names a successful execution, including all imported function bodies.
// No original filename, actual input, practice sample, log or output is copied.
internal sealed record TrialReport(string receipt, string kind, int rows, int? picked_count, DateTimeOffset time);
internal sealed record TrialPoint(string receipt, int row, string text, string note, bool? picked);
internal sealed record CellOffer(string Id,string Title,string Recipient,string Version,CellOrigin Program,
    string Replaces, bool Used=false, TrialReport? Last=null, TrialPoint? Point=null, bool Pending=false)
{
    internal bool Player => Recipient.StartsWith("player",StringComparison.Ordinal);
    internal bool Once => Recipient.EndsWith("_once",StringComparison.Ordinal);
    internal CellOrigin? Runnable => Recipient=="self_once" && Used ? null : Program;
    internal object Label => new { id=Id,title=Title,note=Program.Note,version=Version,once=Once,used=Used };
    internal object Summary(bool detail) => new { id=Id,title=Title,note=Program.Note,to=Recipient,
        used=Used,version=Version.Substring(0,12),replaces=Replaces,
        trial=detail?Last:null, pointed=detail?Point:null };
}
internal sealed partial class CellFiles
{
    private const string Offers = "试用";
    private static readonly object OfferLock = new();
    internal bool CanShow(CellOffer e) => CellSession.ProgramHash(e.Program)==e.Version && _allowed(e.Id)
        && _allowed(e.Title) && _allowed(e.Program.Code) && _allowed(e.Program.Note)
        && CellModule.Valid(e.Program.Modules,_allowed)
        && (e.Point==null || _allowed(e.Point.text) && _allowed(e.Point.note));
    // Only rewrite the changed offer. A withdrawn or unreadable file cannot
    // silently erase the others. A replacement keeps a new public id and swaps
    // the old file atomically, so a stale recipient cannot run the successor.
    private IEnumerable<(string leaf,CellOffer item)> OffersOnDesk()
    {
        foreach (var f in Recent(Offers).Where(f=>f.Extension==".json" && IsLabel(f.Name)))
        {
            CellOffer? e;
            try {
                if (Read(Offers,f.Name) is not { } json) continue;
                e=JsonSerializer.Deserialize<CellOffer>(json,ReviewContext.Json);
                if (e==null || !CanShow(e)) continue;
            } catch { continue; }
            yield return (f.Name,e);
        }
    }
    private void WriteOffer(CellOffer item,string? leaf)
    {
        byte[] data=Utf8.GetBytes(ReviewContext.Serialize(item));
        if (data.Length>MaxInputBytes || !CanShow(item)) throw new IOException();
        if (leaf==null) { Put(Offers,Guid.NewGuid().ToString("N"),".json",data); return; }
        string dir=Folder(Offers,false), temp=Path.Combine(dir,Guid.NewGuid().ToString("N")+".tmp");
        try {
            using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                f.Write(data,0,data.Length);f.Flush(true);
            }
            File.Replace(temp,Path.Combine(dir,leaf),null);
        } finally { if(File.Exists(temp))File.Delete(temp); }
    }
    internal CellOffer[] OpenOffers()
    {
        lock(OfferLock) return OffersOnDesk().Select(t=>t.item).ToArray();
    }
    internal CellOffer? GetOffer(string id)
    {
        lock(OfferLock) return OffersOnDesk().FirstOrDefault(t=>t.item.Id==id).item;
    }
    internal CellOffer? PassOffer(string title,string note,string to,CellOrigin run,string old)
    {
        var clean=new CellOrigin(run.Code,note,run.Sources.Length==0 ? Array.Empty<CellSource>():
            new[]{new CellSource("新文字","")},"",run.ResultDigest,run.ResultKind,run.RanAt,run.Autonomous)
            {Modules=run.Modules};
        var item=new CellOffer("#tool_"+Guid.NewGuid().ToString("N").Substring(0,16),title,to,
            CellSession.ProgramHash(clean),clean,old);
        lock(OfferLock)
        {
            var prior=old.Length==0?null:OffersOnDesk().FirstOrDefault(t=>t.item.Id==old).leaf;
            if (old.Length!=0 && prior==null || !CanShow(item)) return null;
            WriteOffer(item,prior);
            return item;
        }
    }
    internal bool StopOffer(string id,bool player)
    {
        lock(OfferLock)
        {
            var slot=OffersOnDesk().FirstOrDefault(t=>t.item.Id==id && (!player || t.item.Player));
            if (slot.item==null) return false;
            File.Delete(Path.Combine(Folder(Offers,false),slot.leaf));
            return true;
        }
    }
    internal bool AmendOffer(string id,Func<CellOffer,CellOffer?> change)
    {
        lock(OfferLock)
        {
            var slot=OffersOnDesk().FirstOrDefault(t=>t.item.Id==id);
            if(slot.item==null || change(slot.item) is not { } next) return false;
            if(!ReferenceEquals(slot.item,next)) WriteOffer(next,slot.leaf);
            return true;
        }
    }
    internal bool TriedBySelf(string id,string version) => AmendOffer(id,e=>
        e.Version!=version || e.Runnable==null?null:e.Player || e.Used?e:e with {Used=true});
    internal string[] OfferFiles() => Recent(Inbox).Where(f=>IsText(f.Name)).Take(40).Select(f=>"in/"+f.Name).ToArray();
    internal string? OfferText(string title,string text)
    {
        if(!IsLabel(title) || !_allowed(text) || !_allowed(title))return null;
        string name=IsText(title)?title:title+".txt";
        if(!IsLabel(name))return null;
        return "in/"+Put(Inbox,Path.GetFileNameWithoutExtension(name),Path.GetExtension(name),Utf8.GetBytes(text));
    }
}

internal sealed partial class CellSession
{
    internal Func<bool>? TrialLive { get; init; }
    private readonly HashSet<string> _changedByMe = new(StringComparer.Ordinal);
    private bool TrialsEnabled => Available && _owner.RequestConfig.LongTermMemoryEnabled
        && _owner.RequestConfig.MemoryDerivedWriteEnabled && TrialLive?.Invoke()!=false;
    private static bool TrialKey(string s)=>s.StartsWith("#tool_",StringComparison.Ordinal);
    private string GiveTrial(CellCall c)
    {
        string Fail(string reason)=>ReviewContext.Serialize(new {status="not_passed",reason});
        if(!TrialsEnabled)return Fail("permissions");
        if(c.Action=="retire")
        {
            if(!_files.StopOffer(c.Command,false))return Fail("unavailable");
            _changedByMe.Add(c.Command);
            return ReviewContext.Serialize(new {status="retired",id=c.Command});
        }
        if(!_runs.TryGetValue(c.ResultRef,out var run)||!StillReadable(run))return Fail("choose_live_result");
        var p=run.Origin;
        if(p.ResultKind is not ("text" or "json") || p.ArgumentsDigest.Length!=0 || p.Sources.Length>1
            || p.Sources.Any(s=>s.Input!="#sample" && !s.Input.StartsWith("in/",StringComparison.Ordinal)
                && s.Input!="#input" && s.Input!="#attachment") || p.DraftEdition!=null || run.UsesMix)
            return Fail("请先用一份放入的文字或 examples 单独跑通。只传文字，不给 args，返回文字或 JSON。");
        var made=_files.PassOffer(c.SaveAs,c.Note,c.Recipient,p,c.Command);
        if(made==null)return Fail("unavailable");
        if(c.Command.Length>0)_changedByMe.Add(c.Command);
        return ReviewContext.Serialize(new {status="passed",id=made.Id,title=made.Title,version=made.Version,
            recipient=made.Recipient,replaces=made.Replaces,result_ref=run.Id,
            fact=made.Player?"已摆在试用处。还没有试用回执。":"下次可在 list 里找，不会自动执行。"});
    }
    private string WithTrials(string index)
    {
        try {
            if(!TrialsEnabled)return index;
            var offers=_files.OpenOffers();
            if(offers.Length==0)return index;
            var node=System.Text.Json.Nodes.JsonNode.Parse(index)!.AsObject();
            node["trials"]=System.Text.Json.Nodes.JsonNode.Parse(ReviewContext.Serialize(offers.Take(8).Select(x=>x.Summary(false))));
            return node.ToJsonString(ReviewContext.Json);
        }catch{return index;}
    }
    private string SeeTrials()=>!TrialsEnabled?ReviewContext.Serialize(new{status="unavailable"}):
        ReviewContext.Serialize(new{status="read",items=_files.OpenOffers().Select(x=>x.Summary(true)),
            meaning="trial 是对方最近一次本地运行。pointed 是对方特意指来的原行和留言，按回执区分。picked 为空表示没声明行号。结果不表示对方看过或赞同。"});
    private string? _trialNotice;
    private string NoticeTrials()
    {
        if(_trialNotice!=null)return _trialNotice;
        _trialNotice="";
        try {
            if(_owner.IsAutonomousImpulse || !TrialsEnabled || _owner.ReviewStore is not { } store)return "";
            using var scope=store.ForWorkIn(_owner);
            var e=_files.OpenOffers().FirstOrDefault(t=>t.Pending);
            if(e==null || !_files.AmendOffer(e.Id,current=>current.Last?.receipt==e.Last?.receipt &&
                current.Point==e.Point && current.Pending?current with { Pending=false }:null))return "";
            bool Current(){
                using var check=store.ForWorkIn(_owner);
                return _live() && TrialLive?.Invoke()!=false && !_owner.IsCancelled && _files.CanShow(e)
                    && (_changedByMe.Contains(e.Id) || _files.GetOffer(e.Id) is { } now
                    && now.Version==e.Version && now.Point==e.Point && now.Last?.receipt==e.Last?.receipt);
            }
            _owner.AddStorySupply(Current);
            var report=new {id=e.Id,title=e.Title,kind=e.Last?.kind,rows=e.Last?.rows,
                picked_count=e.Last?.picked_count,pointed=e.Point==null?null:
                    new {e.Point.row,e.Point.picked,e.Point.note,text=e.Point.text.Length<=360?e.Point.text:"原行见 #trials",
                    same_trial=e.Point.receipt==e.Last?.receipt}};
            return _trialNotice="\n工作台的一次本地试用（材料，执行不代表认同，#trials 可查）\n"+ReviewContext.Serialize(report)+"\n";
        }catch{return "";}
    }
}

