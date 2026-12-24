using System;
using System.Text;
using System.Text.Json;

namespace LilithBridge;

// An inline photo is still part of the wire (including the user's outbound
// cap). Base64 carried in a typed image slot is not a page of history. Text
// quoted by a person or a file, even a data: URL, is always counted in full.
internal static class HistoryBudget
{
    internal static long Charge(string json, long? wireBytes = null)
    {
        long bytes = wireBytes ?? Encoding.UTF8.GetByteCount(json);
        if (json.IndexOf("data:image/", StringComparison.Ordinal) < 0) return bytes;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("messages", out var messages)
                && !root.TryGetProperty("input", out messages)) return bytes;
            long images = 0;
            foreach (var entry in messages.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("content", out var parts)
                    && !entry.TryGetProperty("output", out parts)) continue;
                if (parts.ValueKind != JsonValueKind.Array) continue;
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object
                        || !part.TryGetProperty("type", out var type)
                        || !part.TryGetProperty("image_url", out var image)) continue;
                    if (type.GetString() == "image_url")
                    {
                        if (!image.TryGetProperty("url", out image)) continue;
                    }
                    else if (type.GetString() != "input_image") continue;
                    if (image.ValueKind != JsonValueKind.String) continue;
                    // Wire encoders may escape '+' as \u002B. Measure its
                    // serialized representation. Retain the MIME header.
                    string raw = image.GetRawText();
                    int prefix = raw.IndexOf(";base64,", StringComparison.Ordinal);
                    if (prefix is > 11 and < 64 && raw.StartsWith("\"data:image/", StringComparison.Ordinal))
                        images += raw.Length - (prefix + 8) - 1;
                }
            }
            return images > 0 && images < bytes ? bytes - images : bytes;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return bytes; }
    }
}
