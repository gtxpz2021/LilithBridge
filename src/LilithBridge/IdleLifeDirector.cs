using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed record IdleImpulsePlan(
    string Act,
    string Query = "",
    string Why = "",
    string Path = "",
    string Idea = "");

internal sealed record PocketDiscovery(
    DateTimeOffset ForagedAtUtc,
    string Query,
    string Why,
    string ExcerptSummary,
    string ClippingPath);

internal sealed record IdleExecutionOutcome(
    bool Executed,
    string Act,
    string Status,
    PocketDiscovery? Discovery = null,
    string CraftTargetPath = "");

/// <summary>
/// Cost-disciplined, subjectivity-preserving idle life director:
/// - Channel 1 (0 extra polling requests): Piggybacks on ExperienceAnchored B1Reflection via
///   optional_idle_impulse (null 85%+ by default; Lilith decides herself).
/// - Channel 2 (AFK-zero quiet presence fallback): Only when a real human is confirmed active
///   at the desk within 600s, quiet coexistence >= 2700s, PocketDiscovery == null, and >= 6h
///   cooldown (max 1 standalone check per process session), sends ONE lightweight deepseek-flash
///   (thinking: disabled) check offering {none | forage | craft}.
/// Never rolls random dice for Lilith and never pollutes Profile or NaturalMemory.
/// </summary>
internal sealed class IdleLifeDirector
{
    public const double MaxHumanIdleSecondsForPresence = 600.0;   // 10 min AFK ceiling (AFK = 0 calls)
    public const double MinQuietCoexistenceSeconds = 2700.0;      // 45 min quiet coexistence without chat
    public const double PiggybackCooldownSeconds = 1800.0;        // 30 min floor between idle impulses
    public const double StandaloneCheckCooldownSeconds = 21600.0; // 6 hours between standalone checks
    public const int MaxStandaloneChecksPerSession = 1;

    private static readonly Regex UnsafeSlugPattern = new(@"[^a-zA-Z0-9\u4e00-\u9fff_-]+", RegexOptions.CultureInvariant);

    internal const string QuietPresenceSystemPrompt =
        "你是莉莉丝，此刻正安静陪着桌前的人各自忙着（已经好一会儿没说话了）。这不是要打扰他，也不是要你找活干。\n" +
        "绝大多数时候直接选 {\"act\":\"none\"} 继续安静待着就好。\n" +
        "只有当你自己真冒出一点小念头时，才可选另外两个出口：\n" +
        "- {\"act\":\"forage\",\"query\":\"具体想查的冷门词或问题\",\"why\":\"一句话好奇缘由\"}：自己去外网翻一眼真凭实据记进小剪报；\n" +
        "- {\"act\":\"craft\",\"path\":\"creations/xxx.html\",\"idea\":\"想在房间里鼓捣的小卡片或小机关构思\"}：顺手在后台做个小玩意。\n" +
        "仅输出单根 JSON 对象，不加解释文字。";

    private readonly object _lock = new();
    private DateTimeOffset _lastImpulseExecutedUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastCraftActivityUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastStandaloneCheckUtc = DateTimeOffset.MinValue;
    private int _standaloneChecksThisSession;
    private bool _inFlight;

    public bool IsInFlight { get { lock (_lock) return _inFlight; } }
    public int StandaloneChecksThisSession { get { lock (_lock) return _standaloneChecksThisSession; } }

    /// <summary>
    /// Records any explicit/manual craft activity so B1 piggyback does not immediately
    /// spawn a duplicate idle craft right after Lilith already crafted something.
    /// </summary>
    public void RecordExternalCraftActivity(DateTimeOffset nowUtc)
    {
        lock (_lock)
        {
            _lastCraftActivityUtc = nowUtc;
        }
    }

    public bool CanAcceptPiggybackImpulse(BridgeConfig config, PocketDiscovery? currentPocket, DateTimeOffset nowUtc)
        => CanAcceptPiggybackImpulse(config, currentPocket, nowUtc, act: null, craftBusy: false);

    public bool CanAcceptPiggybackImpulse(
        BridgeConfig config,
        PocketDiscovery? currentPocket,
        DateTimeOffset nowUtc,
        string? act,
        bool craftBusy)
    {
        if (config == null || !config.EmbodiedVerbsEnabled || !config.EmbodiedIdleLifeEnabled)
            return false;
        if (currentPocket != null)
            return false;
        bool isCraft = string.Equals(act, "craft", StringComparison.OrdinalIgnoreCase);
        if (isCraft && craftBusy)
            return false;
        lock (_lock)
        {
            if (_inFlight) return false;
            if (_lastImpulseExecutedUtc != DateTimeOffset.MinValue
                && (nowUtc - _lastImpulseExecutedUtc).TotalSeconds < PiggybackCooldownSeconds)
                return false;
            if (isCraft && _lastCraftActivityUtc != DateTimeOffset.MinValue
                && (nowUtc - _lastCraftActivityUtc).TotalSeconds < PiggybackCooldownSeconds)
                return false;
            return true;
        }
    }

    /// <summary>
    /// Channel 2 pure physical presence gate (zero random dice, zero AFK polling).
    /// Returns true ONLY when all 5 physical & cost conditions hold simultaneously.
    /// </summary>
    public bool ShouldOfferQuietPresenceOpportunity(
        BridgeConfig config,
        double secondsSinceHumanInput,
        double secondsSinceLastDialogue,
        bool isSleeping,
        bool isBusy,
        bool isNativeStory,
        PocketDiscovery? currentPocket,
        DateTimeOffset nowUtc)
    {
        if (config == null || !config.EmbodiedVerbsEnabled || !config.EmbodiedIdleLifeEnabled)
            return false;
        if (isSleeping || isBusy || isNativeStory)
            return false;
        // Condition 2: Human MUST be genuinely present at desk (AFK > 600s => 0 HTTP requests!).
        if (double.IsNaN(secondsSinceHumanInput) || secondsSinceHumanInput < 0 || secondsSinceHumanInput > MaxHumanIdleSecondsForPresence)
            return false;
        // Condition 3: Quiet coexistence >= 45 minutes without dialogue.
        if (double.IsNaN(secondsSinceLastDialogue) || secondsSinceLastDialogue < MinQuietCoexistenceSeconds)
            return false;
        // Condition 4: Never stack discoveries when pocket already holds an unshared one.
        if (currentPocket != null)
            return false;

        lock (_lock)
        {
            if (_inFlight)
                return false;
            // Condition 5: Strict session + 6-hour quota.
            if (_standaloneChecksThisSession >= MaxStandaloneChecksPerSession)
                return false;
            if (_lastStandaloneCheckUtc != DateTimeOffset.MinValue
                && (nowUtc - _lastStandaloneCheckUtc).TotalSeconds < StandaloneCheckCooldownSeconds)
                return false;
            if (_lastImpulseExecutedUtc != DateTimeOffset.MinValue
                && (nowUtc - _lastImpulseExecutedUtc).TotalSeconds < PiggybackCooldownSeconds)
                return false;
            return true;
        }
    }

    public static bool TryParseImpulseJson(string? rawJson, out IdleImpulsePlan? plan)
    {
        plan = null;
        if (string.IsNullOrWhiteSpace(rawJson))
            return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(DeepSeekClient.StripJsonFencesPublic(rawJson).Trim());
            return TryParseImpulseElement(doc.RootElement, out plan);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryParseImpulseElement(JsonElement el, out IdleImpulsePlan? plan)
    {
        plan = null;
        if (el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.Object)
            return false;

        if (!el.TryGetProperty("act", out JsonElement actEl) || actEl.ValueKind != JsonValueKind.String)
            return false;

        string act = (actEl.GetString() ?? "").Trim().ToLowerInvariant();
        if (act is "" or "none")
        {
            plan = null;
            return true;
        }

        if (act == "forage")
        {
            string query = el.TryGetProperty("query", out JsonElement qEl) && qEl.ValueKind == JsonValueKind.String
                ? MemoryStore.Clean(qEl.GetString() ?? "").Trim() : "";
            string why = el.TryGetProperty("why", out JsonElement wEl) && wEl.ValueKind == JsonValueKind.String
                ? MemoryStore.Clean(wEl.GetString() ?? "").Trim() : "";
            if (query.Length == 0)
                return false;
            if (query.Length > DeepSeekWebForage.MaxQueryChars)
                query = query[..DeepSeekWebForage.MaxQueryChars].TrimEnd();
            if (why.Length > DeepSeekWebForage.MaxPurposeChars)
                why = why[..DeepSeekWebForage.MaxPurposeChars].TrimEnd();
            plan = new IdleImpulsePlan("forage", Query: query, Why: why);
            return true;
        }

        if (act == "craft")
        {
            string idea = el.TryGetProperty("idea", out JsonElement iEl) && iEl.ValueKind == JsonValueKind.String
                ? MemoryStore.Clean(iEl.GetString() ?? "").Trim() : "";
            string rawPath = el.TryGetProperty("path", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String
                ? (pEl.GetString() ?? "").Trim() : "";
            if (idea.Length == 0)
                return false;
            if (idea.Length > LilithRoomTool.MaxIdeaChars)
                idea = idea[..LilithRoomTool.MaxIdeaChars].TrimEnd();
            string normPath = LilithRoomTool.NormalizeCraftTargetPath(rawPath, DateTimeOffset.UtcNow, out string pathErr);
            if (pathErr.Length > 0)
                normPath = LilithRoomTool.NormalizeCraftTargetPath("", DateTimeOffset.UtcNow, out _);
            plan = new IdleImpulsePlan("craft", Path: normPath, Idea: idea);
            return true;
        }

        return false;
    }

    public static string BuildQuietPresenceMaterial(IReadOnlyList<string> recentTopicSnippets, IReadOnlyList<string> roomFilePaths, DateTimeOffset nowLocal)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"当前时间：{nowLocal:yyyy-MM-dd HH:mm}");
        if (recentTopicSnippets.Count > 0)
        {
            sb.AppendLine("近期聊过的零碎话头：");
            foreach (string s in recentTopicSnippets.Take(5))
                sb.AppendLine("- " + (s.Length > 100 ? s[..100] + "…" : s));
        }
        if (roomFilePaths.Count > 0)
        {
            sb.AppendLine("LilithRoom/ 里已有的文件：" + string.Join(", ", roomFilePaths.Take(12)));
        }
        sb.Append("如果你现在只想继续安静待着，直接返回 {\"act\":\"none\"}。");
        return sb.ToString();
    }

    /// <summary>
    /// Runs Channel 2 standalone quiet-presence decision (1 lightweight deepseek-flash call)
    /// and executes the chosen impulse if Lilith picks forage or craft.
    /// </summary>
    public async Task<IdleExecutionOutcome> RunQuietPresenceCheckAsync(
        Func<string, string, CancellationToken, Task<string?>> askFlashJsonAsync,
        IReadOnlyList<string> recentTopicSnippets,
        LilithRoomSandbox room,
        Func<WebForageArgs, CancellationToken, Task<string>> forageAsync,
        ILilithCraftQueue? craftQueue,
        DateTimeOffset nowUtc,
        CancellationToken token)
    {
        lock (_lock)
        {
            if (_inFlight)
                return new IdleExecutionOutcome(false, "none", "busy");
            _inFlight = true;
            _lastStandaloneCheckUtc = nowUtc;
            _standaloneChecksThisSession++;
        }

        try
        {
            var files = room.ListFiles()
                .Select(o => o.GetType().GetProperty("path")?.GetValue(o)?.ToString() ?? "")
                .Where(s => s.Length > 0)
                .ToList();
            string material = BuildQuietPresenceMaterial(recentTopicSnippets, files, nowUtc.ToLocalTime());
            string? raw = await askFlashJsonAsync(QuietPresenceSystemPrompt, material, token).ConfigureAwait(false);
            if (!TryParseImpulseJson(raw, out IdleImpulsePlan? plan) || plan == null)
            {
                NativeEventLog.Trace("idle_life.quiet_none", "mod", "lilith", "quiet presence check settled with act=none");
                return new IdleExecutionOutcome(false, "none", "none");
            }
            return await ExecuteImpulseCoreAsync(plan, room, forageAsync, craftQueue, nowUtc, token).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) _inFlight = false;
        }
    }

    /// <summary>
    /// Executes an already chosen impulse (e.g. from Channel 1 B1Reflection piggyback).
    /// </summary>
    public async Task<IdleExecutionOutcome> ExecuteImpulseAsync(
        IdleImpulsePlan? plan,
        LilithRoomSandbox room,
        Func<WebForageArgs, CancellationToken, Task<string>> forageAsync,
        ILilithCraftQueue? craftQueue,
        DateTimeOffset nowUtc,
        CancellationToken token)
    {
        if (plan == null || string.Equals(plan.Act, "none", StringComparison.OrdinalIgnoreCase))
            return new IdleExecutionOutcome(false, "none", "none");

        lock (_lock)
        {
            if (_inFlight)
                return new IdleExecutionOutcome(false, plan.Act, "busy");
            _inFlight = true;
        }

        try
        {
            return await ExecuteImpulseCoreAsync(plan, room, forageAsync, craftQueue, nowUtc, token).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) _inFlight = false;
        }
    }

    private async Task<IdleExecutionOutcome> ExecuteImpulseCoreAsync(
        IdleImpulsePlan plan,
        LilithRoomSandbox room,
        Func<WebForageArgs, CancellationToken, Task<string>> forageAsync,
        ILilithCraftQueue? craftQueue,
        DateTimeOffset nowUtc,
        CancellationToken token)
    {
        if (string.Equals(plan.Act, "forage", StringComparison.OrdinalIgnoreCase))
        {
            var args = new WebForageArgs(plan.Query, "", plan.Why);
            string envelopeJson = await forageAsync(args, token).ConfigureAwait(false);
            if (!TryExtractOkForageExcerpt(envelopeJson, out string excerpt))
            {
                NativeEventLog.Trace("idle_life.forage_unavailable", "mod", "system", plan.Query);
                return new IdleExecutionOutcome(false, "forage", "unavailable");
            }

            string clippingPath = BuildClippingPath(plan.Query, nowUtc.ToLocalTime());
            string clippingMd = BuildClippingMarkdown(plan, excerpt, nowUtc.ToLocalTime());
            // Write with author="lilith" so PeekPlayerChanges NEVER false-alarms this clipping as a player edit!
            RoomWriteResult wr = room.WriteText(clippingPath, clippingMd, author: "lilith");
            string savedPath = wr.Ok ? wr.RelativePath : "";

            string summary = excerpt.Length > 220 ? excerpt[..220].TrimEnd() + "…" : excerpt;
            var discovery = new PocketDiscovery(nowUtc, plan.Query, plan.Why, summary, savedPath);
            lock (_lock) _lastImpulseExecutedUtc = nowUtc;

            NativeEventLog.Trace("idle_life.forage_saved", "mod", "lilith",
                plan.Query, $"clipping={savedPath};chars={excerpt.Length}");
            return new IdleExecutionOutcome(true, "forage", "ok", Discovery: discovery);
        }

        if (string.Equals(plan.Act, "craft", StringComparison.OrdinalIgnoreCase))
        {
            if (craftQueue == null)
                return new IdleExecutionOutcome(false, "craft", "craft_queue_unavailable");

            string targetPath = LilithRoomTool.NormalizeCraftTargetPath(plan.Path, nowUtc, out string normErr);
            if (normErr.Length > 0)
                targetPath = LilithRoomTool.NormalizeCraftTargetPath("", nowUtc, out _);

            var job = new LilithCraftJobRequest(targetPath, plan.Idea, "空闲自己起意的小手作", IsAutonomousIdle: true);
            LilithCraftEnqueueResult enq = craftQueue.Enqueue(job);
            if (enq.Accepted)
                lock (_lock) _lastImpulseExecutedUtc = nowUtc;

            NativeEventLog.Trace("idle_life.craft_enqueued", "mod", "lilith", targetPath, $"status={enq.Status}");
            return new IdleExecutionOutcome(enq.Accepted, "craft", enq.Status, CraftTargetPath: targetPath);
        }

        return new IdleExecutionOutcome(false, "none", "none");
    }

    private static bool TryExtractOkForageExcerpt(string? envelopeJson, out string excerpt)
    {
        excerpt = "";
        if (string.IsNullOrWhiteSpace(envelopeJson))
            return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(envelopeJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            string status = root.TryGetProperty("status", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String
                ? (stEl.GetString() ?? "") : "";
            if (!string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!root.TryGetProperty("excerpt", out JsonElement exEl) || exEl.ValueKind != JsonValueKind.String)
                return false;
            excerpt = DeepSeekWebForage.SanitizeExcerpt(exEl.GetString());
            return excerpt.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    internal static string BuildClippingPath(string query, DateTimeOffset nowLocal)
    {
        string raw = UnsafeSlugPattern.Replace(query ?? "", "-").Trim('-');
        if (raw.Length > 24) raw = raw[..24].Trim('-');
        if (raw.Length == 0) raw = $"note-{nowLocal:HHmmss}";
        return $"clippings/{nowLocal:yyyyMMdd}-{raw}.md";
    }

    private static string BuildClippingMarkdown(IdleImpulsePlan plan, string excerpt, DateTimeOffset nowLocal)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {plan.Query}");
        sb.AppendLine();
        sb.AppendLine($"- 检索时间：{nowLocal:yyyy-MM-dd HH:mm}");
        if (!string.IsNullOrWhiteSpace(plan.Why))
            sb.AppendLine($"- 起意缘由：{plan.Why}");
        sb.AppendLine("- 来源性质：外部网页只读摘录（非共同经历记忆）");
        sb.AppendLine();
        sb.AppendLine(excerpt);
        return sb.ToString();
    }

    public static string FormatPocketDiscoveryDynamicHint(PocketDiscovery pocket)
    {
        string hhmm = pocket.ForagedAtUtc.ToLocalTime().ToString("HH:mm");
        string clip = pocket.ClippingPath.Length > 0 ? $"；顺手记在了 {pocket.ClippingPath}" : "";
        return $"[兜里刚翻到的小事（{hhmm} 自己顺手查的{clip}，未提起过，可随口聊也可不提；聊起时直接说新鲜事本身，不念路径或工具词）] {pocket.ExcerptSummary}";
    }

    /// <summary>
    /// Reads genuine Windows system-wide human keyboard/mouse idle seconds via GetLastInputInfo.
    /// Returns double.PositiveInfinity on failure (fail-closed => treats as AFK => 0 requests).
    /// </summary>
    public static double GetSystemIdleSeconds()
    {
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info))
                return double.PositiveInfinity;
            uint nowTicks = unchecked((uint)Environment.TickCount);
            uint elapsedMs = unchecked(nowTicks - info.dwTime);
            return elapsedMs / 1000.0;
        }
        catch
        {
            return double.PositiveInfinity;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
}
