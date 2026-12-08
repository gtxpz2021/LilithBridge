using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed record LilithRoomToolArgs(
    string Action,
    string Path,
    string Content,
    string Title,
    string Prelude,
    int Width = 0,
    int Height = 0)
{
    public LilithRoomToolArgs(string Action, string Path, string Content, string Title, string Prelude)
        : this(Action, Path, Content, Title, Prelude, 0, 0) { }
}

internal sealed record LilithCraftJobRequest(
    string TargetPath,
    string Idea,
    string SourceContextHint,
    bool IsAutonomousIdle = false,
    int PreferredWidth = 0,
    int PreferredHeight = 0)
{
    public LilithCraftJobRequest(string TargetPath, string Idea, string SourceContextHint, bool IsAutonomousIdle = false)
        : this(TargetPath, Idea, SourceContextHint, IsAutonomousIdle, 0, 0) { }
}

internal sealed record LilithCraftEnqueueResult(
    bool Accepted,
    string Status,
    string TargetPath,
    string ActiveJobPath,
    string Reason);

internal interface ILilithCraftQueue
{
    bool IsBusy { get; }
    string ActiveTargetPath { get; }
    LilithCraftEnqueueResult Enqueue(LilithCraftJobRequest request);
}

/// <summary>
/// Orthogonal single-entry room organ folding room_read / room_write / room_preview /
/// room_present / workbench_delegate into one crisp session-static tool: lilith_room.
/// Supports inspect (list, read text + drafts/ review, and direct multimodal image inspection),
/// note (fast <=4KB text note write), present (table-corner airlocked micro-stage),
/// and craft (non-blocking handoff to background async LilithCraftWorker).
/// </summary>
internal static class LilithRoomTool
{
    public const string ToolName = "lilith_room";
    public const int MaxNoteChars = 4096;
    public const int MaxIdeaChars = 600;
    public const int MaxTitleChars = 32;

    public static object ToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = ToolName,
            description = "打理你的桌角小房间与小舞台：inspect 查看房间或子目录文件清单、读文本或亲眼看对方放进来的图片；note 随手写短便签或批注（<=4096字，.md/.txt/.json/.canvas）；craft 构思互动小玩意、手绘卡片或小画交由后台制作（不卡对话，做好后通知你，由你自己定画布大小与互动玩法）；present 把做好的 .html/.svg 摆上桌角浮窗给对方玩（可自由指定窗口宽高，drafts/ 草稿须先 inspect 过目）；open_folder 当对方想看或打开你的小房间文件夹时，直接帮他在电脑上打开该文件夹。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    action = new
                    {
                        type = "string",
                        @enum = new[] { "inspect", "note", "present", "craft", "open_folder" },
                        description = "动作：inspect（看清单/读文本/看图）、note（写短便签）、present（端上桌角浮窗）、craft（后台异步制作/改版小玩意）、open_folder（直接为对方打开小房间文件夹）"
                    },
                    path = new
                    {
                        type = "string",
                        description = "可选，相对路径（如 creations、creations/clock.html、notes/jotting.md、cat.png）；inspect 留空或传子目录名时列清单，note/craft 留空自动命名"
                    },
                    content = new
                    {
                        type = "string",
                        description = "note 时为短便签正文（<=4096字）；craft 时为想做的玩具/画作的构思、互动点子与视觉风格（1..600字）"
                    },
                    title = new
                    {
                        type = "string",
                        description = "可选，present 时浮窗小标题（<=32字）"
                    },
                    prelude = new
                    {
                        type = "string",
                        description = "可选，craft 时先对对方搭的一句短话（<=40字）；若同轮正文已开口则无需填写"
                    },
                    width = new
                    {
                        type = "integer",
                        description = "可选，由你决定浮窗/画布宽度（240..960，如小便签 320、小游戏 480、画作/桌面场景 680~800；留空自动适配）"
                    },
                    height = new
                    {
                        type = "integer",
                        description = "可选，由你决定浮窗/画布高度（180..760，如小便签 240、小游戏 420、画作/桌面场景 500~600；留空自动适配）"
                    }
                },
                required = new[] { "action" },
                additionalProperties = false
            }
        }
    };

    public static bool TryParseArguments(string json, out LilithRoomToolArgs? args, out string error)
    {
        args = null;
        error = "";
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException)
        {
            error = "arguments were not valid JSON";
            return false;
        }
        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "arguments must be an object";
                return false;
            }
            if (!root.TryGetProperty("action", out JsonElement actEl) || actEl.ValueKind != JsonValueKind.String)
            {
                error = "action is required";
                return false;
            }
            string action = (actEl.GetString() ?? "").Trim().ToLowerInvariant();
            if (action is not ("inspect" or "note" or "present" or "craft" or "open_folder"))
            {
                error = "action must be inspect, note, present, craft or open_folder";
                return false;
            }

            string path = "";
            if (root.TryGetProperty("path", out JsonElement pathEl) && pathEl.ValueKind != JsonValueKind.Null)
            {
                if (pathEl.ValueKind != JsonValueKind.String) { error = "path must be a string"; return false; }
                path = (pathEl.GetString() ?? "").Trim();
            }

            string content = "";
            if (root.TryGetProperty("content", out JsonElement contentEl) && contentEl.ValueKind != JsonValueKind.Null)
            {
                if (contentEl.ValueKind != JsonValueKind.String) { error = "content must be a string"; return false; }
                content = contentEl.GetString() ?? "";
            }

            string title = "";
            if (root.TryGetProperty("title", out JsonElement titleEl) && titleEl.ValueKind != JsonValueKind.Null)
            {
                if (titleEl.ValueKind != JsonValueKind.String) { error = "title must be a string"; return false; }
                title = MemoryStore.Clean(titleEl.GetString() ?? "").Trim();
                if (title.Length > MaxTitleChars) title = title[..MaxTitleChars].TrimEnd();
            }

            string prelude = "";
            if (root.TryGetProperty("prelude", out JsonElement preludeEl) && preludeEl.ValueKind != JsonValueKind.Null)
            {
                if (preludeEl.ValueKind != JsonValueKind.String) { error = "prelude must be a string"; return false; }
                prelude = DeepSeekWebForage.CleanPrelude(preludeEl.GetString());
            }

            int width = 0;
            if (root.TryGetProperty("width", out JsonElement widthEl) && widthEl.ValueKind != JsonValueKind.Null)
            {
                if (widthEl.ValueKind != JsonValueKind.Number || !widthEl.TryGetInt32(out int parsedW))
                {
                    error = "width must be an integer";
                    return false;
                }
                if (parsedW > 0)
                    width = StageAirlockPolicy.ClampStageWidth(parsedW);
            }

            int height = 0;
            if (root.TryGetProperty("height", out JsonElement heightEl) && heightEl.ValueKind != JsonValueKind.Null)
            {
                if (heightEl.ValueKind != JsonValueKind.Number || !heightEl.TryGetInt32(out int parsedH))
                {
                    error = "height must be an integer";
                    return false;
                }
                if (parsedH > 0)
                    height = StageAirlockPolicy.ClampStageHeight(parsedH);
            }

            if (action == "present" && path.Length == 0)
            {
                error = "path is required for present";
                return false;
            }
            if (action == "note")
            {
                if (string.IsNullOrWhiteSpace(content))
                {
                    error = "content is required for note";
                    return false;
                }
                if (content.Length > MaxNoteChars)
                {
                    error = "note_content_exceeds_4096_chars";
                    return false;
                }
            }
            if (action == "craft")
            {
                string idea = MemoryStore.Clean(content).Trim();
                if (idea.Length == 0)
                {
                    error = "content (idea description) is required for craft";
                    return false;
                }
                if (idea.Length > MaxIdeaChars)
                    idea = idea[..MaxIdeaChars].TrimEnd();
                content = idea;
            }

            args = new LilithRoomToolArgs(action, path, content, title, prelude, width, height);
            return true;
        }
    }

    public static string NormalizeNoteTargetPath(string? rawPath, DateTimeOffset nowUtc, out string error)
    {
        error = "";
        string raw = (rawPath ?? "").Trim().Replace('\\', '/');
        if (raw.Length == 0)
            return $"notes/note-{nowUtc.ToLocalTime():yyyyMMdd-HHmmss}.md";

        if (raw.Contains("..") || raw.Contains(':') || raw.StartsWith('/'))
        {
            error = "invalid_note_path";
            return "";
        }

        string ext = Path.GetExtension(raw);
        if (ext.Length == 0)
        {
            raw += ".md";
            ext = ".md";
        }
        if (!LilithRoomSandbox.IsNoteExtension(ext))
        {
            error = "note_only_allows_md_txt_json_canvas_use_craft_for_html";
            return "";
        }

        if (!raw.Contains('/'))
            raw = "notes/" + raw;
        return raw;
    }

    public static string NormalizeCraftTargetPath(string? rawPath, DateTimeOffset nowUtc, out string error)
    {
        error = "";
        string raw = (rawPath ?? "").Trim().Replace('\\', '/');
        if (raw.Length == 0)
            return $"creations/toy-{nowUtc.ToLocalTime():HHmmss}.html";

        if (raw.Contains("..") || raw.Contains(':') || raw.StartsWith('/'))
        {
            error = "invalid_craft_path";
            return "";
        }

        string ext = Path.GetExtension(raw);
        if (ext.Length == 0)
        {
            raw += ".html";
            ext = ".html";
        }
        if (!LilithRoomSandbox.IsPresentablePath(raw))
        {
            error = "craft_only_supports_html_or_svg";
            return "";
        }

        if (!raw.Contains('/'))
            raw = "creations/" + raw;
        return raw;
    }

    public static Task<(string Receipt, VisionImage? Image)> ExecuteAsync(
        LilithRoomSandbox room,
        LilithRoomToolArgs args,
        bool allowsImages,
        Func<string, string, CancellationToken, Task<(string Receipt, VisionImage? Preview)>>? presentAsync,
        ILilithCraftQueue? craftQueue,
        string sourceContextHint,
        CancellationToken token) =>
        ExecuteSizedAsync(
            room,
            args,
            allowsImages,
            presentAsync == null
                ? null
                : (path, title, _, _, ct) => presentAsync(path, title, ct),
            craftQueue,
            sourceContextHint,
            token);

    public static async Task<(string Receipt, VisionImage? Image)> ExecuteSizedAsync(
        LilithRoomSandbox room,
        LilithRoomToolArgs args,
        bool allowsImages,
        Func<string, string, int, int, CancellationToken, Task<(string Receipt, VisionImage? Preview)>>? presentAsync,
        ILilithCraftQueue? craftQueue,
        string sourceContextHint,
        CancellationToken token,
        Func<(bool Ok, string Status, string Reason)>? openFolder = null)
    {
        switch (args.Action)
        {
            case "inspect":
                return ExecuteInspect(room, args.Path, allowsImages);

            case "note":
                return (ExecuteNote(room, args.Path, args.Content), null);

            case "present":
                if (presentAsync == null)
                {
                    return (ReviewContext.Serialize(new
                    {
                        source = "lilith_room_airlock",
                        status = "unavailable",
                        reason = "stage_presenter_unavailable",
                        path = args.Path
                    }), null);
                }
                int w = args.Width;
                int h = args.Height;
                if ((w <= 0 || h <= 0) && room.TryReadPreferredStageSize(args.Path, out int prefW, out int prefH))
                {
                    if (w <= 0) w = prefW;
                    if (h <= 0) h = prefH;
                }
                w = StageAirlockPolicy.ClampStageWidth(w);
                h = StageAirlockPolicy.ClampStageHeight(h);
                return await presentAsync(args.Path, args.Title, w, h, token).ConfigureAwait(false);

            case "craft":
                return (ExecuteCraft(room, args, craftQueue, sourceContextHint), null);

            case "open_folder":
                return (ExecuteOpenFolder(room, openFolder), null);

            default:
                return (ReviewContext.Serialize(new
                {
                    source = "lilith_room_airlock",
                    status = "invalid_arguments",
                    reason = "unknown_action"
                }), null);
        }
    }

    private static string ExecuteOpenFolder(
        LilithRoomSandbox room,
        Func<(bool Ok, string Status, string Reason)>? openFolder)
    {
        if (openFolder == null)
        {
            return ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "open_folder",
                status = "unavailable",
                folder_path = room.RootPath,
                meaning = "当前环境无法直接弹开资源管理器，但你可以如实把 folder_path 位置告诉对方，或让他点浮窗右上角“房间”按钮、或在输入框敲 /room 打开。"
            });
        }
        var res = openFolder();
        return ReviewContext.Serialize(new
        {
            source = "lilith_room_airlock",
            action = "open_folder",
            status = res.Status,
            reason = res.Reason,
            folder_path = room.RootPath,
            meaning = res.Ok
                ? "已经帮对方在电脑上直接弹开了你的小房间文件夹（里面能看到你的小玩意和便签，对方也可以直接往里拖文件）；顺口自然搭一句就好，不用念一长串路径。"
                : (res.Status == "blocked_in_proactive"
                    ? "主动搭话时不会擅自帮对方弹系统文件夹；等对方开口要看时再帮他打开。"
                    : "刚才未能弹开文件夹（" + res.Reason + "），你可以把真实位置告诉对方，或让他在输入框敲 /room 打开。")
        });
    }

    private static (string Receipt, VisionImage? Image) ExecuteInspect(
        LilithRoomSandbox room, string path, bool allowsImages)
    {
        if (room.TryResolveSafeDirectory(path, out string normDir))
        {
            var files = room.ListFiles(normDir.Length == 0 ? null : normDir);
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "inspect",
                status = "listed",
                directory = normDir.Length == 0 ? "/" : normDir,
                folder_path = room.RootPath,
                files,
                meaning = normDir.Length == 0
                    ? "以上是你小房间当前的文件清单（真实文件夹在 folder_path；游戏右键菜单里没有房间入口，切勿编造右键菜单项。若对方问在哪打开，可直接调 lilith_room(action=\"open_folder\") 帮他弹开，或告诉他点浮窗标题栏右上角“房间”按钮、或在输入框输入 /room）。"
                    : $"以上是你小房间 {normDir}/ 里的文件清单（房间根目录在 folder_path；想帮对方直接打开文件夹可调 lilith_room(action=\"open_folder\")）。"
            }), null);
        }

        string ext = Path.GetExtension(path.Trim());
        if (LilithRoomSandbox.IsImageExtension(ext))
        {
            if (!room.ReadImageAsVisionImage(path, out VisionImage? image, out string imgErr) || image == null)
            {
                return (ReviewContext.Serialize(new
                {
                    source = "lilith_room_airlock",
                    action = "inspect",
                    status = imgErr == "file_not_found" ? "not_found" : "rejected",
                    path,
                    is_image = true,
                    error = imgErr,
                    meaning = "未能读取这张图片：" + imgErr
                }), null);
            }
            string receipt = ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "inspect",
                status = "ok",
                path,
                is_image = true,
                width = image.Width,
                height = image.Height,
                sha256 = image.Sha256,
                vision_attached = allowsImages,
                meaning = allowsImages
                    ? "已把你房间里的这张图片画面直接递到眼前；按实际看到的细节自然回应即可。"
                    : "当前模型不支持图像输入，仅确认文件存在，无法看到画面内容。"
            });
            return (receipt, allowsImages ? image : null);
        }

        RoomReadResult res = room.ReadFile(path, markDraftReviewed: true);
        if (!res.Ok)
        {
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "inspect",
                status = res.Status,
                path = res.RelativePath,
                error = res.Error
            }), null);
        }
        return (ReviewContext.Serialize(new
        {
            source = "lilith_room_airlock",
            action = "inspect",
            status = "ok",
            path = res.RelativePath,
            is_image = res.IsImage,
            bytes = res.ByteSize,
            sha256 = res.Sha256,
            content = res.TextContent,
            meaning = "读取完毕（仅限本轮工具上下文参考，不会污染长期用户画像）。"
        }), null);
    }

    private static string ExecuteNote(LilithRoomSandbox room, string rawPath, string content)
    {
        if (content.Length > MaxNoteChars)
        {
            return ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "note",
                status = "rejected",
                error = "note_content_exceeds_4096_chars",
                meaning = "短便签单次最多 4096 字。"
            });
        }

        string targetPath = NormalizeNoteTargetPath(rawPath, DateTimeOffset.UtcNow, out string normErr);
        if (normErr.Length > 0)
        {
            return ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "note",
                status = "rejected",
                path = rawPath,
                error = normErr,
                meaning = normErr == "note_only_allows_md_txt_json_canvas_use_craft_for_html"
                    ? "note 只用于随手记 .md/.txt/.json/.canvas 短便签；要做 .html/.svg 小玩意请改用 action=\"craft\"。"
                    : "路径被沙盒拒绝：" + normErr
            });
        }

        RoomWriteResult res = room.WriteText(targetPath, content, author: "lilith");
        if (res.Ok)
            NativeEventLog.Trace("room.note", "mod", "lilith", res.RelativePath, $"bytes={res.ByteSize}");
        return ReviewContext.Serialize(new
        {
            source = "lilith_room_airlock",
            action = "note",
            status = res.Status,
            path = res.RelativePath,
            bytes = res.ByteSize,
            error = res.Error,
            meaning = res.Ok
                ? "短便签已记进你的 LilithRoom 沙盒。"
                : "写入被沙盒拒绝：" + res.Error
        });
    }

    private static string ExecuteCraft(
        LilithRoomSandbox room,
        LilithRoomToolArgs args,
        ILilithCraftQueue? craftQueue,
        string sourceContextHint)
    {
        string targetPath = NormalizeCraftTargetPath(args.Path, DateTimeOffset.UtcNow, out string normErr);
        if (normErr.Length > 0)
        {
            return ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "craft",
                status = "rejected",
                path = args.Path,
                error = normErr,
                meaning = "craft 仅支持在 LilithRoom/ 内制作 .html 或 .svg 作品。"
            });
        }
        if (!room.ResolveSafePath(targetPath, forWrite: true, out _, out string safeRel, out string pathErr))
        {
            return ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "craft",
                status = "rejected",
                path = targetPath,
                error = pathErr
            });
        }

        var job = new LilithCraftJobRequest(safeRel, args.Content, sourceContextHint, IsAutonomousIdle: false, args.Width, args.Height);
        LilithCraftEnqueueResult enq = craftQueue != null
            ? craftQueue.Enqueue(job)
            : new LilithCraftEnqueueResult(true, "craft_started", safeRel, "", "");

        if (!enq.Accepted)
        {
            return ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "craft",
                status = enq.Status,
                target_path = safeRel,
                active_job_path = enq.ActiveJobPath,
                reason = enq.Reason,
                meaning = enq.Status == "craft_busy"
                    ? "手头上一件小玩意还在收尾，等那件弄好再起新的；现在先照常聊天。"
                    : "现在暂时腾不出手制作：" + enq.Reason
            });
        }

        NativeEventLog.Trace("room.craft_enqueued", "mod", "lilith", safeRel,
            $"idea_chars={args.Content.Length};size={args.Width}x{args.Height}");
        return ReviewContext.Serialize(new
        {
            source = "lilith_room_airlock",
            action = "craft",
            status = "craft_started",
            target_path = safeRel,
            width = args.Width > 0 ? args.Width : StageAirlockPolicy.DefaultStageWidth,
            height = args.Height > 0 ? args.Height : StageAirlockPolicy.DefaultStageHeight,
            meaning = "已经放进后台慢慢鼓捣了，做好后会通知你；现在直接用自己的语气跟他聊即可，不用提文件名、代码或后台工坊。"
        });
    }
}
