using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LilithBridge;

// This offer belongs to one observed frame, in one request. Unlike a
// public turn, this is just the author trying both sides of her own work.
internal sealed record TrialRehearsal(string Handle, int Frame, int Question, string[] Moves, bool Writing)
{
    private IEnumerable<(string Action,string Move)> Options => Moves.Length==0
        ? new[]{("try_line","")} : Moves.Select((m,i)=>("try_"+(i+1),m));
    internal static TrialRehearsal? Read(string handle,int frame,JsonElement snapshot)
    {
        if(frame<=0 || snapshot.ValueKind!=JsonValueKind.Object || !snapshot.TryGetProperty("rehearsal",out var playable)
            || playable.ValueKind!=JsonValueKind.Object || !playable.TryGetProperty("question",out var id)
            || !id.TryGetInt32(out int seq) || seq<=0 || !playable.TryGetProperty("moves",out var choices)
            || choices.ValueKind!=JsonValueKind.Array || choices.GetArrayLength()>12
            || !playable.TryGetProperty("write",out var write) || write.ValueKind!=JsonValueKind.String) return null;
        bool writing=!string.IsNullOrEmpty(write.GetString());
        var moves=choices.EnumerateArray().Select(m=>m.GetString() ?? "").ToArray();
        if(moves.Any(m=>m.Length is 0 or >40) || moves.Length==0 && !writing)return null;
        return new(handle,frame,seq,moves,writing);
    }
    internal string Describe() => "副本在等另一边出手。你可以自己接着试。"
        + string.Join("，",Options.Select(p=>p.Action+(p.Move.Length>0?" 选「"+p.Move+"」":"")))
        + (Writing?"，用 line 写进游戏。":"。");
    internal void Offer(JsonArray actions,JsonObject props)
    {
        foreach(var (name,_) in Options)actions.Add(name);
        if(Writing)props["line"]=JsonSerializer.SerializeToNode(new{type="string",description="只给试玩副本的一句话，最多180字。"});
    }
    internal bool TryAnswer(string json,out LilithRoomToolArgs? args,out string error)
    {
        args=null;
        error="use_private_copy_offer";
        try
        {
            using var doc=JsonDocument.Parse(json);
            var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("action",out var name)||name.ValueKind!=JsonValueKind.String)return false;
            var choice=Options.FirstOrDefault(p=>p.Action==name.GetString());
            if(choice.Action==null)return false;
            foreach(var item in root.EnumerateObject())
                if(item.Name=="action" || (Writing && item.Name=="line")) continue;
                else if(item.Name=="trial_id" && item.Value.ValueKind==JsonValueKind.String && item.Value.GetString()==Handle) continue;
                else if(item.Name=="frame_seq" && item.Value.ValueKind==JsonValueKind.Number && item.Value.TryGetInt32(out var seq) && seq==Frame) continue;
                else return false;
            string text="";
            if(Writing)
            {
                if(!root.TryGetProperty("line",out var line)||line.ValueKind!=JsonValueKind.String
                    ||line.GetString()?.Trim() is not { Length: >0 and <=180 } sentence)return false;
                text=sentence;
            }
            args=new LilithRoomToolArgs("trial","",text,"","")
            {
                TrialOp="reply",TrialId=Handle,TrialFrameSeq=Frame,PrivateQuestion=Question,GameMove=choice.Move
            };
            error="";
            return true;
        }
        catch(JsonException){return false;}
    }
}
