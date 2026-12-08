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
    bool IsAutonomousIdle = false);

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

    internal const string CraftSystemPrompt =
        "你是莉莉丝的幕后手工台，负责把她的鬼点子做成能在桌角断网小浮窗里把玩的单文件 HTML 或 SVG 作品。\n" +
        "硬约束：\n" +
        "1. 输出必须是完整、直接可渲染的单文件 HTML（含 <!DOCTYPE html><html>...</html>）或独立 SVG（<svg ...>...</svg>），不要附带解释文字。\n" +
        "2. 所有 CSS 与 JS 必须纯内联，严禁引用任何外部 CDN、字体、图片、fetch 或外网链接（运行在 100% 断网沙盒 https://lilith.room/ 中）。\n" +
        "3. 尺寸适配 380x320 深色通透桌角小浮窗（body margin:0，深色柔和质感，文字清晰不溢出）。\n" +
        "4. 在有趣的关键按钮或互动点上接入 window.lilithStage && window.lilithStage.emit('event_name', '简短中文细节')，方便玩家点玩时回传给莉莉丝。";

    internal const string CraftRepairSystemPrompt =
        "你是莉莉丝的幕后手工台修补步骤。根据刚捕获的离屏浏览器 JS 运行时报错（以及预览图，若有），直接修复代码中的语法/运行时/排版缺陷。\n" +
        "硬约束：输出修复后的完整单文件 HTML 或 SVG 代码，纯内联零外链，不加额外说明文字。";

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
        bool previewVerified = false;
        string[] remainingErrors = Array.Empty<string>();
        bool wroteFile = false;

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

            // Step 1: Drafting via DeepSeekModels.Flash
            string draftPrompt = BuildDraftPrompt(request, existingCode, workbenchDraft, isSvg);
            string? rawCode = await _generateCodeAsync(CraftSystemPrompt, draftPrompt, null, token).ConfigureAwait(false);
            string code = ExtractCodePayload(rawCode);

            if (code.Length > 0)
            {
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

                if (wroteFile && _previewAsync != null)
                {
                    try
                    {
                        StageRenderResult render = await _previewAsync(request.TargetPath, token).ConfigureAwait(false);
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

                string repairPrompt = BuildRepairPrompt(request, code, diagnostics, isSvg);
                string? repairedRaw = await _generateCodeAsync(CraftRepairSystemPrompt, repairPrompt, previewImage, token).ConfigureAwait(false);
                string repaired = ExtractCodePayload(repairedRaw);
                if (repaired.Length > 0)
                {
                    code = repaired;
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
                    request.IsAutonomousIdle);

                lock (_stateLock)
                {
                    _pendingReveal = reveal;
                }
                NativeEventLog.Trace("craft.completed", "mod", "lilith",
                    request.TargetPath,
                    $"preview_verified={previewVerified};js_errors={remainingErrors.Length};idle={request.IsAutonomousIdle}");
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

    private static string BuildDraftPrompt(LilithCraftJobRequest request, string existingCode, string workbenchDraft, bool isSvg)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"目标路径：{request.TargetPath}（格式：{(isSvg ? "独立 SVG" : "单文件 HTML")}）");
        sb.AppendLine($"莉莉丝的鬼点子与要求：{request.Idea}");
        if (!string.IsNullOrWhiteSpace(request.SourceContextHint))
            sb.AppendLine($"刚才聊到的语境线索：{request.SourceContextHint}");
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
        sb.Append("请直接输出完整单文件代码。");
        return sb.ToString();
    }

    private static string BuildRepairPrompt(LilithCraftJobRequest request, string currentCode, string[] errors, bool isSvg)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"目标路径：{request.TargetPath}（{(isSvg ? "SVG" : "HTML")}）");
        sb.AppendLine($"原始构思：{request.Idea}");
        sb.AppendLine("离屏渲染检查发现的问题：");
        foreach (string err in errors.Take(8))
            sb.AppendLine("- " + err);
        sb.AppendLine("当前代码：");
        sb.AppendLine(currentCode.Length > 8000 ? currentCode[..8000] : currentCode);
        sb.Append("请修复以上报错并直接输出完整可运行的单文件代码。");
        return sb.ToString();
    }

    public static string FormatInProgressNotice(string activePath) =>
        $"[小房间动态] 你刚起意的小玩意（{activePath}）正在后台收尾中。";

    public static string FormatPendingRevealNotice(PendingCraftReveal reveal)
    {
        string statusText = reveal.RemainingJsErrors.Length > 0
            ? $"已放进 LilithRoom/{reveal.RelativePath}，不过离屏自检还剩 {reveal.RemainingJsErrors.Length} 个小毛病（{string.Join("；", reveal.RemainingJsErrors.Take(2))}）"
            : reveal.PreviewVerified
                ? $"已做好并通过离屏自检（无报错），放在 LilithRoom/{reveal.RelativePath}"
                : $"已写好放在 LilithRoom/{reveal.RelativePath}（未经过离屏预览）";
        return $"[小房间动态] 你后台鼓捣的小玩意「{reveal.Idea}」{statusText}；若想端给他看可调 lilith_room(action=\"present\", path=\"{reveal.RelativePath}\")。";
    }

    public static string BuildCraftReadyContext(PendingCraftReveal reveal)
    {
        string checkNote = reveal.RemainingJsErrors.Length > 0
            ? $"离屏试跑时还留着一点小报错（{string.Join("；", reveal.RemainingJsErrors.Take(2))}），你可以大方拿半成品自嘲耍赖，也可以先不端出来。"
            : reveal.PreviewVerified
                ? "离屏自检已经跑通，没有报错。"
                : "文件已落盘（当前环境未跑离屏预览）。";
        return $"[后台手工台完工提醒] 你刚在后台鼓捣的小玩意（{reveal.RelativePath}，构思：{reveal.Idea}）已经收尾好了。{checkNote}"
            + $"若此刻想拿出来给他把玩，直接调 lilith_room(action=\"present\", path=\"{reveal.RelativePath}\") 并随口搭一句；不想打扰也可以静默略过或留张纸条。";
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
