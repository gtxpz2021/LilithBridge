using System.Text.Json;
using System.Text;
namespace LilithBridge;

// One local, replaceable instrument. A name by itself is insufficient.
// No original arguments, materials, return value or code go into this file.
internal sealed record NextLook(string Id, string Command, string Program, CellSource[] Inputs, string Output)
{
    public bool PutAway { get; init; }
}

internal sealed partial class CellFiles
{
    // Local to a single CellSession. Only automatic impressions
    // and broad listings omit these things. An exact read still works.
    internal HashSet<string> Aside { get; }=new(StringComparer.Ordinal);
    private const string LookFile="再看一次.json";
    internal NextLook? WaitingLook()
    {
        lock (MomentLock)
        {
            string? data=Read(ChoiceDir,LookFile);
            if(data is not {Length:>0 and <=8192}) return null;
            var n=JsonSerializer.Deserialize<NextLook>(data);
            return n is {Id.Length:32,Command.Length:>0,Program.Length:64,Inputs.Length:>0 and <=8,Output.Length:64}
                && IsLabel(n.Command) && _allowed(n.Command) &&
                n.Inputs.All(s=>s is {Input.Length:>0 and <=256,Digest.Length:64} && _allowed(s.Input)) ? n:null;
        }
    }
    internal bool PlaceLook(NextLook? next, string? expected=null)
    {
        lock(MomentLock)
        {
            if(expected!=null && WaitingLook()?.Id!=expected) return false;
            string dir=Folder(ChoiceDir,next!=null);
            string path=Path.Combine(dir,LookFile);
            if(next==null)
            {
                if(!File.Exists(path)) return false;
                File.Delete(path);
                return true;
            }
            string data=JsonSerializer.Serialize(next,ReviewContext.Json);
            if(!_allowed(data) || data.Length>8192)return false;
            string temp=Path.Combine(dir,Guid.NewGuid().ToString("N")+".part");
            using (var s=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                var bytes=Utf8.GetBytes(data);
                s.Write(bytes,0,bytes.Length);
                s.Flush(true);
            }
            if(File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
            return true;
        }
    }
}
internal sealed partial class CellSession
{
    private bool CanWatch => _owner.Near && Available && _owner.RequestConfig.LongTermMemoryEnabled &&
        _owner.RequestConfig.MemoryDerivedWriteEnabled;
    private string? WaitingName()=>CanWatch && _files.WaitingLook() is {PutAway:false} n &&
        _files.Command(n.Command) is { } program && ProgramHash(program)==n.Program ? n.Command:null;
    private string StopWatching()
    {
        if(CanWatch && _files.WaitingLook() is { PutAway:false } n &&
            _files.PlaceLook(n with { PutAway=true },n.Id))
            return ReviewContext.Serialize(new {status="removed",view="不再重跑。下一次独处，程序和那份输入也暂不摊开。原件都在，仍能按名字找。"});
        return ReviewContext.Serialize(new {status="not_removed"});
    }
    private static bool TextKey(string key)=>Flat(key) && Path.GetExtension(key).ToLowerInvariant() is
        ".csv" or ".txt" or ".json" or ".md" or ".jsonl" or ".log" or ".tsv";
    private CellInput? ForLook(string key)=>key=="#here" ? Surface():TextKey(key) ? _files.Input(key) : null;
    private string Watch(CellOrigin origin, string command)
    {
        if(!CanWatch || !CellFiles.IsLabel(command) || _files.Command(command) is not { } program ||
            ProgramHash(program)!=ProgramHash(origin) || origin.ArgumentsDigest.Length!=0 || origin.Sources.Length==0 ||
            origin.ResultKind is not ("text" or "json") || program.DraftEdition!=null)
            return "未摆。要试过的具名程序，直接从工作台文字或 #here 读，返回文字或 JSON，不传 args。";
        var inputs=new List<CellSource>();
        foreach(var s in origin.Sources)
        {
            var f=ForLook(s.Input);
            if(f==null||!Allowed(f.Text)) return "未摆。只接工作台文字或 #here。";
            // The newly saved program is itself on the desk. Baseline the
            // directory after saving; that write is not a change to wait for.
            if(s.Input!="#here" && f.InputStamp!=s.Digest) return "未摆。输入已换版。";
            inputs.Add(new(s.Input,f.InputStamp));
        }
        var next=new NextLook(Guid.NewGuid().ToString("N"),command,ProgramHash(origin),inputs.ToArray(),origin.ResultDigest);
        return CanWatch && _files.PlaceLook(next) ? "已摆。输入变化后的下一次独处试一遍，不另外叫醒。收起用 unwatch。" : "未摆。";
    }
    // Only on an existing personal-time request. Never schedule, speak,
    // save, replay a gesture, or ask the service for a new turn.
    private async Task<string> LookAgain()
    {
        if(!CanWatch || !_owner.PersonalTime || _owner.ReviewStore is not { } store)return "";
        NextLook choice;
        CellOrigin method;
        var current=new List<CellInput>();
        using(store.ForWorkIn(_owner))
        {
            if (_files.WaitingLook() is not { } n) return "";
            if(n.PutAway)
            {
                if(_files.PlaceLook(null,n.Id))
                {
                    _files.Aside.Add(n.Command);
                    foreach(var input in n.Inputs.Where(s=>TextKey(s.Input)))_files.Aside.Add(input.Input);
                }
                return "";
            }
            choice=n;
            if(_files.Command(choice.Command) is not { } p || ProgramHash(p)!=choice.Program || p.DraftEdition!=null)
            {
                _files.PlaceLook(null,n.Id);
                return "";
            }
            method=p;
            foreach(var src in choice.Inputs)
            {
                if(ForLook(src.Input) is not { } f || !Allowed(f.Text)) return "";
                current.Add(f);
            }
            if (current.Sum(f=>Encoding.UTF8.GetByteCount(f.Text))>CellFiles.MaxInputBytes ||
                current.Select(f=>f.InputStamp).SequenceEqual(choice.Inputs.Select(s=>s.Digest)))return "";
            _owner.Token.ThrowIfCancellationRequested();
            if(!_files.PlaceLook(null,n.Id))return "";
        }
        // At most one actual attempt, even if interrupted. Do not retry
        // non-deterministic code after a timeout or a lost service reply.
        var packet=ProgramPacket(CellModule.Body(method.Code,method.Modules),current,null);
        CellResult result;
        try
        {
            using var bound=CancellationTokenSource.CreateLinkedTokenSource(_owner.Token);
            bound.CancelAfter(4500);
            result=await _stage.RunCellAsync(packet,bound.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_owner.IsCancelled) { throw; }
        catch { result=new("unavailable",""); }
        // A file that she adds during this turn must not revoke the
        // earlier view. Recheck the names that were actually supplied.
        var held=current.Where(f=>f.Name=="#here").SelectMany(f=>JsonSerializer.Deserialize<NearItem[]>(f.Text)
            ?? Array.Empty<NearItem>()).ToArray();
        bool Current()
        {
            try
            {
                using var scope=store.ForWorkIn(_owner);
                return _live() && !_owner.IsCancelled && _owner.RequestConfig.NearThingsEnabled &&
                    _files.Command(choice.Command) is { } v && ProgramHash(v)==choice.Program &&
                    held.All(t=>Allowed(t.id)) &&
                    choice.Inputs.Select((s,i)=>s.Input=="#here" ? current[i].InputStamp : ForLook(s.Input)?.InputStamp)
                        .SequenceEqual(current.Select(f=>f.InputStamp));
            }
            catch {return false;}
        }
        if(!CanWatch || !Current())return "";
        string? value=result.Kind is "text" or "json" && Allowed(result.Body) ? Head(result.Body,160):null;
        if(value!=null && !Allowed(value)) return "";
        var changed=choice.Inputs.Where((s,i)=>s.Digest!=current[i].InputStamp).Select(s=>s.Input).ToArray();
        if(value is "" or "[]" or "null")return "";
        _owner.AddStorySupply(Current);
        return "\n[你摆的程序 · 输入变化后这一次试用，已收起。输出只是材料] "+
            ReviewContext.Serialize(new {command=choice.Command,changed, result=value,
                same_result=value==null ? (bool?)null : choice.Output==CellOrigin.Digest(null,result.Body),
                status=value==null?"no_text_result":"returned"});
    }
}
