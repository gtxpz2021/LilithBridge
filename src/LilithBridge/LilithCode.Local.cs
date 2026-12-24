using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LilithBridge;

internal static partial class LilithCode
{
    // Local providers may send a scalar XML parameter in place of the
    // declared array. Decode only arguments of a real native call. The
    // regular parser still decides whether the operation exists.
    private static bool PictureReference(string key) => key=="#attachment"
        || key.StartsWith("#made",StringComparison.Ordinal) || key.StartsWith("#point",StringComparison.Ordinal)
        || key.StartsWith("out/",StringComparison.Ordinal) && key.EndsWith(".png",StringComparison.OrdinalIgnoreCase);

    internal static CellCall? LocalCall(string arguments, out string issue)
    {
        var parsed = Parse(arguments,out issue);
        if (parsed != null || arguments.Length > 180000) return parsed;
        try
        {
            if (JsonNode.Parse(arguments,documentOptions:new JsonDocumentOptions{MaxDepth=16}) is not JsonObject obj)
                return null;
            string action = obj["action"]?.ToString() ?? "";
            string note = "";
            bool changed = false;
            foreach (string key in new[]{"inputs","imports","examples","edits","args"})
            {
                if (obj[key] is not JsonValue value || !value.TryGetValue<string>(out var text)) continue;
                if (text.StartsWith("[",StringComparison.Ordinal) || text.StartsWith("{",StringComparison.Ordinal))
                {
                    var decoded = JsonNode.Parse(text, documentOptions:new JsonDocumentOptions{MaxDepth=15});
                    if (decoded is JsonArray && key != "args" || decoded is JsonObject && key == "args")
                    { obj[key]=decoded;changed=true; }
                }
                else if (key == "inputs" && text.StartsWith("#",StringComparison.Ordinal)
                    && text.Length <= 128 && !text.Any(char.IsWhiteSpace) && text.IndexOfAny(new[]{',','，','、','[',']'})<0)
                {
                    obj[key]=new JsonArray(JsonValue.Create(text));changed=true;
                }
            }
            // With a handwritten program the name of a delivered picture
            // can be used as its subject. Preserve the ordered inputs when
            // they explicitly include that very picture. Never drop an
            // unrelated command or an edit intended for its source.
            if (action == "run" && obj["code"] is JsonValue script && script.TryGetValue<string>(out var body)
                && !string.IsNullOrWhiteSpace(body) && obj["command"] is JsonValue field
                && field.TryGetValue<string>(out var item) && PictureReference(item)
                && !obj.ContainsKey("find") && !obj.ContainsKey("replace") && !obj.ContainsKey("edits"))
            {
                if (obj["inputs"] == null || obj["inputs"] is JsonArray { Count: 0 })
                    obj["inputs"] = new JsonArray(JsonValue.Create(item));
                if (obj["inputs"] is JsonArray inputs && inputs.Any(i=>i?.ToString() == item))
                { obj.Remove("command"); changed=true; }
            }
            if (changed && Parse(obj.ToJsonString(ReviewContext.Json),out issue) is { } fixedCall)
                return fixedCall;
            string reason = "other";
            if (action == "run" && obj["code"] != null && obj["command"] != null)
            {
                reason = "two_programs";
                note = "这次写了 code 就不用 command。要用哪件原料，放在 inputs 里。";
            }
            else if (action == "keep")
            {
                reason = "keep";
                note = "要交出去，keep 只需刚才的 result_ref 和带扩展名的 output 文件名。";
            }
            else if (action == "read")
            {
                reason = "read";
                note = "read 只要在 command 里放一个编号或名字。";
            }
            else if (action == "run")
            {
                reason = obj.ContainsKey("result_ref") ? "early_ref" : obj["note"] != null ? "note"
                    : obj["inputs"] is JsonValue ? "input_type" : obj["args"] is JsonValue ? "arg_type" : "run";
                note = "从头动手，run 只需 code 和用到的 inputs 数组。程序里用 files[0] 取第一件。先 return 结果。";
            }
            // Diagnostic categories never include source text, arguments or filenames.
            NativeEventLog.Trace("workbench.argument_shape","mod","system","local",reason);
            if (note.Length>0) issue = note;
        }
        catch (Exception e) when(e is JsonException or ArgumentException or InvalidOperationException) { }
        return null;
    }
}
