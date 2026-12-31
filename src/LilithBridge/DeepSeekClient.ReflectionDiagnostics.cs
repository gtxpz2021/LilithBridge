using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DeepSeekClient
{
    // Require one complete response, then check each proposal as an indivisible unit.
    // Provenance, persistence and pending consumption remain caller-owned.
    internal async Task<ReflectionLocalOutcome> RunReflectionOutcomeAsync(
        BridgeConfig config, string source, CancellationToken cancellationToken,
        ReflectionDispatch? dispatch)
    {
        var sendObservation = new ReflectionSendObservation();
        if (!config.HasModelConnection || string.IsNullOrWhiteSpace(source))
        {
            TraceReflectionParse(null, "precondition", !config.HasModelConnection
                ? "not_configured" : "no_source", 0, 0, "", null, null);
            return ReflectionLocalOutcome.Capture(sendObservation, null, null, "precondition",
                !config.HasModelConnection ? "not_configured" : "no_source");
        }
        ApiResult? envelope = null;
        string stage = "send", code = "no_completion", exceptionType = "";
        int contentChars = 0, normalizedChars = 0;
        long? jsonLine = null, jsonByte = null;
        string? publicContent = null, parserInput = null;
        ReflectionLocalOutcome Finish(ReflectionResult? result = null) =>
            ReflectionLocalOutcome.Capture(sendObservation, envelope, result, stage, code);
        try
        {
            // These are the sender's real identities, not a second diagnostic
            // request or a correlation inferred from log timing.
            envelope = new ApiResult { ReflectionSend = sendObservation };
            string? text = await SendTextAsync(config, config.ReflectionModel,
                BuildReflectionPrompt(), source, config.ReflectionMaxTokens, 0.2, false,
                cancellationToken, "reflection", reflectionDispatch: dispatch,
                envelopeOverride: envelope, jsonObject: true).ConfigureAwait(false);
            contentChars = envelope.Response.ContentChars;
            if (string.IsNullOrWhiteSpace(text)) return Finish();
            contentChars = text.Length;
            publicContent = text;
            stage = "root";
            parserInput = text;
            normalizedChars = text.Length;
            using JsonDocument doc = ReflectionInput.Parse(text, out var form);
            if (form != "direct") VisitDiagnostics.Emit("ordinary","form_" + form);
            stage = "shape";
            var result = new ReflectionResult { SelectionSnapshot = envelope.SelectionSnapshot };
            string? shapeFailure = ReflectionResponseShape.Read(doc.RootElement, result);
            if (shapeFailure != null) { code = shapeFailure; return Finish(); }
            stage = "summary";
            if (doc.RootElement.TryGetProperty("reflection", out JsonElement reflection)
                && reflection.ValueKind == JsonValueKind.String)
                result.Summary = MemoryStore.Clean(reflection.GetString());
            stage = "thought";
            if (doc.RootElement.TryGetProperty("thought", out JsonElement thought)
                && thought.ValueKind == JsonValueKind.String)
                result.Thought = MemoryStore.Clean(thought.GetString());
            stage = "legacy_memories";
            if (doc.RootElement.TryGetProperty("memories", out JsonElement memories)
                && memories.ValueKind == JsonValueKind.Array)
                ReadMemoryPatchArray(memories, result.Patches);
            code = result.Rejected != RejectedReflectionPart.None ? "parsed_partial"
                : result.Note == null && result.Lesson == null && result.Relationship == null
                ? "parsed_empty" : "parsed_proposal";
            stage = "complete";
            return Finish(result);
        }
        catch (Exception error)
        {
            exceptionType = error.GetType().Name;
            if (error is JsonException jsonError)
            {
                jsonLine = jsonError.LineNumber;
                jsonByte = jsonError.BytePositionInLine;
            }
            code = stage == "send" ? "completion_exception"
                : error is JsonException ? "json_parse_error" : "field_read_error";
            return Finish();
        }
        finally
        {
            TraceReflectionParse(envelope, stage, code, contentChars, normalizedChars,
                exceptionType, jsonLine, jsonByte);
            try
            {
                if (publicContent != null && parserInput != null && code is
                    "json_parse_error" or "field_read_error" or "non_object_prefix" or "empty_after_fence"
                    or "schema_type_error" or "schema_duplicate_field" or "schema_unknown_field")
                {
                    bool sent = envelope?.Response.HttpSendStartedMs != null;
                    ReflectionFailureEvidence.Observe(publicContent, parserInput,
                        sent ? envelope!.RequestId : "", sent ? envelope!.Response.AttemptId : "",
                        stage, code, exceptionType, jsonLine, jsonByte,
                        !string.IsNullOrEmpty(config.ApiKey) && publicContent.Contains(config.ApiKey, StringComparison.Ordinal));
                }
            }
            catch { /* Observation cannot affect parsing, pending or caller. */ }
        }
    }

    private static void TraceReflectionParse(ApiResult? envelope, string stage, string code,
        int contentChars, int normalizedChars, string exceptionType, long? jsonLine, long? jsonByte)
    {
        try
        {
            VisitDiagnostics.Emit("parse",code);
            bool dispatched = envelope?.Response.HttpSendStartedMs != null;
            NativeEventLog.Trace("memory.reflection.parse", "mod", "system", "reflection result classified",
                JsonSerializer.Serialize(new
                {
                    request_id = dispatched ? envelope!.RequestId : "",
                    attempt_id = dispatched ? envelope!.Response.AttemptId : "",
                    link_state = dispatched ? "transport_attempt" : "not_dispatched",
                    stage, code, content_chars = contentChars, normalized_chars = normalizedChars,
                    exception_type = exceptionType, json_line = jsonLine, json_byte = jsonByte
                }));
        }
        catch
        {
            // Diagnostic failure must not change response acceptance or consumption.
        }
    }
}
