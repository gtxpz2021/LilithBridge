using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

// The room's working file can change independently of what was handed over.
// Only single-file local creations are published here. No live WebView state.
internal sealed record SharedWork(string OriginalPath, string Sha256, int Width, int Height)
{
    internal string PathInRoom => LilithRoomSandbox.EditionFolder + "/" + Sha256.ToLowerInvariant()
        + Path.GetExtension(OriginalPath).ToLowerInvariant();

    internal bool Valid => !string.IsNullOrEmpty(OriginalPath) && OriginalPath.StartsWith("creations/", StringComparison.OrdinalIgnoreCase)
        && LilithRoomSandbox.IsPresentablePath(OriginalPath)
        && Sha256 is { Length: 64 } && Sha256.All(Uri.IsHexDigit);

    internal RoomReadResult? Resolve(LilithRoomSandbox room, MemoryStore memory, DateTimeOffset at)
    {
        if (!Valid || !room.ResolveSafePath(OriginalPath, false, out _, out string normal, out _)
            || normal != OriginalPath) return null;
        var copy = room.ReadFile(PathInRoom, markDraftReviewed: false);
        return copy.Ok && !copy.IsImage && string.Equals(copy.Sha256, Sha256, StringComparison.OrdinalIgnoreCase)
            && memory.AllowsOwnDraft(OriginalPath, copy.TextContent, at) ? copy : null;
    }

    internal static string SourceFor(SharedWork? work, string path, string digest) =>
        work is { Valid: true } && string.Equals(path, work.PathInRoom, StringComparison.OrdinalIgnoreCase)
        && string.Equals(work.Sha256, digest, StringComparison.OrdinalIgnoreCase) ? work.OriginalPath : path;

    // Put the relation on the evidence itself, where a rerun, review or
    // second read would otherwise consist of two equally plausible paths.
    internal string LocateReceipt(string receipt)
    {
        try
        {
            if (JsonNode.Parse(receipt) is not JsonObject result || result["path"]?.ToString() is not { } path)
                return receipt;
            bool shelf = string.Equals(path, PathInRoom, StringComparison.OrdinalIgnoreCase);
            if (!shelf && !string.Equals(path, OriginalPath, StringComparison.OrdinalIgnoreCase)) return receipt;
            var sha = (result["loaded_bytes_sha256"] ?? result["sha256"])?.ToString();
            bool same = string.Equals(sha, Sha256, StringComparison.OrdinalIgnoreCase);
            result["relation_to_selected_page"] = shelf && same
                ? "这是对方在稿页上指的那一版。"
                : shelf ? "稿页副本，未能确认与递出时一致。"
                : same ? "工作文件，与对方所指稿页的内容一致。"
                : "工作文件。对方指的是另一份，稿页上的定版 #page。";
            return ReviewContext.Serialize(result);
        }
        catch (JsonException) { return receipt; }
    }

    internal object? Reference() => !Valid ? null : new { handed_edition = PathInRoom, work_file_at_time = OriginalPath, sha256 = Sha256 };
}

internal sealed partial class LilithRoomSandbox
{
    internal const string EditionFolder = ".lilith-shelf-v1";

    // Copy bytes, including any encoding marker. Publishing must never
    // overwrite a file. The archived version counts against the room quota.
    internal SharedWork? KeepEdition(RoomReadResult read, int width, int height)
    {
        if (!read.Ok || read.IsImage || !ResolveSafePath(read.RelativePath, false, out string source, out string path, out _)) return null;
        var edition = new SharedWork(path, read.Sha256, width, height);
        if (!edition.Valid) return null;
        lock (_lock)
        {
            if (!ResolveSafePath(edition.PathInRoom, false, out string dest, out _, out _)) return null;
            if (!File.Exists(dest))
            {
                if (new FileInfo(source).Length > MaxFileBytes || read.ByteSize + ComputeTotalRoomBytesLocked() > MaxTotalRoomBytes) return null;
                var bytes = File.ReadAllBytes(source);
                if (bytes.LongLength != read.ByteSize || ComputeSha256(bytes) != read.Sha256) return null;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (!ResolveSafePath(edition.PathInRoom, false, out dest, out _, out _)) return null;
                var tmp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        f.Write(bytes, 0, bytes.Length);
                    File.Move(tmp, dest);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
            var copy = ReadFile(edition.PathInRoom, markDraftReviewed: false);
            return copy.Ok && copy.Sha256 == read.Sha256 ? edition : null;
        }
    }
}

internal sealed partial class DialogueRequest
{
    internal bool CanLeaveWork => CanUseEncounterText && ReviewStore != null && !HandedOverPage
        && !IsUnpromptedQuiet && SharedTurn == null && RequestConfig.EmbodiedRoomEnabled;
}

internal sealed partial class BridgeController
{
    [HideFromIl2Cpp]
    private string LeaveSharedWork(DialogueRequest owner, LilithRoomSandbox room, LilithRoomToolArgs args, CancellationToken token)
    {
        static string Fail(string reason) => ReviewContext.Serialize(new { action = "leave", status = "not_executed",
            reason, window_shown = false, meaning = "这次没有把作品留在稿页里。" });
        try
        {
            if (!owner.CanLeaveWork || owner.EncounterWorkspace == null || owner.ReviewStore == null) return Fail("unavailable");
            var read = room.ReadFile(args.Path, markDraftReviewed: false);
            string text = string.IsNullOrWhiteSpace(args.Content) ? args.Title : args.Content;
            if (!read.Ok || read.IsImage || !read.RelativePath.StartsWith("creations/", StringComparison.OrdinalIgnoreCase)
                || !LilithRoomSandbox.IsPresentablePath(read.RelativePath) || string.IsNullOrWhiteSpace(args.Title)
                || !owner.ReviewStore.AllowsOwnDraft(args.Title, text, DateTimeOffset.UtcNow)
                || !owner.ReviewStore.AllowsOwnDraft(read.RelativePath, read.TextContent, DateTimeOffset.UtcNow)) return Fail("source_unavailable");
            int w = args.Width, h = args.Height;
            if ((w <= 0 || h <= 0) && room.TryReadPreferredStageSize(read.RelativePath, out int pw, out int ph))
            {
                if (w <= 0) w = pw;
                if (h <= 0) h = ph;
            }
            if (owner.IsCancelled || token.IsCancellationRequested) return Fail("cancelled");
            var work = room.KeepEdition(read, StageAirlockPolicy.ClampStageWidth(w), StageAirlockPolicy.ClampStageHeight(h));
            if (work == null || owner.IsCancelled || token.IsCancellationRequested) return Fail("version_unavailable");
            var result = owner.EncounterWorkspace.WriteEdition(args.Title, text, null, "shared_work", null, work);
            if (!result.Ok || result.Meta == null) return Fail(result.Reason);
            owner.HandedOverPage = true;
            owner.NoteEncounter(LookupReceipt.PageShared);
            NativeEventLog.Trace("room.left_on_shelf", "mod", "lilith", read.RelativePath,
                $"sha={read.Sha256};revision={result.Meta.Revision};autonomous={owner.IsAutonomousImpulse}");
            return ReviewContext.Serialize(new { action = "leave", status = "shared", title = args.Title,
                revision = result.Meta.Revision, work = work.Reference(), window_shown = false,
                meaning = "作品的这一版已留在对方的稿页里。没有开窗，也没有对方已看或已玩的记录。" });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return Fail("storage_unavailable");
        }
    }

    [HideFromIl2Cpp]
    private async Task<string> OpenWorkFromPageAsync(EncounterDraftVersionMeta page)
    {
        try
        {
            if (!_config.SealedEncounterEnabled || !_config.EmbodiedRoomEnabled || !_config.EmbodiedVerbsEnabled)
                return "小房间或稿页当前未启用";
            var room = EnsureRoomSandbox();
            var item = new SealedEncounterWorkspace(DataPaths.Root()).ReadDraft(page.Name, page.Revision);
            if (item is not { } source || source.Meta.SourceKey != page.SourceKey || source.Meta.Sha256 != page.Sha256
                || source.Meta.SharedAtUtc == null || source.Meta.Work is not { } work || work != page.Work
                || !_memory.AllowsOwnDraft(page.Name, source.Text, page.SavedAtUtc)
                || work.Resolve(room, _memory, page.SavedAtUtc) == null) return "递来的这一版已不可用";
            if (_activePresentedStageVisible && _activePresentedStagePath == work.PathInRoom
                && string.Equals(_activePresentedStageSha256, work.Sha256, StringComparison.OrdinalIgnoreCase))
                return "这一版已在桌角打开";
            var result = await HandleRoomStageToolCallAsync(room, work.PathInRoom, page.Name, work.Width, work.Height,
                true, CancellationToken.None, false).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(result.Receipt);
            if (!doc.RootElement.TryGetProperty("presented_sha256", out var shown)
                || !string.Equals(shown.GetString(), work.Sha256, StringComparison.OrdinalIgnoreCase)) return "未能确认这一版在桌角打开";
            _sessionState.WorkingDesk.RecordPlayerOpening(work.PathInRoom, work.Sha256);
            return "";
        }
        catch (Exception e)
        {
            NativeEventLog.Trace("room.page_open_failed", "mod", "player", "page", e.GetType().Name);
            return "作品暂时打不开";
        }
    }
}
