using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LilithBridge;

internal sealed class RoomManifestEntry
{
    public string Sha256 { get; set; } = "";
    public DateTimeOffset LastModifiedUtc { get; set; }
    public string LastAuthor { get; set; } = "lilith";
    public string ReportedSha256 { get; set; } = "";
    // Optional, independent of file ownership, review and change delivery.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? TrialViewport { get; set; }
}

internal sealed class RoomManifest
{
    public Dictionary<string, RoomManifestEntry> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed record RoomWriteResult(bool Ok, string Status, string RelativePath, string Sha256, long ByteSize, string Error)
{
    public string ConflictCopyPath { get; init; } = "";
    public string ConflictCopySha256 { get; init; } = "";
    public bool ConflictCopyWritten { get; init; }
    public string DiskSha256 { get; init; } = "";
    public long DiskCreationUtcTicks { get; init; }
    public long DiskLastWriteUtcTicks { get; init; }
    public uint DiskVolumeSerial { get; init; }
    public ulong DiskFileIndex { get; init; }
}

internal sealed record RoomFileBaseline(
    bool Exists,
    string Sha256,
    long CreationTimeUtcTicks = 0,
    long LastWriteTimeUtcTicks = 0,
    long ByteSize = 0,
    uint VolumeSerial = 0,
    ulong FileIndex = 0)
{
    public bool HasIdentityGuard => Exists && (CreationTimeUtcTicks > 0 || LastWriteTimeUtcTicks > 0 || FileIndex > 0);
}

internal sealed record RoomReadResult(bool Ok, string Status, string RelativePath, bool IsImage, string TextContent, long ByteSize, string Sha256, string Error)
{
    internal bool CallsPlay { get; init; }
    internal string ReadingRange { get; init; } = "";
    internal object? GameSections { get; set; }
}

internal sealed record RoomDiffResult(bool HasChanges, string SingleLineSummary, IReadOnlyList<string> ModifiedByPlayer, IReadOnlyList<string> AddedByPlayer);

internal sealed record PendingRoomFileCommit(string RelativePath, string Sha256, DateTimeOffset LastModifiedUtc, string LastAuthor, string PriorManifestSha256 = "");

internal sealed record PendingRoomChangeBatch(RoomDiffResult Diff, IReadOnlyList<PendingRoomFileCommit> Commits)
{
    public IReadOnlyList<string> PrunedMissingPaths { get; init; } = Array.Empty<string>();
}

internal sealed record RoomListedFile(string path, long bytes, string last_author, string modified_utc)
{
    internal string KnownSha { get; init; } = "";
}

internal sealed record RoomListPageResult(
    IReadOnlyList<object> Files,
    int TotalCount,
    int ReturnedCount,
    int Offset,
    bool HasMore,
    IReadOnlyDictionary<string, int> SubdirectoryCounts);

/// <summary>
/// Canonical physical sandbox cage for LilithRoom/ plus tangible-continuity SHA-256 manifest diffing
/// and drafts/ sovereignty review tracking.
/// </summary>
internal sealed partial class LilithRoomSandbox
{
    public const int MaxFileBytes = 256 * 1024;          // 256 KB per text file
    public const long MaxReadImageBytes = 4L * 1024 * 1024; // 4 MB per read-only image
    public const long MaxTotalRoomBytes = 32L * 1024 * 1024; // 32 MB total quota
    public const int MaxReadTextChars = 24000;

    private static readonly HashSet<string> WritableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".svg", ".css", ".js", ".md", ".txt", ".json", ".canvas"
    };

    private static readonly HashSet<string> NoteWritableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".json", ".canvas"
    };

    private static readonly HashSet<string> ReadOnlyImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif"
    };

    private static readonly HashSet<string> PresentableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".svg"
    };

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly object _lock = new();
    private readonly string _canonicalRoot;
    private readonly string _canonicalRootWithSep;
    private readonly string _manifestPath;
    private readonly Dictionary<string, string> _reviewedDraftHashes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Deterministic test hook fired outside _lock during guarded writes with stages:
    /// "after_read", "after_check", "before_replace". Null in production (zero overhead).
    /// </summary>
    internal Action<string, string>? WriteStageHookForTests { get; set; }

    public string RootPath => _canonicalRoot;
    public string ManifestPath => _manifestPath;

    public LilithRoomSandbox(string dataRoot) : this(dataRoot, initialize: true) { }

    // Revalidating an old draft must not recreate a deleted room or its files.
    internal static bool ResolveExistingRoomRead(string roomRoot, string relativePath, out string fullPath)
    {
        fullPath = "";
        var root = PortCompat.TrimEndingDirectorySeparator(Path.GetFullPath(roomRoot));
        var parent = Path.GetDirectoryName(root);
        if (parent == null || !Directory.Exists(root)) return false;
        var sandbox = new LilithRoomSandbox(parent, initialize: false);
        return string.Equals(sandbox.RootPath, root, StringComparison.OrdinalIgnoreCase)
            && sandbox.ResolveSafePath(relativePath, false, out fullPath, out _, out _);
    }

    private LilithRoomSandbox(string dataRoot, bool initialize)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
            throw new ArgumentException("dataRoot is required", nameof(dataRoot));
        string rawRoom = Path.Combine(dataRoot, "LilithRoom");
        if (initialize) Directory.CreateDirectory(rawRoom);
        _canonicalRoot = Path.GetFullPath(rawRoom).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _canonicalRootWithSep = _canonicalRoot + Path.DirectorySeparatorChar;
        _manifestPath = Path.Combine(Path.GetFullPath(dataRoot), "state", "lilith-room-manifest.json");
        if (initialize) EnsureInitialLayout();
    }

    private void EnsureInitialLayout()
    {
        try
        {
            foreach (string sub in new[] { "creations", "clippings", "notes", "drafts" })
                Directory.CreateDirectory(Path.Combine(_canonicalRoot, sub));
            string readme = Path.Combine(_canonicalRoot, "notes", "README.txt");
            if (!File.Exists(readme))
            {
                string text = "LilithRoom — 莉莉丝的小房间。\n" +
                    "· creations/：她自己构思并在桌角浮窗里摆出来的互动小玩意与小画。\n" +
                    "· notes/ & clippings/：她随手记下的短便签和网上翻到的冷门小剪报。\n" +
                    "你可以直接编辑这里的文件，或者丢一张图片进来，她下次留意到改动时会认出来。";
                File.WriteAllText(readme, text, new UTF8Encoding(false));
                lock (_lock)
                {
                    RoomManifest m = LoadManifestLocked();
                    string hash = ComputeSha256(Encoding.UTF8.GetBytes(text));
                    m.Files["notes/README.txt"] = new RoomManifestEntry
                    {
                        Sha256 = hash,
                        ReportedSha256 = hash,
                        LastModifiedUtc = DateTimeOffset.UtcNow,
                        LastAuthor = "lilith"
                    };
                    SaveManifestLocked(m);
                }
            }
        }
        catch { }
    }

    public bool ResolveSafePath(string? relativePath, bool forWrite, out string fullPath, out string normalizedRel, out string error)
    {
        fullPath = "";
        normalizedRel = "";
        error = "";

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = "path_empty";
            return false;
        }
        string raw = relativePath.Trim();
        foreach (char c in raw)
        {
            if (c < 0x20 || c == 0x7F)
            {
                error = "control_char_blocked";
                return false;
            }
        }
        if (raw.StartsWith("\\\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal))
        {
            error = "unc_path_blocked";
            return false;
        }
        if (raw.Contains(':'))
        {
            error = "drive_or_stream_blocked";
            return false;
        }
        if (Path.IsPathRooted(raw) || raw.StartsWith('\\') || raw.StartsWith('/'))
        {
            error = "absolute_path_blocked";
            return false;
        }

        string[] segments = raw.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Length > 8)
        {
            error = "invalid_path_depth";
            return false;
        }

        foreach (string seg in segments)
        {
            if (seg == "." || seg == ".." || seg.Contains("..", StringComparison.Ordinal))
            {
                error = "path_traversal_blocked";
                return false;
            }
            string baseName = Path.GetFileNameWithoutExtension(seg);
            if (ReservedDeviceNames.Contains(baseName))
            {
                error = "reserved_device_name_blocked";
                return false;
            }
        }

        normalizedRel = string.Join("/", segments);
        string ext = Path.GetExtension(normalizedRel);
        if (forWrite && normalizedRel.StartsWith(EditionFolder + "/", StringComparison.OrdinalIgnoreCase))
        {
            error = "shared_edition_read_only";
            return false;
        }
        if (forWrite)
        {
            if (!WritableExtensions.Contains(ext))
            {
                error = "extension_not_allowed";
                return false;
            }
        }
        else
        {
            if (!WritableExtensions.Contains(ext) && !ReadOnlyImageExtensions.Contains(ext))
            {
                error = "extension_not_allowed";
                return false;
            }
        }

        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(_canonicalRoot, normalizedRel.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch
        {
            error = "invalid_path";
            return false;
        }

        if (!candidate.StartsWith(_canonicalRootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            error = "escaped_root_blocked";
            return false;
        }

        // Reject symlinks / junctions / reparse points along EVERY path segment from root to target!
        if (HasReparsePointOnPath(candidate))
        {
            error = "reparse_point_blocked";
            return false;
        }

        fullPath = candidate;
        return true;
    }

    private bool HasReparsePointOnPath(string targetFullPath)
    {
        try
        {
            if (Directory.Exists(_canonicalRoot) && (File.GetAttributes(_canonicalRoot) & FileAttributes.ReparsePoint) != 0)
                return true;

            string trimmedTarget = targetFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(trimmedTarget, _canonicalRoot, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!targetFullPath.StartsWith(_canonicalRootWithSep, StringComparison.OrdinalIgnoreCase))
                return true;

            string relative = targetFullPath[_canonicalRootWithSep.Length..];
            string[] parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            string cursor = _canonicalRoot;
            foreach (string part in parts)
            {
                cursor = Path.Combine(cursor, part);
                if (File.Exists(cursor) || Directory.Exists(cursor))
                {
                    FileAttributes attrs = File.GetAttributes(cursor);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
            }
            return false;
        }
        catch
        {
            return true; // Fail closed.
        }
    }

    public static bool IsPresentablePath(string normalizedRel) =>
        PresentableExtensions.Contains(Path.GetExtension(normalizedRel));

    public static bool IsNoteExtension(string? ext) =>
        !string.IsNullOrWhiteSpace(ext) && NoteWritableExtensions.Contains(ext);

    public static bool IsImageExtension(string? ext) =>
        !string.IsNullOrWhiteSpace(ext) && ReadOnlyImageExtensions.Contains(ext);

    public static bool IsDraftPath(string normalizedRel) =>
        normalizedRel.StartsWith("drafts/", StringComparison.OrdinalIgnoreCase);

    private static readonly Regex MetaStageSizePattern = new(
        @"name\s*=\s*[""']lilith-stage-size[""'][^>]*content\s*=\s*[""'](\d{3,4})\s*[xX×,]\s*(\d{3,4})[""']|content\s*=\s*[""'](\d{3,4})\s*[xX×,]\s*(\d{3,4})[""'][^>]*name\s*=\s*[""']lilith-stage-size[""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex DataStageSizePattern = new(
        @"data-stage-size\s*=\s*[""'](\d{3,4})\s*[xX×,]\s*(\d{3,4})[""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public bool TryResolveSafeDirectory(string? relativeDir, out string normalizedDir)
    {
        normalizedDir = "";
        string raw = (relativeDir ?? "").Trim();
        if (raw.Length == 0 || raw is "." or "/" or "\\")
        {
            normalizedDir = "";
            return true;
        }
        foreach (char c in raw)
        {
            if (c < 0x20 || c == 0x7F)
                return false;
        }
        if (raw.Contains(':') || raw.StartsWith("\\\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal))
            return false;

        string clean = raw.Replace('\\', '/').Trim('/');
        if (clean.Length == 0 || clean == ".")
        {
            normalizedDir = "";
            return true;
        }
        string[] segs = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length == 0 || segs.Length > 6)
            return false;
        foreach (string seg in segs)
        {
            if (seg == "." || seg == ".." || seg.Contains("..", StringComparison.Ordinal) || ReservedDeviceNames.Contains(seg))
                return false;
        }
        string norm = string.Join("/", segs);
        string cand;
        try { cand = Path.GetFullPath(Path.Combine(_canonicalRoot, norm.Replace('/', Path.DirectorySeparatorChar))); }
        catch { return false; }

        if (!cand.StartsWith(_canonicalRootWithSep, StringComparison.OrdinalIgnoreCase))
            return false;
        if (HasReparsePointOnPath(cand) || !Directory.Exists(cand))
            return false;

        normalizedDir = norm;
        return true;
    }

    public static bool TryParsePreferredStageSize(string? htmlOrSvg, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(htmlOrSvg))
            return false;
        string head = htmlOrSvg.Length > 4096 ? htmlOrSvg[..4096] : htmlOrSvg;
        Match m = MetaStageSizePattern.Match(head);
        if (m.Success)
        {
            string ws = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value;
            string hs = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[4].Value;
            if (int.TryParse(ws, out int w) && int.TryParse(hs, out int h) && w > 0 && h > 0)
            {
                width = StageAirlockPolicy.ClampStageWidth(w);
                height = StageAirlockPolicy.ClampStageHeight(h);
                return true;
            }
        }
        Match dm = DataStageSizePattern.Match(head);
        if (dm.Success && int.TryParse(dm.Groups[1].Value, out int dw) && int.TryParse(dm.Groups[2].Value, out int dh) && dw > 0 && dh > 0)
        {
            width = StageAirlockPolicy.ClampStageWidth(dw);
            height = StageAirlockPolicy.ClampStageHeight(dh);
            return true;
        }
        return false;
    }

    public bool TryReadPreferredStageSize(string relativePath, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!ResolveSafePath(relativePath, forWrite: false, out string fullPath, out string normRel, out _))
            return false;
        if (!IsPresentablePath(normRel) || !File.Exists(fullPath))
            return false;
        try
        {
            string text = File.ReadAllText(fullPath, Encoding.UTF8);
            return TryParsePreferredStageSize(text, out width, out height);
        }
        catch
        {
            return false;
        }
    }

    public RoomWriteResult WriteText(string relativePath, string content, string author = "lilith")
    {
        if (!ResolveSafePath(relativePath, forWrite: true, out string fullPath, out string normRel, out string error))
            return new RoomWriteResult(false, "rejected", relativePath ?? "", "", 0, error);

        byte[] bytes = new UTF8Encoding(false).GetBytes(content ?? "");
        if (bytes.Length > MaxFileBytes)
            return new RoomWriteResult(false, "quota_exceeded", normRel, "", bytes.Length, "file_exceeds_256kb_limit");

        lock (_lock)
        {
            long existingSize = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
            long currentTotal = ComputeTotalRoomBytesLocked();
            if (currentTotal - existingSize + bytes.Length > MaxTotalRoomBytes)
                return new RoomWriteResult(false, "quota_exceeded", normRel, "", bytes.Length, "room_exceeds_32mb_quota_please_clean_old_files");

            string? parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            // Re-verify reparse points after directory creation.
            if (HasReparsePointOnPath(fullPath))
                return new RoomWriteResult(false, "rejected", normRel, "", 0, "reparse_point_blocked");

            string tmp = fullPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                PortCompat.MoveFile(tmp, fullPath, true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }

            string hash = ComputeSha256(bytes);
            var fiAfter = new FileInfo(fullPath);
            DateTimeOffset diskMtimeUtc = new DateTimeOffset(fiAfter.LastWriteTimeUtc, TimeSpan.Zero);
            RoomManifest manifest = LoadManifestLocked();
            manifest.Files[normRel] = new RoomManifestEntry
            {
                Sha256 = hash,
                ReportedSha256 = string.Equals(author, "lilith", StringComparison.OrdinalIgnoreCase) ? hash : "",
                LastModifiedUtc = diskMtimeUtc,
                LastAuthor = author
            };
            SaveManifestLocked(manifest);

            if (IsDraftPath(normRel) && string.Equals(author, "lilith", StringComparison.OrdinalIgnoreCase))
                _reviewedDraftHashes[normRel] = hash;

            return new RoomWriteResult(true, "written", normRel, hash, bytes.Length, "")
            {
                DiskSha256 = hash,
                DiskCreationUtcTicks = fiAfter.CreationTimeUtc.Ticks,
                DiskLastWriteUtcTicks = fiAfter.LastWriteTimeUtc.Ticks
            };
        }
    }

    /// <summary>
    /// Collision-safe write for automated artifacts (such as web clippings):
    /// atomically preserves existing distinct files or player-modified files by allocating
    /// a deterministic sibling suffix (-2, -3, ...), while treating an identical unmodified
    /// Lilith-authored file as idempotent ("already_saved").
    /// </summary>
    public RoomWriteResult WriteTextAvoidOverwrite(string preferredRelativePath, string content, string author = "lilith")
    {
        if (!ResolveSafePath(preferredRelativePath, forWrite: true, out string baseFullPath, out string baseNormRel, out string error))
            return new RoomWriteResult(false, "rejected", preferredRelativePath ?? "", "", 0, error);

        byte[] bytes = new UTF8Encoding(false).GetBytes(content ?? "");
        if (bytes.Length > MaxFileBytes)
            return new RoomWriteResult(false, "quota_exceeded", baseNormRel, "", bytes.Length, "file_exceeds_256kb_limit");

        string newHash = ComputeSha256(bytes);

        lock (_lock)
        {
            return WriteTextAvoidOverwriteLocked(baseNormRel, baseFullPath, bytes, newHash, author);
        }
    }

    private RoomWriteResult WriteTextAvoidOverwriteLocked(
        string baseNormRel, string baseFullPath, byte[] bytes, string newHash, string author)
    {
        RoomManifest manifest = LoadManifestLocked();
        string chosenRel = baseNormRel;
        string chosenFull = baseFullPath;

        if (File.Exists(chosenFull))
        {
            try
            {
                byte[] existingBytes = File.ReadAllBytes(chosenFull);
                string existingHash = ComputeSha256(existingBytes);
                bool unmodifiedLilithExactDuplicate =
                    string.Equals(existingHash, newHash, StringComparison.OrdinalIgnoreCase)
                    && manifest.Files.TryGetValue(chosenRel, out RoomManifestEntry? entry)
                    && string.Equals(entry.LastAuthor, "lilith", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(entry.Sha256, existingHash, StringComparison.OrdinalIgnoreCase);
                if (unmodifiedLilithExactDuplicate)
                {
                    var existingFi = new FileInfo(chosenFull);
                    return new RoomWriteResult(true, "already_saved", chosenRel, existingHash, existingBytes.Length, "")
                    {
                        DiskSha256 = existingHash,
                        DiskCreationUtcTicks = existingFi.CreationTimeUtc.Ticks,
                        DiskLastWriteUtcTicks = existingFi.LastWriteTimeUtc.Ticks
                    };
                }
            }
            catch
            {
                // Fall through to non-colliding sibling allocation.
            }
        }

        string dirPart = Path.GetDirectoryName(baseNormRel)?.Replace('\\', '/') ?? "";
        string stem = Path.GetFileNameWithoutExtension(baseNormRel);
        string ext = Path.GetExtension(baseNormRel);

        // Retry create-only atomic move across deterministic sibling suffixes so even an external
        // process creating chosenFull mid-flight can never be clobbered.
        for (int attempt = 0; attempt < 110; attempt++)
        {
            if (attempt == 0)
            {
                if (File.Exists(baseFullPath))
                    continue;
                chosenRel = baseNormRel;
                chosenFull = baseFullPath;
            }
            else
            {
                string candidateRel = attempt <= 99
                    ? (dirPart.Length > 0 ? $"{dirPart}/{stem}-{attempt + 1}{ext}" : $"{stem}-{attempt + 1}{ext}")
                    : (dirPart.Length > 0 ? $"{dirPart}/{stem}-{Guid.NewGuid().ToString("N")[..8]}{ext}" : $"{stem}-{Guid.NewGuid().ToString("N")[..8]}{ext}");
                if (!ResolveSafePath(candidateRel, forWrite: true, out string candFull, out string candNorm, out _))
                    continue;
                if (File.Exists(candFull))
                    continue;
                chosenRel = candNorm;
                chosenFull = candFull;
            }

            long currentTotal = ComputeTotalRoomBytesLocked();
            if (currentTotal + bytes.Length > MaxTotalRoomBytes)
                return new RoomWriteResult(false, "quota_exceeded", chosenRel, "", bytes.Length, "room_exceeds_32mb_quota_please_clean_old_files");

            string? parentDir = Path.GetDirectoryName(chosenFull);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            if (HasReparsePointOnPath(chosenFull))
                return new RoomWriteResult(false, "rejected", chosenRel, "", 0, "reparse_point_blocked");

            string tmp = chosenFull + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            bool moved = false;
            try
            {
                File.WriteAllBytes(tmp, bytes);
                PortCompat.MoveFile(tmp, chosenFull, false);
                moved = true;
            }
            catch (IOException) when (File.Exists(chosenFull))
            {
                // External creator won this slot; try next sibling suffix.
            }
            finally
            {
                if (!moved)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
            if (!moved) continue;

            var fiAfter = new FileInfo(chosenFull);
            DateTimeOffset diskMtimeUtc = new DateTimeOffset(fiAfter.LastWriteTimeUtc, TimeSpan.Zero);
            manifest.Files[chosenRel] = new RoomManifestEntry
            {
                Sha256 = newHash,
                ReportedSha256 = string.Equals(author, "lilith", StringComparison.OrdinalIgnoreCase)
                    || author == "bridge_example" ? newHash : "",
                LastModifiedUtc = diskMtimeUtc,
                LastAuthor = author
            };
            SaveManifestLocked(manifest);

            if (IsDraftPath(chosenRel) && string.Equals(author, "lilith", StringComparison.OrdinalIgnoreCase))
                _reviewedDraftHashes[chosenRel] = newHash;

            return new RoomWriteResult(true, "written", chosenRel, newHash, bytes.Length, "")
            {
                DiskSha256 = newHash,
                DiskCreationUtcTicks = fiAfter.CreationTimeUtc.Ticks,
                DiskLastWriteUtcTicks = fiAfter.LastWriteTimeUtc.Ticks
            };
        }

        return new RoomWriteResult(false, "conflict_exhausted", baseNormRel, "", bytes.Length, "unable_to_allocate_unique_path");
    }

    public RoomFileBaseline CaptureBaseline(string relativePath)
    {
        if (!ResolveSafePath(relativePath, forWrite: false, out string fullPath, out _, out _))
            return new RoomFileBaseline(false, "");
        try
        {
            if (!File.Exists(fullPath))
                return new RoomFileBaseline(false, "");
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] existing = ReadAllStreamBytes(fs);
            var fi = new FileInfo(fullPath);
            TryReadFileIdentity(fs.SafeFileHandle, out uint vol, out ulong idx);
            return new RoomFileBaseline(true, ComputeSha256(existing), fi.CreationTimeUtc.Ticks, fi.LastWriteTimeUtc.Ticks, existing.Length, vol, idx);
        }
        catch
        {
            return new RoomFileBaseline(false, "");
        }
    }

    public static string BuildConflictCopyPath(string normRel, DateTimeOffset nowUtc)
    {
        string clean = (normRel ?? "").Trim().Replace('\\', '/');
        string dirPart = Path.GetDirectoryName(clean)?.Replace('\\', '/') ?? "";
        string stem = Path.GetFileNameWithoutExtension(clean);
        string ext = Path.GetExtension(clean);
        string stamp = nowUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss");
        string name = $"{stem}.craft-conflict-{stamp}{ext}";
        return dirPart.Length > 0 ? $"{dirPart}/{name}" : name;
    }

    /// <summary>
    /// Compare-and-swap text write for background craft workers: refuses to overwrite
    /// when the file on disk diverged from expectedSha256 (empty string means file must not exist).
    /// Always preserves BOTH versions on conflict by saving the crafted content into a non-colliding
    /// sibling conflict copy instead of discarding or overwriting.
    /// </summary>
    public RoomWriteResult WriteTextIfExpectedSha256(string relativePath, string content, string expectedSha256, string author = "lilith")
    {
        string expected = (expectedSha256 ?? "").Trim();
        var baseline = new RoomFileBaseline(expected.Length > 0, expected);
        return WriteTextIfExpectedBaseline(relativePath, content, baseline, author);
    }

    public RoomWriteResult WriteTextIfExpectedBaseline(string relativePath, string content, RoomFileBaseline baseline, string author = "lilith")
    {
        if (!ResolveSafePath(relativePath, forWrite: true, out string fullPath, out string normRel, out string error))
            return new RoomWriteResult(false, "rejected", relativePath ?? "", "", 0, error);

        byte[] bytes = new UTF8Encoding(false).GetBytes(content ?? "");
        if (bytes.Length > MaxFileBytes)
            return new RoomWriteResult(false, "quota_exceeded", normRel, "", bytes.Length, "file_exceeds_256kb_limit");

        string newHash = ComputeSha256(bytes);
        string expected = (baseline.Sha256 ?? "").Trim();

        // Phase 1 (unlocked read + deterministic test pause point "after_read")
        RoomFileBaseline preRead = CaptureBaseline(normRel);
        WriteStageHookForTests?.Invoke("after_read", normRel);

        // Phase 2 (unlocked pre-check + deterministic test pause point "after_check")
        if (!BaselineMatches(baseline, preRead, out string preMismatchReason))
        {
            return PreserveConflictCopyAndBuildResult(normRel, bytes, newHash, author, preRead.Sha256, preRead.ByteSize, preMismatchReason);
        }
        WriteStageHookForTests?.Invoke("after_check", normRel);

        // Phase 3 (stage temp payload + deterministic test pause point "before_replace")
        string? parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);
        if (HasReparsePointOnPath(fullPath))
            return new RoomWriteResult(false, "rejected", normRel, "", 0, "reparse_point_blocked");

        string tmp = fullPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, bytes);
            WriteStageHookForTests?.Invoke("before_replace", normRel);

            // Phase 4 (OS-locked atomic commit inside _lock — NEVER trusts unlocked pre-checks!)
            lock (_lock)
            {
                if (HasReparsePointOnPath(fullPath))
                    return new RoomWriteResult(false, "rejected", normRel, "", 0, "reparse_point_blocked");

                if (!baseline.Exists || expected.Length == 0)
                {
                    long currentTotal = ComputeTotalRoomBytesLocked();
                    if (currentTotal + bytes.Length > MaxTotalRoomBytes)
                        return new RoomWriteResult(false, "quota_exceeded", normRel, "", bytes.Length, "room_exceeds_32mb_quota_please_clean_old_files");

                    // Kernel-atomic create-only move (overwrite: false). If an external writer created
                    // fullPath at ANY instant before this syscall, NTFS rejects it without touching fullPath!
                    try
                    {
                        PortCompat.MoveFile(tmp, fullPath, false);
                        tmp = ""; // ownership transferred to fullPath
                    }
                    catch (IOException) when (File.Exists(fullPath))
                    {
                        RoomFileBaseline survivor = CaptureBaseline(normRel);
                        return PreserveConflictCopyLocked(normRel, bytes, newHash, author, survivor.Sha256, survivor.ByteSize, "target_created_concurrently");
                    }

                    var fiCreated = new FileInfo(fullPath);
                    RoomFileBaseline createdBase = CaptureBaseline(normRel);
                    UpdateManifestAfterWriteLocked(normRel, newHash, author, fiCreated.LastWriteTimeUtc);
                    return new RoomWriteResult(true, "written", normRel, newHash, bytes.Length, "")
                    {
                        DiskSha256 = newHash,
                        DiskCreationUtcTicks = createdBase.CreationTimeUtcTicks > 0 ? createdBase.CreationTimeUtcTicks : fiCreated.CreationTimeUtc.Ticks,
                        DiskLastWriteUtcTicks = createdBase.LastWriteTimeUtcTicks > 0 ? createdBase.LastWriteTimeUtcTicks : fiCreated.LastWriteTimeUtc.Ticks,
                        DiskVolumeSerial = createdBase.VolumeSerial,
                        DiskFileIndex = createdBase.FileIndex
                    };
                }
                else
                {
                    // Target is expected to exist: open with exclusive-write / non-delete FileShare.Read!
                    // While this OS handle is open, no external writer on Windows can modify, delete,
                    // or MoveFileEx(REPLACE_EXISTING) fullPath. Re-read & verify bytes FROM THIS HANDLE,
                    // then commit through THIS SAME HANDLE so there is ZERO unlocked TOCTOU gap.
                    FileStream? fs = null;
                    try
                    {
                        fs = new FileStream(fullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                    }
                    catch (FileNotFoundException)
                    {
                        return PreserveConflictCopyLocked(normRel, bytes, newHash, author, "", 0, "target_deleted_concurrently");
                    }
                    catch (DirectoryNotFoundException)
                    {
                        return PreserveConflictCopyLocked(normRel, bytes, newHash, author, "", 0, "target_deleted_concurrently");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        RoomFileBaseline live = CaptureBaseline(normRel);
                        return PreserveConflictCopyLocked(normRel, bytes, newHash, author, live.Sha256, live.ByteSize, "target_locked_concurrently");
                    }

                    bool committed = false;
                    string conflictReason = "";
                    string liveSha = "";
                    long liveSize = 0;
                    DateTime postWriteUtc = DateTime.UtcNow;
                    long postCreateTicks = 0;
                    long postWriteTicks = 0;
                    uint postVol = 0;
                    ulong postIdx = 0;

                    using (fs)
                    {
                        byte[] liveBytes = ReadAllStreamBytes(fs);
                        liveSize = liveBytes.Length;
                        liveSha = ComputeSha256(liveBytes);
                        var fiLive = new FileInfo(fullPath);
                        TryReadFileIdentity(fs.SafeFileHandle, out uint liveVol, out ulong liveIdx);
                        var lockedLive = new RoomFileBaseline(true, liveSha, fiLive.CreationTimeUtc.Ticks, fiLive.LastWriteTimeUtc.Ticks, liveSize, liveVol, liveIdx);

                        if (!BaselineMatches(baseline, lockedLive, out conflictReason))
                        {
                            // Do NOT touch fs! Leave external version 100% intact.
                        }
                        else
                        {
                            long currentTotal = ComputeTotalRoomBytesLocked();
                            if (currentTotal - liveSize + bytes.Length > MaxTotalRoomBytes)
                                return new RoomWriteResult(false, "quota_exceeded", normRel, "", bytes.Length, "room_exceeds_32mb_quota_please_clean_old_files");

                            fs.Position = 0;
                            fs.Write(bytes, 0, bytes.Length);
                            fs.SetLength(bytes.Length);
                            fs.Flush(flushToDisk: true);
                            postVol = liveVol;
                            postIdx = liveIdx;
                            committed = true;
                        }
                    }

                    if (!committed)
                    {
                        return PreserveConflictCopyLocked(normRel, bytes, newHash, author, liveSha, liveSize, conflictReason);
                    }

                    var fiAfter = new FileInfo(fullPath);
                    postWriteUtc = fiAfter.LastWriteTimeUtc;
                    postCreateTicks = fiAfter.CreationTimeUtc.Ticks;
                    postWriteTicks = fiAfter.LastWriteTimeUtc.Ticks;
                    UpdateManifestAfterWriteLocked(normRel, newHash, author, postWriteUtc);
                    return new RoomWriteResult(true, "written", normRel, newHash, bytes.Length, "")
                    {
                        DiskSha256 = newHash,
                        DiskCreationUtcTicks = postCreateTicks,
                        DiskLastWriteUtcTicks = postWriteTicks,
                        DiskVolumeSerial = postVol,
                        DiskFileIndex = postIdx
                    };
                }
            }
        }
        finally
        {
            if (tmp.Length > 0)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private static bool BaselineMatches(RoomFileBaseline expected, RoomFileBaseline actual, out string reason)
    {
        reason = "";
        if (!expected.Exists || string.IsNullOrEmpty(expected.Sha256))
        {
            if (actual.Exists)
            {
                reason = "target_created_concurrently";
                return false;
            }
            return true;
        }
        if (!actual.Exists)
        {
            reason = "target_deleted_concurrently";
            return false;
        }
        if (!string.Equals(actual.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            reason = "file_modified_concurrently";
            return false;
        }
        if (expected.HasIdentityGuard)
        {
            bool fileIndexDiverged = expected.FileIndex > 0 && actual.FileIndex > 0
                && (actual.FileIndex != expected.FileIndex || actual.VolumeSerial != expected.VolumeSerial);
            bool timestampDiverged = (expected.CreationTimeUtcTicks > 0 && actual.CreationTimeUtcTicks != expected.CreationTimeUtcTicks)
                || (expected.LastWriteTimeUtcTicks > 0 && actual.LastWriteTimeUtcTicks != expected.LastWriteTimeUtcTicks);
            if (fileIndexDiverged || timestampDiverged)
            {
                reason = "file_recreated_concurrently";
                return false;
            }
        }
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    private static bool TryReadFileIdentity(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out uint volumeSerial, out ulong fileIndex)
    {
        volumeSerial = 0;
        fileIndex = 0;
        try
        {
            if (GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info))
            {
                volumeSerial = info.VolumeSerialNumber;
                fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                return true;
            }
        }
        catch { }
        return false;
    }

    private RoomWriteResult PreserveConflictCopyAndBuildResult(
        string normRel, byte[] bytes, string newHash, string author, string diskSha, long diskSize, string reason)
    {
        lock (_lock)
        {
            return PreserveConflictCopyLocked(normRel, bytes, newHash, author, diskSha, diskSize, reason);
        }
    }

    private RoomWriteResult PreserveConflictCopyLocked(
        string normRel, byte[] bytes, string newHash, string author, string diskSha, long diskSize, string reason)
    {
        string conflictRel = BuildConflictCopyPath(normRel, DateTimeOffset.UtcNow);
        RoomWriteResult copyRes = ResolveSafePath(conflictRel, forWrite: true, out string copyFull, out string copyNorm, out string copyErr)
            ? WriteTextAvoidOverwriteLocked(copyNorm, copyFull, bytes, newHash, author)
            : new RoomWriteResult(false, "rejected", conflictRel, "", bytes.Length, copyErr);

        return new RoomWriteResult(false, "version_conflict", normRel, diskSha, diskSize, reason)
        {
            ConflictCopyPath = copyRes.Ok ? copyRes.RelativePath : "",
            ConflictCopySha256 = copyRes.Ok ? copyRes.Sha256 : "",
            ConflictCopyWritten = copyRes.Ok,
            DiskSha256 = diskSha
        };
    }

    private void UpdateManifestAfterWriteLocked(string normRel, string hash, string author, DateTime lastWriteTimeUtc)
    {
        DateTimeOffset diskMtimeUtc = new DateTimeOffset(lastWriteTimeUtc, TimeSpan.Zero);
        RoomManifest manifest = LoadManifestLocked();
        manifest.Files[normRel] = new RoomManifestEntry
        {
            Sha256 = hash,
            ReportedSha256 = string.Equals(author, "lilith", StringComparison.OrdinalIgnoreCase) ? hash : "",
            LastModifiedUtc = diskMtimeUtc,
            LastAuthor = author
        };
        SaveManifestLocked(manifest);

        if (IsDraftPath(normRel) && string.Equals(author, "lilith", StringComparison.OrdinalIgnoreCase))
            _reviewedDraftHashes[normRel] = hash;
    }

    private static byte[] ReadAllStreamBytes(Stream stream)
    {
        stream.Position = 0;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    // Recognize both the advertised form and ordinary local JS bindings
    // (also in a comma-separated declaration). A generic .play() might be
    // an audio element. Only an actual reference to this bridge opts in.
    internal static bool OffersLivePlay(string text)
    {
        if (text.IndexOf("lilithStage",StringComparison.Ordinal)<0)return false;
        if (text.IndexOf("lilithStage.play",StringComparison.Ordinal)>=0
            || text.IndexOf("lilithStage?.play",StringComparison.Ordinal)>=0)return true;
        var names=new HashSet<string>(StringComparer.Ordinal) { "lilithStage" };
        const string assign=@"(?<![\w$])([$\w]{1,64})\s*=\s*(?:window\s*\.\s*)?lilithStage\b(?=\s*[,;\r\n}])";
        const string play=@"(?<![\w$])([$\w]{1,64})\s*\??\.\s*play\b";
        foreach (Match m in Regex.Matches(text,assign))names.Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(text,play))
            if (names.Contains(m.Groups[1].Value))return true;
        return false;
    }

    public RoomReadResult ReadFile(string relativePath, bool markDraftReviewed = true)
        => ReadPart(relativePath, markDraftReviewed, "");

    internal RoomReadResult ReadPart(string relativePath, bool markDraftReviewed, string query)
        => ReadRoomText(relativePath, markDraftReviewed, query, false);

    // A private program may work against all bytes of an edition already
    // opened in this request. Ordinary inspect/preview replies stay paged.
    internal RoomReadResult ReadProgramPage(string relativePath)
        => ReadRoomText(relativePath, false, "", true);

    // A player is waiting while a live turn is open. The tail of a saved
    // piece can start in 234k digits and omit the parser entirely. Quote
    // only complete sections from this very edition, never a stock source.
    private static string? JointExcerpt(string source)
    {
        if (!source.Contains("function jointSheet(o)")) return null;
        int start = source.IndexOf("function parse(text){", StringComparison.Ordinal);
        int finish = start < 0 ? -1 : source.IndexOf("function receive(text,", start, StringComparison.Ordinal);
        int scene = source.LastIndexOf("refresh=jointSheet({", StringComparison.Ordinal);
        int end = scene < 0 ? -1 : source.IndexOf("})();", scene, StringComparison.Ordinal);
        if (finish <= start || scene < finish || end <= scene || finish-start+end-scene > 3500) return null;
        return source.Substring(start, finish-start).TrimEnd()+"\n…\n"+source.Substring(scene,end-scene).TrimEnd();
    }

    private RoomReadResult ReadRoomText(string relativePath, bool markDraftReviewed, string query, bool program)
    {
        if (!ResolveSafePath(relativePath, forWrite: false, out string fullPath, out string normRel, out string error))
            return new RoomReadResult(false, "rejected", relativePath ?? "", false, "", 0, "", error);

        if (!File.Exists(fullPath))
            return new RoomReadResult(false, "not_found", normRel, false, "", 0, "", "file_not_found");

        var fi = new FileInfo(fullPath);
        string ext = Path.GetExtension(normRel);
        bool isImage = ReadOnlyImageExtensions.Contains(ext);
        if (!isImage && fi.Length > MaxFileBytes)
            return new RoomReadResult(false, "too_large", normRel, false, "", fi.Length, "", "file_exceeds_256kb_limit");

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(fullPath);
        }
        catch (FileNotFoundException)
        {
            return new RoomReadResult(false, "not_found", normRel, false, "", 0, "", "file_not_found");
        }
        catch (DirectoryNotFoundException)
        {
            return new RoomReadResult(false, "not_found", normRel, false, "", 0, "", "file_not_found");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RoomReadResult(false, "locked", normRel, isImage, "", fi.Length, "", "file_locked");
        }
        string hash = ComputeSha256(bytes);

        lock (_lock)
        {
            if (markDraftReviewed && IsDraftPath(normRel))
                _reviewedDraftHashes[normRel] = hash;
        }

        if (isImage)
            return new RoomReadResult(true, "ok", normRel, true, $"[图片文件：{normRel}，大小 {bytes.Length} 字节]", bytes.Length, hash, "");

        string text = Encoding.UTF8.GetString(bytes);
        // Identify the interface on the exact bytes served, before making a
        // reading excerpt. Hand-drawn art may precede all the rules and JS.
        bool page = ext.Equals(".html", StringComparison.OrdinalIgnoreCase);
        bool callsPlay = page && OffersLivePlay(text);
        string range = "";
        int length = text.Length;
        bool turn = page && query == "turn_script";
        bool script = page && (turn || query.Trim() == "script");
        if (turn && JointExcerpt(text) is {} excerpt)
        {
            range = "共玩中摘出本页的坐标读法和实际落笔处。其余省略，离桌可在 inspect 用 script 再翻。";
            text = excerpt;
        }
        else if (script && text.IndexOf("<script", StringComparison.OrdinalIgnoreCase) is int start && start >= 0)
        {
            int at = Math.Max(start, length - MaxReadTextChars);
            range = $"作品脚本所在的末段，第 {at+1} 到 {length} 字。";
            text = text[at..];
        }
        else if (!program && length > MaxReadTextChars)
        {
            int last = (length - 1) / MaxReadTextChars + 1;
            if (query.StartsWith("page=",StringComparison.Ordinal) && int.TryParse(query[5..].Trim(), out int number) && number >= 1 && number <= last)
            {
                int at = (number-1)*MaxReadTextChars, end = Math.Min(length,at+MaxReadTextChars);
                if (at > 0 && char.IsLowSurrogate(text[at])) at--;
                if (end < length && char.IsLowSurrogate(text[end])) end--;
                text = text[at..end];
                range = $"第 {number} 页，共 {last} 页。可以用 content=page=页码 接着翻。";
            }
            else if (page)
            {
                int first = MaxReadTextChars/2-40, tail = text.Length-first;
                if (char.IsLowSurrogate(text[first])) first--;
                if (char.IsLowSurrogate(text[tail])) tail--;
                text = text[..first] + "\n...[省去中段]...\n" + text[tail..];
                range = $"这是开头和末尾。共 {last} 页，想细看可以用 content=page=页码 或 script 单看脚本。";
            }
            else
            {
                text = text[..MaxReadTextChars] + "\n...[已截断]";
                range = $"第 1 页，共 {last} 页。可以用 content=page=2 接着翻。";
            }
        }
        return new RoomReadResult(true, "ok", normRel, false, text, bytes.Length, hash, "")
            { CallsPlay = callsPlay, ReadingRange = range };
    }

    /// <summary>
    /// Reads a whitelisted room image (.png/.jpg/.jpeg/.webp/.gif, <= 4MB) in pure .NET
    /// (zero UnityEngine.Texture2D dependency), validates path isolation and real file magic
    /// headers against spoofed extensions, and wraps it as a VisionImage for role="tool".
    /// </summary>
    public bool ReadImageAsVisionImage(string relativePath, out VisionImage? image, out string error)
    {
        image = null;
        error = "";
        if (!ResolveSafePath(relativePath, forWrite: false, out string fullPath, out string normRel, out string pathErr))
        {
            error = pathErr;
            return false;
        }
        string ext = Path.GetExtension(normRel).ToLowerInvariant();
        if (!ReadOnlyImageExtensions.Contains(ext))
        {
            error = "extension_not_allowed";
            return false;
        }
        if (!File.Exists(fullPath))
        {
            error = "file_not_found";
            return false;
        }
        var fi = new FileInfo(fullPath);
        if (fi.Length <= 0 || fi.Length > MaxReadImageBytes)
        {
            error = "image_exceeds_4mb_or_empty";
            return false;
        }
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(fullPath);
        }
        catch (FileNotFoundException)
        {
            error = "file_not_found";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "file_locked";
            return false;
        }
        if (!TryValidateImageHeader(ext, bytes, out string mime, out int width, out int height))
        {
            error = "invalid_image_magic_header";
            return false;
        }
        image = new VisionImage
        {
            DataUrl = $"data:{mime};base64,{Convert.ToBase64String(bytes)}",
            Width = width,
            Height = height,
            CapturedAt = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero),
            CaptureOutcome = "room_image",
            Sha256 = ComputeSha256(bytes)
        };
        return true;
    }

    internal static bool TryValidateImageHeader(string ext, byte[] bytes, out string mime, out int width, out int height)
    {
        mime = "";
        width = 0;
        height = 0;
        switch (ext)
        {
            case ".png":
                if (bytes.Length < 24
                    || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47
                    || bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A)
                    return false;
                mime = "image/png";
                width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
                height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
                return width > 0 && height > 0;

            case ".jpg":
            case ".jpeg":
                if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8 || bytes[2] != 0xFF)
                    return false;
                mime = "image/jpeg";
                TryReadJpegDimensions(bytes, out width, out height);
                return true;

            case ".gif":
                if (bytes.Length < 10
                    || bytes[0] != (byte)'G' || bytes[1] != (byte)'I' || bytes[2] != (byte)'F'
                    || bytes[3] != (byte)'8' || (bytes[4] != (byte)'7' && bytes[4] != (byte)'9')
                    || bytes[5] != (byte)'a')
                    return false;
                mime = "image/gif";
                width = bytes[6] | (bytes[7] << 8);
                height = bytes[8] | (bytes[9] << 8);
                return width > 0 && height > 0;

            case ".webp":
                if (bytes.Length < 12
                    || bytes[0] != (byte)'R' || bytes[1] != (byte)'I' || bytes[2] != (byte)'F' || bytes[3] != (byte)'F'
                    || bytes[8] != (byte)'W' || bytes[9] != (byte)'E' || bytes[10] != (byte)'B' || bytes[11] != (byte)'P')
                    return false;
                mime = "image/webp";
                return true;

            default:
                return false;
        }
    }

    private static void TryReadJpegDimensions(byte[] bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        int i = 2;
        while (i + 9 < bytes.Length)
        {
            if (bytes[i] != 0xFF) { i++; continue; }
            byte marker = bytes[i + 1];
            if (marker == 0xD9 || marker == 0xDA) break;
            int segLen = (bytes[i + 2] << 8) | bytes[i + 3];
            if (segLen < 2) break;
            if (marker is 0xC0 or 0xC1 or 0xC2 && i + 8 < bytes.Length)
            {
                height = (bytes[i + 5] << 8) | bytes[i + 6];
                width = (bytes[i + 7] << 8) | bytes[i + 8];
                return;
            }
            i += 2 + segLen;
        }
    }

    public bool MarkDraftReviewed(string relativePath)
    {
        if (!ResolveSafePath(relativePath, forWrite: false, out string fullPath, out string normRel, out _))
            return false;
        if (!File.Exists(fullPath))
            return false;
        string hash = ComputeSha256(File.ReadAllBytes(fullPath));
        lock (_lock)
        {
            _reviewedDraftHashes[normRel] = hash;
            return true;
        }
    }

    /// <summary>
    /// Sovereignty gate: external workbench outputs land in drafts/. Lilith MUST personally read
    /// (room_read) or preview (room_preview) the current hash before room_present allows showing it.
    /// </summary>
    public bool CanPresentFile(string relativePath, out string normRel, out string fullPath, out string rejectReason)
    {
        rejectReason = "";
        if (!ResolveSafePath(relativePath, forWrite: false, out fullPath, out normRel, out string pathErr))
        {
            rejectReason = pathErr;
            return false;
        }
        if (!IsPresentablePath(normRel))
        {
            rejectReason = "only_html_or_svg_can_be_presented";
            return false;
        }
        if (!File.Exists(fullPath))
        {
            rejectReason = "file_not_found";
            return false;
        }
        if (IsDraftPath(normRel))
        {
            string currentHash = ComputeSha256(File.ReadAllBytes(fullPath));
            lock (_lock)
            {
                if (!_reviewedDraftHashes.TryGetValue(normRel, out string? reviewedHash)
                    || !string.Equals(reviewedHash, currentHash, StringComparison.OrdinalIgnoreCase))
                {
                    rejectReason = "draft_must_be_reviewed_before_present";
                    return false;
                }
            }
        }
        return true;
    }

    public IReadOnlyList<object> ListFiles(string? subFolder = null) =>
        ListFilesPage(subFolder, offset: 0, limit: 64, nameFilter: null).Files;

    public RoomListPageResult ListFilesPage(string? subFolder = null, int offset = 0, int limit = 64, string? nameFilter = null)
    {
        var results = new List<object>();
        var subCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string baseDir = _canonicalRoot;
        string subPrefix = "";
        if (!string.IsNullOrWhiteSpace(subFolder))
        {
            string cleanSub = subFolder.Trim().Replace('\\', '/').Trim('/');
            if (cleanSub.Contains("..") || cleanSub.Contains(':'))
                return new RoomListPageResult(results, 0, 0, 0, false, subCounts);
            string cand = Path.GetFullPath(Path.Combine(_canonicalRoot, cleanSub));
            if (!cand.StartsWith(_canonicalRootWithSep, StringComparison.OrdinalIgnoreCase) || HasReparsePointOnPath(cand) || !Directory.Exists(cand))
                return new RoomListPageResult(results, 0, 0, 0, false, subCounts);
            baseDir = cand;
            subPrefix = cleanSub + "/";
        }

        int safeOffset = Math.Max(0, offset);
        int safeLimit = Math.Clamp(limit, 1, 64);
        string filter = (nameFilter ?? "").Trim();

        lock (_lock)
        {
            RoomManifest manifest = LoadManifestLocked();
            var allEntries = new List<(string Rel, string Full)>();
            foreach (string file in EnumerateSafeFiles(baseDir))
            {
                string rel = file[_canonicalRootWithSep.Length..].Replace('\\', '/');
                // Track subdirectory breakdown across the full directory (even when >64 items)
                string tail = subPrefix.Length > 0 && rel.StartsWith(subPrefix, StringComparison.OrdinalIgnoreCase)
                    ? rel[subPrefix.Length..]
                    : rel;
                int slash = tail.IndexOf('/');
                string bucket = slash > 0 ? tail[..slash] : ".";
                subCounts[bucket] = subCounts.TryGetValue(bucket, out int curCount) ? curCount + 1 : 1;

                if (filter.Length > 0 && !rel.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;
                allEntries.Add((rel, file));
            }
            allEntries.Sort((a, b) => string.Compare(a.Rel, b.Rel, StringComparison.OrdinalIgnoreCase));

            int total = allEntries.Count;
            foreach (var (rel, file) in allEntries.Skip(safeOffset).Take(safeLimit))
            {
                FileInfo fi;
                try { fi = new FileInfo(file); }
                catch { continue; }
                manifest.Files.TryGetValue(rel, out RoomManifestEntry? entry);
                results.Add(new RoomListedFile(rel, fi.Exists ? fi.Length : 0,
                    entry?.LastAuthor ?? "unknown", fi.Exists ? fi.LastWriteTimeUtc.ToString("O") : "")
                    { KnownSha = entry?.Sha256 ?? "" });
            }
            bool hasMore = safeOffset + results.Count < total;
            return new RoomListPageResult(results, total, results.Count, safeOffset, hasMore, subCounts);
        }
    }

    /// <summary>
    /// Phase 1 (Peek): Scans LilithRoom/ against lilith-room-manifest.json to detect unreported
    /// player-modified or player-added files WITHOUT mutating or persisting manifest.ReportedSha256.
    /// Call CommitPlayerChanges(batch) ONLY once the dialogue turn is confirmed delivered.
    /// </summary>
    public PendingRoomChangeBatch PeekPlayerChanges(DateTimeOffset? nowUtc = null)
    {
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        var modified = new List<string>();
        var added = new List<string>();
        var summaryBits = new List<string>();
        var commits = new List<PendingRoomFileCommit>();
        var presentOnDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missingFromDisk = new List<string>();

        lock (_lock)
        {
            RoomManifest manifest = LoadManifestLocked();

            foreach (string file in EnumerateSafeFiles(_canonicalRoot))
            {
                string rel = file[_canonicalRootWithSep.Length..].Replace('\\', '/');
                string ext = Path.GetExtension(rel);
                if (!WritableExtensions.Contains(ext) && !ReadOnlyImageExtensions.Contains(ext))
                    continue;
                presentOnDisk.Add(rel);
                var fi = new FileInfo(file);
                if (fi.Length > 4L * 1024 * 1024) continue;

                string hash = ComputeSha256(File.ReadAllBytes(file));
                DateTimeOffset mtimeUtc = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);

                if (manifest.Files.TryGetValue(rel, out RoomManifestEntry? entry))
                {
                    if (!string.Equals(entry.ReportedSha256, hash, StringComparison.OrdinalIgnoreCase)
                        && (!string.Equals(entry.Sha256, hash, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(entry.LastAuthor, "lilith", StringComparison.OrdinalIgnoreCase)))
                    {
                        bool wasLilithFile = string.Equals(entry.LastAuthor, "lilith", StringComparison.OrdinalIgnoreCase);
                        modified.Add(rel);
                        string ago = FormatRelativeMinutes(now - mtimeUtc);
                        summaryBits.Add(wasLilithFile
                            ? $"你上次留下的 {rel} 被他改动过了（{ago}）"
                            : $"{rel} 刚被改动过（{ago}）");
                        commits.Add(new PendingRoomFileCommit(rel, hash, mtimeUtc, "player", entry.Sha256));
                    }
                }
                else
                {
                    added.Add(rel);
                    bool isImg = ReadOnlyImageExtensions.Contains(ext);
                    summaryBits.Add(isImg ? $"新多了一张图片 {rel}" : $"新多了一个文件 {rel}");
                    commits.Add(new PendingRoomFileCommit(rel, hash, mtimeUtc, "player", ""));
                }
            }

            foreach (string trackedRel in manifest.Files.Keys)
            {
                if (!presentOnDisk.Contains(trackedRel))
                    missingFromDisk.Add(trackedRel);
            }
        }

        if (summaryBits.Count == 0)
            return new PendingRoomChangeBatch(new RoomDiffResult(false, "", modified, added), Array.Empty<PendingRoomFileCommit>())
            {
                PrunedMissingPaths = missingFromDisk
            };

        string joined = string.Join("；另外", summaryBits.Take(3));
        if (summaryBits.Count > 3)
            joined += $"（共 {summaryBits.Count} 处变动）";
        string line = $"[你的小房间动态] 发现 LilithRoom 里有变动：{joined}。需要看具体内容或图片可调 lilith_room(action=\"inspect\")。";
        return new PendingRoomChangeBatch(new RoomDiffResult(true, line, modified, added), commits)
        {
            PrunedMissingPaths = missingFromDisk
        };
    }

    /// <summary>
    /// Phase 2 (Commit): Persists ReportedSha256 for a previously peeked change batch once the turn
    /// actually reaches confirmed delivery or accepted proactive silence.
    /// Verifies live disk state so files edited again, deleted, or recreated between Peek and Commit
    /// keep accurate ownership and are never silently lost or ghost-cached.
    /// </summary>
    public void CommitPlayerChanges(PendingRoomChangeBatch? batch)
    {
        if (batch == null || (batch.Commits.Count == 0 && batch.PrunedMissingPaths.Count == 0))
            return;

        lock (_lock)
        {
            RoomManifest manifest = LoadManifestLocked();
            bool dirty = false;

            foreach (string missingRel in batch.PrunedMissingPaths)
            {
                if (ResolveSafePath(missingRel, forWrite: false, out string missingFull, out string normMissing, out _)
                    && !File.Exists(missingFull)
                    && manifest.Files.Remove(normMissing))
                {
                    dirty = true;
                }
            }

            foreach (PendingRoomFileCommit commit in batch.Commits)
            {
                bool safe = ResolveSafePath(commit.RelativePath, forWrite: false, out string fullPath, out string normRel, out _);
                bool existsNow = safe && File.Exists(fullPath);

                if (!existsNow)
                {
                    // File was deleted between Peek and Commit: prune stale entry so any future
                    // recreation (even with identical content) is cleanly detected as newly added.
                    if (manifest.Files.Remove(commit.RelativePath))
                        dirty = true;
                    continue;
                }

                string diskSha = "";
                try { diskSha = ComputeSha256(File.ReadAllBytes(fullPath)); }
                catch { continue; }

                if (manifest.Files.TryGetValue(normRel, out RoomManifestEntry? existing))
                {
                    // If Lilith herself wrote a genuinely different version AFTER this peek, do not clobber it.
                    if (string.Equals(existing.LastAuthor, "lilith", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(existing.Sha256, commit.PriorManifestSha256, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(existing.Sha256, existing.ReportedSha256, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Only mark commit.Sha256 as reported; if the player already modified the file again
                    // to a newer diskSha != commit.Sha256, leaving ReportedSha256 = commit.Sha256 ensures
                    // the very next Peek detects diskSha as a brand new player change.
                    if (!string.Equals(existing.ReportedSha256, commit.Sha256, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(existing.Sha256, commit.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.Equals(existing.Sha256, commit.Sha256, StringComparison.OrdinalIgnoreCase))
                            existing.TrialViewport = null;
                        existing.Sha256 = commit.Sha256;
                        existing.ReportedSha256 = commit.Sha256;
                        existing.LastModifiedUtc = commit.LastModifiedUtc;
                        existing.LastAuthor = commit.LastAuthor;
                        dirty = true;
                    }
                }
                else
                {
                    manifest.Files[normRel] = new RoomManifestEntry
                    {
                        Sha256 = commit.Sha256,
                        ReportedSha256 = commit.Sha256,
                        LastModifiedUtc = commit.LastModifiedUtc,
                        LastAuthor = commit.LastAuthor
                    };
                    dirty = true;
                }

                // If the file was deleted and recreated between Peek and Commit with the SAME content
                // (or edited again), ensure diskSha vs commit.Sha256 stays honest; when diskSha != commit.Sha256,
                // ReportedSha256 holds commit.Sha256 so next Peek immediately notices diskSha.
                _ = diskSha;
            }
            if (dirty)
                SaveManifestLocked(manifest);
        }
    }

    /// <summary>
    /// Legacy one-shot scan preserved for W3.2 compatibility: peeks and immediately commits ReportedSha256.
    /// Live runtime uses two-phase PeekPlayerChanges -> delivery confirmation -> CommitPlayerChanges.
    /// </summary>
    public RoomDiffResult ScanForPlayerChanges(DateTimeOffset? nowUtc = null)
    {
        PendingRoomChangeBatch batch = PeekPlayerChanges(nowUtc);
        if (batch.Diff.HasChanges)
            CommitPlayerChanges(batch);
        return batch.Diff;
    }

    private static string FormatRelativeMinutes(TimeSpan delta)
    {
        if (delta.TotalSeconds < 90) return "刚刚";
        if (delta.TotalMinutes < 60) return $"{(int)Math.Round(delta.TotalMinutes)} 分钟前";
        if (delta.TotalHours < 24) return $"{(int)Math.Round(delta.TotalHours)} 小时前";
        return $"{(int)Math.Round(delta.TotalDays)} 天前";
    }

    private IEnumerable<string> EnumerateSafeFiles(string dir, bool includeEditions = false)
    {
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            if (!includeEditions && string.Equals(cur, Path.Combine(_canonicalRoot, EditionFolder), StringComparison.OrdinalIgnoreCase)) continue;
            if (HasReparsePointOnPath(cur)) continue;
            string[] files;
            try { files = Directory.GetFiles(cur); }
            catch { continue; }
            foreach (string f in files)
            {
                if (f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                if (HasReparsePointOnPath(f)) continue;
                yield return f;
            }
            string[] subDirs;
            try { subDirs = Directory.GetDirectories(cur); }
            catch { continue; }
            foreach (string sd in subDirs)
            {
                if (!HasReparsePointOnPath(sd))
                    stack.Push(sd);
            }
        }
    }

    private long ComputeTotalRoomBytesLocked()
    {
        long total = 0;
        foreach (string f in EnumerateSafeFiles(_canonicalRoot, includeEditions: true))
        {
            try { total += new FileInfo(f).Length; }
            catch { }
        }
        return total;
    }

    private RoomManifest LoadManifestLocked()
    {
        try
        {
            if (File.Exists(_manifestPath))
            {
                RoomManifest? m = JsonSerializer.Deserialize<RoomManifest>(File.ReadAllText(_manifestPath, Encoding.UTF8));
                if (m != null)
                {
                    if (m.Files == null) m.Files = new(StringComparer.OrdinalIgnoreCase);
                    return m;
                }
            }
        }
        catch { }
        return new RoomManifest();
    }

    private void SaveManifestLocked(RoomManifest manifest)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_manifestPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = _manifestPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(manifest, DialogueMaterialEnvelope.DataJson), new UTF8Encoding(false));
            PortCompat.MoveFile(tmp, _manifestPath, true);
        }
        catch { }
    }

    private static string ComputeSha256(byte[] data)
    {
        byte[] hash = PortCompat.Sha256(data);
        return PortCompat.ToHexString(hash).ToLowerInvariant();
    }
}
