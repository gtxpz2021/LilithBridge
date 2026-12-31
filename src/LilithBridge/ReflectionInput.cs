using System;
using System.Text.Json;

namespace LilithBridge;

// Only an entire response with exactly one object. Keep every property, even
// duplicates: the consuming protocol owns key, shape and authority checks.
internal static class ReflectionInput
{
    internal static bool SingleReference(JsonElement value)
        => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } id && id == id.Trim();

    internal static JsonDocument Parse(string raw, out string form)
    {
        form = "direct";
        var body = raw.Trim();
        if (body.StartsWith("\uFEFF", StringComparison.Ordinal))
        {
            body = body[1..].TrimStart();
            form = "normalized";
        }
        if (body.StartsWith("```", StringComparison.Ordinal))
        {
            int line = body.IndexOf('\n');
            if (line < 3 || line + 4 > body.Length || !body.EndsWith("```", StringComparison.Ordinal))
                throw new JsonException();
            string tag = body[3..line].Trim();
            if (tag.Length != 0 && !tag.Equals("json", StringComparison.OrdinalIgnoreCase))
                throw new JsonException();
            body = body[(line+1)..^3].Trim();
            form = "fenced";
        }
        JsonDocument? doc = null;
        try
        {
            try { doc = JsonDocument.Parse(body); }
            catch (JsonException)
            {
                doc = JsonDocument.Parse(body,new JsonDocumentOptions { AllowTrailingCommas = true });
                form = "normalized";
            }
            var root = doc.RootElement;
            // No recursive unwrapping, prefix salvage or picking one of many.
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 1)
            {
                form = "single_object";
                var item = root[0].GetRawText();
                doc.Dispose();
                doc = JsonDocument.Parse(item,new JsonDocumentOptions { AllowTrailingCommas = true });
            }
            else if (root.ValueKind == JsonValueKind.String)
            {
                form = "encoded_object";
                var item = root.GetString()!;
                doc.Dispose();
                doc = JsonDocument.Parse(item,new JsonDocumentOptions { AllowTrailingCommas = true });
            }
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            CheckStrings(doc.RootElement);
            var result = doc;
            doc = null;
            return result;
        }
        catch (InvalidOperationException) { throw new JsonException(); }
        finally { doc?.Dispose(); }
    }

    // System.Text.Json can defer validation of escaped surrogate pairs until
    // GetString or Name. Reject unreadable strings before proposals are split.
    private static void CheckStrings(JsonElement item)
    {
        switch (item.ValueKind)
        {
            case JsonValueKind.String: _ = item.GetString(); break;
            case JsonValueKind.Object:
                foreach (var p in item.EnumerateObject()) { _ = p.Name; CheckStrings(p.Value); }
                break;
            case JsonValueKind.Array:
                foreach (var child in item.EnumerateArray()) CheckStrings(child);
                break;
        }
    }
}
