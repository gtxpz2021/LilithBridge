using System;
using System.Linq;

namespace LilithBridge;

// Functions are snapshots of runnable source, never handles to files at
// execution time. The existing Worker evaluates this single static program.
// No eval, host callbacks, recursively loaded catalog or injected input text.
internal sealed record CellModule(string Reference, string Source)
{
    internal static bool Valid(CellModule[]? parts, Func<string, bool> allowed)
    {
        if (parts == null) return true;
        if (parts.Length is 0 or > 8) return false;
        int n = 0;
        foreach (var part in parts)
            if (part is not { Reference.Length: > 0 and <= 256, Source.Length: > 0 and <= 128000 }
                || (n += part.Source.Length) > 128000 || !allowed(part.Reference) || !allowed(part.Source)) return false;
        return true;
    }

    internal static string Body(string main, CellModule[]? parts)
    {
        if (parts == null) return main;
        var functions = string.Join(",\n", parts.Select(m =>
            "async (files = [], args = {}) => {\n" + m.Source + "\n}"));
        // Each function owns its lexical dependencies. A program can return
        // any JS value to the caller before the normal result conversion.
        return "return (async (use) => {\n" + main + "\n})([\n" + functions + "\n]);";
    }
}