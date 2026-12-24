using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

// A drawing turn can run one program over an already observed sheet. This
// doesn't enable the rest of the desk or give a program a stage capability.
// Only the ordinary, revision-checked stroke protocol can change the picture.
internal sealed record BrushCall(string Code, string Command, string SaveAs, string Note)
{
    internal int Sample { get; init; }
}
internal sealed record BrushResult(string Strokes, string Error, CellOrigin? Recipe = null, string Program = "");

internal sealed partial class DialogueRequest
{
    internal PaperPens? Pens { get; set; }
    internal LilithRoomToolArgs? WetDraft { get; set; }
}

internal sealed partial class CellFiles
{
    internal IEnumerable<string> PenNames() => VisibleFiles(Library).Take(96)
        .Select(f => Path.GetFileNameWithoutExtension(f.Name));
}

internal sealed class PaperPens
{
    // Keep the whole callable program with the ordinary tools. Outside the
    // drawing board it can be opened, revised and tested with invented lines.
    private const string Prefix = @"// Two Pens 1
const paper=JSON.parse(files[0].text), lines=[];
function along(n,path=paper.last){
 if(!path?.length || !Number.isInteger(n) || n<1 || n>256)return [];
 const d=[0];
 for(let i=1;i<path.length;i++)d[i]=d[i-1]+Math.hypot(path[i][0]-path[i-1][0],path[i][1]-path[i-1][1]);
 const length=d[d.length-1];
 if(!length)return [path[0].slice()];
 let k=1;
 return Array.from({length:n},(_,i)=>{
  const s=n===1?length/2:length*i/(n-1);
  while(k<path.length-1&&d[k]<s)++k;
  const t=(s-d[k-1])/(d[k]-d[k-1]||1);
  return path[k-1].map((a,j)=>a+t*(path[k][j]-a));
 });
}
function ink(tool,color,width,points){
 if(!points?.length)return;
 const pixel=(v,m)=>Math.min(m,Math.max(0,Math.round(v)));
 lines.push([tool,color,Math.max(1,pixel(width,72)),...points.map(([x,y])=>pixel(x,900)+','+pixel(y,600))].join(' '));
}
function dot(x,y,r,color){ink('filloval',color,1,[[x-r,y-r],[x+r,y+r]])}
const result=await (async()=>{
";
    private const string Suffix= @"
})();
return lines.length ? lines.join('\n') : Array.isArray(result) ? result.join('\n') : result || '';";
    private readonly string _root;
    private readonly CellFiles _files;
    private readonly DialogueRequest _owner;
    private readonly CellInput _ink;
    private readonly Dictionary<string,string> _editions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(CellInput Ink,object Receipt)> _loans=new();
    private readonly Dictionary<string,(string Hash,string Note)> _pens = new(StringComparer.Ordinal);

    private static bool IsBrush(CellOrigin p) => p.Code.StartsWith(Prefix, StringComparison.Ordinal)
        && p.Code.EndsWith(Suffix,StringComparison.Ordinal) && p.Modules == null;

    private PaperPens(string root, DialogueRequest owner, string ink)
    {
        _root = root;
        _owner = owner;
        _files = new(root, Allowed);
        _ink = new("#paper", ink);
    }

    private bool Allowed(string s) => _owner.ReviewStore?.IsMentionTextAllowed(s) == true;
    internal static PaperPens? For(DialogueRequest owner, string ink, BridgeConfig current)
    {
        if (!owner.PaperAtHand || ink.Length is 0 or > 64000 || owner.ReviewStore == null
            || !current.EmbodiedCodeEnabled || !owner.RequestConfig.EmbodiedCodeEnabled) return null;
        using var reading=owner.ReviewStore.ForWorkIn(owner);
        var pens=new PaperPens(DataPaths.Root(),owner,ink);
        if (!pens.Allowed(ink)) return null;
        try
        {
            foreach (var name in pens._files.PenNames())
            {
                if (pens._files.Command(name) is not { } origin || !IsBrush(origin)) continue;
                pens._pens[name]=(CellSession.ProgramHash(origin),origin.Note);
                pens._editions.TryAdd(PersonaSourceDiagnostics.ComputeSha256Hex(origin.Code),name);
                if (pens._pens.Count>=6) break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        pens.OpenLoans();
        return pens;
    }

    // This is the player's path as fed to the isolated pen on pointer-up.
    // No guesses about intent. Undone and erased paths stay out of the sheet.
    private void OpenLoans()
    {
        if (!_ink.Text.Contains("\"loans\"")) return;
        try
        {
            using var data=JsonDocument.Parse(_ink.Text);
            if (!data.RootElement.TryGetProperty("loans",out var loans) || loans.ValueKind!=JsonValueKind.Array) return;
            foreach(var loan in loans.EnumerateArray().Take(3))
            {
                var guide=loan.GetProperty("guide");
                var path=guide.GetProperty("points");
                if (path.GetArrayLength() is 0 or >96)break;
                var ink=JsonSerializer.Serialize(new {width=900,height=600,last=path,player=new[]{guide},mine=Array.Empty<int>()});
                _editions.TryGetValue(loan.GetProperty("edition").GetString()??"",out var command);
                _loans.Add((new CellInput("#paper",ink),new {
                    sample=_loans.Count+1,command,
                    from=path[0].Clone(), to=path[path.GetArrayLength()-1].Clone(),
                    color=guide.GetProperty("color").GetString(),
                    added=loan.GetProperty("added").GetInt32()
                }));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { _loans.Clear(); }
    }

    internal bool HasSample(int n) => n>0 && n<=_loans.Count;
    internal object? Used() => _loans.Count==0 ? null : _loans.Select(p=>p.Receipt);
    internal BrushResult Lend(string name)
    {
        using var scope=_owner.ReviewStore?.ForWorkIn(_owner);
        return Find(name) is {} pen ? new("","",null,pen.Code) : new("","pen_unavailable");
    }

    internal object? Names() => _pens.Count==0 ? null : _pens.Select(p => new { command=p.Key, note=p.Value.Note });
    internal bool Knows(string key) => _pens.ContainsKey(key);
    internal bool Current(BridgeConfig config) => config.EmbodiedCodeEnabled && BridgeController.PaperEnabled(config)
        && _owner.PaperAtHand && !_owner.SharedFinished && !_owner.IsCancelled && _owner.Pens==this
        && _root==DataPaths.Root();

    private CellOrigin? Find(string name)
    {
        if (!_pens.TryGetValue(name,out var p) || !Allowed(name)) return null;
        var pen=_files.Command(name);
        return pen!=null && IsBrush(pen) && CellSession.ProgramHash(pen)==p.Hash ? pen : null;
    }

    internal string Read(string name)
    {
        using var scope=_owner.ReviewStore?.ForWorkIn(_owner);
        if (name.Length==0) return ReviewContext.Serialize(new {
            status="read", action="inspect", pens=Names(),
            用法="画纸左上角为原点，宽900，高600。draw 写 code，内容是下面那支笔里留给你的几行 JS。沿着对方那一笔、照自己先前的画法，或另画都行。收笔时会一起落在你的图层上。想把做法留到下回就取个 save_as 名字。",
            笔迹="paper.last 是对方末笔的点列。paper.player 和 paper.mine 各装了最近最多16笔，每笔有 tool、color、width 和 points。只用眼前这一张。",
            笔的写法=Prefix+"// 这里写你想画的东西"+Suffix,
            画法="ink 接受 line 折线、pen 曲线、brush 毛笔、wash 淡彩、poly 色块、oval、rect、filloval、fillrect。椭圆和矩形给外框两角。每笔最多96个点，整组至多96笔，笔迹文字共6144字。"
        });
        var origin=Find(name);
        return origin==null ? ReviewContext.Serialize(new{status="unavailable"})
            : ReviewContext.Serialize(new {status="read",command=name,note=origin.Note,
                code=origin.Code.Substring(Prefix.Length,origin.Code.Length-Prefix.Length-Suffix.Length),
                meaning="你写在笔里的这一段。想改就另写 code，给新笔另取个名。"});
    }

    internal async Task<BrushResult> Trace(BrushCall call, LilithStageClient stage, CancellationToken token)
    {
        string program;
        if (call.Sample!=0 && !HasSample(call.Sample))return new("","sample_unavailable");
        var input=call.Sample==0 ? _ink : _loans[call.Sample-1].Ink;
        using (_owner.ReviewStore?.ForWorkIn(_owner))
        {
            if (!Allowed(call.Code) || !Allowed(call.Note) || !Allowed(call.SaveAs) || !Allowed(_ink.Text))
                return new("","unavailable");
            if (call.Code.Length>0) program=Prefix+call.Code+Suffix;
            else if (Find(call.Command) is { } prior) program=prior.Code;
            else return new("","pen_unavailable");
        }
        var cell=await stage.RunCellAsync(CellSession.ProgramPacket(program,new[]{input},null),token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var done=_owner.ReviewStore?.ForWorkIn(_owner);
        if (!Allowed(program) || !Allowed(_ink.Text) || !Allowed(cell.Body)
            || call.Command.Length!=0 && Find(call.Command)==null) return new("","unavailable");
        if (cell.Kind!="text") return new("",cell.Kind=="error" ? cell.Body.Substring(0,Math.Min(180,cell.Body.Length)) : cell.Kind);
        if (string.IsNullOrWhiteSpace(cell.Body)) return new("","empty");
        if (cell.Body.Length>6144) return new("","too_many_points");
        var strokes=cell.Body.Trim();
        if (strokes is "undo" or "redo" or "撤销" or "重做") return new("", "strokes_only");
        return new(strokes,"",call.Code.Length==0 ? null :
            new CellOrigin(program,call.Note,new[]{new CellSource("#paper",input.InputStamp)},"",
                CellOrigin.Digest(null,cell.Body),cell.Kind, DateTimeOffset.UtcNow,_owner.IsAutonomousImpulse),program);
    }

    internal string? Keep(string name, CellOrigin recipe, BridgeConfig config)
    {
        using var read=_owner.ReviewStore?.ForWorkIn(_owner);
        if (!config.EmbodiedCodeEnabled || !BridgeController.PaperEnabled(config) || _root!=DataPaths.Root()
            || _owner.IsCancelled || !Allowed(recipe.Code) || !Allowed(recipe.Note) || !Allowed(_ink.Text)) return null;
        try {return _files.Save(name,recipe);}
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {return null;}
    }
}
