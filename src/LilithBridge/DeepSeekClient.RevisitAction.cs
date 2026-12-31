using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DeepSeekClient
{
    internal const string RevisitActionToolName = "revisit_thought";
    // Keep the tool schema completely static so DeepSeek KV prefix cache never
    // invalidates when optional revisit targets appear/disappear between turns.
    private static readonly object StaticRevisitToolDefinition = new
    {
        type = "function", function = new
        {
            name = RevisitActionToolName,
            description = "可选：当本轮上下文末尾明确给出了「可选重访想法」（如 #1、#2）且确有必要时，请求一次后台重访。"
                + "reason 简短说明想回看什么，不写私密推理。未列出可选对象时不要调用。"
                + "返回受理、忙碌或版本变化后继续交流；受理不等于完成，不必等待或插话。每次交流只尝试一次，不自动续想。",
            parameters = new
            {
                type = "object", properties = new
                {
                    target = new { type = "string",
                        description = "本轮上下文末尾列出的短编号，例如 #1。" },
                    reason = new { type = "string", minLength = 1, maxLength = 600 },
                    include_current_message = new { type = "boolean",
                        description = "若要对照玩家本次聊天原话，填 true。省略时只重看旧依据。reason 是重看缘由，不能代替原话。" }
                }, required = new[] { "target", "reason" }, additionalProperties = false
            }
        }
    };

    private static object RevisitActionToolDefinition() => StaticRevisitToolDefinition;

    // In her own time the tool only exists after an intentional, complete
    // read. Do not repeat the note, supply a task, or suggest an outcome.
    private static object QuietRevisitTool(DialogueRequest request)
    {
        var properties = new Dictionary<string, object>
        {
            ["target"] = new { type = "string", @enum = new[] { "#1" }, description = "最近主动读完的那条笔记。" },
            ["reason"] = new { type = "string", minLength = 1, maxLength = 600, description = "简述缘由，随请求保留。不填私密推理。" }
        };
        if (request.LastOpenedExchange != null)
            properties["include_exchange"] = new { type = "boolean", description = "也带上最近一次 back_then 翻出的交谈原话。省略只带旧依据。" };
        return new { type = "function", function = new { name = RevisitActionToolName,
            description = "把这条笔记及依据交给后台重读一次。可留下新版本或收起原页。受理后不用等待。",
            parameters = new { type = "object", properties, required = new[] { "target", "reason" }, additionalProperties = false } } };
    }

    private static ThoughtRevisitChoice? ParseQuietRevisit(string json, ThoughtRevisitTarget[] offered,
        DialogueRequest request, out string error)
    {
        error = "invalid_arguments";
        if (!request.CanRevisitInOwnTime || offered.Length != 1) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object || obj.EnumerateObject().GroupBy(p => p.Name)
                .Any(g => g.Count() != 1 || g.Key is not ("target" or "reason" or "include_exchange"))
                || !obj.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.String || target.GetString() != "#1"
                || !obj.TryGetProperty("reason", out var why) || why.ValueKind != JsonValueKind.String
                || why.GetString() is not { Length: > 0 and <= 600 } reason || string.IsNullOrWhiteSpace(reason)) return null;
            bool include = obj.TryGetProperty("include_exchange", out var add);
            if (include && (request.LastOpenedExchange == null || add.ValueKind is not (JsonValueKind.True or JsonValueKind.False))) return null;
            error = "";
            return new(offered[0].Target, reason) { OwnTime = true,
                ExchangeIds = include && add.GetBoolean() ? request.LastOpenedExchange : null };
        }
        catch (JsonException) { return null; }
    }

    internal static string RevisitActionOfferContext(ThoughtRevisitTarget[] targets, DialogueRequest request)
    {
        if (targets.Length == 0) return "";
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[可选重访想法（供 revisit_thought 引用，target 仅本轮有效，按需选用）]");
        for (int i = 0; i < targets.Length; i++)
        {
            // A #T handle exists only for a complete, visible thought line.
            // Match the exact source version, never the text or the position.
            var target = targets[i];
            string? handle = request.ThoughtSourceHandles.FirstOrDefault(p => p.Value == target.Target).Key;
            sb.Append('#').Append(i + 1).Append(" | ").AppendLine(handle != null
                ? "见 " + handle : RevisitLocatorText(target.VisibleText));
        }
        return sb.ToString().TrimEnd();
    }

    private static string RevisitLocatorText(string text)
    {
        int length = Math.Min(text.Length, 96);
        if (length < text.Length && length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length];
    }

    internal static ThoughtRevisitChoice? ParseRevisitAction(string json, ThoughtRevisitTarget[] offered, out string error)
    {
        error = "invalid_arguments";
        try
        {
            using var document = JsonDocument.Parse(json); var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var props = root.EnumerateObject().ToArray();
            if (props.GroupBy(p => p.Name).Any(g => g.Count() != 1)
                || props.Any(p => p.Name == "include_current_message"
                    ? p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    : p.Value.ValueKind != JsonValueKind.String))
                return null;
            if (!root.TryGetProperty("reason", out var reasonEl)) return null;
            string reason = reasonEl.GetString()!;
            if (string.IsNullOrWhiteSpace(reason) || reason.Length > 600) return null;

            // Preferred single-turn short handle (#1..#N): C# restores full EventId + SHA256.
            bool hasCurrent = root.TryGetProperty("include_current_message", out var current);
            if (props.Length == (hasCurrent ? 3 : 2) && root.TryGetProperty("target", out var targetEl))
            {
                string target = (targetEl.GetString() ?? "").Trim();
                error = "target_not_offered_for_this_http";
                if (!target.StartsWith('#') || !int.TryParse(target[1..], out int index)
                    || index < 1 || index > offered.Length)
                    return null;
                error = ""; return new(offered[index - 1].Target, reason) { IncludeCurrentMessage = hasCurrent && current.GetBoolean() };
            }

            // Legacy compatibility: accept exact (history_ref, version, reason) if directly passed.
            if (props.Length != 3 || props.Any(p => p.Name is not ("history_ref" or "version" or "reason")))
                return null;
            string reference = root.GetProperty("history_ref").GetString()!, version = root.GetProperty("version").GetString()!;
            error = "target_not_offered_for_this_http";
            var matches = offered.Where(t => "note:" + t.Target.EventId == reference && t.Target.Fingerprint == version).ToArray();
            if (matches.Length != 1) return null;
            error = ""; return new(matches[0].Target, reason);
        }
        catch (JsonException) { return null; }
    }

    private static string? ReadRevisitActionCall(string arguments, string id, JsonElement message,
        IReadOnlyList<RejectedToolCall>? extras, ApiResult envelope)
    {
        var request = envelope.DialogueRequest!;
        if (envelope.NativeToolOffer?.RevisitDeclared != true)
            return RejectCompletion(envelope, "rejected_revisit_action", "Thought revisit was not declared for this HTTP");
        var offered = envelope.NativeToolOffer.RevisitTargets ?? Array.Empty<ThoughtRevisitTarget>();
        if (offered.Length == 0)
        {
            if (!request.CanExecuteNativeTool) return RejectCompletion(envelope, "attempt_limit", "No continuation budget remains");
            envelope.PendingNativeCall = new(NativeToolKind.RevisitAction, id, message.Clone(),
                Error: "no_qualified_target_in_current_context", RejectedExtras: extras, Revisit: null);
            envelope.Response.Outcome = "accepted_tool_call_invalid";
            return "";
        }
        var choice = request.IsAutonomousImpulse
            ? ParseQuietRevisit(arguments, offered, request, out string error)
            : ParseRevisitAction(arguments, offered, out error);
        if (!request.CanExecuteNativeTool) return RejectCompletion(envelope, "attempt_limit", "No continuation budget remains");
        envelope.PendingNativeCall = new(NativeToolKind.RevisitAction, id, message.Clone(), Error: error,
            RejectedExtras: extras, Revisit: choice);
        envelope.Response.Outcome = error.Length == 0 ? "accepted_tool_call" : "accepted_tool_call_invalid";
        return "";
    }

    private static async Task<string> ExecuteRevisitAction(DialogueRequest request, PendingNativeCall call, ApiResult response)
    {
        ThoughtRevisitReceipt receipt;
        if (call.Revisit == null || call.Error.Length > 0) receipt = new("not_accepted", call.Error);
        else if (request.RevisitAction == null || !request.CanExecuteNativeTool || !WorkSourcesPermitted(response, request))
            receipt = new("not_accepted", "owner_or_source_changed");
        else
        {
            var permission = CaptureWorkSourcesPermission(response, request);
            // Freeze the reason's actual source footprint before any subsequent HTTP.
            var basis = request.RevisitActionBasis();
            receipt = await request.RevisitAttempt.Run(call.Revisit,
                () => request.RevisitAction(call.Revisit, call.Id, basis, permission)).ConfigureAwait(false);
        }
        return ReviewContext.Serialize(new { status = receipt.Status, reason = receipt.Reason,
            revisit_id = receipt.OperationId, completed = false,
            continuation = request.IsAutonomousImpulse ? "不必等待，也不用开口。" : "继续当前交流；没有自动续想、等待完成或插话" });
    }
}
