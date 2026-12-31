using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

// A sample is a particular material and exposure, not the JPEG obtained from it.
// No trial has a clock, file, dispatcher or write path back to the sill.
internal sealed class SunTrial
{
    internal sealed record Sample(Sunprint Paper, long At)
    {
        internal string Blue => Paper.Pixels(At);
        internal Sample Later(long ms) => new(Paper, At + ms);

        internal Sample Cut(string formula,string stencil,int seconds)
        {
            // Same settling operation as changing the live stencil. In particular
            // do not round-trip Paper.Pixels, nor restart the control stencil.
            return new(Paper with {
                Total=Paper.Total+At, Elapsed=0, Offset=0, Rule=formula,
                Stencil=stencil, Duration=seconds, Base=Paper.At(At)
            },0);
        }
    }

    internal sealed record Settings(long Span,int Period,int? Frame,int[]? Box);
    internal static bool TryOptions(JsonElement? args,string code,out Settings settings)
    {
        long span=120000;
        int period=900;
        int? frame=null;
        int[]? box=null;
        settings=null!;
        if(args is {} obj){
            if(obj.ValueKind!=JsonValueKind.Object)return false;
            var keys=new HashSet<string>(StringComparer.Ordinal);
            foreach(var prop in obj.EnumerateObject()){
                if(!keys.Add(prop.Name))return false;
                var v=prop.Value;
                if(prop.Name=="box"){
                    if(v.ValueKind!=JsonValueKind.Array || v.GetArrayLength()!=4)return false;
                    box=new int[4];
                    for(int i=0;i<4;i++)if(v[i].ValueKind!=JsonValueKind.Number || !v[i].TryGetInt32(out box[i]))return false;
                    if(box[0]<0 || box[1]<0 || box[2]<1 || box[3]<1 ||
                        box[0]>Sunprint.Width-box[2] || box[1]>Sunprint.Height-box[3])return false;
                    continue;
                }
                if(v.ValueKind!=JsonValueKind.Number)return false;
                if(prop.Name=="frame" && v.TryGetInt32(out int k) && k>=0 && k<=Sunprint.Frames)frame=k;
                else if(prop.Name=="seconds" && v.TryGetDouble(out double s) && s>=1 && s<=14400)span=(long)Math.Round(s*1000d);
                else if(prop.Name=="minutes" && !string.IsNullOrWhiteSpace(code) && v.TryGetDouble(out double m) && m>=.25 && m<=240)
                    period=(int)Math.Round(m*60d);
                else return false;
            }
        }
        settings=new(span,period,frame,box);
        return true;
    }

    internal CellInput Data {get;}
    internal Sample Start {get;}
    internal Sample Test {get;}
    internal string[] Rules {get;}
    internal int[] Changes {get;} = new int[Sunprint.Frames+1];
    internal int[] Distinct {get;} = new int[Sunprint.Frames+1];
    internal double[] Seconds {get;} = new double[Sunprint.Frames+1];
    internal Sample Pick(int i) => Test.Later(_offsets[i]);
    private readonly long[] _offsets=new long[Sunprint.Frames+1];

    internal SunTrial(Sample start,Sample? cut,Settings options,string[] dependencies)
    {
        Start=start;
        Test=cut??start;
        Rules=dependencies.Concat(new[]{start.Paper.Rule,Test.Paper.Rule}).Distinct().ToArray();
        string first=start.Blue;
        var frames=new object[Sunprint.Frames+1];
        int[] rect=options.Box??new[]{0,0,Sunprint.Width,Sunprint.Height};
        for(int k=0;k<=Sunprint.Frames;k++){
            long dt=_offsets[k]=(options.Span*k+Sunprint.Frames/2)/Sunprint.Frames;
            double s=Seconds[k]=dt/1000d;
            string a=cut==null ? first : start.Later(dt).Blue;
            string b=Pick(k).Blue;
            int tones=0;
            for(int y=rect[1];y<rect[1]+rect[3];y++)for(int x=rect[0];x<rect[0]+rect[2];x++){
                int i=y*Sunprint.Width+x;
                if(a[i]!=b[i])Changes[k]++;
                int bit=1<<(b[i]-'0');
                if((tones&bit)==0){Distinct[k]++;tones|=bit;}
            }
            frames[k]=new{s,a,b};
        }
        // Only visible colours and sample offsets can be composed into a page.
        // The trial and control share the same starting material and visitor.
        Data=new("film.json",JsonSerializer.Serialize(new{
            width=Sunprint.Width,height=Sunprint.Height,cut=cut!=null,box=rect,frames
        }));
    }

    internal string Page()=>BridgeController.EmbeddedPage("SunProof").Replace("%%SUN_FRAMES%%",Data.Text);
}
