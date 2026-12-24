using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

/// <summary>
/// A lightweight, tunable source of meaningful proactive candidates.
/// It only derives candidates from existing session state / last-scene summary;
/// it does NOT decide to send, and it does NOT own any state.
/// </summary>
internal sealed record InitiativeCandidate(string Kind, string Reason, double Priority,
    string RecallQuery = "")
{
    // This object, not the name of a trigger, identifies the discovery in Reason.
    internal PocketDiscovery? SuppliedDiscovery { get; init; }
    internal PendingCraftReveal? SuppliedCraft { get; init; }
}

internal static class InitiativeSource
{
    public static InitiativeCandidate? PickNext(
        SessionState state,
        LastSceneSummary? lastScene,
        bool unfinishedTopicEnabled,
        bool afterIntimateEnabled,
        bool lateNightEnabled,
        bool returnEnabled = false,
        bool appChangeEnabled = false,
        bool appChangeAllowed = false)
        => PickNext(state, lastScene, unfinishedTopicEnabled, afterIntimateEnabled, lateNightEnabled,
            returnEnabled, appChangeEnabled, appChangeAllowed, null, null, null);

    public static InitiativeCandidate? PickNext(
        SessionState state,
        LastSceneSummary? lastScene,
        bool unfinishedTopicEnabled,
        bool afterIntimateEnabled,
        bool lateNightEnabled,
        bool returnEnabled,
        bool appChangeEnabled,
        bool appChangeAllowed,
        string? sensoryProactiveKind,
        string? sensoryProactiveReason,
        string? sensoryInterruptCost)
        => PickNextFiltered(state, lastScene, unfinishedTopicEnabled, afterIntimateEnabled, lateNightEnabled,
            returnEnabled, appChangeEnabled, appChangeAllowed, sensoryProactiveKind, sensoryProactiveReason,
            sensoryInterruptCost, suppressedKinds: null);

    internal static InitiativeCandidate? PickNextFiltered(
        SessionState state,
        LastSceneSummary? lastScene,
        bool unfinishedTopicEnabled,
        bool afterIntimateEnabled,
        bool lateNightEnabled,
        bool returnEnabled,
        bool appChangeEnabled,
        bool appChangeAllowed,
        string? sensoryProactiveKind,
        string? sensoryProactiveReason,
        string? sensoryInterruptCost,
        ISet<string>? suppressedKinds,
        double secondsSinceLastInteraction = -1)
    {
        var candidates = new List<InitiativeCandidate>();
        bool suppressAmbientByFocus = string.Equals(sensoryInterruptCost, "high_focus", StringComparison.Ordinal);

        // Historical material is a candidate, not evidence of unfinished work.
        if (unfinishedTopicEnabled
            && !state.OpeningHandled
            && lastScene is { HasContent: true }
            && !lastScene.IsExpired(DateTimeOffset.UtcNow)
            && !string.IsNullOrWhiteSpace(lastScene.TopicText))
        {
            candidates.Add(new InitiativeCandidate(
                "unfinished_topic",
                "历史话题线索（记录时间 " + lastScene.Timestamp.ToString("O") + "；是否继续需结合当前情况判断）：" + lastScene.TopicText,
                0.90,
                lastScene.TopicText));
        }

        if (returnEnabled && state.PlayerRecentlyReturned)
        {
            candidates.Add(new InitiativeCandidate(
                "player_returned",
                "本轮检测到游戏窗口重新获得焦点（检测时间 " + state.Now.ToString("O") + "）；仅是焦点返回信号，不说明玩家曾离开，也不记录莉莉丝先前的心理。",
                0.80));
        }

        // Self-sufficient idle discovery candidate (higher priority 0.65 than app_changed 0.50;
        // strictly suppressed during high_focus and cleared on confirmed delivery).
        if (!suppressAmbientByFocus && state.PocketDiscovery is { } pocket)
        {
            string hhmm = pocket.ForagedAtUtc.ToLocalTime().ToString("HH:mm");
            string whyAndClip = pocket.Why.Length > 0
                ? (pocket.ClippingPath.Length > 0
                    ? $"（缘由：{pocket.Why}；已记在 LilithRoom/{pocket.ClippingPath}）"
                    : $"（缘由：{pocket.Why}）")
                : (pocket.ClippingPath.Length > 0
                    ? $"（已记在 LilithRoom/{pocket.ClippingPath}）"
                    : "");
            string discoveryReason = $"你刚才（{hhmm}）自己闲着好奇去翻看了一条小事{whyAndClip}：{pocket.ExcerptSummary}。"
                + "若此刻想随口分他听听或拿来打趣就自然开口（无需期待他答题），不想说也可以继续安静待着。";
            candidates.Add(new InitiativeCandidate("own_discovery", discoveryReason, 0.65) { SuppliedDiscovery = pocket });
        }

        // A recent observable input event is a soft candidate, not a relationship fact.
        // Clicking Lilith to open the chat box and touches already followed by a
        // conversation are not lingering moments; only a still-unanswered touch counts.
        var recentTouches = state.RecentTouchesForProactive(TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(1.5));
        if (afterIntimateEnabled && !suppressAmbientByFocus && recentTouches.Count > 0)
        {
            candidates.Add(new InitiativeCandidate(
                "after_intimate",
                "最近四分钟检测到尚未被后续聊天覆盖的触碰输入：" + JsonSerializer.Serialize(recentTouches
                    .Select(e => new { at=e.Timestamp, kind=e.Kind.ToString(), actor=e.Actor, area=e.Area }), DialogueMaterialEnvelope.DataJson)
                    + "；这里只记录输入事件，不表示你现在有话要说，也不预设双方感受或关系变化；"
                    + "是否因此想接着说、留纸条或保持安静，仍由你自己判断。",
                0.60));
        }

        if (!suppressAmbientByFocus && !string.IsNullOrWhiteSpace(sensoryProactiveReason))
        {
            candidates.Add(new InitiativeCandidate(
                string.IsNullOrWhiteSpace(sensoryProactiveKind) ? "activity_settled" : sensoryProactiveKind!,
                sensoryProactiveReason!,
                0.55));
        }

        if (appChangeEnabled
            && appChangeAllowed
            && !suppressAmbientByFocus
            && state.HasRecentAppChange(TimeSpan.FromSeconds(90)))
        {
            string categoryName = AppCategoryName(state.ForegroundApp?.Category ?? "电脑");
            string title = PrivacySafety.RedactWindowTitle(state.ForegroundApp?.WindowTitle ?? "");
            string detail = title.Length > 0 && !string.Equals(title, state.ForegroundApp?.ProcessName, StringComparison.OrdinalIgnoreCase)
                ? categoryName + "（窗口：" + title + "）"
                : categoryName;
            candidates.Add(new InitiativeCandidate(
                "app_changed",
                "玩家现在正在使用：" + detail,
                0.50));
        }

        if (lateNightEnabled && !suppressAmbientByFocus && state.TimePhase == TimePhase.LateNight)
        {
            string lateReason = "当前时段为深夜（本轮时间 " + state.Now.ToString("O") + "）；这本身不证明玩家醒着或打算睡觉。";
            var utterance = state.RecentEvents.LastOrDefault(e => e.Kind == SceneEventKind.UserInput
                && e.Actor.Equals("player", StringComparison.OrdinalIgnoreCase) && e.Details == state.LastUserText);
            if (utterance != null)
                lateReason += " 最近一条由玩家提交的原话（引语中的人物及意图未核实）："
                    + JsonSerializer.Serialize(new { at=utterance.Timestamp, submitted_by=utterance.Actor, text=utterance.Details }, DialogueMaterialEnvelope.DataJson)
                    + "；请按原话和语境理解，不将否定、转述或提问改写为玩家的早睡承诺。";
            candidates.Add(new InitiativeCandidate(
                "late_night",
                lateReason,
                0.45));
        }

        // Mid-session quiet-companionship opportunity: bridges dead silence after an active session
        // without nagging or mislabeling past topics as unfinished tasks.
        if (!suppressAmbientByFocus
            && state.HasPlayerContribution
            && secondsSinceLastInteraction >= 360.0)
        {
            candidates.Add(new InitiativeCandidate(
                "mid_session_linger",
                AmbushPrompt.BuildMidSessionLingerReason(secondsSinceLastInteraction),
                0.42));
        }

        if (candidates.Count == 0)
            return null;

        InitiativeCandidate? best = null;
        foreach (InitiativeCandidate candidate in candidates)
        {
            if (suppressedKinds != null && suppressedKinds.Contains(candidate.Kind))
                continue;
            if (best == null || candidate.Priority > best.Priority)
                best = candidate;
        }
        return best;
    }

    private static string AppCategoryName(string category)
    {
        return category switch
        {
            "coding" => "写代码/工作",
            "browser" => "浏览器",
            "video" => "看视频",
            "music" => "听音乐",
            "chat" => "聊天",
            "office" => "办公",
            "design" => "设计/画画",
            "game" => "玩游戏",
            "desktop" => "桌面",
            _ => "电脑"
        };
    }
}
