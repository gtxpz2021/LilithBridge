using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class WorkingDeskHandoff
{
    // Short-lived receipts, never speech, personality traits or a to-do queue.
    // The source of a saved program lives with the selected edition on disk.
    private sealed record ProgramReceipt(DateTimeOffset At, bool Alone, string Operation, string Kind,
        string? Output, string? Program, bool? Linked, string? Used, int Changes)
    {
        internal int Remaining = MaxUnrelatedBeforeClear;
        internal bool Permitted(BridgeConfig config, MemoryStore memory) =>
            (Used is not ("#turn" or "#activity") || config.InterventionInquiryEnabled)
            && (Used != "#activity" || config.TraceEnabled)
            && (Operation != "compose" || config.EmbodiedRoomEnabled)
            && (Output == null || memory.IsMentionTextAllowed(Output))
            && (Program == null || memory.IsMentionTextAllowed(Program))
            && (Used == null || memory.IsMentionTextAllowed(Used));
    }
    private readonly List<ProgramReceipt> _programs = new();

    internal void RecordPlacement(bool alone, string path, bool linked)
    {
        lock (_lock)
        {
            _programs.Add(new(DateTimeOffset.UtcNow, alone, "compose", "page", path, null, linked, null, 0));
            if (_programs.Count > 12) _programs.RemoveAt(0);
        }
    }

    internal void RecordInspection(bool alone, string key, string form)
    {
        // No body, path outside the desk, user-supplied title or ephemeral handle.
        if (key.StartsWith("#", StringComparison.Ordinal)
            && key is not ("#activity" or "#turn" or CellStudies.Art)) return;
        lock (_lock)
        {
            _programs.Add(new(DateTimeOffset.UtcNow, alone, "read", form, null, null, null, key, 0));
            if (_programs.Count > 12) _programs.RemoveAt(0);
        }
    }

    internal void RecordProgram(bool alone, CellCall call, string kind, string? output = null,
        string? program = null, bool? linked = null)
    {
        if (kind is not ("error" or "timeout" or "text" or "json" or "png")) return;
        if (call.Action == "keep" && output == null && program == null) return;
        // Transient refs such as #r1 do not identify an object in a later turn.
        string? used = call.Command.Length == 0 || call.Command.StartsWith("#", StringComparison.Ordinal)
            ? null : call.Command;
        lock (_lock)
        {
            _programs.Add(new(DateTimeOffset.UtcNow, alone, call.Action, kind, output, program, linked, used, call.Edits.Length));
            if (_programs.Count > 12) _programs.RemoveAt(0);
        }
    }

    internal string ProgramBlock(BridgeConfig config, MemoryStore memory)
    {
        if (!config.EmbodiedVerbsEnabled || !config.EmbodiedCodeEnabled) return "";
        ProgramReceipt[] snapshot;
        lock (_lock) snapshot = _programs.ToArray();
        var visible = snapshot.Where(p => p.Permitted(config, memory)).ToArray();
        if (visible.Length == 0) return "";
        string Ref(string label) => JsonSerializer.Serialize(label, DialogueMaterialEnvelope.DataJson);
        var recent = visible.Where(p => p.Output != null || p.Program != null).Reverse().Take(3).Reverse()
            .Select(p => (p.Alone ? "主动时" : "交谈时")
                + (p.Program != null ? "留了程序 " + Ref(p.Program) : "")
                + (p.Output != null ? (p.Operation == "compose" ? "存了独立页 " : p.Output.StartsWith("shelf/", StringComparison.Ordinal) ? "留底稿 " : "放入对方的结果目录 ") + Ref(p.Output) : "")).ToArray();
        var lastRead = visible.LastOrDefault(p => p.Operation == "read");
        int failed = visible.Count(p => p.Kind is "error" or "timeout");
        return "[近期工作台回执] 运行" + visible.Count(p => p.Operation == "run") + "次"
            + (lastRead != null ? (lastRead.Alone ? "，最近一次主动时取回 " : "，最近一次交谈时取回 ") + Ref(lastRead.Used!) : "")
            + (failed > 0 ? "，其中报错或超时" + failed + "次" : "")
            + (recent.Length > 0 ? "。" + string.Join("，", recent)
                + "。用 lilith_code read 可复查文件或程序，独立页需先用 lilith_room inspect。未确认对方看过。" : "。")
            + " 操作明细在 #actions。";
    }

    internal CellInput Actions(BridgeConfig config, MemoryStore memory, LilithRoomSandbox? room, LilithCraftWorker? worker)
    {
        ProgramReceipt[] programs;
        Lookup[] copies;
        ActionObservation[] actions;
        lock (_lock)
        {
            programs = _programs.ToArray();
            copies = config.EmbodiedRoomEnabled && config.EmbodiedRoomTrialEnabled ? _lookups.ToArray() : Array.Empty<Lookup>();
            actions = _actions.Where(a => a.Web ? config.EmbodiedWebForageEnabled : config.EmbodiedStageActEnabled).ToArray();
        }
        var trials = new List<object>();
        var seen = new HashSet<(string, string)>();
        foreach (var entry in copies)
        {
            if (room == null || entry.Trace is not { } trace || entry.Status.Length != 0) continue;
            var file = room.ReadFile(entry.Read.RelativePath, markDraftReviewed: false);
            if (!file.Ok || file.Sha256 != entry.Read.Sha256 || !memory.IsMentionTextAllowed(file.RelativePath)
                || !memory.IsMentionTextAllowed(file.TextContent)) continue;
            var order = worker?.FindBriefChecked(file.RelativePath, file.Sha256, file.TextContent);
            seen.Add((file.RelativePath, file.Sha256));
            trials.Add(new
            {
                path = file.RelativePath, digest = file.Sha256, trace.Openings, trace.Inputs, trace.Moves,
                trace.Frame, saved_frame = entry.LastTrialFrame != null, public_window_opened = entry.Presented,
                commissioned = order == null ? null : new { order.EntryPoint, order.CompletedAtUtc, order.Idea }
            });
        }
        var made = new List<object>();
        if (config.EmbodiedRoomEnabled && room != null && worker != null)
            foreach (var (path, digest, order) in worker.RecentCompleted(room))
            {
                if (seen.Contains((path, digest)) || !memory.IsMentionTextAllowed(path)
                    || !memory.IsMentionTextAllowed(order.Idea)) continue;
                made.Add(new { path, digest, order.EntryPoint, order.CompletedAtUtc, order.Idea });
                if (made.Count == 4) break;
            }
        return new("#actions", ReviewContext.Serialize(new
        {
            basis = "这里只有近期操作，重开后可能看不到。以前保存的程序和文件可用 list 查目录。程序按先后，试用按版本。没有在手轨迹的已完成委托另列，无法据此断定试过或没试过。主动轮没有新玩家输入。原委托是当时的想法，页内效果和对方是否看到另计。文件名和委托为引用资料。",
            programs = programs.Where(v => v.Permitted(config, memory)).Select(v => new
            {
                at = v.At, autonomous = v.Alone, action = v.Operation, result = v.Kind, file_ref = v.Output,
                saved_command = v.Program, origin_linked = v.Linked, used = v.Used, edits = v.Changes
            }),
            trials, completed_without_current_trace = made, other = actions.Select(v => new { autonomous = v.Autonomous, fact = v.Fact })
        }));
    }
}
