using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// Sharing points at one verified, immutable edition. There is no second
// generated copy, public message, file launch, or web attachment.
internal sealed partial class SealedEncounterWorkspace
{
    // A process-local hint for the input field. Ledger reads stay off the
    // Enter path. The reader always uses the ledger and reopens the real file.
    private sealed record ShelfHint(string Root, bool Unopened);
    private static volatile ShelfHint? _hint;

    private void RememberShelf(LedgerDoc doc) =>
        _hint = new ShelfHint(_dataRoot, doc.DraftVersions.Any(d => d is { Discarded: false, SharedAtUtc: not null, OpenedAtUtc: null }));

    internal static bool HasNewPages(string dataRoot) =>
        _hint is { Unopened: true } hint && string.Equals(hint.Root, dataRoot, StringComparison.OrdinalIgnoreCase);

    internal void PrimeShelf()
    {
        lock (_gate)
        {
            try { RememberShelf(LoadLedgerUnsafe()); }
            catch { _hint = null; }
        }
    }

    internal EncounterDraftVersionMeta? Publish(EncounterDraftVersionMeta expected)
    {
        lock (_gate)
        {
            var doc = LoadLedgerUnsafe();
            int index = doc.DraftVersions.FindIndex(d => !d.Discarded && d.SourceKey == expected.SourceKey
                && d.Sha256 == expected.Sha256);
            if (index < 0) return null;
            var page = doc.DraftVersions[index];
            if (ReadDraft(page.Name, page.Revision) is not { } check
                || check.Meta.SourceKey != page.SourceKey || check.Meta.Sha256 != page.Sha256) return null;
            if (page.SharedAtUtc == null)
            {
                page = page with { SharedAtUtc = DateTimeOffset.UtcNow };
                doc.DraftVersions[index] = page;
                SaveLedgerUnsafe(doc);
            }
            return page;
        }
    }

    internal bool NotePageOpened(EncounterDraftVersionMeta expected)
    {
        lock (_gate)
        {
            try
            {
                var doc = LoadLedgerUnsafe();
                int index = doc.DraftVersions.FindIndex(d => !d.Discarded && d.SharedAtUtc != null
                    && d.SourceKey == expected.SourceKey && d.Sha256 == expected.Sha256);
                if (index < 0) return false;
                var entry = doc.DraftVersions[index];
                if (ReadDraft(entry.Name, entry.Revision)?.Meta.Sha256 != entry.Sha256) return false;
                doc.DraftVersions[index] = entry with { OpenedAtUtc = DateTimeOffset.UtcNow };
                SaveLedgerUnsafe(doc);
                return true;
            }
            catch { return false; }
        }
    }
}

// A separate view behind history's "稿页" button. Chat search, directory
// listings and a failed render must never produce an opening receipt.
internal sealed class SharedManuscriptView
{
    private readonly SealedEncounterWorkspace _workspace;
    private readonly MemoryStore _memory;
    private EncounterDraftVersionMeta[] _entries = Array.Empty<EncounterDraftVersionMeta>();
    private int _index;
    private EncounterDraftVersionMeta? _rendering, _displayed;
    internal string Caption { get; private set; } = "";
    internal string Status { get; private set; } = "";
    internal bool Unopened => _entries.Any(d => d.OpenedAtUtc == null);
    internal int Count => _entries.Length;
    internal EncounterDraftVersionMeta? DisplayedWork => _displayed?.Work != null ? _displayed : null;
    private bool _failed;

    internal SharedManuscriptView(SealedEncounterWorkspace workspace, MemoryStore memory)
    {
        _workspace = workspace;
        _memory = memory;
        Search("");
    }

    internal void Search(string? title)
    {
        _displayed = _rendering = null;
        _index = 0;
        _failed = false;
        string term = title?.Trim() ?? "";
        try
        {
            _entries = _workspace.ListDraftVersions()
                .Where(d => d.SharedAtUtc != null && (term.Length == 0 || d.Name.Contains(term, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(d => d.SharedAtUtc).ToArray();
        }
        catch { _failed = true; _entries = Array.Empty<EncounterDraftVersionMeta>(); }
    }

    internal bool Move(int offset)
    {
        int next = _index + offset;
        if (next < 0 || next >= Count) return false;
        _displayed = _rendering = null;
        _index = next;
        return true;
    }

    internal HistoryPageText BuildPage()
    {
        _displayed = _rendering = null;
        Caption = "";
        Status = "";
        HistoryPageText Empty(string text) => new(text, Array.Empty<HistoryMessageRange>());
        if (_failed) return Empty("暂时没能打开稿页。");
        if (Count == 0) return Empty("这里还没有符合条件的稿页。");
        Status = $"{_index + 1} / {Count}   ·   按题名查找   ·   双击复制全文";
        var selected = _entries[_index];
        try
        {
            var read = _workspace.ReadDraft(selected.Name, selected.Revision);
            if (read is { } page && page.Meta.SharedAtUtc != null && selected.SourceKey == page.Meta.SourceKey
                && selected.Sha256 == page.Meta.Sha256
                && _memory.AllowsOwnDraft(page.Meta.Name, page.Text, page.Meta.SavedAtUtc))
            {
                _rendering = page.Meta;
                Caption = $"{page.Meta.Name}   ·   第 {page.Meta.Revision} 版\n{page.Meta.SharedAtUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm}   莉莉丝递来";
                var copy = new DialogueHistoryEntry(page.Meta.SourceKey, "莉莉丝", page.Text, page.Meta.SharedAtUtc, "", 0);
                return new HistoryPageText(page.Text, new[] { new HistoryMessageRange(0, page.Text.Length, copy) });
            }
        }
        catch { }
        return Empty("这版稿子暂时打不开。");
    }

    internal PendingChatAttachment? PointAt(int anchor, int focus)
    {
        if (_displayed is not { } page || anchor < 0 || focus < 0
            || anchor > page.CharCount || focus > page.CharCount) return null;
        int start = anchor == focus ? 0 : Math.Min(anchor, focus);
        int length = anchor == focus ? page.CharCount : Math.Abs(anchor - focus);
        var selection = new ManuscriptReference(page.SourceKey, page.Sha256, start, length);
        return selection.Resolve(_workspace, _memory)?.Attachment();
    }

    // Only called after the native page is actually populated.
    internal bool Displayed()
    {
        var opened = _rendering;
        _rendering = null;
        if (opened == null) return true;
        _displayed = opened;
        if (!_workspace.NotePageOpened(opened)) return false;
        _entries[_index] = opened with { OpenedAtUtc = DateTimeOffset.UtcNow };
        return true;
    }
}
