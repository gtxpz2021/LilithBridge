using System;

namespace LilithBridge;

// A bounded view never becomes the source for a subsequent input, edit,
// delivery or manuscript. Offsets match JS string indexing (UTF-16).
internal sealed record CellPreview(string Text, object? Window)
{
    internal static CellPreview Of(string text, int? offset = null)
    {
        const int capacity = 6000;
        if (text.Length <= capacity && offset == null) return new(text, null);
        int At(int index) => index > 0 && index < text.Length && char.IsLowSurrogate(text[index])
            && char.IsHighSurrogate(text[index - 1]) ? index - 1 : index;
        int from = At(Math.Min(text.Length, offset ?? 0));
        int end = At(Math.Min(text.Length, from + (offset == null ? 4200 : capacity)));
        int? last = offset == null ? At(text.Length - 1800) : null;
        return new(text.Substring(from, end - from), new
        {
            characters = text.Length, offset = from, end_exclusive = end,
            next_offset = end < text.Length ? (int?)end : null, tail_offset = last,
            tail = last is { } i ? text.Substring(i) : null,
            view = "UTF-16 位置。末尾为另附片段。read 可指定 offset 续读，运行和留存使用完整原件。"
        });
    }
}
