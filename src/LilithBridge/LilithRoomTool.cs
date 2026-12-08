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
    string Prelude);

internal sealed record LilithCraftJobRequest(
    string TargetPath,
    string Idea,
    string SourceContextHint,
    bool IsAutonomousIdle = false);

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
            description = "操作你的沙盒小房间 LilithRoom/：inspect 查看文件清单、读取文本/草稿或亲眼看玩家放进房间的图片；note 随手写短便签或剪报批注（<=4096字，仅 .md/.txt/.json/.canvas）；present 把房间里现成的 .html/.svg 作品端上桌角微舞台浮窗（不抢焦点，drafts/ 草稿须先 inspect 过目）；craft 提出鬼点子交由后台工坊异步制作或改版 .html/.svg 小玩意（毫秒返回不卡对话，做好后通知你）。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    action = new
                    {
                        type = "string",
                        @enum = new[] { "inspect", "note", "present", "craft" },
                        description = "动作：inspect（看清单/读文本/看图）、note（写短便签）、present（端上桌角浮窗）、craft（后台异步制作/改版小玩意）"
                    },
                    path = new
                    {
                        type = "string",
                        description = "可选，LilithRoom/ 内相对路径（如 creations/clock.html、notes/jotting.md、cat.png）；inspect 留空时列目录，note/craft 留空时自动生成路径"
                    },
                    content = new
                    {
                        type = "string",
                        description = "note 时为短便签正文（<=4096字）；craft 时为想做的玩具/卡片的鬼点子、交互细节与视觉风格描述（1..600字）"
                    },
                    title = new
                    {
                        type = "string",
                        description = "可选，present 时浮窗小标题（<=32字）"
                    },
                    prelude = new
                    {
                        type = "string",
                        description = "可选，craft 时先对玩家搭的一句短话（<=40字）；若你已在同轮正文先开口则无需填写"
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
            if (action is not ("inspect" or "note" or "present" or "craft"))
            {
                error = "action must be inspect, note, present or craft";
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

            args = new LilithRoomToolArgs(action, path, content, title, prelude);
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

    public static async Task<(string Receipt, VisionImage? Image)> ExecuteAsync(
        LilithRoomSandbox room,
        LilithRoomToolArgs args,
        bool allowsImages,
        Func<string, string, CancellationToken, Task<(string Receipt, VisionImage? Preview)>>? presentAsync,
        ILilithCraftQueue? craftQueue,
        string sourceContextHint,
        CancellationToken token)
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
                return await presentAsync(args.Path, args.Title, token).ConfigureAwait(false);

            case "craft":
                return (ExecuteCraft(room, args, craftQueue, sourceContextHint), null);

            default:
                return (ReviewContext.Serialize(new
                {
                    source = "lilith_room_airlock",
                    status = "invalid_arguments",
                    reason = "unknown_action"
                }), null);
        }
    }

    private static (string Receipt, VisionImage? Image) ExecuteInspect(
        LilithRoomSandbox room, string path, bool allowsImages)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            var files = room.ListFiles();
            return (ReviewContext.Serialize(new
            {
                source = "lilith_room_airlock",
                action = "inspect",
                status = "listed",
                files,
                meaning = "以上是你小房间 LilithRoom/ 当前的文件清单。"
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

        var job = new LilithCraftJobRequest(safeRel, args.Content, sourceContextHint, IsAutonomousIdle: false);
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
                    ? $"后台工坊正在收尾另一件小玩意（{enq.ActiveJobPath}），等这件做好再起新的；现在先正常陪他聊。"
                    : "后台工坊当前不可用：" + enq.Reason
            });
        }

        NativeEventLog.Trace("room.craft_enqueued", "mod", "lilith", safeRel, $"idea_chars={args.Content.Length}");
        return ReviewContext.Serialize(new
        {
            source = "lilith_room_airlock",
            action = "craft",
            status = "craft_started",
            target_path = safeRel,
            meaning = "已交由后台开始鼓捣，做好后会通知你；现在先自然跟他说一句即可，不需要在对话里手写代码。"
        });
    }
}
