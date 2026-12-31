using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LilithBridge;

// Off unless the isolated host opted this particular MemoryStore in. No config,
// transcript, draft, reasoning, source id, quote or instruction is written here.
internal sealed partial class MemoryStore
{
    internal BubbleTrial? Phrasing { get; set; }
}
internal sealed partial class DialogueRequest
{
    internal BubbleTrial.Change? NextPhrasing { get; set; }
    internal BubbleTrial.Use? AppliedPhrasing { get; set; }
    internal bool PhrasingSettled { get; set; }
}

internal sealed class BubbleTrial
{
    internal sealed record Recipe(string Cuts, int Gather, string Always="");
    internal sealed record Change(string Action, Recipe? Method, int Turns, int Revision);
    internal sealed record Use(int Revision, string Version, bool Different, Recipe? Method, int Number, int Total);
    private sealed record Edition(int Revision, string Action, Recipe? Method, int Turns, int Left, int Different);
    private sealed record Book(int Format, Edition[] Editions);
    private readonly string _file;
    private readonly object _gate = new();
    private static readonly string[] Actions = { "bubble_view", "bubble_try", "bubble_back", "bubble_again" };
    private const string Marks = "。！？!?；;…，、：,:";
    private const string Stoppers = "。！？!?；;…";
    private const string Open = "“‘「『（(《【\"";
    private const string Close = "”’」』）)》】\"";
    private static bool Valid(Recipe r) => r.Cuts=="换行" ? r.Gather==1 && r.Always=="" : r.Gather is >= 1 and <= 48 && r.Cuts is { Length: > 0 and <= 20 }
        && r.Cuts.All(c => Marks.IndexOf(c) >= 0) && r.Always is { Length: <= 20 }
        && r.Always.All(c => Marks.IndexOf(c) >= 0);
    private BubbleTrial(string data) => _file = Path.Combine(data, "trial-bubbles-v1.json");
    internal bool Scripted { get; private set; }
    internal static void EnableForResearch(MemoryStore store, bool scripted=false)
    {
        if (store.SemanticDataRoot != DataPaths.Root()) throw new InvalidOperationException("wrong research root");
        store.Phrasing = new BubbleTrial(store.SemanticDataRoot) { Scripted=scripted };
    }

    internal static BubbleTrial? For(DialogueRequest? r) =>
        r is {CanInspectInterventions:true, SharedTurn:null, WorkPrototype:null, UserEventId.Length: > 0}
        && r.ReviewStore?.Phrasing is { } trial && r.ReviewSessionIdentity == r.ReviewStore.ReviewSessionIdentity
        && r.ReviewDataRoot == DataPaths.Root() && r.RequestConfig.DataDirectory == r.ReviewDataRoot
        && r.RequestConfig.InterventionInquiryEnabled ? trial : null;

    // Start with exactly the same visible bytes, including the old whitespace
    // policy. Repartition only. The stock mapper then proves source coordinates.
    internal static BubbleDisplayPlan Partition(string text, string cuts, int gather)
        => Arrange(text,new Recipe(cuts,gather));

    // Use a line break she wrote in the sanitized answer, including one
    // normally swallowed by SplitCore. Only the boundary survives such an
    // omission. There is no hidden tag, second generation or extra prompt.
    private static BubbleDisplayPlan ByLine(BubbleDisplayPlan old)
    {
        string raw=old.GeneratedText, body=old.RenderedText;
        if(raw.IndexOfAny(new[]{'\r','\n'})<0)return old;
        var parts=new List<string>();
        var stack=new Stack<char>();
        int start=0, pos=0, gap=0, tokenEnd=-1;
        bool newline=false;
        for(int i=0;i<raw.Length;i++)
        {
            char c=raw[i];
            if(i>tokenEnd && c=='<' && i+1<raw.Length && (char.IsLetter(raw[i+1])||raw[i+1]=='_')){
                int end=raw.IndexOf('>',i+1);
                if(end>i && end-i<=40)tokenEnd=end;
            }
            if((c=='\r'||c=='\n') && i>tokenEnd && stack.Count==0)newline=true;
            if(!char.IsWhiteSpace(c)){
                if(newline && pos>start && pos<body.Length){
                    parts.Add(body.Substring(start,pos-start));
                    if(parts.Count>=64)return old;
                    start=pos;
                }
                newline=false;
                if(i>tokenEnd){
                    if(stack.Count>0 && stack.Peek()==c)stack.Pop();
                    else if(Open.IndexOf(c) is int q && q>=0)stack.Push(Close[q]);
                }
            }
            while(gap<old.WhitespaceOmissions.Count && i>=old.WhitespaceOmissions[gap].GeneratedStartChar
                +old.WhitespaceOmissions[gap].GeneratedChars)gap++;
            if(gap==old.WhitespaceOmissions.Count || i<old.WhitespaceOmissions[gap].GeneratedStartChar)pos++;
        }
        if(start==0 || pos!=body.Length || start>=pos)return old;
        parts.Add(body.Substring(start));
        var plan=BubbleChunks.BuildPlan(raw,parts);
        return plan.IsValid && plan.RenderedText==body ? plan : old;
    }

    // The second trial was requested in conversation. A pause at a strong
    // mark can now take precedence over the count, independently of other marks.
    internal static BubbleDisplayPlan Arrange(string text, Recipe recipe)
    {
        var old = BubbleChunks.BuildPlan(text);
        if (!old.IsValid || !Valid(recipe)) return old;
        if(recipe.Cuts=="换行")return ByLine(old);
        string body=old.RenderedText;
        var parts = new List<string>();
        var stack = new Stack<char>();
        int start=0;
        bool hasWord=false;
        for(int i=0;i<body.Length;i++)
        {
            char c=body[i];
            if (stack.Count>0 && stack.Peek()==c) {stack.Pop();continue;}
            int q=Open.IndexOf(c);
            if(q>=0) {stack.Push(Close[q]);continue;}
            if(c=='<' && i+1<body.Length && (char.IsLetter(body[i+1]) || body[i+1]=='_')
                && body.IndexOf('>',i+1) is int end && end>i && end-i<=40)
            { i=end;hasWord=true;continue; }
            if(!char.IsPunctuation(c)&&!char.IsWhiteSpace(c))hasWord=true;
            if(stack.Count>0 || !hasWord || Marks.IndexOf(c)<0)continue;
            if((c==',' || c==':') && i>0 && i+1<body.Length && char.IsDigit(body[i-1]) && char.IsDigit(body[i+1]))continue;
            bool force=recipe.Always.IndexOf(c)>=0,eligible=recipe.Cuts.IndexOf(c)>=0;
            if(Stoppers.IndexOf(c)>=0)
                while(i+1<body.Length && Stoppers.IndexOf(body[i+1])>=0)
                {
                    i++; force|=recipe.Always.IndexOf(body[i])>=0;
                    eligible|=recipe.Cuts.IndexOf(body[i])>=0;
                }
            if(!force && !eligible)continue;
            int next=i+1;
            while(next<body.Length && char.GetUnicodeCategory(body,next) is
                System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark
                or System.Globalization.UnicodeCategory.EnclosingMark)next+=char.IsSurrogatePair(body,next)?2:1;
            while(next<body.Length && char.IsWhiteSpace(body[next]))next++;
            if(next>=body.Length || (!force && next-start<recipe.Gather))continue;
            parts.Add(body.Substring(start,next-start));start=next;hasWord=false;
            if(parts.Count>=64)return old;
        }
        if(start<body.Length)parts.Add(body.Substring(start));
        var plan=BubbleChunks.BuildPlan(text,parts);
        return plan.IsValid && plan.RenderedText==body ? plan : old;
    }

    private Book Read()
    {
        if(!File.Exists(_file))return new(1,Array.Empty<Edition>());
        var book=JsonSerializer.Deserialize<Book>(File.ReadAllText(_file,Encoding.UTF8));
        if(book?.Format!=1 || book.Editions==null || book.Editions.Length>8 ||
           book.Editions.Any(e=> e==null || e.Revision<1 || e.Turns is <0 or >24 || e.Left<0 || e.Left>e.Turns
             || e.Different<0 || e.Different>e.Turns-e.Left || (e.Action=="bubble_back" ?
             e.Method!=null || e.Turns!=0 : (e.Action is not ("bubble_try" or "bubble_again") || e.Method==null || !Valid(e.Method)))))
            throw new InvalidDataException();
        return book;
    }
    private void Write(Book book)
    {
        string tmp=_file+"."+Guid.NewGuid().ToString("N");
        try{
            File.WriteAllText(tmp,JsonSerializer.Serialize(book),new UTF8Encoding(false));
            PortCompat.MoveFile(tmp,_file,true);
        } finally { if(File.Exists(tmp))File.Delete(tmp); }
    }
    private static int Revision(Book b) => b.Editions.LastOrDefault()?.Revision??0;
    private static Edition? Active(Book b) => b.Editions.LastOrDefault() is {Left:>0} e ? e : null;
    private static object Summary(Book b) => new {
        active=Active(b)?.Method, left=Active(b)?.Left??0,
        history=b.Editions.Skip(Math.Max(0,b.Editions.Length-4)).ToArray()
    };
    // A version is a filter on a normal my_replies read, never a new
    // archive reference. It carries neither event identifiers nor utterances.
    internal const string Prefix = "@分泡/";
    internal static bool Matches(string selector, GeneratedReplyMetadata? m)
        => m is { DeliveryTerminal:true, DeliveryOutcome:"completed", DisplayMappingState:"exact_display_plan",
              BubbleUse:{Method:not null, Number:>0} u } && u.Version==m.DisplayPlanVersion &&
           (selector==Prefix+u.Revision || selector==Prefix+u.Revision+"/"+u.Number);
    private static object? Lookup(Book b)
    {
        var e=b.Editions.LastOrDefault(x=>x.Method!=null && x.Left<x.Turns);
        if(e==null)return null;
        return new {
            查当时用哪一版="这里列的是当前状态。查当时实收可用 review_context，question 写想核对的事，scope 填 my_replies。",
            近一次试行的末几条用query=Prefix+e.Revision,
            只查那版最后一次用query=Prefix+e.Revision+"/"+(e.Turns-e.Left),
            另查="斜线后可以换成别的次序。也可在 query 单填答话原字；只填 question 查到的是最近的答话。"
        };
    }
    internal string Now()
    {
        try{
            lock(_gate){
                var b=Read();
                if(Active(b) is {} active)return $"眼下是你的第{active.Revision}版，还剩{active.Left}/{active.Turns}次，含将答的这一回。";
                return b.Editions.LastOrDefault() switch {
                    null=>"眼下按项目原法。",
                    {Action:"bubble_back"}=>"你已撤回，眼下按项目原法。",
                    {} e=>$"第{e.Revision}版的{e.Turns}次已用完，眼下按项目原法。bubble_again 可重新试。"
                };
            }
        }catch(Exception){return "眼下排法读不到。";}
    }

    internal static object? Report(MemoryStore store)
    {
        var t=store.Phrasing;
        if (t==null)return null;
        lock(t._gate) return Summary(t.Read());
    }
    internal static object Offer(DialogueRequest r, object standard)
    {
        if(r.VoiceSheet is {} sheet)standard=sheet.Offer(standard);
        if(For(r) is not {} trial)return standard;
        var obj=JsonNode.Parse(JsonSerializer.Serialize(standard))!;
        var fn=obj["function"]!;
        fn["description"]=fn["description"]!.GetValue<string>()+
            " bubble_view 看气泡怎样分、来由及试排。bubble_try 用 cuts、gather、always、turns 暂换排法，bubble_again 续用，bubble_back 撤回。";
        // A transient status within the existing tool, never a style instruction
        // in the system or player messages. No character text comes from disk.
        try{
            lock(trial._gate)
            {
                if(Active(trial.Read()) is { Method:{} method } e)
                    fn["description"]=fn["description"]!.GetValue<string>()+
                        $" 试行余{e.Left}/{e.Turns}次，含本次。"+(method.Cuts=="换行"?
                        "这次按你写的换行分泡，没换行沿用项目原法。":"");
            }
        }catch(Exception){ /* Keep inspection available; the view can report failure. */ }
        var props=fn["parameters"]!["properties"]!;
        foreach(string a in Actions)props["action"]!["enum"]!.AsArray().Add(a);
        props["cuts"]=new JsonObject {["type"]="string",["description"]="连写可断开的标点。也可单填「换行」，当场示范和后续都随你写的换行分，没换行按原法。"};
        props["always"]=new JsonObject {["type"]="string",["description"]="可选，这些标点不等攒够就能分，优先于 cuts。"};
        props["gather"]=new JsonObject {["type"]="integer",["description"]="积到几字遇切口就分，1至48。"};
        props["turns"]=new JsonObject {["type"]="integer",["description"]="从下次起用几次，1至24。"};
        props["sample"]=new JsonObject {["type"]="string",["maxLength"]=300,["description"]="可选样句，未发送给对方。"};
        return obj;
    }
    internal static bool IsAction(string action)=>Actions.Contains(action)||VoiceBook.ActionName(action);
    internal static string Ask(DialogueRequest r,string action,string raw,bool stale)
    {
        string Fail(string why)=>ReviewContext.Serialize(new {status="not_applied",reason=why});
        try
        {
            if(VoiceBook.ActionName(action))return r.VoiceSheet?.Ask(r,action,raw,stale)??Fail("没有待商量的样稿");
            if(stale || For(r) is not {} trial || !r.ReviewSupplyPermitted())return Fail("本轮不可用");
            using var doc=JsonDocument.Parse(raw);
            var root=doc.RootElement;
            int Num(string k,int d)=>root.TryGetProperty(k,out var n)?n.GetInt32():d;
            string Str(string k)=>root.TryGetProperty(k,out var n)?n.GetString()??"":"";
            if(root.EnumerateObject().Any(p=>p.Name is not ("action" or "cuts" or "gather" or "always" or "turns" or "sample")))
                return Fail("参数只用 cuts、gather、always、turns 和可选 sample");
            lock(trial._gate)
            {
                var b=trial.Read();var previous=b.Editions.LastOrDefault(e=>e.Method!=null)?.Method;
                var hasCuts=root.TryGetProperty("cuts",out _);
                var recipe=hasCuts?new Recipe(Str("cuts"),Num("gather",1),Str("always")):null;
                string sample=Str("sample");
                int turns=Num("turns",4);
                if(sample.Length>300 || turns is <1 or >24 || (recipe!=null && !Valid(recipe))
                    || (!hasCuts && (root.TryGetProperty("gather",out _) || root.TryGetProperty("always",out _)))
                    || ((action=="bubble_back" || action=="bubble_again") && hasCuts)
                    || ((action=="bubble_back" || action=="bubble_view") && root.TryGetProperty("turns",out _)))
                    return Fail("cuts 连写所选标点，可用 "+Marks+"。gather 1至48，turns 1至24，样句最多300字。");
                if(action=="bubble_try" && recipe==null)return Fail("请用 cuts 写下要停的标点。");
                if(action=="bubble_again" && (recipe=previous)==null)return Fail("还没有试过的排法。");
                var replaced=r.NextPhrasing;
                if(action!="bubble_view")
                {
                    // A second sequential choice replaces the pending one. Reads do not replace it.
                    r.NextPhrasing=new(action,recipe,action=="bubble_back"?0:turns,Revision(b));
                }
                var test=recipe??(r.NextPhrasing!=null?r.NextPhrasing.Method:Active(b)?.Method);
                string[] Parts(BubbleDisplayPlan p)=>p.Chunks.Select(t=>t.Text).ToArray();
                return ReviewContext.Serialize(new {
                    status=action=="bubble_view"?"view":"pending",
                    来由="桥接作者想让气泡像原作一样短，给读者留时间。原排法在28字以内整泡显示，长了尽量凑到24，过长还会在逗号、顿号等处切。标点、换行和切口未必一致。",
                    选择前=trial.Now(), 目前=Summary(b), 另查实收=r.CanReadOwnReplies?Lookup(b):null,
                    下次=r.NextPhrasing is {} next ? next.Action=="bubble_back"?"交付后恢复项目原法。":next.Method?.Cuts=="换行"?$"当场示范也照换行分。这次交付后，另有{next.Turns}条，从下次开始计。":$"刚选的{next.Turns}次尚未开始。本轮样句不扣次数，交付后才生效。":null,
                    被新选择替掉的草案=action=="bubble_view"?null:replaced, 等这次完整交付才登记=r.NextPhrasing,
                    范围="本副本。active 为空用原排法。history 按先后列你的操作，Left 是当时剩余，Different 是实际分法与原排法不同的次数。下次普通文字答话起算，交付完一条扣一次，到期复原。可另试、撤回或续用最近一种。没改措辞和人设。",
                    试法="cuts 连写可停标点 "+Marks+"，攒到 gather 字再遇它就分。always 里的随时分。也可单填 换行，在想停处另起一行，没换行照项目原法。试行时工具里会列余次。两种主意来自其他隔离场的莉莉丝，试演者实现。引号内不断，可能很长。bubble_view 带样句只试排，依次改选以最后一次有效选择为准。my_replies 查发前切口、实收和次数。",
                    样句推演非交付记录=sample.Length==0?null:new {假如按项目原法=Parts(BubbleChunks.BuildPlan(sample)),假如按试法=test==null?null:Parts(Arrange(sample,test)),
                        假如按上次试法_并非当时记录=test==null && previous!=null?Parts(Arrange(sample,previous)):null}
                });
            }
        }
        catch(Exception){return Fail("没有读清排法或记录");}
    }

    private static bool Match(ApiResult reply,DialogueRequest r) =>
        !reply.IsAfterbeat && !reply.IsLocalFallback && !reply.IsProactiveTurn && reply.Error.Length==0
        && r.Id==reply.RequestId && r.UserEventId==reply.SourceUserEventId;

    internal static void Prepare(ApiResult reply,string text,ReplyDeliveryRecord delivery)
    {
        var r=reply.DialogueRequest;
        if(r==null || For(r) is not {} t || !Match(reply,r) || delivery.IsTerminal || delivery.ShownChunks.Count!=0
           || delivery.QueuedAtUtc!=null || r.PhrasingSettled)return;
        try{
            lock(t._gate)
            {
                var book=t.Read();
                var e=Active(book);
                // A draft with real line marks can be demonstrated in the
                // choosing turn. Its promised future turns still start later.
                bool preview=r.NextPhrasing is {Method.Cuts:"换行"} n && n.Revision==Revision(book);
                if(preview && r.NextPhrasing is {} next)
                    e=new(checked(next.Revision+1),next.Action,next.Method,next.Turns,next.Turns,0);
                var plan=e?.Method is {} recipe ? Arrange(text,recipe) : BubbleChunks.BuildPlan(text);
                // If the normal archive will clean trailing whitespace, a new
                // partition must not introduce an unrecordable display gap.
                if(!reply.PreservePublicLineBreaks && plan.Chunks.Any(p=>MemoryStore.Clean(p.Text)!=p.Text))
                    plan=BubbleChunks.BuildPlan(text);
                if(!plan.IsValid)return;
                bool different=!plan.Chunks.Select(c=>c.Text).SequenceEqual(BubbleChunks.Split(text));
                var actual=delivery.PrepareFinalDisplayPlan(text,plan);
                r.AppliedPhrasing=new(e?.Revision??0,actual.Version,different,e?.Method,e==null || preview?0:e.Turns-e.Left+1,e?.Turns??0);
            }
        }catch(Exception){ /* Optional display choice, keep stock plan. */ }
    }
    internal static void Complete(ApiResult reply)
    {
        var r=reply.DialogueRequest;
        if(r?.VoiceSheet is {} sheet && !r.IsCancelled && Match(reply,r) && reply.Delivery is {IsFullyDelivered:true})sheet.Done();
        if(r==null || For(r) is not {} t || !Match(reply,r) || reply.Delivery is not {IsFullyDelivered:true} d
            || (r.AppliedPhrasing?.Method==null && r.NextPhrasing==null))return;
        try{
            lock(t._gate)
            {
                if(r.PhrasingSettled)return;
                r.PhrasingSettled=true;
                var b=t.Read();int rev=Revision(b);
                var rows=b.Editions.ToList();
                if(r.AppliedPhrasing is {Number:>0} used && used.Revision==rev && d.DisplayPlan?.Version==used.Version
                    && Active(b) is {} e)
                    rows[rows.Count-1]=e with {Left=e.Left-1,Different=e.Different+(used.Different?1:0)};
                if(r.NextPhrasing is {} next && next.Revision==rev)
                    rows.Add(new(checked(rev+1),next.Action,next.Method,next.Turns,next.Turns,0));
                var after=rows.Skip(Math.Max(0,rows.Count-8)).ToArray();
                if(!after.SequenceEqual(b.Editions))t.Write(new(1,after));
            }
        } catch(Exception){ /* Failure cannot replace speech or assert success. View reads disk. */ }
    }

    // Only the qualified page's own, already visible text. No generation lookup.
    internal static object? Compare(LogicalMessagePage page, ReplySetting item)
    {
        if(!page.BodyIncluded || page.Offset!=0 || page.NextOffset!=null || page.Unit.HasGaps
            || page.Text!=page.Unit.Text)return null;
        int at=0;
        var parts=new List<string>();
        foreach(var span in page.Unit.SourceSpans)
        {
            if(span.OffsetInUnit!=at || at+span.Chars>page.Text.Length)return null;
            parts.Add(page.Text.Substring(at,span.Chars));at+=span.Chars;
        }
        if(at!=page.Text.Length)return null;
        object? planned=null;
        var meta=item.PlanEvidence;
        // The display record predates delivery. Reveal coordinates only when
        // every planned bubble maps to the complete, still-permitted page.
        if(meta is { DeliveryTerminal:true, DeliveryOutcome:"completed", DisplayMappingState:"exact_display_plan", BubbleUse:{} use }
            && use.Version==meta.DisplayPlanVersion && meta.PlanChunks.Length==parts.Count
            && meta.ShownRanges.Length==parts.Count && (use.Method==null || Valid(use.Method))
            && meta.PlanChunks.Select((p,i)=>p.Index==i && p.DisplayStartChar==page.Unit.SourceSpans[i].OffsetInUnit
                && p.Chars==parts[i].Length && p.TextHash==MemoryStore.SemanticTextHash(parts[i])
                && meta.ShownRanges.Any(s=>s.ChunkIndex==i && s.PlanVersion==use.Version
                    && s.MappingState=="exact_display_plan" && s.EventId==page.Unit.SourceSpans[i].EventId
                    && s.ActualTextHash==p.TextHash)).All(x=>x))
        {
            planned=new {
                当时=use.Method==null?"项目原法":use.Number==0?"当场示范，未占后面的试行次数":$"你选的第{use.Revision}版，第{use.Number}/{use.Total}次",
                试法=use.Method,
                发前预定切口累计字位=meta.PlanChunks.Take(parts.Count-1).Select(p=>p.DisplayStartChar+p.Chars).ToArray(),
                当时分法与原法有别=use.Different
            };
        }
        return new {实收泡数=parts.Count,实收逐泡=parts.ToArray(),发前计划已与实收逐泡核对=planned,
            仅供比较未另发一次=BubbleChunks.Split(page.Text),比较说明="把已显示的字按项目原法重排。",查阅时=item.Now};
    }
}
