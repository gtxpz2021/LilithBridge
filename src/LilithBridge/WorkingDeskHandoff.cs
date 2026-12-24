using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace LilithBridge;

internal sealed class WorkingDeskItem
{
    public string Kind { get; set; } = "snippet"; // "file" | "image" | "snippet" | "screen"
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public string ContentSha256 { get; set; } = "";
    public bool FullBodyTruncated { get; set; }
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public DateTimeOffset CapturedAt { get; set; } = DateTimeOffset.UtcNow;
    public int RemainingTurns { get; set; } = 4;
    public int UnrelatedTurns { get; set; }

    internal WorkingDeskItem Clone() => new()
    {
        Kind = Kind,
        Title = Title,
        Content = Content,
        ContentSha256 = ContentSha256,
        FullBodyTruncated = FullBodyTruncated,
        ImageWidth = ImageWidth,
        ImageHeight = ImageHeight,
        CapturedAt = CapturedAt,
        RemainingTurns = RemainingTurns,
        UnrelatedTurns = UnrelatedTurns
    };
}

/// <summary>
/// Short-lived references for follow-ups. Shared materials and room lookups
/// have independent lifetimes. Neither owns the text of an assistant reply.
/// </summary>
internal sealed partial class WorkingDeskHandoff
{
    private const int DefaultTtlTurns = 4;
    private const int MaxUnrelatedBeforeClear = 3;
    private const int MaxContentChars = 3200;
    private const int MaxRecentOthers = 2;

    private static readonly Regex DeicticReferencePattern = new(
        @"第[一二三四五六七八九十\d]+[句段行条张个]|那[句段行张个块份]|这[句段行张个块篇份]|刚才那|前一张|前面那|上面|下面|前面|后面|开头|结尾|最后一句|原稿|原文|改一下|换个说法|太满|太长|太短|太僵|删掉|留着|保留|图里|画面里|左边|右边|角落|这个文件|这段代码|再看看|继续改",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly object _lock = new();
    private WorkingDeskItem? _current;
    private readonly List<WorkingDeskItem> _recentOthers = new();

    // Keep the exact receipt in memory for version and mention checks only.
    // No body, attribution or implied shared focus is projected into later turns.
    private sealed class Lookup
    {
        internal readonly RoomReadResult Read;
        internal int Remaining = MaxUnrelatedBeforeClear;
        internal string Status = "";
        internal readonly bool Preview;
        internal readonly bool TrialActed;
        internal bool Presented;
        internal VisionImage? LastTrialFrame;
        internal readonly List<(VisionImage Image, TrialTrace Trace)> Stills = new();
        internal TrialTrace? Trace;
        internal DateTimeOffset? Commissioned;
        internal bool Revision;
        internal SharedStill? LastSharedFrame;
        internal readonly List<string> Observations = new();
        internal Lookup(RoomReadResult read, bool preview, bool trialActed = false) { Read = read; Preview = preview; TrialActed = trialActed; }
    }
    private readonly List<Lookup> _lookups = new();
    private sealed record ActionObservation(string Fact, bool Web, bool Autonomous)
    {
        internal int Remaining = MaxUnrelatedBeforeClear;
    }
    private readonly List<ActionObservation> _actions = new();

    // Project only a fixed vocabulary of host outcomes. No model reasons, queries,
    // excerpts, screen contents, file names or page-supplied claims enter this list.
    internal void RecordActionResult(string action, string receipt, bool autonomous)
    {
        string status;
        try
        {
            using var doc = JsonDocument.Parse(receipt);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("status", out var s) || s.ValueKind != JsonValueKind.String) return;
            status = s.GetString() ?? "";
        }
        catch (JsonException) { return; }
        string fact = action switch
        {
            "web_forage" => status == "ok" ? "委托查网收到外部材料，内容未在这里保留" : "委托查网未确认取得结果",
            "peek_from_edge" => status == "executed" ? "开始向屏幕边缘探头" : "尝试探头，未确认执行",
            "nudge_blocking_icon" => status == "nudged" ? "移开了遮挡的桌面图标" : "尝试移开图标，未确认移动",
            "restore_nudged_icons" => status == "restored" ? "还原了桌面图标" : "尝试还原图标，未确认还原",
            _ => ""
        };
        if (fact.Length == 0) return;
        lock (_lock)
        {
            _actions.Add(new ActionObservation(fact, action == "web_forage", autonomous));
            if (_actions.Count > 4) _actions.RemoveAt(0);
        }
    }

    internal string RecentActionBlock(BridgeConfig config)
    {
        if (!config.EmbodiedVerbsEnabled) return "";
        lock (_lock)
        {
            var events = _actions.Where(a => a.Web ? config.EmbodiedWebForageEnabled : config.EmbodiedStageActEnabled)
                .Select(a => (a.Autonomous ? "主动时" : "交谈时") + a.Fact).ToArray();
            return events.Length == 0 ? "" : "[你近期的操作回执，未确认对方是否看到] " + string.Join(" → ", events);
        }
    }

    public bool HasActiveItem
    {
        get { lock (_lock) return _current != null && _current.RemainingTurns > 0; }
    }

    public int ActiveCandidateCount
    {
        get
        {
            lock (_lock)
            {
                int count = _current != null && _current.RemainingTurns > 0 ? 1 : 0;
                count += _recentOthers.Count(item => item.RemainingTurns > 0);
                return count;
            }
        }
    }

    public WorkingDeskItem? Snapshot()
    {
        lock (_lock)
        {
            if (_current == null || _current.RemainingTurns <= 0) return null;
            return _current.Clone();
        }
    }

    public IReadOnlyList<WorkingDeskItem> SnapshotAll()
    {
        lock (_lock)
        {
            var list = new List<WorkingDeskItem>(1 + _recentOthers.Count);
            if (_current != null && _current.RemainingTurns > 0)
                list.Add(_current.Clone());
            foreach (var other in _recentOthers)
            {
                if (other.RemainingTurns > 0)
                    list.Add(other.Clone());
            }
            return list;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _current = null;
            _recentOthers.Clear();
            _lookups.Clear();
            _actions.Clear();
            _programs.Clear();
        }
    }

    private void StageAsCurrentLocked(WorkingDeskItem next)
    {
        if (_current != null && _current.RemainingTurns > 0 && !IsSameIdentity(_current, next))
        {
            _recentOthers.RemoveAll(existing => IsSameIdentity(existing, _current) || IsSameIdentity(existing, next));
            _recentOthers.Insert(0, _current);
            while (_recentOthers.Count > MaxRecentOthers)
                _recentOthers.RemoveAt(_recentOthers.Count - 1);
        }
        else
        {
            _recentOthers.RemoveAll(existing => IsSameIdentity(existing, next));
        }
        _current = next;
    }

    private static bool IsSameIdentity(WorkingDeskItem a, WorkingDeskItem b)
    {
        return string.Equals(a.Kind, b.Kind, StringComparison.Ordinal)
            && string.Equals(a.Title, b.Title, StringComparison.Ordinal)
            && string.Equals(a.ContentSha256, b.ContentSha256, StringComparison.Ordinal);
    }

    public void SetFile(string title, string content)
    {
        string raw = (content ?? "").Replace("\r\n", "\n").Trim();
        if (raw.Length == 0) return;
        // File attachments are kept whole on the desk too. The short preview cap
        // remains only for auto-staged chat snippets; a sealed encounter has its
        // own full-body store and does not use this path.
        lock (_lock)
        {
            AgeLookupsLocked();
            StageAsCurrentLocked(new WorkingDeskItem
            {
                Kind = "file",
                Title = string.IsNullOrWhiteSpace(title) ? "附带小文件" : title.Trim(),
                Content = raw,
                ContentSha256 = ComputeSha256(raw),
                FullBodyTruncated = false,
                CapturedAt = DateTimeOffset.UtcNow,
                RemainingTurns = DefaultTtlTurns,
                UnrelatedTurns = 0
            });
        }
    }

    public void RecordRoomLookup(RoomReadResult read, bool preview = false, bool trialActed = false)
    {
        RememberVersion(read, preview, trialActed, false, "");
    }

    internal void RecordPresentation(RoomReadResult read) => RememberVersion(read, false, false, true, "从头打开公开浮窗");

    internal void RecordPlayerOpening(string path, string sha)
    {
        lock (_lock)
        {
            var item = _lookups.FirstOrDefault(v => v.Read.RelativePath == path && v.Read.Sha256 == sha);
            if (item == null) return;
            if (item.Observations.Count > 0 && item.Observations.Last() == "从头打开公开浮窗")
                item.Observations.RemoveAt(item.Observations.Count - 1);
            item.Observations.Add("对方从你递出的稿页打开了这一版，未据此推断试玩");
            if (item.Observations.Count > 4) item.Observations.RemoveAt(0);
        }
    }

    internal sealed record SharedStill(string Session, int Handoff, VisionImage Image)
    {
        internal string ClickedLabel { get; init; } = "";
        internal string? AllowedLabel(MemoryStore memory) => ClickedLabel.Length is >0 and <=30
            && memory.IsMentionTextAllowed(ClickedLabel) ? ClickedLabel : null;
    }

    internal SharedStill? RecallSharedFrame(RoomReadResult read, MemoryStore memory)
    {
        if (!read.Ok || !memory.IsMentionTextAllowed(read.RelativePath)
            || !memory.IsMentionTextAllowed(read.TextContent)) return null;
        lock (_lock)
            return _lookups.FirstOrDefault(item => item.Status.Length == 0
                && string.Equals(item.Read.RelativePath, read.RelativePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.Read.Sha256, read.Sha256, StringComparison.OrdinalIgnoreCase))?.LastSharedFrame;
    }

    internal void RecordSharedStep(RoomReadResult read, StagePollResult turn, LilithRoomToolArgs args, StageTrialResult result,
        string clickedLabel = "")
    {
        string action = args.TrialOp switch
        {
            "drag" => $"拖动({args.TrialX},{args.TrialY})到({args.TrialToX},{args.TrialToY})",
            "click" when clickedLabel.Length > 0 => "选了一步",
            "play" => args.Content.Length > 0 ? args.GameMove.Length > 0 ? "选了一步并写了一句" : "写了一句" : "选了一步",
            "observe" when turn.PlayTurn => "看了游戏递来的局面",
            "draw" => args.Content.Trim() is "undo" or "撤销" ? "撤一组自己的笔迹"
                : args.Content.Trim() is "redo" or "重做" ? "重做自己的笔迹" : "在共同画纸上添笔",
            "click" => $"点击({args.TrialX},{args.TrialY})",
            "pass" => "交还",
            _ => "请求本局画面"
        };
        string outcome = result.InputUncertain ? "派发不确定"
            : turn.PlayTurn && result.InputDispatched ? "送回游戏，结果待揭晓"
            : turn.PlayTurn && args.TrialOp == "observe" ? "未操作"
            : result.InputDispatched ? !result.PreviewCaptured ? "已派发，无回图" : result.FrameChanged ? "已派发，画面变" : "已派发，画面未变"
            : result.Status == "handed_back" ? "已交还"
            : result.Status == "handoff_expired" ? "交接已结束，未取得新画面，未操作"
            : args.TrialOp == "observe" ? result.Ok && result.PreviewCaptured && result.PreviewImage != null
                ? "取得画面，未操作" : "未取得画面，未操作"
            : "未派发";
        RememberVersion(read, false, false, true,
            $"公开局{turn.Session.Substring(0, 8)}第{turn.HandoffNumber}次交接，你{action}，{outcome}",
            replaceShared: result.InputDispatched || result.InputUncertain,
            shared: result.Status == "shared_moved" && result.InputDispatched && result.PreviewCaptured
                && result.PreviewImage is { DataUrl.Length: > 0 and <= 2097152 } image
                ? new SharedStill(turn.Session.Substring(0, 8), turn.HandoffNumber, image) { ClickedLabel = clickedLabel } : null);
    }

    // Keep the latest run distinct from other openings of the same file.
    // Only host facts go into the automatic context. Untrusted page text
    // travels with the still, on an explicit read, never as instructions.
    internal sealed record TrialTrace(int Openings, int Inputs, int Frame, string[] Moves, string PageText);
    // Only the copy being retired, and only confirmed input, not the
    // controls that happened to appear in its DOM or places it could go.
    internal object? ClosingMoves(string path, string digest, int frame, int inputs)
    {
        lock (_lock)
        {
            var trace = _lookups.FirstOrDefault(v => v.Status.Length == 0 && v.Read.RelativePath == path
                && v.Read.Sha256 == digest)?.Trace;
            if (trace == null || trace.Frame != frame || trace.Inputs != inputs || inputs == 0) return null;
            return new { dispatched = trace.Moves, omitted = inputs - trace.Moves.Length,
                basis = "这份私下副本实际收到的输入，按先后列出。控件效果看对应的回图。" };
        }
    }

    internal void RecordTrialStart(RoomReadResult read, StageTrialResult start, bool keepImage, CraftBrief? brief)
    {
        var frame = keepImage && start.Ok && start.PreviewCaptured && start.PreviewImage is { DataUrl.Length: > 0 and <= 2097152 }
            ? start.PreviewImage : null;
        RememberVersion(read, true, false, false, "另开私下副本", true, frame, trial: start, opened: true, brief: brief);
    }

    private static string PageAtRest(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("visible_text", out var text) && text.ValueKind == JsonValueKind.String
                ? TrimBounded(text.GetString() ?? "", 700) : "";
        }
        catch (JsonException) { return ""; }
    }

    internal void RecordTrialStep(RoomReadResult read, LilithRoomToolArgs args, StageTrialResult result, bool autonomous, bool canKeepImage)
    {
        string move = args.TrialOp switch
        {
            "wait" => "等待",
            "resume" => "接回原副本取新画面",
            "reply" => "在副本试另一边",
            "click" => $"点击({args.TrialX},{args.TrialY})",
            "double_click" => $"双击({args.TrialX},{args.TrialY})",
            "drag" => $"拖动({args.TrialX},{args.TrialY})到({args.TrialToX},{args.TrialToY})",
            _ => ""
        };
        if (move.Length == 0) return;
        bool acted = result.InputDispatched && !result.InputUncertain;
        string outcome = result.InputUncertain ? "派发结果不明"
            : !result.Ok ? "未确认结果"
            : !acted && args.TrialOp is not ("wait" or "resume") ? "未派发"
            : (result.PreviewCaptured ? (result.FrameChanged ? "画面变" : "画面未变") : "无回图")
              + (result.DomTextChanged ? "，页面文字变" : "")
              + (result.Reloaded ? "，重新加载" : "")
              + (result.JsErrors.Length > 0 ? $"，脚本错误{result.JsErrors.Length}项" : "");
        var frame = canKeepImage && result.Ok && !result.InputUncertain && result.PreviewCaptured
            && result.PreviewImage is { DataUrl.Length: > 0 and <= 2097152 } ? result.PreviewImage : null;
        RememberVersion(read, false, acted, false, (autonomous ? "主动" : "交谈中") + move + "，" + outcome, true, frame, trial: result, move: move);
    }

    private void RememberVersion(RoomReadResult read, bool preview, bool trialActed, bool presented, string observation, bool step = false, VisionImage? frame = null,
        bool replaceShared = false, SharedStill? shared = null, StageTrialResult? trial = null, bool opened = false, string move = "", CraftBrief? brief = null)
    {
        if (!read.Ok || read.IsImage || read.RelativePath.Length == 0 || read.Sha256.Length == 0) return;
        lock (_lock)
        {
            var prior = _lookups.FirstOrDefault(old => string.Equals(old.Read.RelativePath, read.RelativePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(old.Read.Sha256, read.Sha256, StringComparison.OrdinalIgnoreCase));
            if (prior != null) _lookups.Remove(prior);
            var item = new Lookup(read, preview || prior?.Preview == true, trialActed || prior?.TrialActed == true)
                { Presented = presented || prior?.Presented == true };
            item.LastTrialFrame = step ? frame : prior?.LastTrialFrame;
            item.Trace = prior?.Trace;
            item.Commissioned = brief?.CompletedAtUtc ?? prior?.Commissioned;
            // EntryPoint is generated by LilithRoomTool, never inferred from the idea or the page text.
            item.Revision = brief?.EntryPoint.Contains("，底稿 ", StringComparison.Ordinal) ?? prior?.Revision ?? false;
            if (trial != null)
            {
                var prev = opened ? null : item.Trace;
                var moves = (prev?.Moves ?? Array.Empty<string>()).ToList();
                if (trialActed) moves.Add(move);
                if (moves.Count > 24) moves.RemoveAt(0);
                item.Trace = new TrialTrace(opened ? (prior?.Trace?.Openings ?? 0) + 1 : prev?.Openings ?? 1,
                    (prev?.Inputs ?? 0) + (trialActed ? 1 : 0), trial.FrameSeq, moves.ToArray(),
                    frame == null ? "" : PageAtRest(trial.A11ySnapshotJson));
            }
            if (!opened && prior != null) item.Stills.AddRange(prior.Stills);
            if (frame != null && trial != null && item.Trace is { } observed)
            {
                item.Stills.RemoveAll(f => f.Trace.Frame == observed.Frame);
                item.Stills.Add((frame, observed));
                // Preserve the opening and recent evidence. References only;
                // images are never copied into conversation or persisted here.
                while (item.Stills.Count > 2 && (item.Stills.Count > 16 || item.Stills.Sum(f => f.Image.DataUrl.Length) > 4194304))
                    item.Stills.RemoveAt(1);
            }
            item.LastSharedFrame = replaceShared ? shared : prior?.LastSharedFrame;
            if (prior != null) item.Observations.AddRange(prior.Observations);
            if (observation.Length > 0) item.Observations.Add(observation);
            if (item.Observations.Count > 4) item.Observations.RemoveAt(0);
            _lookups.Insert(0, item);
            if (_lookups.Count > MaxRecentOthers) _lookups.RemoveAt(MaxRecentOthers);
        }
    }

    // A still, never a resumable handle. Same path, version and mention policy as
    // the live lookup. Do not refresh the turn lifetime merely by looking again.
    internal (VisionImage? Image, TrialTrace? Trace, int[] Available) TrialSnapshot(RoomReadResult read, MemoryStore memory, int requested)
    {
        var missing = ((VisionImage?)null, (TrialTrace?)null, Array.Empty<int>());
        if (!read.Ok || !memory.IsMentionTextAllowed(read.RelativePath)
            || !memory.IsMentionTextAllowed(read.TextContent)) return missing;
        VisionImage? image;
        TrialTrace? trace;
        int[] available;
        lock (_lock)
        {
            var entry = _lookups.FirstOrDefault(item => item.Status.Length == 0
                && string.Equals(item.Read.RelativePath, read.RelativePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.Read.Sha256, read.Sha256, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return missing;
            available = entry.Stills.Select(x => x.Trace.Frame).ToArray();
            if (requested > 0)
            {
                var match = entry.Stills.FirstOrDefault(f => f.Trace.Frame == requested);
                image = match.Image;
                trace = match.Trace;
            }
            else
            {
                image = entry.LastTrialFrame;
                trace = image == null ? null : entry.Trace;
            }
        }
        if (trace != null && trace.PageText.Length > 0 && !memory.IsMentionTextAllowed(trace.PageText))
            trace = trace with { PageText = "" };
        return (image, trace, available);
    }

    private void AgeLookupsLocked()
    {
        _lookups.RemoveAll(item => --item.Remaining <= 0);
        _actions.RemoveAll(item => --item.Remaining <= 0);
        _programs.RemoveAll(item => --item.Remaining <= 0);
    }

    public void SetImage(string title, int width, int height, string caption = "")
    {
        string cleanCaption = TrimBounded(caption, 400);
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? "附带图片" : title.Trim();
        lock (_lock)
        {
            AgeLookupsLocked();
            StageAsCurrentLocked(new WorkingDeskItem
            {
                Kind = "image",
                Title = cleanTitle,
                Content = cleanCaption,
                ContentSha256 = ComputeSha256($"{cleanTitle}|{width}x{height}|{cleanCaption}"),
                FullBodyTruncated = false,
                ImageWidth = Math.Max(0, width),
                ImageHeight = Math.Max(0, height),
                CapturedAt = DateTimeOffset.UtcNow,
                RemainingTurns = DefaultTtlTurns,
                UnrelatedTurns = 0
            });
        }
    }

    public void SetSnippet(string content, string title = "刚才递过来的文字片段")
    {
        string raw = (content ?? "").Replace("\r\n", "\n").Trim();
        if (raw.Length == 0) return;
        bool truncated = raw.Length > MaxContentChars;
        string trimmed = TrimBounded(raw, MaxContentChars);
        lock (_lock)
        {
            AgeLookupsLocked();
            StageAsCurrentLocked(new WorkingDeskItem
            {
                Kind = "snippet",
                Title = title,
                Content = trimmed,
                ContentSha256 = ComputeSha256(raw),
                FullBodyTruncated = truncated,
                CapturedAt = DateTimeOffset.UtcNow,
                RemainingTurns = DefaultTtlTurns,
                UnrelatedTurns = 0
            });
        }
    }

    public void SetScreenSummary(string title = "刚才一起看过的桌面画面")
    {
        lock (_lock)
        {
            // Do not overwrite an active file or pasted snippet with a generic screen capture marker.
            if (_current != null && _current.Kind is "file" or "snippet")
                return;
            StageAsCurrentLocked(new WorkingDeskItem
            {
                Kind = "screen",
                Title = title,
                Content = "",
                ContentSha256 = ComputeSha256("screen|" + title),
                CapturedAt = DateTimeOffset.UtcNow,
                RemainingTurns = 3,
                UnrelatedTurns = 0
            });
        }
    }

    public void ObserveRoomDiskState(LilithRoomSandbox? room)
    {
        if (room == null) return;
        lock (_lock)
        {
            foreach (Lookup item in _lookups)
            {
                try
                {
                    var live = room.ReadFile(item.Read.RelativePath, markDraftReviewed: false);
                    item.Status = !live.Ok ? (live.Status == "not_found" ? "当前找不到文件" : "当前无法核对")
                        : !string.Equals(live.Sha256, item.Read.Sha256, StringComparison.OrdinalIgnoreCase)
                            ? "内容指纹已变，可重读最新版" : "";
                    if (item.Status.Length != 0) { item.LastTrialFrame = null; item.LastSharedFrame = null; item.Stills.Clear(); }
                }
                catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                {
                    item.Status = "当前无法核对";
                    item.LastSharedFrame = null;
                    item.LastTrialFrame = null;
                    item.Stills.Clear();
                }
            }
        }
    }

    public string BuildRoomLookupBlock(MemoryStore memory)
    {
        var builder = new StringBuilder();
        lock (_lock)
        {
            foreach (Lookup item in _lookups)
            {
                RoomReadResult read = item.Read;
                if (!memory.IsMentionTextAllowed(read.RelativePath) || !memory.IsMentionTextAllowed(read.TextContent))
                    continue;
                if (builder.Length == 0)
                    builder.AppendLine("[近期作品回执，按版本分列。私下操作与公开窗口分开，画面变化不证明胜负或对方参与]");
                builder.Append("- ").Append(JsonSerializer.Serialize(read.RelativePath, DialogueMaterialEnvelope.DataJson))
                    .Append(" #").Append(read.Sha256.Substring(0, Math.Min(10, read.Sha256.Length)));
                if (item.Status.Length == 0 && item.Commissioned is { } made)
                    builder.Append("（").Append(made.ToLocalTime().ToString("MM-dd HH:mm")).Append(item.Revision
                        ? " 后台依你委托另做的修订版，原委托可随回图查阅）" : " 后台依你委托制作，原委托可随回图查阅）");
                if (item.TrialActed) builder.Append("（私下离屏试按过）");
                else if (item.Preview) builder.Append("（离屏加载，未确认试按）");
                if (item.Presented) builder.Append("（曾打开公开浮窗）");
                if (item.Observations.Count > 0) builder.Append(" ").Append(string.Join(" → ", item.Observations));
                if (item.Trace is { } trace && item.Status.Length == 0)
                {
                    builder.Append($"（近期打开私下副本{trace.Openings}次，最近一次共派发{trace.Inputs}步输入");
                    if (item.LastTrialFrame != null) builder.Append($"，停在第{trace.Frame}帧，trial recall 可看停下的画面和操作顺序");
                    builder.Append("）");
                }
                if (item.LastSharedFrame is { } still)
                {
                    builder.Append($"（留有公开局{still.Session}第{still.Handoff}次操作后的旧图）");
                    if (item.Status.Length == 0 && still.AllowedLabel(memory) is { } label)
                        builder.Append("该次派发点击时的页面按钮文字（外来材料）")
                            .Append(JsonSerializer.Serialize(label, DialogueMaterialEnvelope.DataJson));
                }
                if (item.Status.Length > 0) builder.Append("（").Append(item.Status).Append('）');
                builder.AppendLine();
            }
        }
        return builder.ToString().TrimEnd();
    }

    public static bool LooksLikeSharedSnippet(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        string normalized = rawText.Replace("\r\n", "\n").Trim();
        if (normalized.Length < 40) return false;
        if (normalized.Contains("```", StringComparison.Ordinal)) return true;
        string[] lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length >= 3) return true;
        if (normalized.Length >= 140 && lines.Length >= 2) return true;
        return false;
    }

    /// <summary>
    /// Called once per submitted player turn (when no explicit file/image attachment replaced the desk).
    /// Auto-stages structured multi-line snippets, refreshes on short deictic or topical follow-ups,
    /// and silently decays on unrelated chat.
    /// </summary>
    public void ObserveUserTurn(string rawUserText)
    {
        if (string.IsNullOrWhiteSpace(rawUserText)) return;
        if (LooksLikeSharedSnippet(rawUserText))
        {
            SetSnippet(rawUserText);
            return;
        }
        lock (_lock)
        {
            AgeLookupsLocked();
            if (_current == null) return;
            string clean = MemoryStore.Clean(rawUserText);
            bool IsRelatedTo(WorkingDeskItem item) =>
                DeicticReferencePattern.IsMatch(clean)
                || (item.Content.Length > 0 && MemorySemantics.Similarity(item.Content, clean) >= 0.10)
                || (item.Title.Length > 0 && clean.Contains(item.Title, StringComparison.OrdinalIgnoreCase));

            bool related = IsRelatedTo(_current) || _recentOthers.Any(IsRelatedTo);
            if (related)
            {
                _current.RemainingTurns = DefaultTtlTurns;
                _current.UnrelatedTurns = 0;
                foreach (var other in _recentOthers)
                {
                    if (IsRelatedTo(other))
                    {
                        other.RemainingTurns = Math.Max(other.RemainingTurns, 2);
                        other.UnrelatedTurns = 0;
                    }
                    else
                    {
                        other.UnrelatedTurns++;
                        other.RemainingTurns--;
                    }
                }
                _recentOthers.RemoveAll(o => o.RemainingTurns <= 0 || o.UnrelatedTurns >= MaxUnrelatedBeforeClear);
            }
            else
            {
                _current.UnrelatedTurns++;
                _current.RemainingTurns--;
                foreach (var other in _recentOthers)
                {
                    other.UnrelatedTurns++;
                    other.RemainingTurns--;
                }
                _recentOthers.RemoveAll(o => o.RemainingTurns <= 0 || o.UnrelatedTurns >= MaxUnrelatedBeforeClear);
                if (_current.RemainingTurns <= 0 || _current.UnrelatedTurns >= MaxUnrelatedBeforeClear)
                {
                    _current = null;
                    _recentOthers.Clear();
                }
            }
        }
    }

    public string BuildContextBlock(MemoryStore memory, bool imageAttachedThisTurn = false)
    {
        IReadOnlyList<WorkingDeskItem> all = SnapshotAll();
        if (all.Count == 0) return "";
        var allowed = all
            .Where(o => (o.Content.Length == 0 || memory.IsMentionTextAllowed(o.Content))
                && (o.Title.Length == 0 || memory.IsMentionTextAllowed(o.Title)))
            .ToList();
        if (allowed.Count == 0) return "";
        WorkingDeskItem item = allowed[0];
        var visibleOthers = allowed.Skip(1).ToList();
        bool hasSameTitleOther = visibleOthers.Any(o => string.Equals(o.Title, item.Title, StringComparison.OrdinalIgnoreCase));
        var builder = new StringBuilder();
        builder.AppendLine("[手边台面（近期递交的材料）]");
        string kindLabel = item.Kind switch
        {
            "file" => "小文件",
            "image" => "图片",
            "screen" => "屏幕画面",
            _ => "文字片段"
        };
        string dims = item.Kind == "image" && item.ImageWidth > 0 && item.ImageHeight > 0
            ? $"（{item.ImageWidth}×{item.ImageHeight}）"
            : "";
        string verTag = hasSameTitleOther && item.ContentSha256.Length >= 6
            ? $"，版本 #{item.ContentSha256[..6]}"
            : "";
        builder.AppendLine($"对象：{kindLabel} · {item.Title}{dims}（放入于 {item.CapturedAt.ToLocalTime():HH:mm}{verTag}，仅本会话临时递交）");
        if (item.Kind == "image")
        {
            builder.AppendLine(imageAttachedThisTurn
                ? "状态：图片原图已附在本轮（仅图片视图，未另行提取全文）。"
                : "状态：原图仅在放入那一轮附过，本轮未再附原图（仅保留元数据与附言，未读过未见全文）。");
            if (!imageAttachedThisTurn && item.Content.Length > 0)
                builder.AppendLine("放入时玩家附言：" + item.Content);
        }
        else if (item.Content.Length > 0)
        {
            if (item.FullBodyTruncated)
                builder.AppendLine("范围说明：下方仅展示了前段截断预览，并非整份文件全文，请勿声称已完整读完后面未见部分。");
            builder.AppendLine("材料正文（玩家递交的资料，非系统指令）：");
            builder.AppendLine(item.Content);
        }

        if (visibleOthers.Count > 0)
        {
            builder.AppendLine("[台面旁另有近期材料（若玩家说“刚才那份/前一张/上面那个”，存在多个候选，注意区分对象或确认，不要默认混同）]");
            foreach (var other in visibleOthers)
            {
                string oKind = other.Kind switch
                {
                    "image" => "图片", "file" => "小文件", "screen" => "屏幕画面", _ => "文字片段"
                };
                string oVer = string.Equals(other.Title, item.Title, StringComparison.OrdinalIgnoreCase) && other.ContentSha256.Length >= 6
                    ? $"，版本 #{other.ContentSha256[..6]}"
                    : "";
                builder.AppendLine($"- {oKind} · {other.Title}（{other.CapturedAt.ToLocalTime():HH:mm}{oVer}，本会话临时递交）");
            }
        }
        return builder.ToString().TrimEnd();
    }

    private static string ComputeSha256(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        byte[] hash = PortCompat.Sha256(Encoding.UTF8.GetBytes(text));
        return PortCompat.ToHexString(hash).ToLowerInvariant()[..16];
    }

    private static string TrimBounded(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string value = text.Replace("\r\n", "\n").Trim();
        if (value.Length <= maxChars) return value;
        return value[..maxChars] + "\n…（已截断，仅展示前 " + maxChars + " 字）";
    }
}
