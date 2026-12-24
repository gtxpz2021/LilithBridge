using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    internal RopePull? TriedPull { get; set; }
    internal NextGrip? AtStartLine {get;set;}
    internal bool PracticedPull {get;set;}
    internal bool CanWarmUp => AtRope && !PracticedPull && RemainingRoomCalls>=2;
    internal bool AtRope => GameChoices?.ContainsKey("invent") == true && SharedFrame > 0
        && RequestConfig.EmbodiedCodeEnabled && !IsCancelled && !SharedFinished;
}

// The worker runs an expression alone, in the normal disposable code cell.
// A public game has no script entry point: only a small numeric surface
// crosses that boundary. The same bounded samples are used at 60 Hz, in
// the private practice room, and on a future read of a saved game.
internal static class CloudRope
{
    internal static readonly Lazy<string> Edition = new(() =>
        RequestSourceBody.Hash(BridgeController.EmbeddedPage("CloudTug")));
    internal static bool Here(string hash) =>
        hash.Length == 64 && string.Equals(hash,Edition.Value,StringComparison.OrdinalIgnoreCase);

    internal const string Record = "\n本局左手按放·60Hz ";
    internal const string Method =
        "用一行 JavaScript 表达式决定每一刻拉多用力，0 休息，1 全力。t 是开始后几秒，x 是云的位置（左旗 −1，正中 0，你的右旗 1），v 是向右的速度，p 是对手刚才四分之一秒的平均拉力，e 是你的体力（0 到 1）。本地按半秒和几档局面取样，场上每帧在相邻样点间平滑变化。最多 600 字。";

    internal static async Task<(RopePull? Grip,string Reason)> Sample(
        LilithStageClient stage, string rule, CancellationToken token)
    {
        if (rule.Length is 0 or >600)return (null,"写短一点，一行算拉力的式子就够了。");
        string expression = rule.Trim().TrimEnd(';');
        const string head = @"
function grip(t,x,v,p,e){
 const f=(
";
        const string tail = @"
 );
 return typeof f==='function'?f(t,x,v,p,e):f;
}
let s='';
for(let a=0;a<=20;a++)for(let b=0;b<=4;b++)for(let c=0;c<3;c++)
 for(let d=0;d<3;d++)for(let h=0;h<3;h++){
  const f=Number(grip(a/2,b/2-1,c-1,d/2,h/2));
  if(!Number.isFinite(f))throw new Error('拉力没有算成数');
  s+=Math.round(9*Math.min(1,Math.max(0,f)));
 }
return s;";
        var ran = await stage.RunCellAsync(CellSession.ProgramPacket(head+expression+tail,
            Array.Empty<CellInput>(),null),token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var grip = new RopePull { rule = rule, samples = ran.Body };
        return ran.Kind=="text" && grip.Valid() ? (grip,"")
            : (null,ran.Kind=="error" ? ran.Body.Substring(0,Math.Min(130,ran.Body.Length)) : "这次没试成。");
    }

    private static readonly int[] Stride={135,27,9,3,1}, Limit={20,4,2,2,2};
    private static double Force(string samples, double[] q, int k=0, int start=0)
    {
        if(k==5)return (samples[start]-'0')/9.0;
        double u=Math.Clamp(q[k],0d,Limit[k]);
        int i=(int)u, left=start+i*Stride[k];
        double f=u-i, a=Force(samples,q,k+1,left);
        return f==0 ? a : a + (Force(samples,q,k+1,left+Stride[k])-a)*f;
    }

    // Keep this step in parity with the recorded edition of CloudTug.tick.
    // The old player's hands end at the last witnessed frame. Never invent
    // continued pressure, a release or a winner after that point.
    private sealed record Run(int Frames, double X, double Left, double Right, double Energy, double Low, double High)
    {
        private static string Place(double x) => Math.Abs(x)<.005 ? "正中" :
            (x<0 ? "左 " : "右 ") + (Math.Abs(x)*100).ToString("0.##",CultureInfo.InvariantCulture) + "%";
        internal bool Ended => Frames==600 || Math.Abs(X)>=1;
        internal string Result => !Ended ? "按放记录到此为止，还没分出结果"
            : Frames==600 && Math.Abs(X)<=.12 && Math.Min(Left,Right)>=2 ? "一起织出彩虹糖"
            : Math.Abs(X)<.00001 ? "平手" : X<0 ? "左边赢" : "你赢";
        internal object Story() => new {
            到第几秒=Math.Round(Frames/60d,2), 云=Place(X), 结果=Result, 左右出力折合满力秒=new[]{Math.Round(Left,2),Math.Round(Right,2)},
            你剩的体力=Math.Round(Energy,2), 最远到过=new[]{Place(Low), Place(High)}
        };
    }

    private static Run Simulate(bool[] holds,int move, RopePull? grip)
    {
        var q=new double[5];
        var past=new double[holds.Length+1];
        double x=0,v=0,l=1,r=1,right=0,lo=0,hi=0;
        int i=0;
        while(i<holds.Length)
        {
            double t=i/60.0,u=holds[i]?1:0;
            double p=Clamp((past[i]-past[Math.Max(0,i-15)])*4);
            q[0]=t*2;q[1]=2+2*x;q[2]=1+v;q[3]=2*p;q[4]=2*r;
            double w=grip!=null ? Force(grip.samples,q) : move switch
            {
                0 => t<1.5 || t%1<.46 ? 1 : 0,
                1 => t%1<.6 || t>=9 ? 1 : 0,
                2 => p,
                3 => t%3<1.7 ? .42 : 1,
                _ => throw new ArgumentOutOfRangeException(nameof(move))
            };
            double a=u*(.16+.84*Clamp(l/.32)), b=w*(.16+.84*Clamp(r/.32));
            v+=(1.05*(b-a)-v)*.1;
            x=Math.Clamp(x+v/60,-1d,1d);
            lo=Math.Min(lo,x);hi=Math.Max(hi,x);
            l=Clamp(l+(.6-1.05*u)/60); r=Clamp(r+(.6-1.05*w)/60);
            past[i+1]=past[i]+a/60;right+=b/60;
            i++;
            if(Math.Abs(x)>=1)break;
        }
        return new Run(i,x,past[i],right,r,lo,hi);
        static double Clamp(double n)=>Math.Clamp(n,0d,1d);
    }

    internal static string Practice(RopePull grip)
    {
        object Against(Func<int,bool> player) =>
            Simulate(Enumerable.Range(0,600).Select(player).ToArray(),4,grip).Story();
        return ReviewContext.Serialize(new{
            status="practice", 对面="两只练习用的手。真人还没上场。",
            一直拉=Against(i=>true), 每秒拉六成再歇=Against(i=>i%60<36),
            meaning="练过了，轮到你上场。invent 留一句 line 就会用刚才这招。想临场改招再写 pull，或者选现成招。"
        });
    }

    internal static bool[]? ReadHands(SharedGameCard c)
    {
        if(c.game!="tug" || !Here(c.edition))return null;
        int start=c.text.LastIndexOf(Record,StringComparison.Ordinal);
        if(start<0)return null;
        var s=c.text.Substring(start+Record.Length);
        if(s.Length<5 || s[3]!=' ' || !int.TryParse(s.Substring(0,3),NumberStyles.None,
                CultureInfo.InvariantCulture,out var n) || n is <1 or >600 || s.Length!=4+(n+3)/4)return null;
        var keys = new bool[n];
        for(int i=0;i<n;i++){
            int value="0123456789abcdef".IndexOf(s[4+i/4]);
            if(value<0)return null;
            keys[i]=(value & (8>>(i%4)))!=0;
        }
        return keys;
    }

    private static string LeftHand(bool[] keys)
    {
        var holds=new List<string>();
        string Time(int frame)=>(frame/60d).ToString("0.00",CultureInfo.InvariantCulture);
        int i=0,count=0;
        while(i<keys.Length)
        {
            if(!keys[i]){i++;continue;}
            int start=i++;
            while(i<keys.Length && keys[i])i++;
            if(++count<=10)holds.Add(Time(start)+"–"+Time(i));
        }
        return count==0 ? "全程没按。"
            : "按住的秒段 "+string.Join("、",holds)+(count>10?" 等，共 "+count+" 段":"")
                +"。这是开关，实际拉力还受体力影响。";
    }

    internal static object? Compare(SharedGameCard card,string move,RopePull? pull)
    {
        if (card.moment is not { } m || ReadHands(card) is not {} keys) return null;
        int old=Array.IndexOf(m.moves,card.move), next=Array.IndexOf(m.moves,move);
        if(old<0 || old>4 || next<0 || next>4 || (old==4)!=(card.pull!=null)
            || (next==4)!=(pull!=null))return null;
        var first=Simulate(keys,old,card.pull);
        if(first.Frames!=keys.Length || !first.Ended)return null;
        var second=Simulate(keys,next,pull);
        return new {
            来自="保留那局对方实际按下和松开的时机，只换你的招。今天这一面只是试算。",
            对面左手=LeftHand(keys), 原来=first.Story(), 换招=second.Story()
        };
    }
}
