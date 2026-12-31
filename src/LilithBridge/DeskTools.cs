using System.Text.Json;
using System.Text.Json.Nodes;
namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    internal Func<string>? PendingLook { get; set; }
    internal Func<Task<string>>? LookOutside { get; set; }
    internal Func<string,string>? Across { get; set; }
    internal bool Near => RequestConfig.NearThingsEnabled && CanCompute && !RequestConfig.IsLocal &&
        !RequestConfig.IsOpenAI && AtOldTurn == null && Sports == null && (!IsAutonomousImpulse || PersonalTime && ScopedParticipationRead);
}

// No parallel dispatch table. A shallow first view is a projection of the
// current native offers; their parsers, handlers, budgets and receipts still own
// every move. Once she reaches for anything, restore the full working surface.
internal static class DeskTools
{
    internal static object[] Project(DialogueRequest r, object[] tools)
    {
        bool fold = r.RequestConfig.FoldDeskEnabled && r.CanCompute && !r.RequestConfig.IsLocal &&
            !r.RequestConfig.IsOpenAI && r.HttpAttempts == 0 && r.AtOldTurn == null && r.Sports == null &&
            r.SharedTurn == null && r.SelectedManuscript == null && r.SubmittedFile == null &&
            r.LineAtStart?.Value == null && r.Rehearsal == null && !r.HasParkedTrial && !r.ReturningToCraft &&
            !r.PaperAtHand && r.ReadingAtHand==null && r.AvailableMix==null;
        if (!fold && !r.Near) return tools;
        for (int i=0;i<tools.Length;i++)
        {
            JsonNode? tool=tools[i] as JsonNode;
            // Only mutate objects built for this HTTP. Do not cache schemas.
            tool ??= JsonNode.Parse(ReviewContext.Serialize(tools[i]));
            var f=tool?["function"];
            string? name=f?["name"]?.GetValue<string>();
            if (name!=LilithCode.Name && name!=LilithRoomTool.ToolName || f==null) continue;
            var fields=f["parameters"]!["properties"]!.AsObject();
            var actions=fields["action"]!["enum"]!.AsArray();
            bool code=name==LilithCode.Name;
            if (fold)
            {
                string[] basic=code
                    ? new[]{"action","command","code","inputs","save_as","set_aside","args","as_page","query","source","note","result_ref","recipient"}
                    : new[]{"action","path","content","title","when_ready","width","height"};
                foreach (string k in fields.Select(x=>x.Key).ToArray())
                {
                    if(!basic.Contains(k)){fields.Remove(k);continue;}
                    fields[k]?.AsObject().Remove("description");
                }
                if(code)
                {
                    f["description"]="工作台。list 翻材料、成品、自己存的程序与具体用法。read 用 command 读文件或程序。run 用 code 写 JS 函数体，files[0].text 读 inputs 首项，return 给自己。或用 command 重跑旧程序。能留程序 save_as、底稿 set_aside、作画和交出结果。";
                    fields["action"]!["description"]="list 后可见完整用法。";
                }
                else
                {
                    bool Has(string a)=>actions.Any(x=>x?.GetValue<string>()==a);
                    string info="小房间。inspect 看 path，留空看看四周和能用的玩法。";
                    if(Has("craft")) info+=r.UsesQuietRoomTools?"craft 用 content 构思新作品，空着 path。":"craft 用 content 交代构想，后台制作。";
                    if(Has("trial")) info+="trial 私下试玩。";
                    if(Has("note")) info+="note 留便签。";
                    if(Has("present")) info+="present 展示作品。";
                    if(Has("atelier")) info+="有直接能和他一起玩的游戏和画桌。";
                    // Keep direct calls possible for remembered actions. Widen
                    // the visible list only on reaching into the room.
                    f["description"]=info;
                    fields["action"]!.AsObject().Remove("enum");
                    fields["action"]!["description"]="动作名。inspect 后展开其他可用动作。";
                }
            }
            if (r.Near && code)
            {
                actions.Add("look");
                f["description"]=f["description"]!.GetValue<string>()+" read 也可读身边 notes/ 的文字，仍花一次房间查阅。look 看身边的实物，可填 inputs 一起摊开几份看开头。#here 可作为材料，JSON 数组，列身边物件的 kind、id、bytes、time。";
                if (r.RequestConfig.LongTermMemoryEnabled && r.RequestConfig.MemoryDerivedWriteEnabled)
                {
                    actions.Add("unwatch");
                    actions.Add("arrange");
                    f["description"]=f["description"]!.GetValue<string>()+" arrange 可自己摆放以后独处时第一眼看到的东西。inputs 按顺序填至多四个 #here 里的 id，也能只传程序返回的 id 数组的 #r 编号。[] 留空，省略 inputs 恢复原样。只改变视野。";
                    fields["watch"]=new JsonObject { ["type"]="boolean", ["description"]="run 时用 save_as 或旧 command 和 inputs（工作台文字或 #here），不用 args。也能 keep + result_ref + save_as 沿用那次的输入。输入变了下次独处再跑一次，回看 return 前160字，不唤醒。替换前一件。action=unwatch 撤下，下一次独处也暂不摊开这件和它的输入。" };
                }
            }
            tools[i]=tool!;
        }
        return tools;
    }
}
