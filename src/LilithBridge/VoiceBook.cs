using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    internal VoiceBook.Turn? VoiceSheet { get; set; }
}

// Created only by the isolated host. Choices point into a closed list. No
// dialog text, free-form tool field or file ever becomes part of the persona.
internal sealed class VoiceBook
{
    private static readonly string[] Base = LilithPersona.DefaultPrompt.Replace("\r","").Split('\n')
        .Where(s=>s.StartsWith("- “",StringComparison.Ordinal)).ToArray();
    private static readonly Dictionary<string,string> Variants = new()
    {
        ["1"] = "- “你来判吧。反正莉莉丝连输掉以后怎么耍赖都想好了~”",
        ["3"] = "- “大块的归你。烤焦的边儿我挑走啦。你替我咬，咬响一点儿。”",
        ["4"] = "- “绕这么大一圈，就为了给自己买张心安理得瘫着的门票呀？真贵。往旁边挪挪。”",
        ["5"] = "- “不行。你先别笑，莉莉丝刚在心里给你画了张脸，画岔了，正返工呢。”",
        ["5短"] = "- “不行。莉莉丝刚在心里给你画了张脸，画岔了，正返工呢。”"
    };
    private static readonly string[] Actions = {"voice_view","voice_try","voice_back"};
    internal static bool ActionName(string name)=>Actions.Contains(name);
    private static readonly string Paper =
        "《六句口吻样稿》\n这张提议来自另一次隔离试聊。受托的 Codex 助手和那份档里的莉莉丝合写了四处改句。这里都是虚构的声线示例，不是这份档里的经历、决定或玩家发言。\n\n"+
        string.Join("\n\n",Base.Select((s,i)=>(i+1)+"　"+(i==1||i==5?"两稿相同":"原稿")+"  "+s.Substring(2)+
          (Variants.TryGetValue((i+1).ToString(),out var alt)?"\n　 合写  "+alt.Substring(2):"")))+
        "\n\n1、3、4 由助手落笔，5 是那一位莉莉丝写的。她后来想收回「你先别笑」，觉得自己先替人笑了。助手舍不得这半句。上面四处是实际试过的版本。另有一个当时没试过的选法：\n5短　"+Variants["5短"].Substring(2)+
        "\n\n这次可以只谈、照旧或选几处试一至三次。只影响本窗口之后的普通回答，双方都能停。";
    private readonly object gate=new();
    private string picks="";
    private int left, generation;
    private bool waiting;
    private readonly List<string> notes=new();
    internal int Left {get{lock(gate)return left;}}
    internal bool Waiting {get{lock(gate)return waiting;}}
    internal string Current {get{lock(gate)return left==0?"原稿":"试稿 "+picks+" · 余 "+left+" 次";}}
    internal string Latest {get{lock(gate)return notes.LastOrDefault()??"";}}
    private void Note(string value){notes.Add(value);if(notes.Count>6)notes.RemoveAt(0);}
    internal string Sheet {
        get{ lock(gate)return Paper+(notes.Count==0?"":"\n\n本窗口的试用记录，按交付先后\n"+string.Join("\n",notes)); }
    }
    internal void Attach(){
        lock(gate){
            if(Base.Length!=6||left!=0)throw new InvalidOperationException("sample unavailable");
            waiting=true;generation++;
        }
    }
    internal void Undo(){
        lock(gate){
            if(left>0)Note("玩家已停止试用，恢复原稿。");
            waiting=false;left=0;picks="";generation++;
        }
    }
    internal string Bind(DialogueRequest request){
        lock(gate){
            if(!waiting&&left==0)return "";
            if(request.IsAutonomousImpulse||request.SharedTurn!=null||request.WorkPrototype!=null||request.UserEventId.Length==0
                ||request.RequestConfig.PersonaPrompt!=LilithPersona.DefaultPrompt||!request.CanInspectInterventions)
                return "";
            var turn=new Turn(this,generation,picks,left,waiting?Sheet:"");
            request.VoiceSheet=turn;
            return turn.Attachment.Length==0?"":"\n【玩家随本次发言递来的外部提议】\n"+turn.Attachment;
        }
    }
    internal sealed class Turn
    {
        readonly VoiceBook book;
        readonly int revision;
        readonly int before;
        readonly string current;
        internal readonly string Attachment;
        internal readonly string Persona;
        internal string Source=>current==""?"项目内置人格底稿（这次仅收到样稿）":"项目内置底稿，口吻示例临时采用合写 "+current+"，其余用原稿";
        private int duration;
        private string? selected;
        private bool sent;
        internal Turn(VoiceBook parent,int rev,string usingSlots,int remaining,string attachment){
            book=parent;revision=rev;before=remaining;current=usingSlots;Attachment=attachment;
            string prompt=LilithPersona.DefaultPrompt;
            if(current.Length>0)foreach(var id in current.Split('、'))prompt=prompt.Replace(Base[id[0]-'1'],Variants[id]);
            Persona=prompt.Trim();
        }
        internal string SystemText(string original){
            string baseline=LilithPersona.DefaultPrompt.Trim();
            if(!original.StartsWith(baseline,StringComparison.Ordinal))throw new InvalidOperationException("unexpected voice source");
            return Persona+original.Substring(baseline.Length);
        }
        internal void Observe(string wire){
            using var json=JsonDocument.Parse(wire);
            var rows=json.RootElement.GetProperty("messages").EnumerateArray();
            var first=rows.First();
            bool delivered=first.GetProperty("role").ValueEquals("system")
                && first.GetProperty("content").GetString()?.StartsWith(Persona,StringComparison.Ordinal)==true
                && (Attachment.Length==0||rows.Any(r=>r.TryGetProperty("content",out var text)&&text.ValueKind==JsonValueKind.String
                    && text.GetString()!.IndexOf(Attachment,StringComparison.Ordinal)>=0));
            if(!delivered)throw new InvalidOperationException("sample dispatch mismatch");
            sent=true;
        }
        internal object Offer(object original){
            var obj=JsonNode.Parse(JsonSerializer.Serialize(original))!;
            var fn=obj["function"]!;
            fn["description"]=fn["description"]!.GetValue<string>()+
                (before==0?" 对方递来了口吻提议，本轮用原稿。":" 本轮用合写示例 "+current+"，还剩"+before+"次（含本次）。")+
                "voice_view 复看样稿和版次，review_context 的 my_replies 可查已说过的话。voice_back 照旧或叫停。"+
                (before==1?"这次之后自动恢复。":"voice_try 选想试的位置 slots，从下次普通回答生效。可选次数 turns。可以只谈或不理。");
            var props=fn["parameters"]!["properties"]!;
            foreach(string a in Actions)if(a!="voice_try"||before!=1)props["action"]!["enum"]!.AsArray().Add(a);
            if(before!=1){
                props["slots"]=new JsonObject {["type"]="array",["description"]="仅 voice_try 填写，选一到四处合写句。5短 去掉「你先别笑」。5 和 5短 二选一。未选位置用原稿。",
                    ["items"]=new JsonObject{["type"]="string",["enum"]=new JsonArray("1","3","4","5","5短")}};
                props["turns"]=new JsonObject {["type"]="integer",["description"]="此后想试几次，1 到 "+(before==0?3:before-1)+"，不填用剩余次数。"};
            }
            return obj;
        }
        internal string Ask(DialogueRequest r,string action,string raw,bool stale){
            string Fail(string reason)=>ReviewContext.Serialize(new{status="not_applied",reason});
            lock(book.gate){
                if(!sent||stale||book.generation!=revision||!r.CanInspectInterventions||!r.ReviewSupplyPermitted()
                    ||r.ReviewStore==null||r.ReviewSessionIdentity!=r.ReviewStore.ReviewSessionIdentity
                    ||r.RequestConfig.DataDirectory!=r.ReviewDataRoot||r.ReviewDataRoot!=DataPaths.Root())return Fail("本轮不可用");
                using var doc=JsonDocument.Parse(raw);var x=doc.RootElement;
                var keys=x.EnumerateObject().Select(p=>p.Name).ToArray();
                if(keys.Distinct().Count()!=keys.Length)return Fail("重复参数");
                if(action=="voice_view"&&keys.Length==1)
                    return ReviewContext.Serialize(new{status="ok",目前=book.Current,样稿=book.Sheet,交付后=selected});
                if(action=="voice_back"&&keys.Length==1){selected="";duration=0;}
                else if(action=="voice_try"&&before!=1){
                    if(keys.Any(k=>k is not ("action" or "slots" or "turns"))||!x.TryGetProperty("slots",out var arr)||arr.ValueKind!=JsonValueKind.Array)return Fail("只填 slots 和可选的 turns");
                    var ids=arr.EnumerateArray().Select(v=>v.ValueKind==JsonValueKind.String?v.GetString()??"":"").ToArray();
                    if(ids.Length is <1 or >4||ids.Any(i=>!Variants.ContainsKey(i))||ids.Select(i=>i[0]).Distinct().Count()!=ids.Length)return Fail("只选 1、3、4、5 或 5短，位置不能重复");
                    int max=before==0?3:before-1,n=max;
                    if(x.TryGetProperty("turns",out var count)&&(count.ValueKind!=JsonValueKind.Number||!count.TryGetInt32(out n)||n<1||n>max))return Fail("最多 "+max+" 次");
                    selected=string.Join("、",ids.OrderBy(i=>i,StringComparer.Ordinal));duration=n;
                }else return Fail("本次不接受此选择");
                return ReviewContext.Serialize(new{status="pending_delivery",本次=book.Current,这次完整送达后=selected==""?"原稿":"合写 "+selected+"，接下来 "+duration+" 次普通回答。其他位置原稿。"});
            }
        }
        internal void Done(){
            lock(book.gate){
                if(!sent||book.generation!=revision)return;
                book.generation++;book.waiting=false;
                string used=before==0?"递稿这次用原稿。":"这次用合写 "+current+"。";
                book.left=selected==null?Math.Max(0,before-1):duration;
                book.picks=book.left==0?"":selected??current;
                book.Note(used+(selected==""?"她选了原稿。":book.left>0?"接下来用 "+book.Current+"。":before>0?"试用结束，恢复原稿。":"没有启用试稿。"));
            }
        }
    }
}
