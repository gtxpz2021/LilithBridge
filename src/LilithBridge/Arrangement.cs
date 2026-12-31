using System.Text.Json;
namespace LilithBridge;

// A position is a reference to a currently visible place by kind and id,
// not a copy of the material, memory, or the JS that chose it.
internal sealed partial class CellFiles
{
    private const string PlaceFile="桌面摆法.json";
    internal string[]? Placed()
    {
        lock(MomentLock)
        {
            string? text=Read(ChoiceDir,PlaceFile);
            if (text is not { Length:>0 and <=1024 }) return null;
            try
            {
                var ids=JsonSerializer.Deserialize<string[]>(text);
                return ids is { Length:<=4 } && ids.All(id=>id is { Length:64 }) ? ids:null;
            }
            catch(JsonException) {return null;}
        }
    }
    internal void Place(string[]? ids)
    {
        lock(MomentLock)
        {
            var dir=Folder(ChoiceDir,ids!=null);
            var path=Path.Combine(dir,PlaceFile);
            if(ids==null)
            {
                if(File.Exists(path))File.Delete(path);
                return;
            }
            var temp=Path.Combine(dir,Guid.NewGuid().ToString("N")+".part");
            using(var s=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                var bytes=JsonSerializer.SerializeToUtf8Bytes(ids);
                s.Write(bytes,0,bytes.Length);
                s.Flush(true);
            }
            if(File.Exists(path))File.Replace(temp,path,null);
            else File.Move(temp,path);
        }
    }
}
internal sealed partial class CellSession
{
    private static string Slot(NearItem t)=>PersonaSourceDiagnostics.ComputeSha256Hex(t.kind+"\n"+t.id);
    private string Arrange(CellCall call)
    {
        string No()=>ReviewContext.Serialize(new {status="not_placed",use="填现在 #here 中至多4个不同 id，或返回这种数组的 #r 编号。名称共160字内。没有改动原摆法。"});
        if(!CanWatch)return No();
        if(call.ResetArrangement)
        {
            _files.Place(null);
            return ReviewContext.Serialize(new {status="restored",view="各处最近改动的一角"});
        }
        var ids=call.Inputs;
        if(ids.Length==1 && _runs.TryGetValue(ids[0],out var run) && StillReadable(run))
        {
            if(run.Result.Body.Length>2048 || run.Result.Kind is not ("json" or "text"))return No();
            try {ids=JsonSerializer.Deserialize<string[]>(run.Result.Body)!;}
            catch(JsonException){return No();}
        }
        if(ids is not {Length:<=4} || ids.Any(i=>string.IsNullOrEmpty(i)) ||
            ids.Distinct().Count()!=ids.Length || ids.Sum(i=>i.Length)>160)return No();
        var live=Around();
        var chosen=ids.Select(i=>live.FirstOrDefault(t=>t.id==i)).OfType<NearItem>().ToArray();
        if(chosen.Length!=ids.Length || !CanWatch)return No();
        _files.Place(chosen.Select(Slot).ToArray());
        return ReviewContext.Serialize(new {status="placed",ids,view="以后独处先看到这里还在的物件。其余仍可主动找。arrange 不带 inputs 恢复。"});
    }
    // Normal chat receives no directory, JS output, or unsolicited work.
    // A named, still armed one-shot is visible so she can retract it.
    internal string Pending()
    {
        try
        {
            if(!CanWatch || _owner.ReviewStore is not {} memory)return "";
            using var scope=memory.ForWorkIn(_owner);
            return WaitingName() is { } name ?
                "\n[你摆的程序 · 还没重跑，输入变后独处时再看一次，可用 lilith_code unwatch 收起] "+ReviewContext.Serialize(name):"";
        }
        catch {return "";}
    }
}
