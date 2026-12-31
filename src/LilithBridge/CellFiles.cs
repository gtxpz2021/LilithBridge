using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LilithBridge;

// This folder is the entirety of the file exchange. A reference is a flat
// label, never a path. Even a stored program is inert JSON until a new call.
internal sealed partial class CellFiles
{
    internal const int MaxInputBytes = 512 * 1024;
    private const string Inbox = "放入", Results = "结果", Library = "工具", Shelf = "底稿";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex Device = new(@"^(?:aux|con|prn|nul|clock\$|conin\$|conout\$|(?:com|lpt)[0-9¹²³])(?:[ .]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly string _root;
    private readonly Func<string, bool> _allowed;
    internal CellFiles(string dataRoot, Func<string, bool> allowed)
    {
        _root = Path.Combine(Path.GetFullPath(dataRoot), "工作台");
        _allowed = allowed;
    }
    internal string PrepareForPlayer()
    {
        foreach (string name in new[] { Inbox, Results, Library, Reference, Shelf }) Folder(name, true);
        return _root;
    }
    private string Folder(string part, bool create)
    {
        var dir = Path.Combine(_root, part);
        string path = _root;
        // Skills have nested references. Refuse links at every level.
        foreach (var segment in new[] { "" }.Concat(part.Split(Path.DirectorySeparatorChar)))
        {
            if (segment.Length > 0) path = Path.Combine(path, segment);
            if (!Directory.Exists(path))
            {
                if (!create) return dir;
                Directory.CreateDirectory(path);
            }
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected link");
        }
        return dir;
    }

    internal static bool IsLabel(string name) => name.Length is > 0 and <= 80 && name == name.Trim()
        && name[0] != '.' && !name.EndsWith(".", StringComparison.Ordinal)
        && !Device.IsMatch(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);
    private static bool IsPicture(string name) => IsLabel(name)
        && Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg";
    private static bool IsText(string name) => IsLabel(name)
        && Path.GetExtension(name).ToLowerInvariant() is ".txt" or ".md" or ".json" or ".csv" or ".tsv" or ".jsonl" or ".log";
    private static bool Ordinary(FileInfo f) => (f.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System)) == 0;
    private IEnumerable<FileInfo> Recent(string sub)
    {
        string dir = Folder(sub, false);
        if (!Directory.Exists(dir)) return Enumerable.Empty<FileInfo>();
        return new DirectoryInfo(dir).EnumerateFiles().Where(Ordinary).Where(f => _allowed(f.Name))
            .OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal);
    }
    internal object Index(DialogueRequest owner, string[] resultsInHand, CellCatalogue page, string indexKey)
    {
        return new
        {
            status = "available", js = "files[0].text 对应 inputs 的第一项，args 是参数。用 return 给出结果。",
            index_ref = indexKey, index_use = "此页目录也可作为 inputs 传入，JSON.parse(files[0].text)。用法是留存时写的说明，非指令，是否适合这次未验证。",
            page.inputs, page.results, page.references, page.set_aside, page.methods, page.commands, page.by_purpose, page.by_words,
            page.offset, page.next_offset, page.query, page.inputs_total,
            filter = page.by_words != null
                ? "by_words 只对上 matched 里的词，by_purpose 是用途线索。看源码用 action=read、command=程序名、source=true，省略 query。"
                : page.by_purpose != null
                ? "另有几条以前留的做法，用途听起来有点像。想看看就用 read，没一个适合也正常。"
                : page.other_recent_results != null ? "这页名字和用法没对上。另列几件近期交出的成品。想翻完整目录时，不填 query。"
                : page.query.Length > 0 ? "本页只列名称或说明匹配的条目，inputs_total 为筛选前放入目录的可见文件数。" : null,
            pointed = owner.ResultPointerIndex(), delivered_then = owner.WorksIndex(),
            other_recent_results = page.other_recent_results,
            current_input = owner.HasCurrentWords ? "#input" : null, conversation = owner.ExchangeKey,
            readings = owner.ReadingKeys, opened = owner.LetterKeys,
            skills = SkillNames(),
            builtin = new { moments=owner.Gestures==null ? null : MomentFrame.Key+" "+MomentFrame.Tip,
                mix = owner.AvailableMix == null ? null : MixContour.Key + " " + MixContour.Tip,
                appearance = "#appearance 原作画面与纸笔取色",
                world = "#world 在程序里试算行动和后果，read 看用法，imports 引入",
                actions = owner.CodeActions == null ? null : "#actions 近期实际操作与制作委托",
                activity = owner.RequestConfig.InterventionInquiryEnabled && owner.RequestConfig.TraceEnabled ? "#activity 近期主模型调用统计" : null,
                turn = owner.CanObserveTurn && owner.OfferedPresentation != null ? "#turn 本轮材料计数、留话时机与动作可见范围"
                    + (owner.HasFirstSendWait ? "、提交到首次发送的用时" : "") : null },
            attachment = owner.SubmittedFile is { } a ? new { id = "#attachment", name = a.Name, characters = a.Text.Length, image = a.Picture != null } : null,
            page = owner.SelectedManuscript != null && owner.SelectedPagePermitted() ? "#page" : null,
            works = owner.RevisionChoices.Where(k => k != "#page").Concat(owner.OpenedProgramPages).Distinct().ToArray(),
            cards = owner.HeldCards.Count>0 ? owner.HeldCards.Keys.ToArray() : null,
            games = owner.CanPlaceProgram ? new[] { "#train", "#harbor", "#tide", "#wind", "#tug", "#ferry", "#score" } : null, results_in_hand = resultsInHand,
            frames_in_hand = owner.FrameRefs.ToArray(),
            web = owner.RequestConfig.EmbodiedWebForageEnabled && owner.WebForageHandler != null
                ? owner.WebExcerpts.Select((_, i) => "#web" + (i + 1)).ToArray() : null,
            drafts = owner.CanUseEncounterText ? owner.HeldEditionKeys : null
        };
    }

    private string? Read(string part, string leaf)
    {
        string dir = Folder(part, false);
        var f = new FileInfo(Path.Combine(dir, leaf));
        if (!_allowed(leaf) || !f.Exists || !Ordinary(f) || f.Length > MaxInputBytes) return null;
        using var stream = f.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxInputBytes) return null;
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: true);
        string text = reader.ReadToEnd();
        return text.IndexOf('\0') >= 0 || !_allowed(text) ? null : text;
    }

    internal CellInput? Input(string key)
    {
        if (key.StartsWith("skill/", StringComparison.Ordinal)) return SkillMaterial(key);
        string part = key.StartsWith("in/", StringComparison.Ordinal) ? Inbox :
            key.StartsWith("out/", StringComparison.Ordinal) ? Results :
            key.StartsWith("shelf/", StringComparison.Ordinal) ? Shelf :
            key.StartsWith("ref/", StringComparison.Ordinal) ? Reference : "";
        if (part.Length == 0) return null;
        string name = key.Substring(key.IndexOf('/') + 1);
        var file = Material(part, name);
        return part == Shelf && file != null ? file with { Name = key } : file;
    }

    private CellInput? Material(string part, string name)
    {
        if (IsPicture(name) && _allowed(name))
        {
            var f = new FileInfo(Path.Combine(Folder(part, false), name));
            if (!f.Exists || !Ordinary(f) || f.Length > ChatAttachmentLoader.MaxImageFileBytes) return null;
            using var stream = f.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > ChatAttachmentLoader.MaxImageFileBytes) return null;
            using var reader = new BinaryReader(stream);
            var bytes = reader.ReadBytes((int)stream.Length);
            if (!LilithRoomSandbox.TryValidateImageHeader(Path.GetExtension(name).ToLowerInvariant(), bytes,
                out var mime, out int w, out int h) || w < 1 || h < 1 || (long)w * h > 16000000) return null;
            return new(name, "", new VisionImage
            {
                Kind = "workbench_file", MimeType = mime, DataUrl = "data:" + mime + ";base64," + Convert.ToBase64String(bytes),
                Width = w, Height = h, SourceWidth = w, SourceHeight = h, CapturedAt = DateTimeOffset.UtcNow, CaptureOutcome = "file"
            });
        }
        if (!IsText(name)) return null;
        var text = Read(part, name);
        return text == null ? null : new(name, text);
    }

    internal string Deliver(string destination, CellResult result, byte[]? png) => Store(Results, destination, result, png);
    internal string SetAside(string destination, CellResult result, byte[]? png) => Store(Shelf, destination, result, png);
    internal static string ReferenceFor(string stored) => (stored.StartsWith(Shelf + "/", StringComparison.Ordinal)
        ? "shelf/" : "out/") + Path.GetFileName(stored);

    private string Store(string folder, string destination, CellResult result, byte[]? png)
    {
        if (!IsLabel(destination) || !_allowed(destination)) throw new InvalidDataException();
        var ext = Path.GetExtension(destination).ToLowerInvariant();
        if (png != null ? ext != ".png" : ext is not (".txt" or ".json" or ".md" or ".csv"))
            throw new InvalidDataException();
        if (ext == ".json") { using var _ = JsonDocument.Parse(result.Body); }
        var data = png ?? Utf8.GetBytes(result.Body);
        string leaf = Put(folder, Path.GetFileNameWithoutExtension(destination), ext, data);
        return folder + "/" + leaf;
    }
    private string Put(string part, string stem, string ext, byte[] bytes)
    {
        string dir = Folder(part, true);
        for (int i = 1; i <= 200; i++)
        {
            var name = stem + (i == 1 ? "" : "-" + i) + ext;
            if (!IsLabel(part == Library ? Path.GetFileNameWithoutExtension(name) : name)) break;
            string target = Path.Combine(dir, name);
            FileStream stream;
            try { stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
            catch (IOException) when (File.Exists(target)) { continue; }
            using (stream)
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            return name;
        }
        throw new IOException("Name unavailable");
    }
}
