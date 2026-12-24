using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;

namespace LilithBridge;

// A small instrument input made from the same events already available
// to this turn. No positions, input content, titles, audio or transcript.
// Beat changes exist only in this session and only while opted in.
internal sealed class MomentTape
{
    private readonly List<(DateTimeOffset At,int Bpm)> _beats = new();
    internal void Tempo(DateTimeOffset at, int bpm)
    {
        if (bpm == 0) { _beats.Clear(); return; }
        if (_beats.Count > 0 && Math.Abs(_beats[_beats.Count-1].Bpm - bpm)<5
            && at - _beats[_beats.Count-1].At < TimeSpan.FromMinutes(2)) return;
        _beats.Add((at,bpm));
        if (_beats.Count>32) _beats.RemoveAt(0);
    }

    internal MomentFrame Capture(BridgeConfig config, IEnumerable<LilithSceneEvent> recent, DateTimeOffset now) =>
        new(now, recent.Where(e=>e.Timestamp<=now && e.Timestamp>now.AddMinutes(-5) && MomentFrame.Kind(e)!=null).TakeLast(64).ToArray(),
            MomentFrame.BeatsEnabled(config) ? _beats.Where(b=>b.At<=now && b.At>now.AddMinutes(-5)).ToArray()
            : Array.Empty<(DateTimeOffset,int)>());
}

internal sealed class MomentFrame
{
    internal bool Empty => _seen.Length==0 && _beats.Length==0;
    internal const string Key = "#moments";
    internal const string Tip = "最近几分钟落在你身上的动作和获准的节拍记录。JSON 数组，n 是行号，ms 从最早一行起算，ago_ms 是距本轮多久。kind 有轻触、双击、长按、右键、拖起、放下、节拍。area、duration_ms、bpm 不一定有。";
    internal static bool BeatsEnabled(BridgeConfig cfg) => cfg.SensoryEnabled && cfg.SensoryBeatGrooveEnabled;
    internal static string? Kind(LilithSceneEvent e) => e.Kind switch
    {
        SceneEventKind.NativeHitArea => "轻触",
        SceneEventKind.Touch when e.Details!="interact_start" => "轻触",
        SceneEventKind.LongPress => "长按",
        SceneEventKind.DoubleClick => "双击",
        SceneEventKind.RightClick => "右键",
        SceneEventKind.DragStart => "拖起",
        SceneEventKind.DragEnd when e.Actor == "player" => "放下",
        _ => null
    };
    private static string? Area(string value)
    {
        string name = SessionState.AreaName(value);
        return name is "头" or "脸" or "身体" or "胸口" or "肩膀" or "手" or "裙子" or "腿" or "脚" or "身上" ? name : null;
    }

    private readonly DateTimeOffset _now;
    private readonly LilithSceneEvent[] _seen;
    private readonly (DateTimeOffset At,int Bpm)[] _beats;

    internal MomentFrame(DateTimeOffset now, LilithSceneEvent[] seen, (DateTimeOffset,int)[] beats)
    { _now=now; _seen=seen; _beats=beats; }
    internal sealed record Row(int n, int ms, int ago_ms, string kind, string? area, int? duration_ms, int? bpm);
    private static int Ms(TimeSpan span) => (int)Math.Round(span.TotalMilliseconds);
    internal Row[] Read(MemoryStore store, DateTimeOffset since, bool tempo)
    {
        var entries = new List<(DateTimeOffset At, LilithSceneEvent? Event, int? Bpm)>();
        foreach (var item in _seen)
            if (item.Timestamp>since && store.IsRequestSceneAllowed(item)) entries.Add((item.Timestamp,item,null));
        if (tempo) foreach (var beat in _beats)
            if (beat.At>since) entries.Add((beat.At,null,beat.Bpm));
        var sorted = entries.OrderBy(x=>x.At).ToArray();
        return sorted.Select((e,i)=>new Row(i,Ms(e.At-sorted[0].At),Ms(_now-e.At),
            e.Event==null ? "节拍" : Kind(e.Event)!, e.Event==null ? null : Area(e.Event.Area),
            e.Event is { Duration: >0 and <=300 } source ? (int)Math.Round(source.Duration*1000d) : null, e.Bpm)).ToArray();
    }

    // A page may bring a handmade instrument to mind once. It never runs it.
    // Only a new cluster of physical actions in the room counts. BPM updates
    // and our own movement are not the player knocking on the window.
    internal bool FreshTouches(MemoryStore store, DateTimeOffset after)
    {
        var taps = Read(store,after,false).Where(e=>e.ago_ms<=45000
            && e.kind is "轻触" or "长按" or "双击").OrderBy(e=>e.ago_ms).ToArray();
        for(int i=2;i<taps.Length;++i)
            if(taps[i].ago_ms-taps[i-2].ago_ms<=15000 && taps[i].ago_ms>taps[i-2].ago_ms) return true;
        return false;
    }
    internal static CellInput Input(Row[] records) => new(Key,ReviewContext.Serialize(records));
    internal static int[]? Selection(CellResult result, int total)
    {
        if (result.Kind is not ("json" or "text") || result.Body.Length>16384) return null;
        try
        {
            using var doc=JsonDocument.Parse(result.Body, new JsonDocumentOptions { MaxDepth=12 });
            var selected=doc.RootElement;
            if(selected.ValueKind==JsonValueKind.Object && selected.TryGetProperty("picks",out var picks)) selected=picks;
            if(selected.ValueKind!=JsonValueKind.Array || selected.GetArrayLength()>8) return null;
            var chosen=new SortedSet<int>();
            foreach(var p in selected.EnumerateArray())
            {
                var id=p.ValueKind==JsonValueKind.Object && p.TryGetProperty("n",out var slot)?slot:p;
                if(id.ValueKind!=JsonValueKind.Number || !id.TryGetInt32(out int n) || n<0 || n>=total)return null;
                chosen.Add(n);
            }
            return chosen.ToArray();
        }
        catch (JsonException) { return null; }
    }
}

// Kept separately from the executable and the user's records. The only
// thing a later run can do is point to rows on a new, finite observation.
// There is no wakeup, looping worker or path from its output to its source.
internal sealed record MomentChoice(string Command, string Program, DateTimeOffset After);
internal sealed record UsedInstrument(string Command,string Program)
{
    internal bool Current(string root,Func<string,bool> allowed)
    {
        try
        {
            return Command is { Length:>1 } && CellFiles.IsLabel(Command) && allowed(Command)
                && new CellFiles(root,allowed).Command(Command) is { } code
                && code.Sources.Length==1 && code.Sources[0].Input==MomentFrame.Key
                && CellSession.ProgramHash(code)==Program && CellModule.Valid(code.Modules,allowed);
        }
        catch {return false;}
    }
}
internal sealed partial class CellFiles
{
    private const string ChoiceName = "下一段.json";
    private const string ChoiceDir = "试样";
    private static readonly object MomentLock = new();
    internal bool HasChoice => File.Exists(Path.Combine(_root,ChoiceDir,ChoiceName));
    internal MomentChoice? Waiting()
    {
        lock (MomentLock)
        {
            string? text = Read(ChoiceDir,ChoiceName);
            if (text is not { Length: >0 and <=4096 }) return null;
            var pick = JsonSerializer.Deserialize<MomentChoice>(text);
            return pick is { Command: { Length: >0 }, Program.Length:64 } && IsLabel(pick.Command)
                && pick.After != default && _allowed(pick.Command) ? pick : null;
        }
    }
    internal void SaveChoice(MomentChoice choice)
    {
        lock (MomentLock)
        {
            var dir = Folder(ChoiceDir,true);
            var path = Path.Combine(dir,ChoiceName);
            var temp = Path.Combine(dir,Guid.NewGuid().ToString("N")+".part");
            using (var stream = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                byte[] bytes=Utf8.GetBytes(JsonSerializer.Serialize(choice));
                stream.Write(bytes,0,bytes.Length);
            }
            if (File.Exists(path)) File.Replace(temp,path,null);
            else File.Move(temp,path);
        }
    }
    internal bool TakeChoice(MomentChoice choice)
    {
        lock (MomentLock)
        {
            if (Waiting()!=choice) return false;
            File.Delete(Path.Combine(Folder(ChoiceDir,false),ChoiceName));
            return true;
        }
    }
}

internal sealed partial class DialogueRequest
{
    internal MomentFrame? Gestures { get; set; }
    internal UsedInstrument? TriedOnTouches { get; set; }
    internal UsedInstrument? InstrumentFor(string occasion,string text) =>
        TriedOnTouches is { } tried && (text.IndexOf(tried.Command,StringComparison.Ordinal)>-1 ||
            occasion.IndexOf(tried.Command,StringComparison.Ordinal)>-1) ? tried : null;
    internal Func<bool>? LiveBeats { get; set; }
    internal Func<Task<string>>? UseMomentProgram { get; set; }
    private Task<string>? _readingMoments;
    internal Task<string> MomentContext() => _readingMoments ??= UseMomentProgram?.Invoke() ?? Task.FromResult("");
}

internal sealed partial class CellSession
{
    private bool UseTempo => _owner.LiveBeats?.Invoke()==true && MomentFrame.BeatsEnabled(_owner.RequestConfig);
    private bool CanWaitForMoment => Available && _owner.Gestures!=null && _owner.RequestConfig.MemoryDerivedWriteEnabled
        && _owner.RequestConfig.LongTermMemoryEnabled;
    private string? SaveMomentChoice(CellCall call, Run run, string? saved)
    {
        if (!call.Listen || !CanWaitForMoment) return null;
        string key = saved ?? call.Command;
        if (_owner.Gestures==null || _owner.ReviewStore==null || run.Origin.ArgumentsDigest.Length!=0
            || (run.Origin.Sources.Length!=1 || run.Origin.Sources[0].Input!=MomentFrame.Key) || !CellFiles.IsLabel(key)
            || _files.Command(key) is not { } command || ProgramHash(command)!=ProgramHash(run.Origin))
            return "要单用 #moments 试跑，把这版程序起名留好，下一次才能用。";
        var rows = _owner.Gestures.Read(_owner.ReviewStore, DateTimeOffset.MinValue,UseTempo);
        if (MomentFrame.Selection(run.Result,rows.Length)==null)
            return "下次只带回你选中的几处。让程序返回 n 的数组，最多八个，不想挑可返回 []。";
        if (!run.Result.MomentsRead)
            return "程序没有读进这次的动作，下一段还没接上。可以用 JSON.parse(files[0].text) 代替写死的记录再试。";
        _files.SaveChoice(new(key,ProgramHash(command),DateTimeOffset.UtcNow));
        return "下次有新动作或节拍的交谈或独处时，用这版程序挑一次。不会叫醒你。";
    }

    internal async Task<string> UseMomentProgram()
    {
        if (_owner.Gestures==null || _owner.Gestures.Empty || !_files.HasChoice || !CanWaitForMoment || _owner.ReviewStore is not { } store
            || _owner.IsAutonomousImpulse && !_owner.PersonalTime || _owner.UserEventId.Length==0 && !_owner.IsAutonomousImpulse) return "";
        try
        {
            MomentChoice choice;
            CellOrigin program;
            MomentFrame.Row[] rows;
            using (store.ForWorkIn(_owner))
            {
                if (_files.Waiting() is not { } saved) return "";
                choice = saved;
                rows = _owner.Gestures.Read(store, choice.After, UseTempo);
                if (rows.Length==0 || _files.Command(choice.Command) is not { } found
                    || ProgramHash(found)!=choice.Program || !CellModule.Valid(found.Modules,Allowed)
                    || !_files.TakeChoice(choice)) return "";
                program=found;
            }
            bool Current()
            {
                using var scope = store.ForWorkIn(_owner);
                return _live() && !_owner.IsCancelled && _files.Command(choice.Command) is { } item
                    && ProgramHash(item)==choice.Program && rows.SequenceEqual(_owner.Gestures.Read(store,choice.After,UseTempo));
            }
            string packet = ProgramPacket(CellModule.Body(program.Code,program.Modules),new[]{MomentFrame.Input(rows)},null);
            CellResult result;
            using (var timeout=CancellationTokenSource.CreateLinkedTokenSource(_owner.Token))
            {
                timeout.CancelAfter(1800);
                result=await _stage.RunCellAsync(packet,timeout.Token).ConfigureAwait(false);
            }
            var picked=MomentFrame.Selection(result,rows.Length);
            NativeEventLog.Trace("work.moments","mod","system","one new sample",
                "records="+rows.Length+";returned="+(picked?.Length ?? -1));
            if (!result.MomentsRead || picked==null || picked.Length==0 || !Current()) return "";
            _owner.AddStorySupply(Current);
            var lines = picked.Select(i=>{
                var e=rows[i];
                return "第"+(i+1)+"条 "+e.ago_ms+"毫秒前 "+e.kind+e.area
                    +(e.duration_ms is int duration?" "+duration+"毫秒":"")
                    +(e.bpm is int bpm?" 约"+bpm+" BPM":"");
            });
            return Environment.NewLine+"[你留的程序 "+ReviewContext.Serialize(choice.Command)
                +" 从刚才"+rows.Length+"条记录中挑了这些片段] "+string.Join("，",lines)
                +"。这一次已经用过。"+(picked.Length<rows.Length?"还有"+(rows.Length-picked.Length)+"条没选进来，完整间隔可以再读 #moments。":"");
        }
        catch (Exception e)
        {
            NativeEventLog.Trace("work.moments","mod","system","sample unavailable",e.GetType().Name);
            return "";
        }
    }
}
