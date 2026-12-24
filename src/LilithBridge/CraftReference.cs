using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// A file opened in this request can be material for a different new file.
// Recognition never supplies a write destination or scans arbitrary room paths.
internal sealed record CraftReference(string Key, string Path, string Sha256, string Code)
{
    internal static bool CanHold(RoomReadResult file) => file.Ok && !file.IsImage
        && file.Sha256.Length == 64 && file.TextContent.Length > 0
        && file.TextContent.Length <= LilithRoomSandbox.MaxReadTextChars
        && LilithRoomSandbox.IsPresentablePath(file.RelativePath)
        && string.Equals(file.Sha256, PersonaSourceDiagnostics.ComputeSha256Hex(file.TextContent),
            StringComparison.OrdinalIgnoreCase);
}

internal sealed partial class DialogueRequest
{
    private readonly Dictionary<string, CraftReference> _openedWorks = new(StringComparer.OrdinalIgnoreCase);
    internal string[] RevisionChoices => _openedWorks.Keys.ToArray();

    // Large works are never silently forwarded to the craft model.
    // Remember just the identity, not an excerpt masquerading as source.
    private readonly Dictionary<string, string> _openedPageHashes = new(StringComparer.OrdinalIgnoreCase);
    internal IEnumerable<string> OpenedProgramPages => _openedPageHashes.Keys;
    private readonly HashSet<string> _listedRoomPages = new(StringComparer.OrdinalIgnoreCase);

    // Listing a name neither reads the body nor makes it a program input.
    // An explicit read can follow the listing on either side of the desk.
    internal void SeeRoomShelf(IReadOnlyList<object> files)
    {
        foreach (var entry in files.OfType<RoomListedFile>())
            if (entry.path.StartsWith("creations/", StringComparison.OrdinalIgnoreCase)
                && LilithRoomSandbox.IsPresentablePath(entry.path)) _listedRoomPages.Add(entry.path);
    }

    internal void ReadListedPage(LilithRoomSandbox? room, string key)
    {
        if (room == null || !CanPlaceProgram || ReviewStore == null || !_listedRoomPages.Contains(key)
            || _openedPageHashes.ContainsKey(key) || _openedWorks.ContainsKey(key)) return;
        var file = room.ReadProgramPage(key);
        if (!file.Ok || file.IsImage || file.Sha256.Length != 64 ||
            !ReviewStore.AllowsOwnDraft(file.RelativePath,file.TextContent,DateTimeOffset.UtcNow)) return;
        RememberPlayedPage(file);
        PrivateLineSourceGuard.ObserveRoomRead(this,file.RelativePath);
    }
    internal string RememberPlayedPage(RoomReadResult file)
    {
        _openedPageHashes[file.RelativePath] = file.Sha256;
        return file.RelativePath;
    }
    internal void HoldOpenedWork(RoomReadResult file)
    {
        if (IsCancelled || ReviewStore == null) return;
        if (file.Ok && !file.IsImage && file.Sha256.Length == 64 && file.ReadingRange.Length > 0
            && file.RelativePath.StartsWith("creations/", StringComparison.OrdinalIgnoreCase)
            && LilithRoomSandbox.IsPresentablePath(file.RelativePath))
            _openedPageHashes[file.RelativePath] = file.Sha256;
        if (!CraftReference.CanHold(file)) return;
        bool selected = SelectedManuscript?.Meta.Work is { Valid: true } w
            && string.Equals(w.PathInRoom, file.RelativePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(w.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase);
        if (!selected && !file.RelativePath.StartsWith("creations/", StringComparison.OrdinalIgnoreCase)) return;
        if (!ReviewStore.AllowsOwnDraft(file.RelativePath, file.TextContent, DateTimeOffset.UtcNow)) return;
        var key = selected ? "#page" : file.RelativePath;
        _openedWorks[key] = new CraftReference(key, file.RelativePath, file.Sha256, file.TextContent);
    }

    private static bool NamesPath(string idea, string key)
    {
        // In plain text only a complete, unambiguous reference to a path
        // just opened counts. Never guess from a title or a suffix.
        static bool Boundary(char c) => char.IsWhiteSpace(c)
            || ",:!()[]{}<>\"'\u0060，。！？；：、（）【】《》「」‘’“”".IndexOf(c) >= 0;
        int at = idea.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        while (at >= 0)
        {
            int tail = at + key.Length;
            if ((at == 0 || Boundary(idea[at - 1])) && (tail == idea.Length || Boundary(idea[tail]))) return true;
            at = idea.IndexOf(key, tail, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    internal bool TrySelectRevision(LilithRoomSandbox room, LilithRoomToolArgs args, out CraftReference? file)
    {
        file = null;
        if (args.From != null)
        {
            if (args.From.Length == 0) return true;
            if (!_openedWorks.TryGetValue(args.From, out file)) return false;
        }
        else if (args.Path.Length == 0)
        {
            // Extra material for a new file only. A named copy never
            // authorizes overwriting either the original or a player's edit.
            foreach (var held in _openedWorks.Values)
            {
                if (!NamesPath(args.Content, held.Key)) continue;
                if (file != null) return false;
                file = held;
            }
        }
        else _openedWorks.TryGetValue(args.Path, out file);
        if (file == null) return true;
        if (file.Key == "#page" && !SelectedPagePermitted()) return false;
        var fresh = room.ReadFile(file.Path, markDraftReviewed: false);
        return fresh.Ok && fresh.Sha256 == file.Sha256 && fresh.TextContent == file.Code
            && ReviewStore?.AllowsOwnDraft(file.Path, file.Code, DateTimeOffset.UtcNow) == true;
    }
}
