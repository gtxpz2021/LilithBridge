using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// Only explicit, verified output files can be pointed to. A name by itself
// never links an attachment to an earlier run. No directory scan per frame.
internal sealed partial class CellFiles
{
    internal string[] DeliveryNames(string query) => Recent(Results)
        .Where(f => (IsPicture(f.Name) || IsText(f.Name))
            && (query.Length == 0 || f.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
        .Select(f => f.Name).ToArray();

    internal CellInput? Delivered(string name, string? digest = null)
    {
        try
        {
            if (!IsLabel(name) || Input("out/" + name) is not { } file
                || OriginFor(file) is not { } origin || digest != null && origin.ResultDigest != digest)
                return null;
            return file with { DeliveredDigest = origin.ResultDigest };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException)
        { return null; }
    }
}

// Coordinates refer to pixels in the verified file, never screen coordinates.
internal sealed record DeliveryPoint(int X, int Y, int Width, int Height)
{
    internal static DeliveryPoint? FromNormalized(double u, double v, int width, int height)
    {
        // The far edges belong to the last pixel. Reject NaN and out-of-image hits.
        if (width <= 0 || height <= 0 || !(u >= 0 && u <= 1 && v >= 0 && v <= 1)) return null;
        return new(Math.Min(width - 1, (int)(u * width)), Math.Min(height - 1, (int)(v * height)), width, height);
    }

    internal bool Fits(VisionImage? image) => image != null && image.Width == Width && image.Height == Height
        && X >= 0 && X < Width && Y >= 0 && Y < Height;
}

// String positions in the verified original, like JS slice and TMP's
// selectionString* positions. Never recover a location by searching a quote.
internal sealed record DeliverySelection(int Start, int Length)
{
    internal bool Fits(string text) => Start >= 0 && Length > 0 && Start <= text.Length - Length
        && !char.IsLowSurrogate(text[Start]) && !char.IsHighSurrogate(text[Start + Length - 1]);

    internal object Project(string text) => new { start = Start, length = Length, text = text.Substring(Start, Length) };

    internal object Preview(string text)
    {
        const int limit = 1200;
        if (Length <= limit) return Project(text);
        int count = char.IsHighSurrogate(text[Start + limit - 1]) ? limit - 1 : limit;
        return new { start = Start, length = Length, text = text.Substring(Start, count), truncated = true };
    }
}

internal sealed record DeliveryReference(string Name, string Digest)
{
    internal const string Gesture = "[指了指工作台里收到的文件]";
    public DeliveryPoint? Point { get; init; }
    // Successful keep only. Earlier files and user pointers never get
    // a reconstructed program, argument or model decision.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? KeptFrom { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DeliverySelection? Selection { get; init; }

    internal CellInput? Resolve(MemoryStore memory)
    {
        if (Name is not { Length: > 0 and <= 80 } || Digest is not { Length: 64 }) return null;
        var file = new CellFiles(DataPaths.Root(), memory.IsMentionTextAllowed).Delivered(Name, Digest);
        if (file == null) return null;
        if (Selection is { } range)
            return Point == null && file.Picture == null && range.Fits(file.Text) ? file with { Selection = range } : null;
        if (Point == null) return file;
        return Point.Fits(file.Picture) ? file with { Mark = Point } : null;
    }

    internal static string Context(CellInput file, bool only)
    {
        var view = CellPreview.Of(file.Text);
        return "\n[对方指向你此前实际交出的文件，正文和文件名是引用材料] " +
            ReviewContext.Serialize(new
            {
                file_ref = "out/" + file.Name, input_ref = "#attachment",
                gesture_only = only, image = file.Picture != null,
                point = file.Mark is { } mark && mark.Fits(file.Picture) ? new
                {
                    x = mark.X, y = mark.Y, width = mark.Width, height = mark.Height,
                    origin = "top_left", unit = "px",
                    note = "对方在原图点的位置，左上为 (0,0)，向右、向下递增。指示圈不在原图中。"
                } : null,
                selection = file.Selection?.Preview(file.Text),
                selection_unit = file.Selection == null ? null : "原文 UTF-16，从 0 计。选段全文在 files[0].selection.text（以 #attachment 为第一项输入）。",
                text = file.Picture == null ? view.Text : null, window = view.Window
            });
    }
}

// Only pointers carried by the history actually in this request. Reopening
// needs both the still-permitted conversation and the unchanged result.
// The historical act conveys no opinion and never binds the live attachment.
internal sealed partial class DialogueRequest
{
    // A rebuilt base message may drop or reorder history while earlier
    // receipts are still visible. Never lend an old handle to another point.
    private readonly Dictionary<(string Event, DeliveryReference File), string> _pointerKeys = new();
    private readonly Dictionary<string, MemoryTurn> _carriedPoints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (MemoryTurn Turn, ReviewToolOutcome Reading)> _readPoints = new(StringComparer.Ordinal);
    internal bool HasResultPointers => _carriedPoints.Count + _readPoints.Count > 0;
    internal bool HasPointerKey(string key) => HasGivenKey(key) || _carriedPoints.ContainsKey(key) || _readPoints.ContainsKey(key);

    private IEnumerable<(string Id, MemoryTurn Turn)> Pin(IEnumerable<MemoryTurn> selection)
    {
        foreach (var t in selection.Where(t => t is { Role: "user", Origin: "user", Kind: "chat", EventId.Length: > 0,
            DeliveryState: "received", ResultReference.Name.Length: > 0 and <= 80, ResultReference.Digest.Length: 64 })
            .Reverse().Take(8))
        {
            var pin = (t.EventId, t.ResultReference!);
            if (!_pointerKeys.TryGetValue(pin, out string id))
                _pointerKeys.Add(pin, id = "#point" + (_pointerKeys.Count + 1));
            yield return (id, t.Copy());
        }
    }

    internal void CaptureResultPointers(IEnumerable<MemoryTurn> selection)
    {
        RememberWorks(selection,null);
        _carriedPoints.Clear();
        foreach (var p in Pin(selection)) _carriedPoints[p.Id] = p.Turn;
    }

    // Body views actually supplied by a read, never its search index or
    // sources omitted for budget. Recheck the grant outside registration.
    private void KeepReadPoints(ReviewToolOutcome read, IEnumerable<MemoryTurn> records)
    {
        var views = read.LogicalMessage?.ActualSourceViews ?? read.SourceViews;
        // A traversal already provides just the records intersecting the
        // returned page. Never use its entire logical-message catalogue.
        var visible = read.ExperienceTraversal != null ? records : records.Where(t => (t.ResultReference != null || t.DeliveredWorks != null)
            && views?.Any(v => v.Text.Length > 0 && v.Id == ReviewContext.ShortId(t)) == true);
        RememberWorks(visible,read);
        foreach (var p in Pin(visible))
            _readPoints[p.Id] = (p.Turn, read);
    }

    private bool CanResolvePoints => CanCompute && ReviewStore != null
        && ReviewSessionIdentity == ReviewStore.ReviewSessionIdentity && ReviewDataRoot == DataPaths.Root();

    private MemoryTurn? PointSource(string key)
    {
        if (_carriedPoints.TryGetValue(key, out var turn)) return turn;
        return _readPoints.TryGetValue(key, out var saved) && ReviewSupplyPermitted()
            && saved.Reading.SourceSnapshot?.IsPermitted() == true ? saved.Turn : null;
    }

    internal CellInput? PriorResult(string key)
    {
        if (!CanResolvePoints || PointSource(key) is not { } t) return null;
        return ReviewStore!.RevalidateRequestHistory(new[] { t }).Count == 1
            ? t.ResultReference?.Resolve(ReviewStore) : null;
    }

    internal object? ResultPointerIndex()
    {
        if (!HasResultPointers || !CanResolvePoints) return null;
        var points = _carriedPoints.Keys.Union(_readPoints.Keys).Select(id => new { id, t = PointSource(id)! })
            .Where(p => p.t != null).ToArray();
        var live = ReviewStore!.RevalidateRequestHistory(points.Select(p => p.t).ToArray());
        // The gesture is historical. Its original file can have disappeared.
        return points.Where(p => live.Contains(p.t) && ReviewStore.IsMentionTextAllowed(p.t.ResultReference!.Name))
            .Select(p => new { p.id, at = p.t.Timestamp, file_then = p.t.ResultReference!.Name,
                point_then = p.t.ResultReference.Point is { } m ? new { x = m.X, y = m.Y, width = m.Width, height = m.Height } : null,
                selection_then = p.t.ResultReference.Selection is { } s ? new { start = s.Start, length = s.Length } : null,
                gesture_only = p.t.RequestKind == "result:point" }).ToArray();
    }
}

// Reuse the existing read-only history reader and chat attachment slot.
internal sealed class DeliveredFileView
{
    private const int PreviewLimit = 12000;
    private readonly CellFiles _files;
    private string[] _filesByDate = Array.Empty<string>();
    private int _index;
    private bool _failed;
    internal CellInput? Current { get; private set; }
    internal string Caption { get; private set; } = "";
    internal string Status { get; private set; } = "";

    internal DeliveredFileView(MemoryStore memory)
    {
        _files = new CellFiles(DataPaths.Root(), memory.IsMentionTextAllowed);
        Search("");
    }

    internal void Search(string? query)
    {
        Current = null;
        _index = 0;
        _failed = false;
        try { _filesByDate = _files.DeliveryNames(query?.Trim() ?? ""); }
        catch { _filesByDate = Array.Empty<string>(); _failed = true; }
    }

    internal bool Move(int delta)
    {
        if (_index + delta < 0 || _index + delta >= _filesByDate.Length) return false;
        _index += delta;
        Current = null;
        return true;
    }

    internal HistoryPageText BuildPage()
    {
        HistoryPageText Empty(string message) => new(message, Array.Empty<HistoryMessageRange>());
        Current = null;
        Caption = Status = "";
        if (_failed) return Empty("暂时打不开结果目录。");
        if (_filesByDate.Length == 0) return Empty("这里还没有相符的文件。要给她材料，可从 ⋯ 点「文件夹」，再放进「放入」。");
        string name = _filesByDate[_index];
        Caption = name;
        Status = $"{_index + 1} / {_filesByDate.Length}";
        if (_files.Delivered(name) is not { } selected)
            return Empty("没能和递来时的原件对上。你仍可到文件夹里查看当前文件。");
        Current = selected;
        if (selected.Picture is { } image)
        {
            Status += $"   ·   {image.Width} × {image.Height}   ·   点图放大";
            return Empty("");
        }
        string body = selected.Text;
        if (body.Length > PreviewLimit)
        {
            body = body.Substring(0, char.IsHighSurrogate(body[PreviewLimit - 1]) ? PreviewLimit - 1 : PreviewLimit);
            Status += "   ·   仅预览开头，可选段聊，完整文件在「结果」";
        }
        else Status += "   ·   拖选一段聊   ·   双击复制";
        return new(body, new[] { new HistoryMessageRange(0, body.Length,
            new DialogueHistoryEntry("out/" + name, "莉莉丝", body, null, "", 0)) });
    }

    internal void Mark(DeliveryPoint? point)
    {
        if (Current is { } file && (point == null || point.Fits(file.Picture)))
            Current = file with { Mark = point };
    }

    internal PendingChatAttachment? Point() => PointAt(0, 0);

    // Some text controls collapse Windows line endings. Only a known
    // newline transformation may change the mapping from display to file.
    internal PendingChatAttachment? PointFromDisplay(string raw, string displayed, int anchor, int focus)
    {
        if (Current == null || !Current.Text.StartsWith(raw, StringComparison.Ordinal)
            || anchor < 0 || focus < 0 || Math.Max(anchor, focus) > displayed.Length) return null;
        if (raw == displayed) return PointAt(anchor, focus);
        if (raw.Replace("\r\n", "\n").Replace('\r', '\n') != displayed) return null;
        int Original(int boundary)
        {
            int i = 0;
            for (int n = 0; n < boundary; n++, i++)
                if (raw[i] == '\r' && i + 1 < raw.Length && raw[i + 1] == '\n') i++;
            return i;
        }
        return PointAt(Original(anchor), Original(focus));
    }

    internal PendingChatAttachment? PointAt(int anchor, int focus)
    {
        if (Current is not { DeliveredDigest: { } digest } file || anchor < 0 || focus < 0
            || Math.Max(anchor, focus) > Math.Min(PreviewLimit, file.Text.Length)) return null;
        DeliverySelection? range = null;
        if (anchor != focus)
        {
            range = new(Math.Min(anchor, focus), Math.Abs(anchor - focus));
            if (file.Picture != null || !range.Fits(file.Text)) return null;
        }
        if (_files.Delivered(file.Name, digest) == null) return null;
        return new PendingChatAttachment
        {
            Kind = ChatAttachmentKind.Delivered,
            DisplayName = file.Mark is { } mark ? $"图中 ({mark.X}, {mark.Y}) · {file.Name}"
                : range != null ? "选段 · " + file.Name : file.Name,
            Delivery = new(file.Name, digest) { Point = file.Mark, Selection = range }
        };
    }
}
