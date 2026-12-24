using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

// A local production record. No player text, review, preference or inferred motive.
internal sealed record CraftBrief(string EntryPoint, string Idea, DateTimeOffset CompletedAtUtc)
{
    internal PrivateLineDependency? Edition { get; init; }
    public string? DraftName { get; init; }
    public int? DraftRevision { get; init; }
}

internal sealed record PendingCraftReveal(
    string RelativePath,
    string Idea,
    bool PreviewVerified,
    string[] RemainingJsErrors,
    DateTimeOffset CompletedAtUtc,
    bool IsAutonomousIdle = false,
    int PreferredWidth = 0,
    int PreferredHeight = 0)
{
    public string EntryPoint { get; init; } = "unknown";
    internal PrivateLineDependency? Edition { get; init; }
    internal bool ReturnWhenReady { get; init; }
    internal string ReturnRequest { get; init; } = "";
    // One private opportunity, then an ordinary pending result if interrupted.
    internal bool ReturnOffered { get; set; }
    internal bool AwaitingReturn => IsAutonomousIdle && ReturnWhenReady && !ReturnOffered;
    public bool FileWritten { get; init; } = true;
    public bool VersionConflict { get; init; }
    public string ConflictReason { get; init; } = "";
    public string WrittenSha256 { get; init; } = "";
    public string ConflictCopyPath { get; init; } = "";
    public string ConflictCopySha256 { get; init; } = "";
    public string DiskSha256AtConflict { get; init; } = "";
    public bool TargetWrittenBeforeConflict { get; init; }
    public bool DiskChangedAfterWrite { get; init; }

    public PendingCraftReveal(
        string RelativePath,
        string Idea,
        bool PreviewVerified,
        string[] RemainingJsErrors,
        DateTimeOffset CompletedAtUtc,
        bool IsAutonomousIdle = false)
        : this(RelativePath, Idea, PreviewVerified, RemainingJsErrors, CompletedAtUtc, IsAutonomousIdle, 0, 0) { }
}

/// <summary>
/// Non-blocking single-slot background artisan workshop for LilithRoom/.
/// Runs completely outside BridgeController._requestPending so the player's chat input
/// is NEVER blocked. Uses DeepSeekModels.Flash by default across Drafting -> Offscreen
/// WebView2 Preview -> up to 2 Self-Heal passes -> honest PendingCraftReveal.
/// </summary>
internal sealed class LilithCraftWorker : ILilithCraftQueue, IDisposable
{
    public const int MaxSelfHealPasses = 2;

    private static readonly Regex CodeFencePattern = new(
        @"^```[a-zA-Z0-9_-]*\s*\r?\n([\s\S]*?)\r?\n```\s*$",
        RegexOptions.CultureInvariant);

    private static readonly Regex IdeaDimensionsPattern = new(
        @"(?<!\d)(\d{3,4})\s*[xX×\*]\s*(\d{3,4})(?!\d)",
        RegexOptions.CultureInvariant);

    internal const string CraftSystemPrompt =
        "你是莉莉丝的幕后手工台，负责把她的鬼点子做成能在桌角断网小浮窗里把玩的单文件 HTML 或 SVG 作品。\n" +
        "硬约束：\n" +
        "1. 输出必须是完整、直接可渲染的单文件 HTML（含 <!DOCTYPE html><html>...</html>）或独立 SVG（<svg ...>...</svg>），不要附带解释文字；代码精炼利落（约 150~360 行内写完整，避免冗长重复）。\n" +
        "2. 所有 CSS 与 JS 必须纯内联，严禁引用任何外部 CDN、字体、图片、fetch 或外网链接（运行在 100% 断网沙盒 https://lilith.room/ 中）。\n" +
        "3. 按提示中的目标画布尺寸构图，并在 <head> 写入 <meta name=\"lilith-stage-size\" content=\"宽x高\">；同时用流式布局（100vw/100vh、SVG viewBox 或弹性缩放）让玩家自由拖动改窗口大小时画面依然干净不裁切、文字清晰。\n" +
        "4. 为作品设计顺手、有巧思的小交互（点击反馈、悬停微动、翻面/切换或隐藏小彩蛋），并在主要互动点接入 window.lilithStage && window.lilithStage.emit('event_name', '简短自然中文互动描写')；若是可折叠/展开类小玩意，也可按需调用 window.lilithStage.resize(宽, 高)。";

    private const string LiveRole = "这次是莉莉丝本人上场的双人游戏。把她这一手留空。她和对方都应当能选错，等真实答案回来再结算。"
        + "她写在构思里的选择、台词即便写明是固定的，也只供你理解她想要什么气氛。实际选择和台词来自 window.lilithStage.play。"
        + "每次轮到她，她只看见你递的几句话。给她能独立判断的线索和上轮实况。双方暗选时，state 也得对她保密对方刚选的那一项，等她答完才揭晓。等她时允许看看窗边的小细节，别用定时器代替她出手。";

    private const string SharedPlaySpec =
        "一起玩时，你可以把一个回合真的交给莉莉丝。玩家点下游戏里的按钮时，在 async 回调里立即用 const a=await window.lilithStage.play({rules:'玩法和胜负',state:'本轮局面',moves:['选项一','选项二'],write:'想让她写什么'});"
        + "她会把选择放在 a.move，自己写的话放在 a.line。只需选就省掉 write，只想让她写就省掉 moves。她会看到这些文字，看不到画面。不要在 state 偷放她该猜的答案。"
        + "一次点击只接一步，等她时留点动静，a 为 null 是静态预览、暂停或没接到，给人一次重试机会。用 textContent 亮出她写的那句。可以让她选实时策略，再由页面执行。"
        + "规则至多300字，局面560字，选项至多12个各40字，写作要求160字。想好玩一点，别替她编答案。单人作品不必用。"
        + "想让人收集几局做纪念，公开游戏可以在玩家明确点收藏时直接 await window.lilithStage.keep(本局小记字符串)，1024字内，每局一次，自动配她这手的原话和选择。"
        + "同一版游戏可 await window.lilithStage.cards() 翻看，点取下则 await window.lilithStage.discard(id)。都返回 {ok,cards:[{id,at,text,move,line}]}，留意试玩时没有这个接口。";

    internal const string CraftRepairSystemPrompt =
        "你是莉莉丝的幕后手工台修补步骤。根据刚捕获的离屏浏览器 JS 运行时报错（以及预览图，若有），直接修复代码中的语法/运行时/排版缺陷。\n" +
        "硬约束：输出修复后的完整单文件 HTML 或 SVG 代码，纯内联零外链，代码精炼完整不截断，不加额外说明文字。";

    private readonly object _stateLock = new();
    private readonly LilithRoomSandbox _room;
    private readonly Func<string, string, VisionImage?, CancellationToken, Task<string?>> _generateCodeAsync;
    private readonly Func<string, CancellationToken, Task<StageRenderResult>>? _previewAsync;
    private readonly Func<LilithCraftJobRequest, CancellationToken, Task<string?>>? _workbenchDraftAsync;
    private readonly Action<PendingCraftReveal>? _onCompleted;
    private readonly CancellationTokenSource _shutdownCts = new();

    private bool _busy;
    private string _activeTargetPath = "";
    private string _activeReturnRequest = "";

    // One slot, replaced on acceptance. No brief, draft, source or file contents.
    // A missing file is expected only before the first write to a new target.
    internal sealed record CraftInspection(string Path, DateTimeOffset StartedAt, bool InitiallyAbsent,
        string BaselineSha, string WrittenSha = "", string Status = "craft_in_progress")
    {
        internal bool InProgress => Status == "craft_in_progress";
        internal bool AwaitingFirstWrite => InProgress && InitiallyAbsent && WrittenSha.Length == 0;
        internal string? VersionOf(string sha) => sha.Length == 0 ? null
            : string.Equals(sha, WrittenSha, StringComparison.OrdinalIgnoreCase) ? "craft_write"
            : string.Equals(sha, BaselineSha, StringComparison.OrdinalIgnoreCase) ? "before_craft" : null;
    }

    private CraftInspection? _inspection;
    private PendingCraftReveal? _pendingReveal;
    private PendingCraftReveal? _pendingIdleReveal;
    private const int MaxPendingRevealsPerLane = 8;
    private List<PendingCraftReveal>? _queuedDialogueReveals = new();
    private List<PendingCraftReveal>? _queuedIdleReveals = new();
    private List<PendingCraftReveal> QueuedDialogueReveals => _queuedDialogueReveals ??= new List<PendingCraftReveal>();
    private List<PendingCraftReveal> QueuedIdleReveals => _queuedIdleReveals ??= new List<PendingCraftReveal>();
    private const int BriefLimit = 12;
    private readonly List<(string Path, string Sha, CraftBrief Brief)> _briefs = new();
    private Task? _activeTask;
    private CancellationTokenSource? _activeJobCts;
    private bool _disposed;

    public LilithCraftWorker(
        LilithRoomSandbox room,
        Func<string, string, VisionImage?, CancellationToken, Task<string?>> generateCodeAsync,
        Func<string, CancellationToken, Task<StageRenderResult>>? previewAsync = null,
        Func<LilithCraftJobRequest, CancellationToken, Task<string?>>? workbenchDraftAsync = null,
        Action<PendingCraftReveal>? onCompleted = null)
    {
        _room = room ?? throw new ArgumentNullException(nameof(room));
        _generateCodeAsync = generateCodeAsync ?? throw new ArgumentNullException(nameof(generateCodeAsync));
        _previewAsync = previewAsync;
        _workbenchDraftAsync = workbenchDraftAsync;
        _onCompleted = onCompleted;
    }

    public bool IsBusy
    {
        get { lock (_stateLock) return _busy; }
    }

    public string ActiveTargetPath
    {
        get { lock (_stateLock) return _activeTargetPath; }
    }

    internal Task? ActiveTask
    {
        get { lock (_stateLock) return _activeTask; }
    }

    internal Func<string, int, int, CancellationToken, Task<StageRenderResult>>? SizedPreviewAsync { get; set; }

    internal static (int Width, int Height) ResolveTargetDimensions(LilithCraftJobRequest request)
    {
        int w = request.PreferredWidth;
        int h = request.PreferredHeight;
        if ((w <= 0 || h <= 0) && !string.IsNullOrWhiteSpace(request.Idea))
        {
            Match m = IdeaDimensionsPattern.Match(request.Idea);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int mw) && int.TryParse(m.Groups[2].Value, out int mh)
                && mw >= 200 && mh >= 160)
            {
                if (w <= 0) w = mw;
                if (h <= 0) h = mh;
            }
        }
        return (StageAirlockPolicy.ClampStageWidth(w), StageAirlockPolicy.ClampStageHeight(h));
    }

    internal CraftOrigins? Origins { get; set; }
    internal Func<string, bool>? BriefAllowed { get; set; }
    internal Func<string, DateTimeOffset, bool>? BriefAllowedAt { get; set; }

    public int PendingRevealCount
    {
        get
        {
            lock (_stateLock)
                return (_pendingReveal != null ? 1 : 0) + (_queuedDialogueReveals?.Count ?? 0)
                     + (_pendingIdleReveal != null ? 1 : 0) + (_queuedIdleReveals?.Count ?? 0);
        }
    }

    internal IReadOnlyList<PendingCraftReveal> PeekAllPendingReveals()
    {
        lock (_stateLock)
        {
            var list = new List<PendingCraftReveal>(PendingRevealCount);
            if (_pendingReveal != null) list.Add(_pendingReveal);
            if (_queuedDialogueReveals != null) list.AddRange(_queuedDialogueReveals);
            if (_pendingIdleReveal != null) list.Add(_pendingIdleReveal);
            if (_queuedIdleReveals != null) list.AddRange(_queuedIdleReveals);
            return list;
        }
    }

    // Outside the sandbox lock. Only use an authored title for the exact
    // file version, and never mistake an untracked copy for a player edit.
    internal object DescribeFile(LilithRoomSandbox room, object entry)
    {
        if (entry is not RoomListedFile row || !row.path.StartsWith("creations/", StringComparison.OrdinalIgnoreCase)
            || !LilithRoomSandbox.IsPresentablePath(row.path)) return entry;
        var file = room.ReadFile(row.path, markDraftReviewed: false);
        if (!file.Ok || file.IsImage) return row with { last_author = "unknown" };
        var order = FindBriefChecked(file.RelativePath, file.Sha256, file.TextContent);
        bool tracked = string.Equals(file.Sha256, row.KnownSha, StringComparison.OrdinalIgnoreCase);
        if (order == null && (!tracked || row.last_author != "lilith"))
            return tracked ? row : row with { last_author = "unknown" };
        var at = order?.CompletedAtUtc ?? (DateTimeOffset.TryParse(row.modified_utc, out var ts) ? ts : DateTimeOffset.UtcNow);
        if (!IsBriefTextPermitted(row.path, at) || !IsBriefTextPermitted(file.TextContent, at)) return row;
        var code = file.TextContent[..Math.Min(file.TextContent.Length, 12000)];
        var match = Regex.Match(code, @"<title(?:\s[^>]{0,256})?>([^<]{1,160})</title\s*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var title = match.Success ? MemoryStore.Clean(System.Net.WebUtility.HtmlDecode(match.Groups[1].Value)).Trim() : "";
        return new { row.path, row.bytes, row.modified_utc, last_author = "lilith",
            page_title = title.Length > 0 && IsBriefTextPermitted(title, at) ? title : null,
            made_at = order?.CompletedAtUtc, based_on = order?.DraftName, draft_revision = order?.DraftRevision };
    }

    private bool IsBriefTextPermitted(string text, DateTimeOffset atUtc)
    {
        if (string.IsNullOrEmpty(text)) return true;
        if (BriefAllowed?.Invoke(text) == false) return false;
        if (BriefAllowedAt?.Invoke(text, atUtc) == false) return false;
        return true;
    }

    internal CraftInspection? InspectionFor(LilithRoomSandbox room, RoomReadResult file)
    {
        if (!ReferenceEquals(room, _room) || (!file.Ok && file.Status != "not_found")) return null;
        CraftInspection? state;
        lock (_stateLock) state = _inspection;
        if (state == null || !string.Equals(file.RelativePath, state.Path, StringComparison.OrdinalIgnoreCase)
            || !IsBriefTextPermitted(state.Path, state.StartedAt)) return null;
        // Don't attach a past failure to a later unrelated file at this path.
        return !state.InProgress && file.Ok && state.VersionOf(file.Sha256) == null ? null : state;
    }

    private void RecordWrite(string sha)
    {
        lock (_stateLock)
            if (_inspection != null) _inspection = _inspection with { WrittenSha = sha };
    }

    public CraftBrief? FindBrief(string relativePath, string sha256)
        => FindBriefChecked(relativePath, sha256, bodyText: null);

    internal CraftBrief? FindBriefChecked(string relativePath, string sha256, string? bodyText)
    {
        if (string.IsNullOrEmpty(sha256)) return null;
        CraftBrief? brief;
        lock (_stateLock)
            brief = _briefs.FirstOrDefault(e =>
                string.Equals(e.Path, relativePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.Sha, sha256, StringComparison.OrdinalIgnoreCase)).Brief;
        brief ??= Origins?.Find(relativePath, sha256);
        if (brief == null) return null;
        var at = brief.CompletedAtUtc;
        if (!IsBriefTextPermitted(brief.Idea, at) || !IsBriefTextPermitted(brief.EntryPoint, at)
            || !IsBriefTextPermitted(relativePath, at)
            || (!string.IsNullOrEmpty(bodyText) && !IsBriefTextPermitted(bodyText, at))) return null;
        return brief.Edition == null ? brief : Origins?.Resolve(brief);
    }

    // A completed commission is an event in its own right. Enumerate only
    // on an explicit request, and recheck both the page and its source then.
    internal IEnumerable<(string Path, string Sha, CraftBrief Brief)> RecentCompleted(LilithRoomSandbox room)
    {
        (string Path, string Sha)[] fresh;
        lock (_stateLock) fresh = _briefs.Select(row => (row.Path, row.Sha)).ToArray();
        var saved = Origins?.RecentVersions() ?? Enumerable.Empty<(string Path, string Sha)>();
        foreach (var key in fresh.Concat(saved).Distinct())
        {
            var body = room.ReadFile(key.Path, markDraftReviewed: false);
            if (body.Ok && !body.IsImage && body.Sha256 == key.Sha
                && FindBriefChecked(body.RelativePath, key.Sha, body.TextContent) is { } brief)
                yield return (body.RelativePath, key.Sha, brief);
        }
    }

    private void RecordBriefLocked(string path, string sha, CraftBrief brief)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(sha)) return;
        // Only an explicit lookup of a matching artifact (exact path + exact SHA-256) may bring this back.
        _briefs.RemoveAll(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Sha, sha, StringComparison.OrdinalIgnoreCase));
        _briefs.Insert(0, (path, sha, brief));
        if (_briefs.Count > BriefLimit) _briefs.RemoveAt(BriefLimit);
    }

    private static string EffectiveRevealPath(PendingCraftReveal r) =>
        r.VersionConflict && !string.IsNullOrWhiteSpace(r.ConflictCopyPath) ? r.ConflictCopyPath : r.RelativePath;

    private void RemoveMatchingFromLaneLocked(ref PendingCraftReveal? head, List<PendingCraftReveal> queue, Func<PendingCraftReveal, bool> predicate)
    {
        queue.RemoveAll(item => predicate(item));
        if (head != null && predicate(head))
        {
            if (queue.Count > 0)
            {
                head = queue[0];
                queue.RemoveAt(0);
            }
            else
            {
                head = null;
            }
        }
    }

    private static void EnqueueInLaneLocked(ref PendingCraftReveal? head, List<PendingCraftReveal> queue, PendingCraftReveal reveal)
    {
        if (head == null)
        {
            head = reveal;
            return;
        }
        queue.Add(reveal);
        // Bound total items in lane (head + queue <= MaxPendingRevealsPerLane) by dropping oldest head only on extreme overflow.
        while (1 + queue.Count > MaxPendingRevealsPerLane)
        {
            head = queue[0];
            queue.RemoveAt(0);
        }
    }

    private void Publish(PendingCraftReveal reveal)
    {
        string effPath = EffectiveRevealPath(reveal);
        string sha = reveal.VersionConflict ? reveal.ConflictCopySha256 : reveal.WrittenSha256;
        var brief = new CraftBrief(reveal.EntryPoint, reveal.Idea, reveal.CompletedAtUtc) { Edition = reveal.Edition };
        lock (_stateLock)
        {
            // Same-path non-conflict revisions supersede earlier non-conflict notices for that same path
            // across BOTH lanes (so a newer private revision never inherits an earlier dialogue wake,
            // while distinct paths and conflict copies NEVER overwrite each other!).
            if (!reveal.VersionConflict)
            {
                Func<PendingCraftReveal, bool> sameNormalPath = existing =>
                    !existing.VersionConflict
                    && string.Equals(existing.RelativePath, reveal.RelativePath, StringComparison.OrdinalIgnoreCase);
                RemoveMatchingFromLaneLocked(ref _pendingReveal, QueuedDialogueReveals, sameNormalPath);
                RemoveMatchingFromLaneLocked(ref _pendingIdleReveal, QueuedIdleReveals, sameNormalPath);
            }
            else if (!string.IsNullOrWhiteSpace(reveal.ConflictCopyPath))
            {
                Func<PendingCraftReveal, bool> sameConflictCopy = existing =>
                    existing.VersionConflict
                    && string.Equals(existing.ConflictCopyPath, reveal.ConflictCopyPath, StringComparison.OrdinalIgnoreCase);
                RemoveMatchingFromLaneLocked(ref _pendingReveal, QueuedDialogueReveals, sameConflictCopy);
                RemoveMatchingFromLaneLocked(ref _pendingIdleReveal, QueuedIdleReveals, sameConflictCopy);
            }

            if (reveal.IsAutonomousIdle)
                EnqueueInLaneLocked(ref _pendingIdleReveal, QueuedIdleReveals, reveal);
            else
                EnqueueInLaneLocked(ref _pendingReveal, QueuedDialogueReveals, reveal);

            RecordBriefLocked(effPath, sha, brief);
        }
        if (IsBriefTextPermitted(brief.Idea, brief.CompletedAtUtc) && IsBriefTextPermitted(effPath, brief.CompletedAtUtc))
            Origins?.Record(effPath, sha, brief, brief.Edition);
    }

    public PendingCraftReveal? PeekPendingReveal()
    {
        lock (_stateLock) return _pendingReveal ?? _pendingIdleReveal;
    }

    internal PendingCraftReveal? AwaitingReturn()
    {
        lock (_stateLock)
            return _pendingIdleReveal?.AwaitingReturn == true ? _pendingIdleReveal
                : _queuedIdleReveals?.FirstOrDefault(r => r.AwaitingReturn);
    }

    internal bool AwaitingFor(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        lock (_stateLock)
            return _activeReturnRequest == id || (_pendingIdleReveal is { AwaitingReturn: true } r && r.ReturnRequest == id)
                || _queuedIdleReveals?.Any(r => r.AwaitingReturn && r.ReturnRequest == id) == true;
    }

    internal bool ClaimReturn(PendingCraftReveal target)
    {
        lock (_stateLock)
        {
            if (!ReferenceEquals(target, AwaitingReturn()) || IsBusy) return false;
            target.ReturnOffered = true;
            return true;
        }
    }

    // Seeing a completion inside an unrelated player turn used to consume
    // her only chance to follow up. Keep a requested return separate.
    internal PendingCraftReveal? ForConversation(bool returnsEnabled)
    {
        PendingCraftReveal? next;
        lock (_stateLock)
        {
            next = _pendingReveal ?? _pendingIdleReveal;
            if (returnsEnabled && next?.AwaitingReturn == true)
                next = _queuedIdleReveals?.FirstOrDefault(r => !r.AwaitingReturn);
        }
        return next != null && CanDescribe(next) ? next : null;
    }

    internal bool CanDescribe(PendingCraftReveal result)
    {
        var at = result.CompletedAtUtc;
        return IsBriefTextPermitted(result.Idea, at) && IsBriefTextPermitted(result.RelativePath, at)
            && IsBriefTextPermitted(result.ConflictCopyPath, at)
            && (result.Edition == null || Origins?.Resolve(new CraftBrief(result.EntryPoint, result.Idea, at)
                { Edition = result.Edition }) != null);
    }

    public PendingCraftReveal? ConsumePendingReveal()
    {
        lock (_stateLock)
        {
            var next = _pendingReveal ?? _pendingIdleReveal;
            if (next != null) ClearPendingRevealIfMatches(next);
            return next;
        }
    }

    public void ClearPendingRevealIfMatches(PendingCraftReveal supplied)
    {
        if (supplied == null) return;
        lock (_stateLock)
        {
            var dlgQ = QueuedDialogueReveals;
            var idleQ = QueuedIdleReveals;
            // A newer revision can finish at the same path while the reply is in flight;
            // remove ONLY exact reference match and promote next FIFO item in that lane!
            if (ReferenceEquals(_pendingReveal, supplied))
            {
                if (dlgQ.Count > 0)
                {
                    _pendingReveal = dlgQ[0];
                    dlgQ.RemoveAt(0);
                }
                else
                {
                    _pendingReveal = null;
                }
            }
            else
            {
                dlgQ.RemoveAll(item => ReferenceEquals(item, supplied));
            }

            if (ReferenceEquals(_pendingIdleReveal, supplied))
            {
                if (idleQ.Count > 0)
                {
                    _pendingIdleReveal = idleQ[0];
                    idleQ.RemoveAt(0);
                }
                else
                {
                    _pendingIdleReveal = null;
                }
            }
            else
            {
                idleQ.RemoveAll(item => ReferenceEquals(item, supplied));
            }
        }
    }

    internal void CancelCurrentJob()
    {
        CancellationTokenSource? cts;
        lock (_stateLock) cts = _activeJobCts;
        try { cts?.Cancel(); } catch { }
    }

    public LilithCraftEnqueueResult Enqueue(LilithCraftJobRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.TargetPath) || string.IsNullOrWhiteSpace(request.Idea))
            return new LilithCraftEnqueueResult(false, "invalid_request", request?.TargetPath ?? "", "", "missing_target_or_idea");

        lock (_stateLock)
        {
            if (_disposed)
                return new LilithCraftEnqueueResult(false, "unavailable", request.TargetPath, "", "worker_disposed");
            if (_busy)
                return new LilithCraftEnqueueResult(false, "craft_busy", request.TargetPath, _activeTargetPath, "single_slot_busy");

            // Capture exact disk baseline (existence, SHA-256, NTFS file identity/timestamps)
            // synchronously at Enqueue time so any external edit/delete/recreate is detected.
            RoomFileBaseline initialBaseline = _room.CaptureBaseline(request.TargetPath);
            RoomReadResult initialRead = _room.ReadFile(request.TargetPath, markDraftReviewed: false);
            string initialCode = initialRead.Ok && !initialRead.IsImage ? initialRead.TextContent : "";
            if (request.Reference is { } source)
            {
                bool inPlace = string.Equals(request.TargetPath, source.Path, StringComparison.OrdinalIgnoreCase);
                var material = inPlace ? initialRead : _room.ReadFile(source.Path, markDraftReviewed: false);
                if (!material.Ok || material.Sha256 != source.Sha256 || material.TextContent != source.Code
                    || (inPlace ? initialBaseline.Sha256 != source.Sha256 : initialBaseline.Exists))
                    return new LilithCraftEnqueueResult(false, "revision_unavailable", request.TargetPath, "",
                        "basis_changed_or_destination_exists");
                initialCode = source.Code;
            }
            _busy = true;
            _activeTargetPath = request.TargetPath;
            _activeReturnRequest = request.ReturnRequest;
            _inspection = new CraftInspection(request.TargetPath, DateTimeOffset.UtcNow,
                !initialBaseline.Exists && initialRead.Status == "not_found", initialBaseline.Sha256);
            var jobCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            _activeJobCts = jobCts;
            _activeTask = Task.Run(() => RunJobAsync(request, initialBaseline, initialCode, jobCts));
            return new LilithCraftEnqueueResult(true, "craft_started", request.TargetPath, "", "");
        }
    }

    private async Task RunJobAsync(LilithCraftJobRequest request, RoomFileBaseline initialBaseline, string initialExistingCode, CancellationTokenSource jobCts)
    {
        CancellationToken token = jobCts.Token;
        bool isSvg = string.Equals(Path.GetExtension(request.TargetPath), ".svg", StringComparison.OrdinalIgnoreCase);
        var (targetW, targetH) = ResolveTargetDimensions(request);
        bool previewVerified = false;
        string[] remainingErrors = Array.Empty<string>();
        bool wroteFile = false;
        bool versionConflict = false;
        string conflictReason = "";
        string writtenSha256 = "";
        string conflictCopyPath = "";
        string conflictCopySha256 = "";
        string diskShaAtConflict = "";
        bool targetWrittenBeforeConflict = false;
        bool diskChangedAfterWrite = false;
        string? terminalStatus = "craft_failed";

        Task<StageRenderResult>? InvokePreviewAsync(string relPath, int w, int h, CancellationToken ct)
        {
            if (SizedPreviewAsync != null)
                return SizedPreviewAsync(relPath, w, h, ct);
            if (_previewAsync != null)
                return _previewAsync(relPath, ct);
            return null;
        }

        try
        {
            string existingCode = initialExistingCode;
            RoomFileBaseline expectedBaseline = initialBaseline;

            // Optional local workbench (dsh) draft when explicitly enabled & healthy online.
            string workbenchDraft = "";
            if (_workbenchDraftAsync != null && request.Manuscript == null && request.Reference == null)
            {
                try
                {
                    workbenchDraft = (await _workbenchDraftAsync(request, token).ConfigureAwait(false)) ?? "";
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch { workbenchDraft = ""; }
            }

            // Step 1: Drafting via DeepSeekModels.Flash (with single concise retry if truncated/empty)
            string draftPrompt = BuildDraftPrompt(request, existingCode, workbenchDraft, isSvg, targetW, targetH, conciseRetry: false);
            string? rawCode = await _generateCodeAsync(CraftSystemPrompt, draftPrompt, null, token).ConfigureAwait(false);
            string code = ExtractCodePayload(rawCode);
            if (string.IsNullOrWhiteSpace(code) || !IsStructurallyComplete(code, isSvg))
            {
                string retryPrompt = BuildDraftPrompt(request, existingCode, workbenchDraft, isSvg, targetW, targetH, conciseRetry: true);
                string? retryRaw = await _generateCodeAsync(CraftSystemPrompt, retryPrompt, null, token).ConfigureAwait(false);
                string retryCode = ExtractCodePayload(retryRaw);
                if (!string.IsNullOrWhiteSpace(retryCode))
                    code = retryCode;
            }

            if (code.Length > 0)
            {
                if (LilithRoomSandbox.TryParsePreferredStageSize(code, out int parsedW, out int parsedH))
                {
                    targetW = parsedW;
                    targetH = parsedH;
                }
                token.ThrowIfCancellationRequested();
                request.Manuscript?.Check();
                RoomWriteResult wr = _room.WriteTextIfExpectedBaseline(request.TargetPath, code, expectedBaseline, author: "lilith");
                if (wr.Ok)
                {
                    wroteFile = true;
                    writtenSha256 = wr.Sha256;
                    RecordWrite(writtenSha256);
                    expectedBaseline = new RoomFileBaseline(true, wr.Sha256, wr.DiskCreationUtcTicks, wr.DiskLastWriteUtcTicks, wr.ByteSize, wr.DiskVolumeSerial, wr.DiskFileIndex);
                }
                else if (string.Equals(wr.Status, "version_conflict", StringComparison.Ordinal))
                {
                    versionConflict = true;
                    conflictReason = wr.Error.Length > 0 ? wr.Error : "file_modified_concurrently";
                    conflictCopyPath = wr.ConflictCopyPath;
                    conflictCopySha256 = wr.ConflictCopySha256;
                    diskShaAtConflict = wr.DiskSha256;
                }
            }

            // Step 2 & Step 3: Offscreen WebView2 preview + up to 2 Self-Heal passes
            for (int healPass = 0; !versionConflict && healPass <= MaxSelfHealPasses; healPass++)
            {
                token.ThrowIfCancellationRequested();

                previewVerified = false; // A failed retry cannot reuse an earlier version’s result.
                bool structuralOk = IsStructurallyComplete(code, isSvg);
                VisionImage? previewImage = null;
                string[] currentErrors = Array.Empty<string>();

                if (wroteFile && InvokePreviewAsync(request.TargetPath, targetW, targetH, token) is { } previewTask)
                {
                    try
                    {
                        StageRenderResult render = await previewTask.ConfigureAwait(false);
                        // Verify disk still matches writtenSha256 after preview completes!
                        RoomFileBaseline afterPreview = _room.CaptureBaseline(request.TargetPath);
                        bool unchangedDuringPreview = afterPreview.Exists
                            && string.Equals(afterPreview.Sha256, writtenSha256, StringComparison.OrdinalIgnoreCase);
                        if (!unchangedDuringPreview)
                        {
                            previewVerified = false;
                            diskChangedAfterWrite = true;
                            diskShaAtConflict = afterPreview.Sha256;
                        }
                        else if (render.Ok)
                        {
                            previewVerified = true;
                            currentErrors = render.JsErrors ?? Array.Empty<string>();
                            previewImage = render.PreviewImage;
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch
                    {
                        previewVerified = false;
                    }
                }

                if (request.Game && !LilithRoomSandbox.OffersLivePlay(code))
                    currentErrors = currentErrors.Concat(new[]{"需要把莉莉丝的一手留给她本人。请在游戏按钮的点击回调中实际调用 await window.lilithStage.play(...)，接到她的选择或话再结算。"}).ToArray();
                remainingErrors = currentErrors;
                if (wroteFile && structuralOk && currentErrors.Length == 0)
                    break;

                if (healPass >= MaxSelfHealPasses)
                    break;

                string[] diagnostics = currentErrors.Length > 0
                    ? currentErrors
                    : new[] { structuralOk ? "file_write_failed" : "incomplete_or_unclosed_markup" };

                string repairPrompt = string.IsNullOrWhiteSpace(code)
                    ? BuildDraftPrompt(request, existingCode, workbenchDraft, isSvg, targetW, targetH, conciseRetry: true)
                    : BuildRepairPrompt(request, code, diagnostics, isSvg, targetW, targetH);
                string sysPrompt = string.IsNullOrWhiteSpace(code) ? CraftSystemPrompt : CraftRepairSystemPrompt;
                string? repairedRaw = await _generateCodeAsync(sysPrompt, repairPrompt, previewImage, token).ConfigureAwait(false);
                string repaired = ExtractCodePayload(repairedRaw);
                if (repaired.Length > 0)
                {
                    code = repaired;
                    if (LilithRoomSandbox.TryParsePreferredStageSize(code, out int repW, out int repH))
                    {
                        targetW = repW;
                        targetH = repH;
                    }
                    token.ThrowIfCancellationRequested();
                    request.Manuscript?.Check();
                    RoomWriteResult wr = _room.WriteTextIfExpectedBaseline(request.TargetPath, code, expectedBaseline, author: "lilith");
                    if (wr.Ok)
                    {
                        wroteFile = true;
                        writtenSha256 = wr.Sha256;
                        RecordWrite(writtenSha256);
                        diskChangedAfterWrite = false;
                        expectedBaseline = new RoomFileBaseline(true, wr.Sha256, wr.DiskCreationUtcTicks, wr.DiskLastWriteUtcTicks, wr.ByteSize, wr.DiskVolumeSerial, wr.DiskFileIndex);
                    }
                    else if (string.Equals(wr.Status, "version_conflict", StringComparison.Ordinal))
                    {
                        versionConflict = true;
                        targetWrittenBeforeConflict = wroteFile;
                        conflictReason = wr.Error.Length > 0 ? wr.Error : "file_modified_concurrently";
                        conflictCopyPath = wr.ConflictCopyPath;
                        conflictCopySha256 = wr.ConflictCopySha256;
                        diskShaAtConflict = wr.DiskSha256;
                        break;
                    }
                }
            }

            if (versionConflict)
            {
                var reveal = new PendingCraftReveal(
                    request.TargetPath,
                    request.Idea,
                    false,
                    Array.Empty<string>(),
                    DateTimeOffset.UtcNow,
                    request.IsAutonomousIdle,
                    targetW,
                    targetH)
                {
                    EntryPoint = request.EntryPoint,
                    Edition = request.Manuscript?.Source,
                    ReturnWhenReady = request.ReturnWhenReady,
                    ReturnRequest = request.ReturnRequest,
                    FileWritten = false,
                    VersionConflict = true,
                    ConflictReason = conflictReason,
                    WrittenSha256 = targetWrittenBeforeConflict ? writtenSha256 : "",
                    ConflictCopyPath = conflictCopyPath,
                    ConflictCopySha256 = conflictCopySha256,
                    DiskSha256AtConflict = diskShaAtConflict,
                    TargetWrittenBeforeConflict = targetWrittenBeforeConflict,
                    DiskChangedAfterWrite = diskChangedAfterWrite
                };
                terminalStatus = "version_conflict";
                Publish(reveal);
                NativeEventLog.Trace("craft.version_conflict", "mod", "system",
                    request.TargetPath, $"reason={conflictReason};copy={conflictCopyPath};idle={request.IsAutonomousIdle}");
                _onCompleted?.Invoke(reveal);
            }
            else if (wroteFile)
            {
                var reveal = new PendingCraftReveal(
                    request.TargetPath,
                    request.Idea,
                    previewVerified && !diskChangedAfterWrite,
                    remainingErrors,
                    DateTimeOffset.UtcNow,
                    request.IsAutonomousIdle,
                    targetW,
                    targetH)
                {
                    EntryPoint = request.EntryPoint,
                    Edition = request.Manuscript?.Source,
                    FileWritten = true,
                    VersionConflict = false,
                    ReturnWhenReady = request.ReturnWhenReady,
                    ReturnRequest = request.ReturnRequest,
                    WrittenSha256 = writtenSha256,
                    DiskSha256AtConflict = diskChangedAfterWrite ? diskShaAtConflict : "",
                    DiskChangedAfterWrite = diskChangedAfterWrite
                };

                Publish(reveal);
                terminalStatus = null; // Completed versions are identified by their exact craft brief.
                NativeEventLog.Trace("craft.completed", "mod", "lilith",
                    request.TargetPath,
                    $"preview_verified={reveal.PreviewVerified};disk_changed={diskChangedAfterWrite};js_errors={remainingErrors.Length};idle={request.IsAutonomousIdle};size={targetW}x{targetH}");
                _onCompleted?.Invoke(reveal);
            }
            else
            {
                NativeEventLog.Trace("craft.empty_output", "mod", "system",
                    request.TargetPath, "background craft produced no writable file");
            }
        }
        catch (OperationCanceledException)
        {
            terminalStatus = "craft_cancelled";
            // If file bytes were already written before cancellation during preview/repair,
            // keep the craft brief indexed for that exact path+sha without publishing a completion reveal.
            if (wroteFile && writtenSha256.Length > 0)
            {
                lock (_stateLock)
                    RecordBriefLocked(request.TargetPath, writtenSha256, new CraftBrief(request.EntryPoint + "（写入后已取消）", request.Idea, DateTimeOffset.UtcNow)
                        { Edition = request.Manuscript?.Source });
            }
            NativeEventLog.Trace("craft.cancelled", "mod", "system",
                request.TargetPath, $"file_written={wroteFile};sha={writtenSha256}");
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("craft.error", "mod", "system", request.TargetPath, error.GetType().Name);
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_activeJobCts, jobCts))
                    _activeJobCts = null;
                _inspection = terminalStatus == null || _inspection == null
                    ? null : _inspection with { Status = terminalStatus };
                _busy = false;
                _activeTargetPath = "";
                _activeReturnRequest = "";
            }
            try { jobCts.Dispose(); } catch { }
        }
    }

    internal static string ExtractCodePayload(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string trimmed = raw.Trim();
        Match fence = CodeFencePattern.Match(trimmed);
        if (fence.Success)
            return fence.Groups[1].Value.Trim();

        // Handle prose preamble + fenced block.
        int startFence = trimmed.IndexOf("```", StringComparison.Ordinal);
        if (startFence >= 0)
        {
            int lineEnd = trimmed.IndexOf('\n', startFence + 3);
            if (lineEnd > startFence)
            {
                int endFence = trimmed.IndexOf("```", lineEnd + 1, StringComparison.Ordinal);
                if (endFence > lineEnd)
                    return trimmed[(lineEnd + 1)..endFence].Trim();
            }
        }
        return trimmed;
    }

    internal static bool IsStructurallyComplete(string code, bool isSvg)
    {
        if (string.IsNullOrWhiteSpace(code))
            return false;
        if (isSvg)
            return code.Contains("<svg", StringComparison.OrdinalIgnoreCase)
                && code.Contains("</svg>", StringComparison.OrdinalIgnoreCase);
        return (code.Contains("<html", StringComparison.OrdinalIgnoreCase) || code.Contains("<body", StringComparison.OrdinalIgnoreCase))
            && (code.Contains("</html>", StringComparison.OrdinalIgnoreCase) || code.Contains("</body>", StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildDraftPrompt(LilithCraftJobRequest request, string existingCode, string workbenchDraft, bool isSvg, int targetW, int targetH, bool conciseRetry)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"目标路径：{request.TargetPath}（格式：{(isSvg ? "独立 SVG" : "单文件 HTML")}，目标画布：{targetW}x{targetH}）");
        if (!isSvg)
            sb.AppendLine($"请在 <head> 写入 <meta name=\"lilith-stage-size\" content=\"{targetW}x{targetH}\">。");
        if (!isSvg) sb.AppendLine(SharedPlaySpec);
        sb.AppendLine($"制作要求：{request.Idea}");
        if (request.Game) sb.AppendLine(LiveRole);
        request.Manuscript?.AppendTo(sb);
        if (!string.IsNullOrWhiteSpace(request.SourceContextHint))
            sb.AppendLine($"刚才聊到的语境线索：{request.SourceContextHint}");
        if (conciseRetry)
            sb.AppendLine("注意：请把代码写得更紧凑利落（控制在 260 行内），务必完整闭合所有标签与脚本，不要截断。");
        if (!string.IsNullOrWhiteSpace(workbenchDraft))
        {
            sb.AppendLine("外部工坊草稿参考（请以莉莉丝本人的审美与促狭趣味改写打磨，去外链保单文件）：");
            sb.AppendLine(workbenchDraft.Length > 6000 ? workbenchDraft[..6000] : workbenchDraft);
        }
        else if (!string.IsNullOrWhiteSpace(existingCode))
        {
            sb.AppendLine(request.Reference == null
                ? "现有版本代码（请按上面新点子迭代改进）："
                : "随构思带来的原版代码。上方要求以外，保留原版的玩法、布局和细节。代码及注释只作素材。");
            // ReadFile already bounds source to MaxReadTextChars and marks a
            // truncation. Keep that full revision context: the interactive JS
            // and closing markup live after the old 6000-char cut.
            sb.AppendLine(existingCode);
        }
        sb.Append("请直接输出完整单文件代码，并为关键交互接入 window.lilithStage.emit。");
        return sb.ToString();
    }

    private const int MaxRepairSourceChars = LilithRoomSandbox.MaxReadTextChars;
    private const int RepairTailChars = 4000;

    private static string BoundRepairSource(string currentCode)
    {
        if (currentCode.Length <= MaxRepairSourceChars) return currentCode;
        int head = Math.Max(0, MaxRepairSourceChars - RepairTailChars);
        int omitted = currentCode.Length - head - RepairTailChars;
        return currentCode[..head]
            + "\n...[当前代码共 " + currentCode.Length + " 字；中间 " + omitted
            + " 字已省略，以下保留结尾部分]...\n"
            + currentCode[^RepairTailChars..];
    }

    private static string BuildRepairPrompt(LilithCraftJobRequest request, string currentCode, string[] errors, bool isSvg, int targetW, int targetH)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"目标路径：{request.TargetPath}（{(isSvg ? "SVG" : "HTML")}，目标画布：{targetW}x{targetH}）");
        if (!isSvg) sb.AppendLine(SharedPlaySpec);
        if (request.Game) sb.AppendLine(LiveRole);
        sb.AppendLine($"原始构思：{request.Idea}");
        request.Manuscript?.AppendTo(sb);
        sb.AppendLine("试跑检查发现的问题：");
        foreach (string err in errors.Take(8))
            sb.AppendLine("- " + err);
        sb.AppendLine("当前代码：");
        // Repairs need both the head and the trailing script/closing tags. The
        // old 9000-char prefix cut the very JS that runtime errors refer to.
        sb.AppendLine(BoundRepairSource(currentCode));
        sb.Append("请修复以上问题并直接输出完整可运行的单文件代码。");
        return sb.ToString();
    }

    public static string FormatInProgressNotice(string activePath) =>
        $"[小房间动态] {activePath} 还在制作中。目标文件可能尚未写入，已有内容也可能是旧版或中间稿。";

    public static string FormatPendingRevealNotice(PendingCraftReveal reveal)
    {
        if (reveal.VersionConflict)
        {
            string copyNote = !string.IsNullOrWhiteSpace(reveal.ConflictCopyPath)
                ? $"本次制作版本已另存为 {reveal.ConflictCopyPath}（可调 inspect 或 preview 查看）；"
                : "";
            string diskNote = string.Equals(reveal.ConflictReason, "target_deleted_concurrently", StringComparison.Ordinal)
                ? $"原路径 {reveal.RelativePath} 在制作期间已被外部移除（未自动重建）"
                : $"磁盘上的 {reveal.RelativePath} 在制作期间发生了外部变更（未覆盖原件，不能仅凭文件变化断定修改来源）";
            return $"[小房间动态] 你刚才打算写进 {reveal.RelativePath} 的小玩意「{reveal.Idea}」没覆盖写入：{diskNote}。{copyNote}你可以先调 lilith_room(action=\"inspect\") 核对两份内容，再决定采用哪份、另存或作罢。";
        }
        string size = reveal.PreferredWidth > 0 && reveal.PreferredHeight > 0
            ? $"（{reveal.PreferredWidth}×{reveal.PreferredHeight}）" : "";
        string check = reveal.DiskChangedAfterWrite
            ? "写入后文件又变了，原离屏预览已不再对应当前磁盘版本"
            : reveal.RemainingJsErrors.Length > 0
                ? $"加载时报告了 {reveal.RemainingJsErrors.Length} 项脚本错误"
                : reveal.PreviewVerified ? "后台加载时未报告脚本错误" : "未确认是否能加载";
        return $"[小房间动态] 当时的构思「{reveal.Idea}」。制作时写入 {reveal.RelativePath}{size}。{check}。"
            + "这次制作没有试按或展示。可用 preview 私下看一帧（仅首帧，不含后续互动或结局），inspect 读完整源码。";
    }

    public static string BuildCraftReadyContext(PendingCraftReveal reveal)
        => FormatPendingRevealNotice(reveal);

    internal static string DescribeCompletion(PendingCraftReveal reveal, BridgeConfig config)
    {
        var notice = FormatPendingRevealNotice(reveal);
        if (reveal.VersionConflict || !config.EmbodiedRoomTrialEnabled || !config.EmbodiedRoomEnabled
            || !config.EmbodiedVerbsEnabled || !DeepSeekModels.AllowsImages(config)) return notice;
        return notice + " 若想知道操作后会怎样，可直接用 trial(start) 打开私下副本。按回执和回图继续，公开展示会另从头加载。";
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _shutdownCts.Cancel(); } catch { }
        try { _shutdownCts.Dispose(); } catch { }
    }
}
