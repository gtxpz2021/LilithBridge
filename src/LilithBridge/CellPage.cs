using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class CellSession
{
    internal string? RecognizePlayedPage(SharedGameCard card)
    {
        if (!Available || _room == null || !_owner.CanPlaceProgram || !_owner.RequestConfig.EmbodiedRoomTrialEnabled
            || !card.work.StartsWith("creations/", StringComparison.OrdinalIgnoreCase)
            || !LilithRoomSandbox.IsPresentablePath(card.work)) return null;
        var read = _room.ReadProgramPage(card.work);
        if (!read.Ok || read.IsImage || !string.Equals(read.Sha256, card.edition, StringComparison.OrdinalIgnoreCase)
            || _owner.ReviewStore?.AllowsOwnDraft(read.RelativePath, read.TextContent, DateTimeOffset.UtcNow) != true)
            return null;
        // Record an exact pointer. No page source enters the prompt, no
        // draft is marked reviewed and no authority to open a window follows.
        return _owner.RememberPlayedPage(read);
    }

    // Index the actual source. Keep the full HTML out of the conversation
    // and never use these partial excerpts as input to a transformation.
    internal object? InspectProgram(string key, string body)
    {
        if (!Available || !_owner.CanPlaceProgram || !Allowed(body)) return null;
        var input = new CellInput(key,body);
        return GameBook(key,body,_files.OriginFor(input));
    }

    private object? GameBook(string key, string body, CellOrigin? recipe)
    {
        if (DialogueRequest.BuiltInGame(key) == null &&
            !key.StartsWith("creations/", StringComparison.OrdinalIgnoreCase)) return null;
        string? Part(string begin, string end)
        {
            int start = body.IndexOf(begin, StringComparison.Ordinal);
            int finish = start < 0 ? -1 : body.IndexOf(end, start + begin.Length, StringComparison.Ordinal);
            return finish > start && finish-start <= 4800 ? body.Substring(start,finish-start).TrimEnd() : null;
        }
        string? setup = null, rules = null, guide = null;
        if (body.Contains("function jointSheet(o)") && Part("refresh=jointSheet({", "})();") is { } music
            && body.Contains("cells:notes,cols:16,rows:8"))
            return new {
                status="read", id=key, characters=body.Length, source=music,
                guide="两人合写一份谱。16 列，每列半拍，8 行 C5 至 C4。同列可叠音。jointSheet 管接笔和回看。音高、节拍、开头都可以改。",
                use="用 run 把 id 放进 inputs，return files[0].text 就能照样取出。也能先改。as_page 私存，没打开。"
            };
        if (body.Contains("<script id=\"sun-film\" type=\"application/json\">") &&
            Part("const moves=[", "function tell(") is { } brushes)
        {
            return new {
                status = "read", id = key, characters = body.Length,
                guide = "晒印的试片。每格可停在 A 或 B 的某一秒。"
                    + (body.Contains("function jointSheet(o)") ? "共玩可自己列坐标改整张纸。下列是同桌局部笔法。":"递笔只作用于最后一笔。")
                    + "页内保存的是推算的颜色，没带原纸、隐藏剂量或画过的笔迹。",
                source = brushes,
                use = "run 把 id 放进 inputs。const film=JSON.parse(files[0].text.split('<script id=\"sun-film\" type=\"application/json\">')[1].split('</script>')[0]); 每一张 film.frames[i] 有 s 秒、a 和 b 两串 120×75 个 0～9。可逐格计算或另画。"
            };
        }
        if (Part("const SETS=[", "const ST=") is { } stops &&
            Part("const OTHER_WINDOWS=[","const ticket=") is { } windows)
        {
            setup = stops;
            rules = windows;
            guide = "SETS 是按车次排列的线路，每条四站。o 是两个站名，p、l 是窗景。OTHER_WINDOWS 同行的两句分别也通向这两个站名。两人猜岔，取前两字和另一站剩下的字拼起来。点窗户时会随机看见 DETAILS 里的一幕。靠站看 settle(st)。"
                + (body.Contains("function timetable(") ? "开车前点票面左上车次，可挑一班车，从任意一站上车。" : "")
                + (body.Contains("function showMap(") ? "第四条线上点乌鸦买半张地图，你藏邮戳、写暗号，同伴来猜。看 rook.onclick。" : "");
        }
        else if (Part("const inventory=[", "const pick=") is { } port && body.Contains("function verse("))
        {
            setup = port;
            rules = Part("function situation(", "function reveal(");
            guide = "inventory 每行是一件失物、它的图形标识和几条暗语。给对方出的谜在游戏里由你亲口写。";
        }
        else if (Part("function reset(", "function band(") is { } tides && body.Contains("function catchLight("))
        {
            setup = tides;
            rules = Part("function band(", "function sweep(");
            guide = "轮流行船看 sail，接光看 band 和 catchLight。";
        }
        if (setup == null) return null;
        return new {
            status = "read", id = key, characters = body.Length,
            earlier = recipe == null ? null : _owner.CardTrail(recipe),
            making = recipe == null ? null : new { 这版的制作程序=recipe.Describe(), 说明="这是当时实际跑出的做法。里面的字符串既可能有原文，也可能是莉莉丝自己新加的。" },
            use = "这里是可以直接改的原文。想动手就用 lilith_code 的 run，把 id 放进 inputs，用 JS 改 files[0].text，return 整份网页，as_page 给新版起个名字。其他地方原样留下。",
            guide, source = setup, more_source = rules, elsewhere = "lilith_code 的 read 用 query 可以直接翻到别处，offset=0 从头看。"
        };
    }

    // A long page would otherwise return only the unchanged head, styles
    // and footer. Show the first and last changes in the actual output.
    private static object Changes(string before, string after)
    {
        int head = 0, tail = 0, n = Math.Min(before.Length, after.Length);
        while (head < n && before[head] == after[head]) head++;
        if (head == n && before.Length == after.Length) return new { changed = false };
        while (tail < n - head && before[before.Length-tail-1] == after[after.Length-tail-1]) tail++;
        string Around(string s, int pos)
        {
            int a = Math.Max(0, pos - 240), b = Math.Min(s.Length, pos + 420);
            if (a > 0 && char.IsLowSurrogate(s[a])) a--;
            if (b < s.Length && char.IsLowSurrogate(s[b])) b++;
            return s.Substring(a,b-a);
        }
        return new { changed = true, same_start = head, same_end = tail, before = Around(before,head),
            after = Around(after,head), last = after.Length - tail - head > 420 ? Around(after,after.Length-tail) : null };
    }

    private async Task<(string,VisionImage?)> FinishPage(CellCall call, Run run,
        IReadOnlyList<CellInput> selected, CancellationToken token)
    {
        if (!_owner.PageResults.Contains(run.Id))
        {
            var other = Finish(call, run, token);
            using var payload = JsonDocument.Parse(other.Item1);
            return (ReviewContext.Serialize(new { result = payload.RootElement, status = "not_saved", result_ref = run.Id,
                meaning = "这次返回的不是一份完整的独立网页或矢量图，没存进小房间。" }), other.Item2);
        }
        if (!Available || !StillReadable(run)) return (ReviewContext.Serialize(new { status = "unavailable" }), null);
        string? stored = null;
        if (call.AsPage.Length != 0 && !_owner.RoomBudgetSpent && _owner.UnifiedRoomHandler is { } room)
        {
            var action = new LilithRoomToolArgs("compose", "", "", call.AsPage, "") { ResultRef = run.Id };
            _owner.RoomCallsThisTurn++;
            stored = (await room(action,token).ConfigureAwait(false)).Receipt;
        }
        _owner.CodeDesk?.RecordProgram(_owner.IsAutonomousImpulse, call, run.Result.Kind, null, null, null);
        using var result = JsonDocument.Parse(stored ?? "null");
        string output = run.Result.Body;
        object? delta = selected.Count == 1 && selected[0].Picture == null && PageKind("text",selected[0].Text) != null
            ? Changes(selected[0].Text,output) : null;
        var preview = delta == null ? CellPreview.Of(output) : null;
        bool placed = result.RootElement.ValueKind == JsonValueKind.Object
            && result.RootElement.TryGetProperty("status", out var status)
            && status.GetString() is "stored" or "already_saved";
        string disposition = placed ? "这一版在小房间里，路径见 placement。"
            : stored == null && _owner.CanSavePage && !_owner.RoomBudgetSpent
                ? $"页面在手里。用 lilith_room 的 compose 可另存，result_ref 填 {run.Id}，title 给它起名。"
                : "程序已返回，没存进小房间。" + (_owner.CanUseEncounterText && _owner.DraftResults.ContainsKey(run.Id)
                    ? $"这次的 {run.Id} 还能用 encounter_text 的 write_draft 私存。" : "");
        return (ReviewContext.Serialize(new
        {
            status = "returned", result_ref = run.Id, placement = result.RootElement,
            page = disposition,
            earlier = _owner.EarlierLines(run.Origin), characters = output.Length, changes = delta, value = preview?.Text, window = preview?.Window,
            log = run.Result.Log, compare = run.Compared, practice = run.LiveStudy
        }), null);
    }

    private readonly Dictionary<string,int> _pageVisits = new(StringComparer.Ordinal);
    private string? WorkInHand(CellOrigin origin)
    {
        if (!_owner.CanPlaceProgram || _owner.HasPlacedPage || _owner.RoomBudgetSpent) return null;
        foreach (var src in origin.Sources)
        {
            if (DialogueRequest.BuiltInGame(src.Input) == null && !src.Input.StartsWith("creations/",StringComparison.OrdinalIgnoreCase)) continue;
            _pageVisits.TryGetValue(src.Digest,out int count);
            _pageVisits[src.Digest] = ++count;
            if (count == 2 || count == 6)
                return $"你已拿这一版跑过 {count} 次程序。小房间里还没另存新版。run 时用 as_page 给新版起名，直接 return 改好的整份网页就能存。";
        }
        return null;
    }

    private static string? PageKind(string kind, string text)
    {
        if (kind != "text" || text.IndexOf('\0') >= 0) return null;
        if (LilithCraftWorker.IsStructurallyComplete(text, false)) return ".html";
        return LilithCraftWorker.IsStructurallyComplete(text, true) ? ".svg" : null;
    }

    // Only offer a standalone document from an explicit read, never a title,
    // a search hit or a snippet that happens to mention an HTML tag.
    internal static string? OfferDraftPage(DialogueRequest? owner, string? handle, string text)
    {
        if (owner == null || !owner.CanSavePage || owner.RoomBudgetSpent || handle == null
            || !owner.HasHeldEdition(handle) || PageKind("text", text) == null) return null;
        string page = text.Trim();
        if (!(page.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || page.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase)
            || page.StartsWith("<body", StringComparison.OrdinalIgnoreCase)
            || page.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
            || page.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))) return null;
        owner.PageResults.Add(handle);
        return "用 lilith_room 的 compose 可把这版原样另存到小房间。result_ref 填 draft_ref，另给 title。不会打开。";
    }

    private void OfferPage(string id, string kind, string text)
    {
        if (_owner.CanPlaceProgram && PageKind(kind, text) != null) _owner.PageResults.Add(id);
    }

    // This only places a new inert file. Inspect, preview, input, publication
    // and handoff keep their separate existing gates and version checks.
    internal (string Receipt, bool Written) Place(string id, string title, CancellationToken token)
    {
        static (string, bool) Fail(string reason) =>
            (ReviewContext.Serialize(new { action = "compose", status = "not_executed", reason }), false);
        using var access = _owner.ReviewStore?.ForWorkIn(_owner);
        if (_room == null || !_owner.CanSavePage || !Available || !_owner.PageResults.Contains(id))
            return Fail("no_page_result");
        // Re-open the exact authorized revision. Only an independently
        // verified program kept with this edition can travel with the copy.
        bool draft = _owner.HasHeldEdition(id);
        var chosen = draft ? null : _runs.TryGetValue(id, out var local) ? local : FromShelf(id);
        // Only the rendered colour samples travel with this edition. No
        // executable cut-out, material state, visitor metadata or file paths.
        string? body = _films.TryGetValue(id,out var film) ? (CanUseFilm(film) ? film.Page() : null)
            : draft ? _owner.BindCraftEdition(id)?.Read()?.Text : chosen?.Result.Body;
        if (body == null || PageKind(chosen?.Result.Kind ?? "text", body) is not {} ext)
            return Fail("page_unavailable");
        if (System.Text.Encoding.UTF8.GetByteCount(body) > LilithRoomSandbox.MaxFileBytes) return Fail("page_exceeds_256KiB");
        if (!CellFiles.IsLabel(title)) return Fail("bad_title");
        string name = title.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? title : title + ext;
        string path = "creations/" + name;
        if (_owner.ReviewStore?.AllowsOwnDraft(path, body, DateTimeOffset.UtcNow) != true
            || chosen != null && !StillReadable(chosen)) return Fail("source_unavailable");
        token.ThrowIfCancellationRequested();
        if (!Available) return Fail("permissions");
        RoomWriteResult result;
        try { result = _room.WriteTextAvoidOverwrite(path, body); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { return Fail("write_failed"); }
        if (!result.Ok) return Fail(result.Status);
        path = result.RelativePath;
        if (result.Status == "already_saved")
        {
            // Equality of bytes says nothing about which program made them.
            // In particular, never replace a possibly different earlier recipe.
            return (ReviewContext.Serialize(new
            {
                action = "compose", status = "already_saved", path, sha256 = result.Sha256, result_ref = id,
                window_shown = false, input_dispatched = false,
                meaning = "同名同内容的一版已在这里。没有改动文件或原有制作记录。"
            }), false);
        }
        var origin = draft ? FindDraftProgram(id) : chosen?.Origin;
        bool linked = origin != null && string.Equals(result.Sha256, origin.ResultDigest, StringComparison.OrdinalIgnoreCase)
            && _files.Link(path, origin);
        _owner.HasPlacedPage = true;
        _owner.CodeDesk?.RecordPlacement(_owner.IsAutonomousImpulse, path, linked);
        return (ReviewContext.Serialize(new
        {
            action = "compose", status = "stored", path, sha256 = result.Sha256, result_ref = id,
            origin_linked = linked, window_shown = false, input_dispatched = false,
            meaning = "单文件已存好。尚未渲染、试用或公开。用本路径可查看这一版。"
        }), true);
    }
}
