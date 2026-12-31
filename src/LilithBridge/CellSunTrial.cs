using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class CellSession
{
    // These capabilities die with this dialogue. Never promote a PNG, a file
    // with the same bytes or a fresh #r1 in another dialogue to a live sample.
    private readonly Dictionary<string,SunTrial.Sample> _exposures=new(StringComparer.Ordinal);
    private readonly Dictionary<string,SunTrial> _films=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> _filmPictures=new(StringComparer.Ordinal);

    private bool CanUseFilm(SunTrial film)=>HasLight && Available && film.Rules.All(Allowed)
        && _owner.ReviewSupplyPermitted() && MyPaper()?.Surface==film.Start.Paper.Surface;

    private bool FilmSourceAllowed(string id) =>
        !_films.TryGetValue(id,out var source) || CanUseFilm(source);

    // Both tracks are sampled at the same offset. Stretch them together
    // for a faint contact print. Keep unscaled digits for her own programs.
    private const string ContactSheet=@"
const {width:w,height:h,frames,box} = JSON.parse(files[0].text);
const [l,t,bw,bh]=box;
const cv=new OffscreenCanvas(1200,1014),p=cv.getContext('2d');
p.fillStyle='#faf7ee';p.fillRect(0,0,cv.width,cv.height);
p.font='bold 16px sans-serif';
for(let k=0;k<frames.length;k++){
 const {s,a,b}=frames[k],X=18+(k%3)*396,Y=8+Math.floor(k/3)*201;
 let low=9,high=0,n=0;
 for(let j=t;j<t+bh;j++)for(let i=l;i<l+bw;i++){
  const m=j*w+i;
  low=Math.min(low,+a[m],+b[m]);high=Math.max(high,+a[m],+b[m]);n+=a[m]!==b[m];
 }
 p.fillStyle='#152f48';p.fillText(k+'   +'+s+' s      '+low+'–'+high+'      Δ '+n,X,Y+16);
 const scale=Math.min(182/bw,139/bh);
 for(let side=0;side<2;side++){
  const col=side?b:a,x=X+side*190;
  const tile=new OffscreenCanvas(bw,bh),g=tile.getContext('2d'),im=g.createImageData(bw,bh);
  for(let v=0,o=0;v<bh;v++)for(let u=0;u<bw;u++){
   const z=+col[(v+t)*w+u+l],q=high===low?z/9:(z-low)/(high-low);
   im.data[o++]=232-216*q;im.data[o++]=239-170*q;im.data[o++]=234-112*q;im.data[o++]=255;
  }
  g.putImageData(im,0,0);p.imageSmoothingEnabled=false;
  p.fillStyle='#e6e1d7';p.fillRect(x,Y+25,182,139);
  p.drawImage(tile,x+91-scale*bw/2,Y+94.5-scale*bh/2,bw*scale,bh*scale);
  p.fillStyle='#315067';p.fillText(side?'B':'A',x+82,Y+183);
 }
}
return cv;";

    private async Task<(string,VisionImage?)> TryLight(CellCall call,CancellationToken token)
    {
        (string,VisionImage?) Fail(string message)=>(ReviewContext.Serialize(new{status="not_executed",reason=message}),null);
        if(!SunTrial.TryOptions(call.Args,call.Code,out var settings))return Fail("invalid_trial");
        if(!HasLight || !Available || MyPaper() is not {} live)return Fail("window_closed");
        string key=call.Command.Length==0 ? Sunprint.Key : call.Command;
        if(_filmPictures.TryGetValue(key,out var filmId))key=filmId;
        SunTrial.Sample start;
        _films.TryGetValue(key,out var parent);
        if(parent!=null){
            if(!CanUseFilm(parent))return Fail("sample_unavailable");
            start=parent.Pick(settings.Frame??Sunprint.Frames);
        } else {
            if(settings.Frame.HasValue)return Fail("frame 只用于接着上一次试晒。");
            if(key==Sunprint.Key)start=new(live,live.Age(Sun!));
            else if(_exposures.TryGetValue(key,out var shot))start=shot;
            else return Fail("用 #sun、这轮未定影时的 sun 照片编号或试晒编号。");
        }
        if(start.Paper.Fixed)return Fail("这张已定影。能从本轮定影前拍过的那一刻试。");
        if(live.Surface!=start.Paper.Surface || !Allowed(start.Paper.Rule))return Fail("sample_unavailable");

        string formula=call.Code.Trim();
        if(formula.StartsWith("return ",StringComparison.Ordinal))formula=formula.Substring(7).Trim();
        SunTrial.Sample? cut=null;
        if(formula.Length>0){
            if(!Allowed(formula))return Fail("unavailable");
            string packet=ProgramPacket(Cut(formula),new[]{start.Paper.Sheet(start.At)},null);
            var shadow=await _stage.RunCellAsync(packet,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if(!Available || !HasLight || !Allowed(formula) || !Allowed(start.Paper.Rule) ||
                !_owner.ReviewSupplyPermitted() || parent!=null && !CanUseFilm(parent))return Fail("withdrawn");
            if(shadow.Kind=="error" && Allowed(shadow.Body))return Fail(shadow.Body.Substring(0,Math.Min(180,shadow.Body.Length)));
            if(shadow.Kind!="text" || shadow.Body.Length!=Sunprint.Count*Sunprint.Frames ||
                shadow.Body.Any(c=>c<'0'||c>'9'))return Fail("没剪成。code 是 0 到 1 的遮光表达式。");
            _owner.ObserveCodeExecution(packet);
            cut=start.Cut(formula,shadow.Body,settings.Period);
        }
        var film=new SunTrial(start,cut,settings,parent?.Rules??Array.Empty<string>());
        if(!CanUseFilm(film) || !Allowed(film.Data.Text) || !Allowed(ContactSheet))return Fail("withdrawn");
        string sheet=ProgramPacket(ContactSheet,new[]{film.Data},null);
        var picture=await _stage.RunCellAsync(sheet,token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if(picture.Kind!="png")return Fail("contact_sheet_unavailable");
        var (bytes,image)=Image(picture.Body,picture.Preview);
        if(bytes==null || image==null)return Fail("print_unavailable");
        string id="#r"+(_runs.Count+1);
        string filmKey="#film"+(_films.Count+1);
        using(var lease=_owner.ReviewStore?.ForWorkIn(_owner)){
            if(!CanUseFilm(film) || !Allowed(film.Data.Text) || !Allowed(ContactSheet))return Fail("withdrawn");
            // As with PrintBlue, rendering the host's own contact sheet is
            // not another author-written program and earns no extra turn.
            var origin=new CellOrigin(ContactSheet,"",new[]{new CellSource(filmKey,film.Data.InputStamp)},"",
                CellOrigin.Digest(bytes,""),"png",DateTimeOffset.UtcNow,_owner.IsAutonomousImpulse);
            _runs.Add(id,new Run(id,origin,picture with {Body="",Preview=""},bytes,image,null));
            _films.Add(filmKey,film);
            _filmPictures.Add(id,filmKey);
            _owner.CodeResults.Add(id);
            _owner.HasObjectInHand=true;
            if(_owner.CanSavePage && !_owner.RoomBudgetSpent)_owner.PageResults.Add(filmKey);
            _owner.CodeDesk?.RecordProgram(_owner.IsAutonomousImpulse,call,"png",null,null,null);
        }

        string? stored=null;
        if(call.AsPage.Length!=0 && _owner.PageResults.Contains(filmKey) && !_owner.RoomBudgetSpent && _owner.UnifiedRoomHandler is {} room){
            var action=new LilithRoomToolArgs("compose","","",call.AsPage,""){ResultRef=filmKey};
            _owner.RoomCallsThisTurn++;
            stored=(await room(action,token).ConfigureAwait(false)).Receipt;
        }
        using var place=JsonDocument.Parse(stored??"null");
        bool see=DeepSeekModels.AllowsImages(_owner.RequestConfig);
        return (ReviewContext.Serialize(new{
            status="simulated",from=key,起点累计秒=(start.Paper.Total+start.At)/1000d,
            试晒= (parent==null?"从真纸取样。":"接上次试片 B 的第 "+(settings.Frame??Sunprint.Frames)+" 格。")
                +(cut==null?"A 停在取样时，B 继续晒。":"A 照旧，B 从此刻换新剪影，周期 "+settings.Period+" 秒。")
                +"按取样时的物件位置推算。试晒不写回，原纸的时钟照旧。",
            图例="0 到 12 按行读。每对左 A 右 B 单独拉开反差，标注秒数、蓝色档位和不同格数。",
            取景= settings.Box,秒=film.Seconds,不同格数=film.Changes,B色阶数=film.Distinct,
            result_ref=id,film_ref=filmKey,vision_attached=see,delivered=false,
            再看=$"proof 用 command={filmKey}，args.frame 选 B 的一帧接着试，默认末帧。args.box 可填 [左,上,宽,高] 放大，坐标 120×75。"
                +$"run 可把 {filmKey} 当 inputs，JSON.parse(files[0].text).frames[i] 里 s 是秒，a、b 各有 9000 个 0～9，均为全纸。",
            placement=place.RootElement,
            光画=stored!=null ? "保存结果见 placement。光画可把不同秒数涂在一起，共玩时对方能把最后一笔递给你。" :
                _owner.PageResults.Contains(filmKey)
                ? $"lilith_room 的 compose 用 result_ref={filmKey} 和 title 私存成能翻动和涂画的整张试片。未展示。":null
        }),see?image:null);
    }
}
