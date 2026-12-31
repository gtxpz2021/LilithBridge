using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace LilithBridge;

// This is the same projection for the model and for a script inspecting a
// directory. No arguments, source bodies or re-openable history capabilities.
internal sealed record CellMethodLead(string command, string note, int examples)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? accepts { get; init; }
}
// Optional word hits for saved programs. Keep them separate from both
// complete literal matches and suggestions by meaning. The directory
// conveys neither code, past arguments nor an execution capability.
internal sealed record CellNameLead(string command, string[] matched, string note, bool had_args, string result);
internal sealed record CellCatalogue(object[] inputs, object[] results, object[] references,
    object[] set_aside, string[] commands, object[] methods, string query, int offset, int? next_offset, int inputs_total)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CellMethodLead[]? by_purpose { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CellNameLead[]? by_words { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? other_recent_results { get; init; }
}

internal sealed partial class CellFiles
{
    private IEnumerable<FileInfo> VisibleFiles(string sub) => Recent(sub)
        .Where(f=>Aside.Count==0 || !Aside.Contains(sub==Library ? Path.GetFileNameWithoutExtension(f.Name)
            : (sub==Inbox?"in/":sub==Results?"out/":sub==Reference?"ref/":"shelf/")+f.Name))
        .Where(f => sub == Library
        ? f.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase) && f.Length <= MaxInputBytes
            && IsLabel(Path.GetFileNameWithoutExtension(f.Name)) && !f.Name.StartsWith("#", StringComparison.Ordinal)
        : IsText(f.Name) && f.Length <= MaxInputBytes || IsPicture(f.Name) && f.Length <= ChatAttachmentLoader.MaxImageFileBytes);

    // Only when she asks to look around. Names are the same public directory
    // entries as in list. No document is opened and a name isn't a handle.
    internal object? InboxView()
    {
        var inputs = VisibleFiles(Inbox).ToArray();
        return inputs.Length == 0 ? null : new
        {
            directory = "工作台/放入", inputs_total = inputs.Length,
            first = inputs.Take(4).Select(f => "in/" + f.Name).ToArray(), access = "lilith_code list / read"
        };
    }

    // Advance by position in each folder, never by number of matches. A sparse
    // search can therefore continue even when a whole page returned no hits.
    internal CellCatalogue Catalogue(string query, int offset, CancellationToken token, List<CellMethodLead>? other = null)
    {
        const int pageSize = 16, window = 128;
        bool Matches(string text) => text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        // "name purpose format" is not necessarily one filename. Search
        // only the same authorized window. A saved program need not have a
        // usage note to be discoverable from its own name.
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var leads = new List<CellNameLead>();
        var inbox = VisibleFiles(Inbox).ToArray();
        FileInfo[] Files(string sub) => (sub == Inbox ? inbox : VisibleFiles(sub))
            .Skip(offset).Take(window + 1).ToArray();
        var methods = new List<object>();
        var commands = new List<string>();
        var dirs = new[] { (Files(Inbox), "in/"), (Files(Results), "out/"),
            (Files(Reference), "ref/"), (Files(Shelf), "shelf/"), (Files(Library), "") };
        var folders = dirs.Select(_ => new List<object>()).ToArray();
        int max = dirs.Max(d => d.Item1.Length);
        int row = 0;
        long checkedBytes = 0;
        for (; row < Math.Min(max, window) && checkedBytes < 12 * 1024 * 1024
            && commands.Count < pageSize && folders.All(f => f.Count < pageSize); row++)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < dirs.Length; i++)
            {
                var (files, prefix) = dirs[i];
                if (row >= files.Length) continue;
                var file = files[row];
                string key = prefix.Length == 0 ? Path.GetFileNameWithoutExtension(file.Name) : prefix + file.Name;
                CellOrigin? origin = null;
                if (prefix is "" or "out/" or "shelf/")
                {
                    // OriginFor binds a note to the exact bytes, not a reused
                    // filename. A changed result can still be found by name.
                    checkedBytes += file.Length;
                    try { origin = Command(key); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
                }
                if (!Matches(key) && (origin == null || !Matches(origin.Note)))
                {
                    if (words.Length > 1 && prefix.Length == 0 && origin != null && _allowed(query) && _allowed(key))
                    {
                        var matched = words.Where(w => w.Length >= 2 && w.Any(char.IsLetterOrDigit)
                            && (key.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0
                                || origin.Note.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)).ToArray();
                        if (matched.Length > 0)
                            leads.Add(new(key, matched, origin.Note, origin.ArgumentsDigest.Length > 0, origin.ResultKind));
                    }
                    // Only the usage note of an otherwise listable method. No
                    // contents of old files, arguments or examples are compared.
                    if (other != null && origin != null && !string.IsNullOrWhiteSpace(origin.Note))
                        other.Add(new(key, origin.Note, origin.Study?.Examples.Length ?? 0) { accepts = origin.ReviewInputs });
                    continue;
                }
                if (prefix.Length == 0)
                {
                    if (origin == null) continue;
                    commands.Add(key);
                }
                else folders[i].Add(new { id = key, bytes = file.Length });
                if (origin == null) continue;
                methods.Add(new
                {
                    command = key, note = origin.Note, accepts = origin.ReviewInputs, practice = origin.Study?.Describe(false),
                    previous = origin.RanAt == default ? null : new
                    {
                        inputs = origin.Sources.Length, had_args = origin.ArgumentsDigest.Length > 0,
                        result = origin.ResultKind, at = origin.RanAt, imports = origin.Modules?.Length ?? 0
                    }
                });
            }
        }
        return new(folders[0].ToArray(), folders[1].ToArray(), folders[2].ToArray(), folders[3].ToArray(),
            commands.ToArray(), methods.ToArray(), query, offset, row < max ? offset + row : null, inbox.Length)
        {
            by_words = leads.Count == 0 ? null : leads.OrderByDescending(m => m.matched.Length)
                .ThenByDescending(m => m.matched.Sum(w => w.Length)).Take(3).ToArray(),
            // The title chosen at delivery can differ from what we called it
            // in conversation. Do not pass these off as matching the query.
            other_recent_results = offset == 0 && query.Length > 0 && folders.All(g => g.Count == 0)
                && commands.Count == 0 && dirs[1].Item1.Length > 0
                ? dirs[1].Item1.Take(4).Select(f => "out/" + f.Name).ToArray() : null
        };
    }
}
