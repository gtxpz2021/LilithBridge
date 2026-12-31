using System;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LilithBridge;

// Derived request metadata only. The stored Role is the sender, not the author
// of every clause. Explicit source labels are reported claims, never identity
// verification. Ambiguous prose is left intact for the reader to interpret.
internal sealed record ReportedSpeechFrame(string source_label, string marker,
    int body_start, string basis = "explicit_source_prefix_in_original_text",
    string status = "reported_not_verified");

internal static class UtteranceAttribution
{
    private static readonly Regex Report = new(
        @"^(?:(?:好吧|好的|嗯|接下来)[，,：:\s]+)?(?<label>[\p{L}\p{N}_·.\-]{1,32}?)(?:回复(?:了)?|回应(?:了)?|说道|写道|说|的原话是)[：:]\s*",
        RegexOptions.CultureInvariant);
    private static readonly Regex SourceLabel = new(
        @"^(?<label>[A-Za-z][A-Za-z0-9_.\-]{0,31})\s*[：:]\s*",
        RegexOptions.CultureInvariant);

    // Preserve who supplied the wording without deciding what the click
    // meant. Never infer a gesture from the text or from a cancelled prompt.
    internal static string InputKind(ChoiceOutcomeKind choice) => choice switch
    {
        ChoiceOutcomeKind.Clicked => "choice:clicked",
        ChoiceOutcomeKind.TableFlipped => "choice:input",
        ChoiceOutcomeKind.None => "input:direct",
        _ => ""
    };
    internal static string? GestureKind(MemoryTurn turn) => turn.Role != "user" ? null : turn.RequestKind switch
    {
        "attachment:only" => "attachment_gesture",
        "result:point" => "result_gesture",
        "page:point" => "page_gesture",
        // Older manuscript references carried an action marker without a dedicated kind.
        _ when turn.PageReference != null && turn.RequestKind != "page:comment"
            && turn.Text == ManuscriptExcerpt.Gesture => "page_gesture",
        _ => null
    };

    internal static string? InputSource(MemoryTurn? turn) => turn is
        { Role: "user", Kind: "chat", Origin: "user", DeliveryState: "received" }
        ? turn.RequestKind switch
        {
            "attachment:only" => "玩家只递来附件，文字标记由程序代记",
            _ when GestureKind(turn) == "page_gesture" => "玩家只指了你递来的稿页，文字标记由程序代记",
            _ when turn.PageReference != null => "玩家提交原话时另指了你递来的稿页",
            "result:point" => "玩家只指了你交出的文件，文字标记由程序代记",
            "result:comment" => "玩家提交原话时另指了你交出的文件",
            "choice:clicked" => "玩家点选了莉莉丝给出的选项",
            "choice:input" => "玩家收起选项后另行输入",
            _ => null
        } : null;

    internal static string? SingleInputSource(IReadOnlyList<MemoryTurn> members)
        => members.Count == 1 ? InputSource(members[0]) : null;

    // Only a recorded direct submission rules out a click on an unlabelled
    // player message. It says nothing about typing, voice or pasted text.
    internal static string? InputEvidence(MemoryTurn? turn) => InputSource(turn)
        ?? (turn is { Role: "user", Kind: "chat", Origin: "user", DeliveryState: "received", RequestKind: "input:direct" }
            ? "玩家直接提交（未点选）" : null);

    internal static string? SingleInputEvidence(IReadOnlyList<MemoryTurn> members)
        => members.Count == 1 ? InputEvidence(members[0]) : null;

    // Put the speaker next to the excerpt, including when a retrieval result
    // contains another person's source question before the answer.
    internal static string ArchiveSpeaker(LogicalDialogueUnit? unit) => unit switch
    {
        null => "生成的回复稿，未确认全部展示",
        { Origin: MemoryStore.LocalFallbackOrigin } => "程序回退",
        { Role: "user", Origin: "game" } => "玩家的原生选项",
        { Role: "assistant", Origin: "game" } => "游戏原生台词",
        { Role: "user", Origin: "user" } => SingleInputEvidence(unit.Members) ?? "玩家（输入方式未记录）",
        { Role: "assistant", Origin: "model" } => "莉莉丝",
        _ => "来源待核实"
    };

    // Store the scheduler's choice only on actually displayed proactive chat.
    // Never persist the Reason (it can include drafts, activity or scene text).
    // RequestKind is already part of a raw logical member's version fingerprint.
    internal static string OpportunityAtDisplay(ApiResult reply)
    {
        if (!reply.IsProactiveTurn || reply.IsAfterbeat || reply.IsLocalFallback
            || reply.SourceUserEventId.Length != 0 || reply.GenerationConfig?.InterventionInquiryEnabled != true)
            return "";
        string key = "proactive:" + reply.ProactiveCandidateKind;
        return OpportunityLabel(key) == null ? "proactive" : key;
    }

    private static string? OpportunityLabel(string key) => key switch
    {
        "proactive:own_draft" => "空闲时有你之前留下的草稿，此处未记录草稿内容",
        "proactive:reflection_idea" => "空闲时有先前回看留下的设想，此处未记录具体内容",
        "proactive:open_time" => "有一段空闲，程序没有指定话题",
        "proactive:quiet_presence" => "长时间安静共处，程序没有指定话题",
        "proactive:mid_session_linger" => "交谈中有一段空闲",
        "proactive:unfinished_topic" => "程序选中了它判为未完的话题，此处未记录具体话题",
        "proactive:own_discovery" => "程序带来先前收下的发现",
        "proactive:player_returned" => "程序判断玩家刚回来",
        "proactive:app_changed" => "程序判断桌面活动有变化",
        "proactive:activity_settled" => "程序判断活动告一段落",
        "proactive:late_night" => "程序选中了深夜时段",
        "proactive:after_intimate" => "一次场景互动后",
        "proactive:craft_ready" => "制作任务有了结果",
        "proactive:craft_return" => "她申请在做好后回来看看",
        "proactive:shared_turn" => "同局操作有了后续",
        "proactive" => "未标明具体触发条件",
        _ => null
    };

    internal static string? ProgramOpportunity(LogicalDialogueUnit? unit)
        => unit == null ? null : DisplayedOpportunity(unit.Members);

    internal static string? DisplayedOpportunity(System.Collections.Generic.IReadOnlyList<MemoryTurn> members)
    {
        if (members.Count == 0 || OpportunityLabel(members[0].RequestKind) is not {} label) return null;
        string key = members[0].RequestKind;
        if (members.Any(m => m.Kind != "chat" || m.Origin != "model" || m.Role != "assistant"
                || m.DeliveryState != "delivered" || m.SourceEventId.Length != 0 || m.RequestKind != key)) return null;
        return "程序给了主动开口的机会（" + label + "）。只记录触发条件，发言动机未知。";
    }

    public static ReportedSpeechFrame? Reported(string role, string? text)
    {
        if (role != "user" || string.IsNullOrWhiteSpace(text)) return null;
        string original = text!;
        int leading = original.Length - original.TrimStart().Length;
        string value = original[leading..];
        Match match = Report.Match(value);
        bool speechPrefix = match.Success;
        if (!match.Success) match = SourceLabel.Match(value);
        if (!match.Success || match.Length == value.Length) return null;
        string label = match.Groups["label"].Value;
        // First/second person and hypothetical subjects are not third parties.
        if (label is "我" or "你" or "我们" or "你们" or "自己"
            || Regex.IsMatch(label, @"^(?:如果|假如|假设|比如|例如|也许|可能|我想|我会|我准备|我刚|我又|我再|我曾|我自己|你想|你会)")) return null;
        return new(label, original[..(leading + match.Length)], leading + match.Length,
            speechPrefix ? "explicit_speech_prefix_in_original_text" : "leading_label_in_original_text");
    }

    public const string Contract = "说话人标注仅表示该条消息的提交者；玩家原话里的引文、转述或假设不自动成为本人经历。有转述前缀时按原文区分转交者与被引对象，不默认来源身份已核实。";

    public static string Describe(string role, string text) => Reported(role,text) is { } frame
        ? "[转述前缀：" + frame.source_label + "，来源身份未核实] " : "";

    // Literal lookup is an additional ranking signal, not an attribution verdict.
    // Short ambiguous quotes do not get this priority; all existing permission,
    // speaker, date, deletion and identifier filters still run in MemoryStore.
    public static string[] LiteralQuotes(string? text) => Regex.Matches(text ?? "",
        "“([^“”\\r\\n]{8,240})”|「([^「」\\r\\n]{8,240})」|『([^『』\\r\\n]{8,240})』|\"([^\"\\r\\n]{8,240})\"")
        .Cast<Match>().Select(m => m.Groups.Cast<Group>().Skip(1).First(g=>g.Success).Value)
        .Where(q => q.Count(char.IsLetterOrDigit) >= 8).Distinct(StringComparer.Ordinal).ToArray();

    public static int QuoteMatch(string text, string[] quotes) => quotes
        .Where(q=>text.Contains(q,StringComparison.Ordinal)).Select(q=>q.Length).DefaultIfEmpty(0).Max();
}
