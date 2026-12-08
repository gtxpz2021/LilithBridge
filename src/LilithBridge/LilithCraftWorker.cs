using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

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
    private PendingCraftReveal? _pendingReveal;
    private Task? _activeTask;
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

    public PendingCraftReveal? PeekPendingReveal()
    {
        lock (_stateLock) return _pendingReveal;
    }

    public PendingCraftReveal? ConsumePendingReveal()
    {
        lock (_stateLock)
        {
            PendingCraftReveal? reveal = _pendingReveal;
            _pendingReveal = null;
            return reveal;
        }
    }

    public void ClearPendingRevealIfMatches(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return;
        lock (_stateLock)
        {
            if (_pendingReveal != null
                && string.Equals(_pendingReveal.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                _pendingReveal = null;
            }
        }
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

            _busy = true;
            _activeTargetPath = request.TargetPath;
            _activeTask = Task.Run(() => RunJobAsync(request, _shutdownCts.Token));
            return new LilithCraftEnqueueResult(true, "craft_started", request.TargetPath, "", "");
        }
    }

    private async Task RunJobAsync(LilithCraftJobRequest request, CancellationToken token)
    {
        bool isSvg = string.Equals(Path.GetExtension(request.TargetPath), ".svg", StringComparison.OrdinalIgnoreCase);
        var (targetW, targetH) = ResolveTargetDimensions(request);
        bool previewVerified = false;
        string[] remainingErrors = Array.Empty<string>();
        bool wroteFile = false;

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
            // Check existing file if revising an existing creation.
            string existingCode = "";
            RoomReadResult existingRead = _room.ReadFile(request.TargetPath, markDraftReviewed: false);
            if (existingRead.Ok && !existingRead.IsImage)
                existingCode = existingRead.TextContent;

            // Optional local workbench (dsh) draft when explicitly enabled & healthy online.
            string workbenchDraft = "";
            if (_workbenchDraftAsync != null)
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
                RoomWriteResult wr = _room.WriteText(request.TargetPath, code, author: "lilith");
                wroteFile = wr.Ok;
            }

            // Step 2 & Step 3: Offscreen WebView2 preview + up to 2 Self-Heal passes
            for (int healPass = 0; healPass <= MaxSelfHealPasses; healPass++)
            {
                token.ThrowIfCancellationRequested();

                bool structuralOk = IsStructurallyComplete(code, isSvg);
                VisionImage? previewImage = null;
                string[] currentErrors = Array.Empty<string>();

                if (wroteFile && InvokePreviewAsync(request.TargetPath, targetW, targetH, token) is { } previewTask)
                {
                    try
                    {
                        StageRenderResult render = await previewTask.ConfigureAwait(false);
                        if (render.Ok)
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
                    RoomWriteResult wr = _room.WriteText(request.TargetPath, code, author: "lilith");
                    wroteFile = wr.Ok;
                }
            }

            if (wroteFile)
            {
                var reveal = new PendingCraftReveal(
                    request.TargetPath,
                    request.Idea,
                    previewVerified,
                    remainingErrors,
                    DateTimeOffset.UtcNow,
                    request.IsAutonomousIdle,
                    targetW,
                    targetH);

                lock (_stateLock)
                {
                    _pendingReveal = reveal;
                }
                NativeEventLog.Trace("craft.completed", "mod", "lilith",
                    request.TargetPath,
                    $"preview_verified={previewVerified};js_errors={remainingErrors.Length};idle={request.IsAutonomousIdle};size={targetW}x{targetH}");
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
            NativeEventLog.Trace("craft.cancelled", "mod", "system", request.TargetPath);
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("craft.error", "mod", "system", request.TargetPath, error.GetType().Name);
        }
        finally
        {
            lock (_stateLock)
            {
                _busy = false;
                _activeTargetPath = "";
            }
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
        sb.AppendLine($"莉莉丝的鬼点子与要求：{request.Idea}");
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
            sb.AppendLine("现有版本代码（请按上面新点子迭代改进）：");
            sb.AppendLine(existingCode.Length > 6000 ? existingCode[..6000] : existingCode);
        }
        sb.Append("请直接输出完整单文件代码，并为关键交互接入 window.lilithStage.emit。");
        return sb.ToString();
    }

    private static string BuildRepairPrompt(LilithCraftJobRequest request, string currentCode, string[] errors, bool isSvg, int targetW, int targetH)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"目标路径：{request.TargetPath}（{(isSvg ? "SVG" : "HTML")}，目标画布：{targetW}x{targetH}）");
        sb.AppendLine($"原始构思：{request.Idea}");
        sb.AppendLine("试跑检查发现的问题：");
        foreach (string err in errors.Take(8))
            sb.AppendLine("- " + err);
        sb.AppendLine("当前代码：");
        sb.AppendLine(currentCode.Length > 9000 ? currentCode[..9000] : currentCode);
        sb.Append("请修复以上问题并直接输出完整可运行的单文件代码。");
        return sb.ToString();
    }

    public static string FormatInProgressNotice(string activePath) =>
        $"[小房间动态] 你刚起意的小玩意（{activePath}）还在收尾中。";

    public static string FormatPendingRevealNotice(PendingCraftReveal reveal)
    {
        string sizeHint = reveal.PreferredWidth > 0 && reveal.PreferredHeight > 0
            ? $"（{reveal.PreferredWidth}×{reveal.PreferredHeight}）"
            : "";
        string statusText = reveal.RemainingJsErrors.Length > 0
            ? $"已放好在 {reveal.RelativePath}{sizeHint}，不过试跑时还留着 {reveal.RemainingJsErrors.Length} 个小毛病（{string.Join("；", reveal.RemainingJsErrors.Take(2))}）"
            : reveal.PreviewVerified
                ? $"已经做好并试跑正常，放在 {reveal.RelativePath}{sizeHint}"
                : $"已写好放在 {reveal.RelativePath}{sizeHint}";
        return $"[小房间动态] 你刚鼓捣的小玩意「{reveal.Idea}」{statusText}；想摆给他看时可调 lilith_room(action=\"present\", path=\"{reveal.RelativePath}\")（可自选 width/height，说话时直接聊作品本身，不用念路径或技术词）。";
    }

    public static string BuildCraftReadyContext(PendingCraftReveal reveal)
    {
        string sizeHint = reveal.PreferredWidth > 0 && reveal.PreferredHeight > 0
            ? $"，默认尺寸 {reveal.PreferredWidth}×{reveal.PreferredHeight}"
            : "";
        string checkNote = reveal.RemainingJsErrors.Length > 0
            ? $"刚试跑时还留着一点小毛病（{string.Join("；", reveal.RemainingJsErrors.Take(2))}），你可以大方拿半成品自嘲耍赖，也可以先收着。"
            : reveal.PreviewVerified
                ? "刚试跑过，画面和按钮都正常。"
                : "文件已经放好（当前环境未跑预览）。";
        return $"[小玩意完工提醒] 你刚起意做的东西（{reveal.RelativePath}{sizeHint}，构思：{reveal.Idea}）已经收尾好了。{checkNote}"
            + $"若此刻想摆上桌角给他玩，调 lilith_room(action=\"present\", path=\"{reveal.RelativePath}\")（想换浮窗大小可传 width/height）并按你自己的口吻自然搭一句（别念文件名或提“后台/离屏自检”）；不想打扰也可以静默略过或留张纸条。";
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
