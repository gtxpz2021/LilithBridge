using System;
using System.IO;
using System.Text.Json;

namespace LilithBridge;

// One pencilled alternative, not another round in the book. It contains
// no player inputs. Reconstruct the comparison from a still readable card.
// A new trial replaces this one; one visit to the starting line spends it.
internal sealed record NextGrip(string Id,string Version,string Name,RopePull Grip)
{
    internal PrivateLineDependency From => new("game_card",Id,Version);
    internal static string? FileAt(string root)
    {
        var dir=new DirectoryInfo(Path.Combine(root,"合玩信笺"));
        return dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint)==0
            ? Path.Combine(dir.FullName,"下局试招.next") : null;
    }
}

internal sealed partial class MemoryStore
{
    private bool PencilIn(DialogueRequest owner,PrivateLineDependency from,LilithRoomToolArgs args)
    {
        if (args.SampledPull is not {} grip || owner.IsCancelled
            || !IsMentionTextAllowed(grip.rule) || !IsMentionTextAllowed(args.Content))return false;
        string tmp="";
        try
        {
            if(NextGrip.FileAt(_root) is not {} file)return false;
            tmp=file+"."+Guid.NewGuid().ToString("N");
            var next=new NextGrip(from.Id,from.Fingerprint,args.Content,grip);
            File.WriteAllBytes(tmp,JsonSerializer.SerializeToUtf8Bytes(next));
            if (File.Exists(file))File.Replace(tmp,file,null);
            else File.Move(tmp,file);
            return true;
        }
        catch {return false;}
        finally {try{if(tmp.Length!=0 && File.Exists(tmp))File.Delete(tmp);}catch{}}
    }

    internal bool GripCurrent(NextGrip next) => CheckCard(next.From).Validity==PrivateLineValidity.Valid
        && IsMentionTextAllowed(next.Grip.rule) && IsMentionTextAllowed(next.Name);

    internal object? AtStartLine(DialogueRequest owner,bool opening=false,PrivateLineDependency? atCard=null)
    {
        using var visit=ForWorkIn(owner);
        try
        {
            var next=owner.AtStartLine;
            if(next==null)
            {
                if(NextGrip.FileAt(_root) is not {} file)return null;
                var info=new FileInfo(file);
                if(!info.Exists || info.Length>12288 || (info.Attributes&FileAttributes.ReparsePoint)!=0)return null;
                var bytes=File.ReadAllBytes(file);
                if(!opening && atCard==null)File.Delete(file);
                next=JsonSerializer.Deserialize<NextGrip>(bytes);
            }
            if(next is not {Name.Length:>0 and <=180} || (atCard!=null && next.From!=atCard)
                || next.Grip?.Valid()!=true || !GripCurrent(next)
                || new GameCardBook(_root).Read(next.Id) is not {} card || CardSource(card)!=next.From
                || CloudRope.Compare(card,RopePull.Invent,next.Grip) is not {} result)return null;
            FollowCard(owner,next.From);
            if(atCard!=null)return new { 试招时写的=next.Name, 当时怎么写的=next.Grip.rule, 旧局试算=result };
            if(opening)return new { 试招时写的=next.Name,
                meaning="这是你上次拿收下的信笺私下试的一招，和那局真正用过的招分开。等对方点上场，它就到手边了。" };
            owner.AtStartLine=next;
            owner.TriedPull=next.Grip;
            return new { 上回私下试过=next.Name, 当时怎么写的=next.Grip.rule, 旧局试算=result,
                meaning="这一局刚开场。想用试过的那招，invent 说句新的 line 就能照原样用。也能改写，或换别招。" };
        }
        catch{return null;}
    }
}
