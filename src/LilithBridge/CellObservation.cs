using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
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
            first_send = owner.FirstSendWait(),
            p.History, p.RecallBoundary, p.Recall, p.ClaimRecords, b1 = p.Continuity, persona = p.Words?.Persona,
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

    // A missing status or a ws_* failure alone says nothing about the route.
    // Retain only fixed labels; never copy the transport object or raw outcome.
    private static (string Via, string Result) Classify(JsonElement d, int? status, string state)
    {
        bool http = status is >= 100 and <= 599 || Number(d, "http_send_started_ms").HasValue;
        string via = http ? "http" : "unknown";
        if (d.TryGetProperty("turn_transport", out var t) && t.ValueKind == JsonValueKind.Object
            && Value(t, "route") == "websocket")
        {
            if (http || status is > 0 || !t.TryGetProperty("websocket", out var ws) || ws.ValueKind != JsonValueKind.Object
                || Number(ws, "connection_packet") is not > 0 || Value(ws, "mode") is not ("1" or "after_tool")
                || Value(ws, "send_state") is not ("not_sent" or "started_or_unknown" or "local_send_complete"))
                return ("unknown", "unknown");
            via = "websocket";
            if (state is "accepted" or "accepted_tool_call" && Value(ws, "send_state") != "local_send_complete")
                return (via, "unknown");
        }
        return (via, state switch
        {
            "accepted" or "accepted_without_finish_reason" => "reply_accepted",
            "accepted_tool_call" => "tool_accepted",
            "cancelled" or "ws_cancelled" => "cancelled",
            "accepted_tool_call_invalid" or "accepted_tool_call_batch_rejected" or "accepted_tool_call_not_executed"
                or "accepted_tool_call_limit" or "rejected_tool_request" or "authorization_revoked" or "selection_changed"
                or "source_permission_changed" or "recall_source_changed" or "ws_duplicate_call" => "rejected",
            "http_error" or "timeout" or "response_error" or "transport_error" or "invalid_response"
                or "invalid_tool_response" or "invalid_json" or "rejected_finish_reason" or "private_markup_in_content"
                or "openai_stream_error" or "chatgpt_incomplete" or "chatgpt_usage_limit" or "openai_rate_limit"
                or "ws_handshake" or "ws_proxy" or "ws_tls" or "ws_send" or "ws_read" or "ws_closed" or "ws_error"
                or "ws_unknown_event" or "ws_invalid_event" or "ws_terminal" or "ws_order" or "ws_sequence"
                or "ws_binding" or "ws_model" or "ws_duplicate" or "ws_control" or "ws_limit" or "ws_binary" => "failed",
            _ => "unknown"
        });
    }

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
        var signals = new List<(string Via, string Result)>();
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
                var signal = Classify(d, status, state);
                signals.Add(signal);
                if (phase == "not_sent") beforeSend++;
                else if (!(status > 0) && signal.Via != "websocket") noStatus++;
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
        object summary = new
        {
            scope = "本轮以前能查到的主模型请求尝试，不含本轮。工具被拒与 HTTP 发送前中断是两件事。实际展示、未送达轮数和根因不在此表。",
            attempts = rows.Count, followups = continuations, not_sent = beforeSend,
            other_no_http_status = noStatus, http_error_status = httpErrors
        };
        if (signals.Any(s => s.Via == "websocket"))
        {
            object Counts(string via)
            {
                var set = signals.Where(s => s.Via == via).ToArray();
                return new
                {
                    attempts = set.Length, reply_accepted = set.Count(s => s.Result == "reply_accepted"),
                    tool_accepted = set.Count(s => s.Result == "tool_accepted"), rejected = set.Count(s => s.Result == "rejected"),
                    failed = set.Count(s => s.Result == "failed"), cancelled = set.Count(s => s.Result == "cancelled"),
                    unknown = set.Count(s => s.Result == "unknown")
                };
            }
            summary = new
            {
                scope = "本轮以前的主模型尝试，按每次接收结果统计。WebSocket 不适用 HTTP 状态。无状态不能推断失败。回复接纳不证明展示，工具请求接纳不证明执行。拒绝含未执行的工具请求。未发是另计的阶段，未送达轮数和根因未知。",
                attempts = rows.Count, followups = continuations, not_sent = beforeSend,
                other_no_http_status = noStatus, http_error_status = httpErrors,
                by_transport = new { websocket = Counts("websocket"), http = Counts("http"), unknown = Counts("unknown") }
            };
            signals.Reverse();
            for (int i = 0; i < rows.Count; ++i)
            {
                var row = JsonSerializer.SerializeToNode(rows[i], ReviewContext.Json)!.AsObject();
                row["transport"] = signals[i].Via;
                row["result"] = signals[i].Result;
                if (signals[i].Via == "websocket") row["status"] = null;
                rows[i] = row;
            }
        }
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

// A live, one-use anchor. Do not reconstruct it from history, which may be
// reused across failed submissions, or from the end timestamp of an API event.
internal sealed record PlayerSubmission(MemoryStore Store, string Session, string User, long Tick, DateTimeOffset Utc)
{
    internal static PlayerSubmission? Start(MemoryStore store, MemoryTurn? turn) =>
        turn is { Role: "user", Origin: "user", DeliveryState: "received", EventId.Length: > 0, SessionId.Length: > 0 }
            && turn.SessionId == store.ReviewSessionIdentity
            ? new(store, turn.SessionId, turn.EventId, Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow) : null;
}

internal sealed partial class DialogueRequest
{
    internal PlayerSubmission? Submission;
    private sealed record FirstSend(PlayerSubmission Start, DateTimeOffset Utc, long TotalMs, long AttemptMs);
    private FirstSend? _firstSend;

    private bool OwnsSubmission(PlayerSubmission start) => CanInspectInterventions && SharedTurn == null
        && start.User == UserEventId && start.Session == ReviewSessionIdentity
        && ReferenceEquals(start.Store, ReviewStore) && start.Store.ReviewSessionIdentity == start.Session;

    internal void ObserveFirstSend(ApiResult packet, string purpose, long preparationMs)
    {
        // Consume at the first local MAIN marker, even if transport then fails.
        // An unverified first marker cannot be replaced by a later continuation.
        var start = Interlocked.Exchange(ref Submission, null);
        if (start == null || purpose != "dialogue" || !OwnsSubmission(start)
            || packet.RequestId != Id || packet.SourceUserEventId != UserEventId
            || packet.Response.RecoveryAttempt != 0) return;
        long elapsed = (long)((Stopwatch.GetTimestamp() - start.Tick) * 1000d / Stopwatch.Frequency);
        if (preparationMs >= 0 && elapsed >= preparationMs)
            _firstSend = new(start, DateTimeOffset.UtcNow, elapsed, preparationMs);
    }

    private FirstSend? CurrentFirstSend => _firstSend is { } first && OwnsSubmission(first.Start) ? first : null;
    internal bool HasFirstSendWait => CurrentFirstSend != null;
    internal object? FirstSendWait()
    {
        if (CurrentFirstSend is not { } first) return null;
        return new
        {
            basis = "从对方这次提交到本机首次标记发送，单位毫秒。总耗时已含本次尝试的发送准备。未计回复和显示，不知道对方何时看到。",
            submitted_local = first.Start.Utc.ToLocalTime(), marked_local = first.Utc.ToLocalTime(),
            total_ms = first.TotalMs, included_preparation_ms = first.AttemptMs
        };
    }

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
