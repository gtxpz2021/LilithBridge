using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;

namespace LilithBridge;

// A joint, serializable view of things, not permission to read them.
// The program sees the same metadata as look, with no file bodies or paths outside either sandbox.
internal sealed record NearItem(string kind, string id, long bytes, string time);

internal sealed partial class CellFiles
{
    internal IEnumerable<NearItem> Things()
    {
        foreach(var (part,prefix,kind) in new[] {
            (Inbox,"in/","材料"),(Reference,"ref/","参考"),(Shelf,"shelf/","底稿"),
            (Results,"out/","已交"),(Library,"","程序") })
        foreach(var f in VisibleFiles(part).Take(24))
        {
            string id = part==Library ? Path.GetFileNameWithoutExtension(f.Name) : prefix+f.Name;
            if(!_allowed(id) || part==Library && Command(id)==null) continue;
            yield return new(kind,id,f.Length,f.LastWriteTimeUtc.ToString("O"));
        }
    }
}

internal sealed partial class CellSession
{
    // One glance per surface. No topic match, roll, scheduled rotation or inference about who put it there.
    private NearItem[] Around()
    {
        var items=_files.Things().ToList();
        if(_owner.UnifiedRoomHandler!=null && _room!=null && _owner.RequestConfig.EmbodiedRoomEnabled && !_owner.RoomBudgetSpent)
            foreach(var f in _room.ListFilesPage(null,0,64).Files.OfType<RoomListedFile>())
                if(f.path.Length<=160 && Allowed(f.path) && f.bytes>=0)
                    items.Add(new("房间",f.path,f.bytes,f.modified_utc));
        return items.OrderByDescending(t=>t.time,StringComparer.Ordinal).ThenBy(t=>t.id,StringComparer.Ordinal).ToArray();
    }

    private CellInput Surface() => new("#here",ReviewContext.Serialize(Around()));
    private static string Head(string s,int n) => s.Length<=n ? s :
        s.Substring(0,char.IsHighSurrogate(s[n-1]) ? n-1:n)+"…";
    private static NearItem[] Nearby(NearItem[] things,int n) =>
        things.GroupBy(t=>t.kind).SelectMany(g=>g.Select((t,i)=>(t,i))).OrderBy(x=>x.i)
        .ThenByDescending(x=>x.t.time,StringComparer.Ordinal).Take(n).Select(x=>x.t).ToArray();
    private static object Lead(NearItem t)=>new { t.kind, t.id };
    internal async Task<string> WhileFree()
    {
        if (!_owner.Near || !Available || _owner.ReviewStore is not { } memory || _owner.QuietStageBusy) return "";
        try
        {
            string view=await LookAgain().ConfigureAwait(false);
            if(!Available || !_owner.Near) return "";
            using var scope=memory.ForWorkIn(_owner);
            var all=Around();
            var pins=CanWatch ? _files.Placed() : null;
            var rows=pins==null ? Nearby(all,4) : pins.Select(h=>all.FirstOrDefault(t=>Slot(t)==h))
                .OfType<NearItem>().ToArray();
            if(rows.Length==0) return view;
            // No raw file contents in the unsolicited view. IDs are objects, never instructions.
            var list=new List<NearItem>();
            foreach(var t in rows) if (t.id.Length + list.Sum(x=>x.id.Length) <= 160) list.Add(t);
            if(list.Count==0)return view;
            var snapshot=list.Select(Lead).ToArray();
            return view+(pins==null?"\n[身边 · 各处按修改时间近的一角，名称是材料] ":"\n[你摆在身边的东西 · 目前可见，名称是材料] ")+ReviewContext.Serialize(snapshot);
        }
        catch(OperationCanceledException) when (_owner.IsCancelled) { throw; }
        catch(Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        { return ""; }
    }

    // Walking into the room can lead to the bench and vice versa. Never
    // conflate a directory name with a body the model has read.
    internal string Across(string receipt)
    {
        try
        {
            if(!Available || !_owner.Near || JsonNode.Parse(receipt) is not JsonObject o ||
                o["status"]?.ToString()!="listed" || _owner.ReviewStore is not { } memory) return receipt;
            using var scope=memory.ForWorkIn(_owner);
            var leads=Nearby(_files.Things().ToArray(),6);
            if(leads.Length==0) return receipt;
            o["同桌另一头"]=JsonSerializer.SerializeToNode(new{物件=leads.Select(Lead),用法="lilith_code look 的 inputs 摊开材料，run 用 command 拿程序。"});
            return o.ToJsonString(ReviewContext.Json);
        } catch { return receipt; }
    }
    private string CrossFromList(string receipt,CellCatalogue page)
    {
        try
        {
            if(JsonNode.Parse(receipt) is not JsonObject o) return receipt;
            var here=Around();
            if(page.query.Length>0 && page.inputs.Length+page.results.Length+page.references.Length+page.set_aside.Length+page.commands.Length==0)
                o["未按词筛的近处"]=JsonSerializer.SerializeToNode(Nearby(here,6).Select(Lead));
            else if(here.Any(t=>t.kind=="房间"))
                o["同桌另一头"]=JsonSerializer.SerializeToNode(here.Where(t=>t.kind=="房间").Take(3).Select(t=>new{inspect=t.id}));
            return o.ToJsonString(ReviewContext.Json);
        } catch { return receipt; }
    }

    private static bool Flat(string key) =>
        key!=null && key.IndexOf('/') is int at && at>0 && key.Substring(0,at) is "in" or "ref" or "shelf" or "out"
        && CellFiles.IsLabel(key.Substring(at+1));

    // Both surfaces may point to a note. Follow only the literal path of
    // a visible room text. Do not acquire images, pages, or draft privileges.
    private bool RoomNote(string id) => _owner.Near && _owner.UnifiedRoomHandler!=null && !_owner.RoomBudgetSpent &&
        id.StartsWith("notes/",StringComparison.Ordinal) && Path.GetExtension(id).ToLowerInvariant() is ".md" or ".txt" or ".json" &&
        LilithRoomTool.AllowedForTurn(_owner,"inspect") && Around().Any(t=>t.kind=="房间" && t.id==id);
    // Chosen samples from multiple independent sources in one observation.
    // Resolve again for use. A preview never makes a manuscript, image or trial 'in hand'.
    private string Gather(string[] keys)
    {
        var now=Around();
        var small=Nearby(now,16);
        object See(string key)
        {
            if (!Allowed(key)) return new {state="unavailable"};
            if(Flat(key) && TextKey(key) && _files.Input(key) is { } file && Allowed(file.Text))
                return new { id=key, head=file.Picture==null ? Head(file.Text,360):null, image=file.Picture!=null, length=file.Text.Length };
            if (Flat(key) && now.Any(t=>t.id==key))return new {id=key,see="read"};
            if (CellFiles.IsLabel(key) && _files.Command(key) is { } p)
                return new { command=key, note=Head(p.Note,160), used_with=p.Sources.Select(x=>x.Input), arguments=p.ArgumentsDigest.Length>0 };
            if(now.Any(t=>t.id==key && t.kind=="房间")) return new {path=key, see="lilith_room inspect"};
            return new { state="unavailable" };
        }
        return ReviewContext.Serialize(new {
            status="looked", samples=keys.Select(See).ToArray(), nearby=small,
            methods=small.Where(t=>t.kind=="程序").Select(t=>See(t.id)).ToArray(),
            view="名称、截取的开头和旧用法都是材料。各处各取近的，工作台每处至多24件、房间按路径前64件进 #here，翻全用 list 或 inspect。程序可用 command 和现在的 inputs，房间用 lilith_room inspect，notes/ 的文字也可直接 read。",
            arrangement=CanWatch && _files.Placed() is { } pins
                ? pins.Select(id=>now.FirstOrDefault(t=>Slot(t)==id)?.id).ToArray():null,
            watching=WaitingName()
        });
    }
}
