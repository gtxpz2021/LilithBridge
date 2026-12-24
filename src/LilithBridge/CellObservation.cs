using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LilithBridge;

// A view, never a log reader for programs. Reconstruct a small typed table
// from existing transport observations. No free strings from disk, file paths,
// request ids, messages, system prompts, model reasoning or raw exceptions.
internal static class CellObservation
{
    // The same small view is readable as prose or as a program input. It
    // describes opportunities, never the contents of a page or a player's intent.
    internal static object? Occasion(DialogueRequest owner)
    {
        if (!owner.CanObserveTurn) return null;
        bool leave = owner.CanLeaveLine;
        bool slot = leave && owner.LineAtStart != null;
        bool quiet = slot && owner.RequestConfig.EmbodiedIdleLifeEnabled;
        bool transfer = leave && owner.CanDeferQuiet;
        return new
        {
            basis = "查阅时的入口和已提出的动作，执行仍看权限与回执。独处机会由程序择时，不表示对方此刻想互动。",
            source = owner.IsAutonomousImpulse
                ? owner.LineAtStart?.Value?.When == "quiet" ? "own_note" : "program"
                : owner.UserEventId.Length > 0 ? "dialogue" : "other",
            design = "保存、再看、邀请对方参与分开处理。可以留下一件东西而不定时，也可以改动让它再出现的场合。",
            can = new
            {
                next_exchange = slot, quiet, topic = owner.CanWriteFuture && owner.Future == null,
                move_quiet_to_topic = transfer, read_kept = owner.KeptEdition != null,
                my_pages = owner.CanSeekFuture, write_draft = owner.CanUseEncounterText,
                share_draft = owner.CanHandOverPage, present_choices = owner.PresentChoicesHandler != null
            },
            on_topic = "从独处转给话题时，用你写的场合和后来的发言比对，可能漏掉或认错。相近时只给翻页入口，未替你决定要谈。",
            pending = new { private_line = owner.StagedLine != null, player_choices = owner.StagedChoicePlan != null },
            audience = "存稿与留话私存。气泡、递稿和选项是给对方的。留空台词不会撤回已安排的弹窗。"
        };
    }

    internal static CellInput? Turn(DialogueRequest owner)
    {
        if (!owner.CanObserveTurn || owner.OfferedPresentation is not { } p) return null;
        return new("#turn", ReviewContext.Serialize(new
        {
            basis = "发起本次操作时已装入的基础材料计数。未含工具回执或新输入。送入不代表采用，引用可指向相同正文。",
            p.History, p.RecallBoundary, p.Recall, b1 = p.Continuity, persona = p.Words?.Persona,
            p.EncounterNotice, p.Arranged, p.LegacyShaping, p.DepthAnchor, p.EverydayStyle,
            occasion = Occasion(owner)
        }));
    }

    private static int? Number(JsonElement json, string name) =>
        json.TryGetProperty(name, out var f) && f.ValueKind == JsonValueKind.Number && f.TryGetInt32(out int n) && n >= 0 ? n : null;
    private static string Value(JsonElement json, string name) =>
        json.TryGetProperty(name, out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() ?? "" : "";

    private static string? Tool(string label) =>
        Enum.TryParse<NativeToolKind>(label, out var tool) && tool.ToString() == label
        && Enum.IsDefined(typeof(NativeToolKind), tool) ? label : null;

    internal sealed record Activity(CellInput Table, object Summary);
    internal static CellInput? Recent(string root, DialogueRequest owner) => owner.RecentAttempts(root)?.Table;

    internal static Activity? Read(string root, DialogueRequest owner)
    {
        if (!owner.RequestConfig.InterventionInquiryEnabled || !owner.RequestConfig.TraceEnabled) return null;
        string dir = Path.Combine(root, "telemetry");
        var f = new FileInfo(Path.Combine(dir, "v4-native-events.jsonl"));
        if (!f.Exists || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0
            || (f.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        // Read only complete rows from a bounded tail. Keep the table stable
        // for the whole turn, even as the model makes further calls.
        using var stream = f.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long end = stream.Length, start = Math.Max(0, end - 1536 * 1024);
        stream.Seek(start, SeekOrigin.Begin);
        byte[] bytes = new byte[end - start];
        int n = 0, got;
        while (n < bytes.Length && (got = stream.Read(bytes, n, bytes.Length - n)) > 0) n += got;
        var lines = Encoding.UTF8.GetString(bytes, 0, n).Split('\n');
        var rows = new List<object>();
        var groups = new Dictionary<string, int>(StringComparer.Ordinal);
        int beforeSend = 0, noStatus = 0, httpErrors = 0, continuations = 0;
        for (int i = lines.Length - 2; i >= (start == 0 ? 0 : 1) && rows.Count < 64; --i)
        {
            var line = lines[i].TrimStart('\uFEFF');
            if (line.Length > 50000 || !line.Contains("model.response", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                if (e.ValueKind != JsonValueKind.Object || Value(e, "kind") != "model.response" || Value(e, "source") != "api"
                    || !DateTimeOffset.TryParse(Value(e, "ts"), out var at)) continue;
                using var inner = JsonDocument.Parse(Value(e, "details"));
                var d = inner.RootElement;
                if (d.ValueKind != JsonValueKind.Object || Value(d, "request_kind") != "main") continue;
                string id = Value(d, "request_id");
                if (id == owner.Id) continue;
                string reason = Value(d, "request_purpose");
                if (reason is not ("dialogue" or "dialogue:tool" or "proactive" or "proactive:tool")) continue;
                if (!groups.TryGetValue(id, out int group)) groups[id] = group = groups.Count + 1;
                string state = Value(d, "outcome");
                string phase = Value(d, "response_phase");
                string asked = Value(d, "requested_tool");
                var limit = Number(d, "max_output_tokens");
                int? status = Number(d, "http_status");
                if (phase == "not_sent") beforeSend++;
                else if (!(status > 0)) noStatus++;
                else if (status >= 400) httpErrors++;
                bool followup = reason.EndsWith(":tool", StringComparison.Ordinal);
                if (followup) continuations++;
                rows.Add(new
                {
                    group = id.Length == 0 ? (int?)null : group,
                    at = at.ToUniversalTime(), started_at = DateTimeOffset.TryParse(Value(d, "attempt_started_utc"), out var began)
                        ? began.ToUniversalTime() : (DateTimeOffset?)null,
                    proactive = reason.StartsWith("proactive", StringComparison.Ordinal),
                    followup, status,
                    phase = phase is "not_sent" or "sending_headers" or "headers_received" or "reading_body"
                        or "validating_body" or "complete" ? phase : null,
                    outcome = state is "accepted" or "accepted_tool_call" or "accepted_tool_call_invalid"
                        or "accepted_tool_call_batch_rejected" or "accepted_tool_call_not_executed" or "accepted_tool_call_limit" or "http_error"
                        or "private_markup_in_content" or "timeout" or "response_error" or "rejected_finish_reason"
                        or "transport_error" or "not_sent" or "cancelled" or "invalid_response" ? state : "other",
                    requested_tool = Tool(asked), paired_tool = Tool(Value(d, "paired_tool")),
                    ms = Number(d, "latency_ms"), prompt = Number(d, "prompt_tokens"), generated = Number(d, "completion_tokens"),
                    output_limit = limit > 0 ? limit : null, configured_budget = Number(d, "dialogue_snapshot_budget")
                });
            }
            catch (JsonException) { }
        }
        if (rows.Count == 0) return null;
        rows.Reverse();
        var summary = new
        {
            scope = "本轮以前能查到的主模型请求尝试，不含本轮。工具被拒与 HTTP 发送前中断是两件事。实际展示、未送达轮数和根因不在此表。",
            attempts = rows.Count, followups = continuations, not_sent = beforeSend,
            other_no_http_status = noStatus, http_error_status = httpErrors
        };
        return new(new CellInput("#activity", ReviewContext.Serialize(new
        {
            basis = "从旧到新。group 相同属同一轮，followup 是工具续轮。phase=not_sent 表示发送前中断。工具请求不证明执行，accepted 不证明展示。日志可截尾，空值未知。",
            columns = new
            {
                at = "这次尝试结束后记下响应事件的时刻 UTC，已包含这次耗时。相邻事件间隔不能确定人在等或正在线。",
                started_at = "这次尝试开始计时的时刻 UTC，旧日志未记录。",
                ms = "这一次耗时，毫秒。各段相加只算请求用时，未计段间工具操作、准备材料或展示。",
                generated = "输出 token 数，含推理，不是字数", prompt = "输入 token 数"
            },
            summary, attempts = rows
        })), summary);
    }
}

internal sealed partial class DialogueRequest
{
    // Both the factual inquiry and any program read the same frozen observation.
    private CellObservation.Activity? _lastAttempts;
    private bool _observedAttempts;
    internal CellObservation.Activity? RecentAttempts(string root)
    {
        if (IsCancelled || !RequestConfig.TraceEnabled || !RequestConfig.InterventionInquiryEnabled) return null;
        if (!_observedAttempts)
        {
            try { _lastAttempts = CellObservation.Read(root, this); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            _observedAttempts = true;
        }
        return _lastAttempts;
    }

    internal DialoguePresentation? OfferedPresentation { get; set; }
}
