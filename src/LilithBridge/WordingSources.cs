using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// Like the other presentation receipts, this belongs to the exact base that
// earned the tool call. Keep references to already selected materials only.
// No transcript, prompt contents, locators or phrase index are persisted.
internal sealed class WordingSources
{
    private readonly IReadOnlyList<RequestSourceBody> _bodies;
    private readonly IReadOnlyList<ThoughtRevisitTarget> _notes;
    private readonly B1Packet? _b1;
    private readonly string _persona;
    private readonly string _everyday;
    private readonly bool _builtin;

    internal WordingSources(BridgeConfig cfg, IReadOnlyList<RequestSourceBody> bodies,
        IReadOnlyList<ThoughtRevisitTarget> notes, B1Packet? b1, string everyday) : this(cfg,bodies,notes,b1,everyday,null) {}

    internal WordingSources(BridgeConfig cfg, IReadOnlyList<RequestSourceBody> bodies,
        IReadOnlyList<ThoughtRevisitTarget> notes, B1Packet? b1, string everyday, VoiceBook.Turn? sample)
    {
        _bodies = bodies;
        _notes = notes;
        _b1 = b1;
        _everyday = everyday;
        _persona = sample?.Persona ?? cfg.PersonaPrompt.Trim();
        _builtin = sample!=null || (cfg.PersonaSourceKind == "builtin_default"
            || cfg.PersonaSourceKind.EndsWith("_fallback_builtin", StringComparison.Ordinal))
            && _persona == LilithPersona.DefaultPrompt.Trim();
        Persona = sample!=null?sample.Source:_persona.Length == 0 ? "未附人格底稿" : cfg.PersonaSourceKind switch
        {
            "custom_file" => "配置文件指定的人格底稿",
            "inline_prompt" => "设置里写入的人格底稿",
            _ when _builtin => "项目内置人格底稿",
            _ => "另行提供的人格底稿，来源未核实"
        };
    }

    internal string Persona { get; }
    internal string? PreparedReminder { get; init; }
    internal bool? ReminderSent { get; set; }
    internal bool? ComparisonSent => PreparedReminder == DeepSeekClient.RecallComparisonReminder ? ReminderSent : false;
    internal bool WordingSent => PreparedReminder == DeepSeekClient.WordingReminder && ReminderSent == true;

    internal string Locate(string phrase, DialogueRequest owner)
    {
        bool Has(string text) => text.IndexOf(phrase, StringComparison.Ordinal) >= 0;
        var hits = new List<string>();
        void Found(string name) { if (!hits.Contains(name)) hits.Add(name); }
        void Input(string where, string text, string? evidence)
        {
            string source = evidence ?? "输入方式未记录";
            if (UtteranceAttribution.Reported("user", text) != null) source += "，含转述前缀，来源未核实";
            Found(where + " · " + source);
        }
        // Already-present history cannot satisfy a new lookup after a refusal.
        bool history = !MemorySemantics.DeclinesArchiveRecall(owner.ReviewCurrentText);
        bool spoken = false;
        foreach (var body in _bodies)
        {
            if (!history && (body.Location != "current_input" || body.EventId != owner.UserEventId)) continue;
            if (!body.Qualified || !Has(body.Text)) continue;
            if (body.Origin == "model" && body.Role == "assistant")
            {
                spoken = true;
                Found("你说过的气泡");
            }
            else if (body.Origin == "user")
                Input(body.EventId == owner.UserEventId ? "本轮输入" : "以前的输入", body.Text, body.InputEvidence);
            else if (body.Origin == "game") Found(body.Role == "assistant" ? "原生剧情台词" : "原生游戏选项");
            else if (body.Origin == "local_fallback") Found("程序代答");
        }
        if (history && owner.OpenedSpeech is { } scene)
            foreach (var page in scene.Pages)
            {
                if (!page.BodyIncluded || !Has(page.Text)) continue;
                if (page.Unit.Role == "assistant" && page.Unit.Origin == "model")
                {
                    spoken = true;
                    Found("刚翻到的交谈里你说过的气泡");
                }
                else if (page.Unit.Role == "user" && page.Unit.Origin == "user")
                    Input("刚翻到的输入", page.Text, UtteranceAttribution.SingleInputEvidence(page.Unit.Members));
            }
        if (history && _notes.Any(n => Has(n.VisibleText))) Found("这轮列出的反思笔记");
        if (history && owner.RevisitToolTargets.Any(n => Has(n.VisibleText))) Found("翻过的反思笔记");
        if (history && _b1 != null)
            foreach (var m in _b1.Materials)
                if (m.Ref.Kind == "b1" && Has(m.Text)) Found(B1ReadableView.NoteOrigin(m));
        if (Has(_everyday)) Found("这一轮的日常接话提醒");
        if (history && ComparisonSent == true && Has(DeepSeekClient.RecallComparisonReminder))
            Found("这一轮的旧事核对提示");
        if (WordingSent && Has(DeepSeekClient.WordingReminder))
            Found("这一轮的代拟消息提示");
        // Custom instructions are private. Only check an exact phrase already
        // present in her delivered speech, never arbitrary player guesses.
        bool checkPersona = _builtin || spoken || _persona.Length == 0;
        if (checkPersona && Has(_persona)) Found("人格底稿");
        return ReviewContext.Serialize(new
        {
            status = "ok", 人格底稿 = Persona, 核对 = hits,
            底稿核对 = checkPersona ? "已比对原字" : "自定义底稿只核对这轮材料里你曾说出口的原字，本次未查",
            本轮所选模型 = ModelReceipt.Selected(owner.RequestConfig),
            范围 = (history ? "只比对本轮可核对的底稿、日常接话提醒、" + (ComparisonSent == true ? "旧事核对提示、" : "")
                    + (WordingSent ? "代拟消息提示、" : "") + "部分笔记、输入、气泡和最近翻出的一次问答。"
                : "对方未同意查记录，只核对本轮输入和本轮引导。")
                + "字面重合不能说明源头，没找到也不能归给模型习惯。"
        });
    }
}

internal sealed partial class DialogueRequest
{
    // Don't advertise an extra tool in an unoccupied first request.
    internal LogicalMessageReadPacket? OpenedSpeech { get; set; }
    internal bool OfferWordCheck => CanTraceWords && (!IsAutonomousImpulse
        || (Lookup & LookupReceipt.Material) != 0 || ExploredReply);
    internal bool CanTraceWords => !IsCancelled && SharedTurn == null && RequestConfig.InterventionInquiryEnabled
        && (CanInspectInterventions || PersonalTime && ScopedParticipationRead && SupportsPrivateLine);
}
