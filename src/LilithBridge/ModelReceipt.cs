using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace LilithBridge;

// Only used on an intentional visit to a past exchange. Preserve the
// distinction between the name we asked for and the name on the response.
// Neither identifies a person or gives us access to a host's internal routing.
internal sealed record ModelReceipt(string Requested, string Returned)
{
    private static string Label(string? value)
    {
        if (value is not { Length: > 0 and <= 96 }
            || !value.All(c => c < 128 && (char.IsLetterOrDigit(c) || "-_.".Contains(c)))) return "";
        if (value == LocalInference.Model || value.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("deepseek-", StringComparison.OrdinalIgnoreCase)
            || value.Length > 1 && value[0]=='o' && char.IsDigit(value[1])) return value;
        return "";
    }

    internal static ModelReceipt? Make(string? requested, string? returned)
    {
        string a = Label(requested), b = Label(returned);
        return a.Length + b.Length > 0 ? new(a, b) : null;
    }

    internal static ModelReceipt? Capture(ApiResult reply)
    {
        if (reply.IsLocalFallback || reply.DialogueRequest?.RequestConfig.InterventionInquiryEnabled != true)
            return null;
        return Make(reply.Response.RequestedModel, reply.Response.ResponseModel);
    }

    internal static string? Selected(BridgeConfig config) =>
        config.InterventionInquiryEnabled ? Make(config.Model, "")?.Requested : null;

    internal string Description(string occasion = "当时那句旧答")
    {
        if (Returned == Requested) return $"{occasion}，请求和回执都是 {Returned}。";
        if (Returned.Length == 0) return $"{occasion}只查到请求选了 {Requested}。";
        if (Requested.Length == 0) return $"{occasion}只查到回执写着 {Returned}。";
        return $"{occasion}，请求选了 {Requested}，回执写着 {Returned}。";
    }

    // Old archives have no model field. A request can have many attempts
    // (including tool calls). Match the exact pair and the originating user
    // event, in the same profile. Only labels leave this method.
    internal static ModelReceipt? ForReply(GeneratedReplySnapshot source, string root,
        BridgeConfig config, CancellationToken token)
    {
        if (!config.InterventionInquiryEnabled) return null;
        if (source.ReadMetadata.Model is {} saved) return Make(saved.Requested, saved.Returned);
        if (!config.TraceEnabled || source.RequestId.Length == 0 || source.AttemptId.Length == 0
            || source.SourceUserId.Length == 0) return null;
        string folder = Path.Combine(root,"telemetry");
        try
        {
            if (!Directory.Exists(folder) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return null;
            foreach (string suffix in new[] { "", ".old" })
            {
                token.ThrowIfCancellationRequested();
                var file = new FileInfo(Path.Combine(folder, "v4-native-events.jsonl" + suffix));
                if (!file.Exists || file.Length > 10 * 1024 * 1024
                    || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is {} line)
                {
                    token.ThrowIfCancellationRequested();
                    if (line.Length > 50000 || !line.Contains(source.AttemptId, StringComparison.Ordinal)
                        || !line.Contains("model.response", StringComparison.Ordinal)) continue;
                    try
                    {
                        using var row = JsonDocument.Parse(line);
                        var e = row.RootElement;
                        if (Text(e, "kind") != "model.response" || Text(e, "source") != "api") continue;
                        using var fields = JsonDocument.Parse(Text(e, "details"));
                        var d = fields.RootElement;
                        if (Text(d, "request_kind") == "main" && Text(d, "request_id") == source.RequestId
                            && Text(d, "attempt_id") == source.AttemptId && Text(d, "source_user_event_id") == source.SourceUserId)
                            return Make(Text(d, "requested_model"), Text(d, "response_model"));
                    }
                    catch (JsonException) { }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private static string Text(JsonElement j,string key) =>
        j.ValueKind == JsonValueKind.Object && j.TryGetProperty(key,out var v)
        && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
