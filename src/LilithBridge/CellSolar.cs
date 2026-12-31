using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    internal Func<bool>? PaperInLight {get;set;}
    internal bool CanShowSill => CanExpose && !IsAutonomousImpulse && !UsesQuietRoomTools && !ReturningToCraft
        && BridgeController.PaperEnabled(RequestConfig) && PaperInLight!();
    internal bool CanExpose => PaperInLight!=null && CanCompute && WindowLight.Enabled(RequestConfig);
}

internal sealed partial class CellSession
{
    internal WindowLight? Sun {get;init;}
    internal Func<bool>? Bright {get;init;}
    private bool HasLight=>_owner.CanExpose && Sun!=null && Bright?.Invoke()==true;

    private Sunprint? MyPaper()
    {
        if(!HasLight)return null;
        var p=_files.ReadWindow();
        if(p!=null && !Allowed(p.Rule))throw new InvalidOperationException("paper_unavailable");
        return p;
    }
    private CellInput? FromWindow()
    {
        var paper=MyPaper();
        return paper?.Sheet(paper.Age(Sun!));
    }

    // The cell is called once when she makes a mask. A sampled moving
    // shadow, not a background script, lasts until her next intervention.
    private static string Cut(string formula)=> @"
const sheet=files.length?JSON.parse(files[0].text):null;
function older(x,y){return x>=0&&x<1&&y>=0&&y<1&&sheet ? Number(sheet.shade[Math.floor(y*75)*120+Math.floor(x*120)])/9:0;}
const make=(x,y,t,b,s,stamp)=>(
" + formula.TrimEnd(';') + @"
);
let s='';
for(let k=0;k<12;k++)for(let j=0;j<75;j++)for(let i=0;i<120;i++){
 const x=(i+.5)/120, y=(j+.5)/75, t=k/11, b=sheet?Number(sheet.blue[120*j+i])/9:0;
 const mask=sheet?Number(sheet.shade[120*j+i])/9:0;
 const stamp=(cx,cy,w=25/120)=>{
    if(!sheet || !sheet.at || !(w>0))return 0;
    const u=sheet.at[0]+Math.round((x-cx)*25/w),v=sheet.at[1]+Math.round((y-cy)*25*.625/w);
    return u<0||u>=120||v<0||v>=75?0:Number(sheet.veil[v*120+u])/9;
 };
 let v=make(x,y,t,b,mask,stamp);
 if(typeof v==='function')v=v(x,y,t,b,mask,stamp);
 if(!Number.isFinite(+v))throw Error('阴影需要是数或真假');
 s+=Math.round(Math.min(1,Math.max(0,Number(v)))*9);
}
return s;";

    // The player's print contains only the settled image. No formula,
    // future exposure, file paths or hidden stencils in the PNG.
    internal const string PrintBlue=@"
const {width:w,height:h,blue}=JSON.parse(files[0].text);
const S=8,M=46,W=w*S+2*M,H=h*S+2*M+14;
const paper=new OffscreenCanvas(W,H),pen=paper.getContext('2d'),out=pen.createImageData(W,H),d=out.data;
let seed=8093;
const rnd=()=>((seed=Math.imul(1664525,seed)+1013904223>>>0)/4294967296);
const mix=(a,b,t)=>a+(b-a)*t;
const f=(x,y)=>Number(blue[Math.max(0,Math.min(w-1,x))+w*Math.max(0,Math.min(h-1,y))])/9;
const clamp=t=>Math.min(1,Math.max(0,t));
const c=[[251,247,229],[172,207,213],[49,133,171],[12,74,140],[9,38,93]];
const sm=t=>t*t*(3-2*t);
for(let Y=0,q=0;Y<H;Y++)for(let X=0;X<W;X++){
 const a=X-M,b=Y-M,r=rnd(),g=(r-.5)*14+(rnd()-.5)*8;
 const x=(a+r*.85+.54*Math.sin(.15*b))/S-.5,y=(b+rnd()*.8+.65*Math.cos(.17*a))/S-.5;
 const u=Math.floor(x),v=Math.floor(y),fx=sm(x-u),fy=sm(y-v);
 const ink=mix(mix(f(u,v),f(u+1,v),fx),mix(f(u,v+1),f(u+1,v+1),fx),fy);
 const edge=Math.min(a+1.6*Math.sin(.12*b),w*S-a+1.7*Math.sin(.22*b),b+Math.sin(.2*a),h*S-b+1.2*Math.sin(.14*a))
            +2.4*Math.sin(.037*a+.03*b)+r*3;
 const t=4*clamp(clamp((edge+2)/4)*ink*(.98+.026*Math.cos(.017*a+.005*b)+.02*Math.sin(.049*b)+.055*(rnd()-.5)));
 const j=Math.min(3,Math.floor(t));
 for(let k=0;k<3;k++)d[q++]=mix(c[j][k],c[j+1][k],t-j)+g;
 d[q++]=255;
}
pen.putImageData(out,0,0);return paper;";

    private string? _blueInHand;
    private Run? _lastPrint;
    private string? _lastShadow;
    private async Task<(string,VisionImage?)> Expose(CellCall call,CancellationToken token)
    {
        (string,VisionImage?) Fail(string why)=> (ReviewContext.Serialize(new{status="unchanged",reason=why}),null);
        if(!HasLight||Sun is not {} light||!Available)return Fail("window_closed");
        var old=MyPaper();
        bool fresh=old==null || old.Fixed;
        string formula=call.Code.Trim();
        if(formula.StartsWith("return ",StringComparison.Ordinal))formula=formula.Substring(7).Trim();
        bool cut=formula.Length>0,finish=call.Action=="develop";
        if(!cut && old==null)return Fail("还没有纸。sun 给一行 code 剪个影子就能开始。");
        var paper=old;
        if(cut)
        {
            if(!Allowed(formula))return Fail("unavailable");
            int seconds=900;
            if(call.Args is {} args && args.TryGetProperty("minutes",out var value)){
                if(!value.TryGetDouble(out var minutes)||minutes<.25||minutes>240)return Fail("minutes 从 0.25 到 240。");
                seconds=(int)Math.Round(minutes*60d);
            }
            var before=fresh?Array.Empty<CellInput>():new[]{old!.Sheet(old.Age(light))};
            string packet=ProgramPacket(Cut(formula),before,null);
            var took=await _stage.RunCellAsync(packet,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if(!HasLight || !Available || !Allowed(formula))return Fail("window_closed");
            if(took.Kind=="error" && Allowed(took.Body))return Fail(took.Body.Substring(0,Math.Min(took.Body.Length,180)));
            if(took.Kind!="text" || took.Body.Length!=Sunprint.Count*Sunprint.Frames || took.Body.Any(c=>c<'0'||c>'9'))
                return Fail("没剪成。code 写一个 0 到 1 的表达式。");
            _owner.ObserveCodeExecution(packet);
            paper=Sunprint.Change(light,old,formula,took.Body,seconds);
        }
        if(paper==null)return Fail("empty");
        if(finish && !paper.Fixed)paper=paper.Checkpoint(light) with {Id=Guid.NewGuid().ToString("N"),SheetId=paper.Surface,Fixed=true};
        long ms=paper.Age(light);
        string blue=paper.Pixels(ms);
        var sheet=paper.Sheet(ms);
        // The texture is deterministic and the full-resolution pixels
        // depend only on the blue. A hand can move without leaving a
        // visible trace yet. Keep the paper and its new shadow distinct.
        var earlier=_blueInHand==blue ? _lastPrint : null;
        var picture=earlier?.Result ?? await _stage.RunCellAsync(ReviewContext.Serialize(new {
            code=PrintBlue,files=new[]{new{name=sheet.Name,text=sheet.Text}},sunprint=true
        }),token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var current=_owner.ReviewStore?.ForWorkIn(_owner);
        if(!HasLight || !Available || !Allowed(paper.Rule) || !_owner.ReviewSupplyPermitted()
            || old!=null && !Allowed(old.Rule) || MyPaper()?.Id!=old?.Id)return Fail("window_changed");
        if(picture.Kind!="png")return Fail("print_unavailable");
        var (bytes,image)=earlier==null ? Image(picture.Body,picture.Preview,480) : (earlier.Png,earlier.Image);
        if(bytes==null || image==null)return Fail("print_unavailable");
        bool fixing=finish && old is {Fixed:false};
        if ((cut||fixing) && !_files.WriteWindow(old,paper))return Fail("window_changed");

        string id="#r"+(_runs.Count+1);
        var origin=new CellOrigin(PrintBlue,"",new[]{new CellSource(Sunprint.Key,sheet.InputStamp)},"",
            CellOrigin.Digest(bytes,""),"png",DateTimeOffset.UtcNow,_owner.IsAutonomousImpulse);
        var run=new Run(id,origin,picture with {Body="",Preview=""},bytes,image,null);
        _runs.Add(id,run);
        if(!paper.Fixed)_exposures.Add(id,new SunTrial.Sample(paper,ms));
        _owner.CodeResults.Add(id);
        _owner.HasObjectInHand=true;
        string? kept=null;
        if(fixing)
        {
            try
            {
                var saved=_files.SetAside("晒印-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".png",run.Result,bytes);
                kept=CellFiles.ReferenceFor(saved);
                _files.Link(saved,origin);
            }
            catch{} // the fixed paper is still on the sill
        }
        _owner.CodeDesk?.RecordProgram(_owner.IsAutonomousImpulse,call,"png",kept,null,null);
        bool see=earlier==null && DeepSeekModels.AllowsImages(_owner.RequestConfig);
        bool sameShadow=_lastShadow==paper.Id && !cut && !finish;
        _blueInHand=blue;
        _lastPrint=run;
        _lastShadow=paper.Id;
        return (ReviewContext.Serialize(new {
            status=paper.Fixed?"developed":cut?"exposing":"looking",
            晒了多少秒=Math.Round((paper.Total+ms)/1000d,1), 这道影子放了几秒=Math.Round(ms/1000d,1),
            从白到深蓝要几秒=paper.Duration, 剪影=cut||sameShadow?null:paper.Rule, 图例="· : o O # 由浅到深，影子越深越遮光。",
            按照现在的剪影=cut && !fresh ? Sunprint.Effect(old!,paper) : null,
            纸上已有的蓝=earlier!=null?"和 "+earlier.Id+" 的颜色一样。":Sunprint.PrintMap(blue),
            现在的影子=paper.Fixed?null:Sunprint.PrintMap(paper.Cast(ms)),
            接着剪=paper.Fixed?null:"太阳底下再换一次影子，式子里的 s 就是你此刻挡住的程度。0 透光能变蓝，1 留白。"
                +(paper.Visitor==null?"":"code 里直接用 stamp(中心x,中心y,宽度比例) 借小物件的形状。从 s 减去它就是镂空，加上它就是再挡一层。"),
            对方亲手放的=paper.Visitor is {} item ? new {物件=item.Label, 左起比例=Math.Round((item.X+.5)/120,3),
                上起比例=Math.Round((item.Y+.5)/75,3), 影子=Sunprint.PrintMap(item.Mask)} : null,
            result_ref=id, file_ref=kept, vision_attached=see, delivered=false,
            meaning=(paper.Fixed ? (kept==null?"已定影。":"已定影，照片已留在底稿里。")+"下一次放影子会换成新纸。"
                : "只在游戏开着时晒，换影子会留下旧蓝，develop 可以定影。")
                +(!paper.Fixed ? $"用 proof 加 command={id} 可从拍照时刻分出副本试晒，args.seconds 选时长。":"")
                +"想留一张此刻的照片，用 keep + result_ref 交 png。#sun 可当输入。"
                +(_owner.CanShowSill?"想和对方一起看纸，用 lilith_room 的 sill 打开窗台。":"")
        }),see?image:null);
    }
}
