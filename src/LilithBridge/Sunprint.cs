using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace LilithBridge;

// Game time, not wall time or model turns. No IO, webview, timer or
// closures on Update. A gap during sleep is not time spent in the room.
internal sealed class WindowLight
{
    internal readonly string Session = Guid.NewGuid().ToString("N");
    private float _then=-1;
    private bool _on;
    private long _ms;
    internal long Now => Interlocked.Read(ref _ms);

    internal static bool Enabled(BridgeConfig cfg) => cfg.EmbodiedVerbsEnabled && cfg.EmbodiedCodeEnabled
        && cfg.LongTermMemoryEnabled && cfg.MemoryDerivedWriteEnabled;

    internal void Sample(float when, bool enabled)
    {
        if(_on && enabled && _then>=0 && when>_then && when-_then<=5)
            Interlocked.Add(ref _ms,(long)Math.Round(1000d*(when-_then)));
        _then=when;
        _on=enabled;
    }

    internal void Close(string root)
    {
        try
        {
            if(Now<=0)return;
            var files=new CellFiles(root,_=>false);
            if(files.ReadWindow() is { Fixed:false } p)
                files.WriteWindow(p,p.Checkpoint(this));
        }
        catch{} // like the last scene, do not prevent shutdown
    }
}

// Each stencil is a finite sequence of transmittance samples. Only
// changing a stencil mixes its dose into the paper. Looking, asking for
// a file, closing or restarting the game cannot round-trip the pixels.
internal sealed record PaperObject(string Kind,int X,int Y,string Mask)
{
    internal string Label=>Kind switch {"ginkgo"=>"银杏","key"=>"钥匙","whale"=>"鲸","plane"=>"纸飞机",_=>""};
    internal bool Valid()=>Label.Length>0 && X>=0 && X<Sunprint.Width && Y>=0 && Y<Sunprint.Height
        && Mask is {Length:Sunprint.Count} && Mask.All(c=>c is >='0' and <='9') && Mask.Any(c=>c!='0');
}

internal sealed record Sunprint(string Id,string Session,long Stamp,long Elapsed,long Total,
    int Duration,string Rule,string Stencil,double[] Base,bool Fixed)
{
    public PaperObject? Visitor {get;init;}
    public string SheetId {get;init;}="";
    public long Offset {get;init;}
    internal string Surface=>SheetId.Length>0?SheetId:Id;
    internal const int Width=120,Height=75,Count=Width*Height,Frames=12;
    internal const string Key="#sun";
    internal bool Valid()=>Guid.TryParseExact(Id,"N",out _) && Guid.TryParseExact(Session,"N",out _)
        && (SheetId=="" || Guid.TryParseExact(SheetId,"N",out _))
        && (Visitor==null || Visitor.Valid()) && Offset>=0 && Offset<=Elapsed
        && Stamp>=0 && Elapsed>=0 && Total>=0 && Duration is >=15 and <=14400
        && Rule is {Length:>0 and <=3000} && Stencil is {Length:Count*Frames}
        && Stencil.All(c=>c is >='0' and <='9')
        && Base is {Length:Count} && Base.All(v=>v>=0 && v<=1);
    internal long Age(WindowLight clock)=>Elapsed+(Fixed?0:Math.Max(0,clock.Now-(Session==clock.Session?Stamp:0)));
    internal Sunprint Checkpoint(WindowLight clock)=>this with { Elapsed=Age(clock),Session=clock.Session,Stamp=clock.Now };
    internal double[] At(long ms)
    {
        var ink=(double[])Base.Clone();
        double end=ms/(1000d*Duration), begin=Offset/(1000d*Duration);
        for(int k=0;k<Frames && k/(double)Frames<end;k++)
        {
            double dt=(k==Frames-1 ? end : Math.Min(end,(k+1d)/Frames))-Math.Max(begin,k/(double)Frames);
            if(dt<=0)continue;
            for(int i=0;i<Count;i++)
            {
                int covered=Stencil[k*Count+i]-'0';
                if(Visitor is {} shadow) covered=Math.Max(covered,shadow.Mask[i]-'0');
                ink[i]=Math.Min(1d,ink[i]+(9-covered)*(dt/9d));
            }
        }
        return ink;
    }
    // Touching an object settles the paper, but the moving cut-out
    // continues from the very same instant. No restart of its animation.
    internal Sunprint Move(WindowLight clock,PaperObject? item)
    {
        var at=Checkpoint(clock);
        return at with {Id=Guid.NewGuid().ToString("N"),SheetId=Surface,Offset=at.Elapsed,
            Base=At(at.Elapsed),Visitor=item};
    }
    internal string Cast(long ms)=>Stencil.Substring(Count*(int)Math.Min(Frames-1,ms*(double)Frames/(Duration*1000d)),Count);
    internal string Pixels(long ms)
    {
        var blue=At(ms);
        var data=new char[Count];
        for (int i=0;i<data.Length;i++)data[i]=(char)('0'+(int)Math.Floor(9*blue[i]+.5));
        return new string(data);
    }
    internal CellInput Sheet(long ms)=>new("sunprint.json",ReviewContext.Serialize(new {
        width=Width,height=Height,blue=Pixels(ms),shade=Cast(ms),seconds=(Total+ms)/1000d,
        since_change=ms/1000d, period=Duration, developed=Fixed,
        veil=Visitor?.Mask, placed=Visitor?.Label, at=Visitor is {} o ? new[]{o.X,o.Y} : null
    }));
    internal static string PrintMap(string cells)
    {
        const string shade="·:oO#";
        var row=new System.Text.StringBuilder();
        for(int y=0;y<Height;y+=5)
        {
            if(y!=0)row.Append('\n');
            for(int x=0;x<Width;x+=5)
            {
                int sum=0;
                for(int a=0;a<5;a++)for(int b=0;b<5;b++)sum+=cells[(y+a)*Width+x+b]-'0';
                row.Append(shade[(sum*4+112)/225]);
            }
        }
        return row.ToString();
    }
    // One paired projection at the instant work was changed. No score
    // for the intention or explanation, just what the material affords.
    internal static object Effect(Sunprint old,Sunprint now)
    {
        long then=now.Total-old.Total;
        long more=500L*now.Duration;
        string original=old.Pixels(then+more), revised=now.Pixels(more);
        int added=0,lost=0;
        var map=new System.Text.StringBuilder();
        for(int y=0;y<Height;y+=5)
        {
            if(y>0)map.Append('\n');
            for(int x=0;x<Width;x+=5)
            {
                int extra=0, less=0;
                for(int a=0;a<5;a++)for(int b=0;b<5;b++)
                {
                    int i=(y+a)*Width+x+b;
                    int change=revised[i]-original[i];
                    if(change>0)extra++;
                    else if(change<0)less++;
                }
                added+=extra;
                lost+=less;
                map.Append(extra>0?(less>0?'*':'+'):less>0?'-':'·');
            }
        }
        bool identical=old.Stencil==now.Stencil && old.Duration==now.Duration;
        return new {
            比一比="两种摆法从刚才那一刻各晒 "+(more/1000d)+" 秒的推算，时间没有真的过去。",
            差别=added+lost==0 ? "纸面看不出变化。"+(identical?"剪影的每一帧也都和原先相同。":"已经晒蓝的地方不会变白，叠着两片也只能挡一次光。")
                : "下图 + 是会比原来更蓝，- 会更浅，* 是两者都有，· 没变。",
            位置=added+lost==0?null:map.ToString()
        };
    }

    internal static Sunprint Change(WindowLight clock,Sunprint? old,string formula,string samples,int seconds)
    {
        var paper=old is {Fixed:false}?old:null;
        var at=paper?.Age(clock)??0;
        return new Sunprint(Guid.NewGuid().ToString("N"),clock.Session,clock.Now,0,(paper?.Total??0)+at,
            seconds,formula,samples,paper?.At(at)??new double[Count],false)
            { SheetId=paper?.Surface??Guid.NewGuid().ToString("N"),Visitor=paper?.Visitor };
    }
}

internal sealed partial class CellFiles
{
    private const string Sill="窗边", Paper="晒印.json";
    private static readonly object WindowLock=new();
    internal bool OnSill=>File.Exists(Path.Combine(_root,Sill,Paper));
    internal Sunprint? ReadWindow()
    {
        lock(WindowLock)
        {
            var file=new FileInfo(Path.Combine(Folder(Sill,false),Paper));
            if(!file.Exists)return null;
            if(file.Length is <=0 or >512000 || (file.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException();
            var p=JsonSerializer.Deserialize<Sunprint>(File.ReadAllBytes(file.FullName));
            return p?.Valid()==true?p:throw new InvalidDataException();
        }
    }
    internal bool WriteWindow(Sunprint? prior,Sunprint p)
    {
        lock(WindowLock)
        {
            if(!p.Valid()||ReadWindow()?.Id!=prior?.Id)return false;
            string file=Path.Combine(Folder(Sill,true),Paper);
            string pending=file+"."+Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(pending,JsonSerializer.SerializeToUtf8Bytes(p));
                if(prior==null)File.Move(pending,file);
                else File.Replace(pending,file,null);
                return true;
            }
            finally {if(File.Exists(pending))File.Delete(pending);}
        }
    }
}
