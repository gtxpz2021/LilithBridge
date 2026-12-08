using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
}

internal sealed class RoomManifest
{
    public Dictionary<string, RoomManifestEntry> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed record RoomWriteResult(bool Ok, string Status, string RelativePath, string Sha256, long ByteSize, string Error);

internal sealed record RoomReadResult(bool Ok, string Status, string RelativePath, bool IsImage, string TextContent, long ByteSize, string Sha256, string Error);

internal sealed record RoomDiffResult(bool HasChanges, string SingleLineSummary, IReadOnlyList<string> ModifiedByPlayer, IReadOnlyList<string> AddedByPlayer);

internal sealed record PendingRoomFileCommit(string RelativePath, string Sha256, DateTimeOffset LastModifiedUtc, string LastAuthor, string PriorManifestSha256 = "");

internal sealed record PendingRoomChangeBatch(RoomDiffResult Diff, IReadOnlyList<PendingRoomFileCommit> Commits);

/// <summary>
/// Canonical physical sandbox cage for LilithRoom/ plus tangible-continuity SHA-256 manifest diffing
/// and drafts/ sovereignty review tracking.
/// </summary>
internal sealed class LilithRoomSandbox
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

    public string RootPath => _canonicalRoot;
    public string ManifestPath => _manifestPath;

    public LilithRoomSandbox(string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
            throw new ArgumentException("dataRoot is required", nameof(dataRoot));
        string rawRoom = Path.Combine(dataRoot, "LilithRoom");
        Directory.CreateDirectory(rawRoom);
        _canonicalRoot = Path.GetFullPath(rawRoom).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _canonicalRootWithSep = _canonicalRoot + Path.DirectorySeparatorChar;
        _manifestPath = Path.Combine(Path.GetFullPath(dataRoot), "state", "lilith-room-manifest.json");
        EnsureInitialLayout();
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

            string tmp = fullPath + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, fullPath, overwrite: true);

            string hash = ComputeSha256(bytes);
            DateTimeOffset diskMtimeUtc = new DateTimeOffset(new FileInfo(fullPath).LastWriteTimeUtc, TimeSpan.Zero);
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

            return new RoomWriteResult(true, "written", normRel, hash, bytes.Length, "");
        }
    }

    public RoomReadResult ReadFile(string relativePath, bool markDraftReviewed = true)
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

        byte[] bytes = File.ReadAllBytes(fullPath);
        string hash = ComputeSha256(bytes);

        lock (_lock)
        {
            if (markDraftReviewed && IsDraftPath(normRel))
                _reviewedDraftHashes[normRel] = hash;
        }

        if (isImage)
            return new RoomReadResult(true, "ok", normRel, true, $"[图片文件：{normRel}，大小 {bytes.Length} 字节]", bytes.Length, hash, "");

        string text = Encoding.UTF8.GetString(bytes);
        if (text.Length > MaxReadTextChars)
            text = text[..MaxReadTextChars] + "\n...[已截断]";
        return new RoomReadResult(true, "ok", normRel, false, text, bytes.Length, hash, "");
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
        byte[] bytes = File.ReadAllBytes(fullPath);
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

    private static bool TryValidateImageHeader(string ext, byte[] bytes, out string mime, out int width, out int height)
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

    public IReadOnlyList<object> ListFiles(string? subFolder = null)
    {
        var results = new List<object>();
        string baseDir = _canonicalRoot;
        if (!string.IsNullOrWhiteSpace(subFolder))
        {
            string cleanSub = subFolder.Trim().Replace('\\', '/').Trim('/');
            if (cleanSub.Contains("..") || cleanSub.Contains(':'))
                return results;
            string cand = Path.GetFullPath(Path.Combine(_canonicalRoot, cleanSub));
            if (!cand.StartsWith(_canonicalRootWithSep, StringComparison.OrdinalIgnoreCase) || HasReparsePointOnPath(cand) || !Directory.Exists(cand))
                return results;
            baseDir = cand;
        }

        lock (_lock)
        {
            RoomManifest manifest = LoadManifestLocked();
            foreach (string file in EnumerateSafeFiles(baseDir))
            {
                string rel = file[_canonicalRootWithSep.Length..].Replace('\\', '/');
                var fi = new FileInfo(file);
                manifest.Files.TryGetValue(rel, out RoomManifestEntry? entry);
                results.Add(new
                {
                    path = rel,
                    bytes = fi.Length,
                    last_author = entry?.LastAuthor ?? "player",
                    modified_utc = fi.LastWriteTimeUtc.ToString("O")
                });
                if (results.Count >= 64) break;
            }
        }
        return results;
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

        lock (_lock)
        {
            RoomManifest manifest = LoadManifestLocked();

            foreach (string file in EnumerateSafeFiles(_canonicalRoot))
            {
                string rel = file[_canonicalRootWithSep.Length..].Replace('\\', '/');
                string ext = Path.GetExtension(rel);
                if (!WritableExtensions.Contains(ext) && !ReadOnlyImageExtensions.Contains(ext))
                    continue;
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
        }

        if (summaryBits.Count == 0)
            return new PendingRoomChangeBatch(new RoomDiffResult(false, "", modified, added), Array.Empty<PendingRoomFileCommit>());

        string joined = string.Join("；另外", summaryBits.Take(3));
        if (summaryBits.Count > 3)
            joined += $"（共 {summaryBits.Count} 处变动）";
        string line = $"[你的小房间动态] 发现 LilithRoom 里有变动：{joined}。需要看具体内容或图片可调 lilith_room(action=\"inspect\")。";
        return new PendingRoomChangeBatch(new RoomDiffResult(true, line, modified, added), commits);
    }

    /// <summary>
    /// Phase 2 (Commit): Persists ReportedSha256 for a previously peeked change batch once the turn
    /// actually reaches confirmed delivery or accepted proactive silence.
    /// </summary>
    public void CommitPlayerChanges(PendingRoomChangeBatch? batch)
    {
        if (batch == null || batch.Commits.Count == 0)
            return;

        lock (_lock)
        {
            RoomManifest manifest = LoadManifestLocked();
            bool dirty = false;
            foreach (PendingRoomFileCommit commit in batch.Commits)
            {
                if (manifest.Files.TryGetValue(commit.RelativePath, out RoomManifestEntry? existing))
                {
                    // If Lilith herself wrote a genuinely different version AFTER this peek, do not clobber it.
                    if (string.Equals(existing.LastAuthor, "lilith", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(existing.Sha256, commit.PriorManifestSha256, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(existing.Sha256, existing.ReportedSha256, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!string.Equals(existing.ReportedSha256, commit.Sha256, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(existing.Sha256, commit.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        existing.Sha256 = commit.Sha256;
                        existing.ReportedSha256 = commit.Sha256;
                        existing.LastModifiedUtc = commit.LastModifiedUtc;
                        existing.LastAuthor = commit.LastAuthor;
                        dirty = true;
                    }
                }
                else
                {
                    manifest.Files[commit.RelativePath] = new RoomManifestEntry
                    {
                        Sha256 = commit.Sha256,
                        ReportedSha256 = commit.Sha256,
                        LastModifiedUtc = commit.LastModifiedUtc,
                        LastAuthor = commit.LastAuthor
                    };
                    dirty = true;
                }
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

    private IEnumerable<string> EnumerateSafeFiles(string dir)
    {
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            string cur = stack.Pop();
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
        foreach (string f in EnumerateSafeFiles(_canonicalRoot))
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
            File.Move(tmp, _manifestPath, overwrite: true);
        }
        catch { }
    }

    private static string ComputeSha256(byte[] data)
    {
        byte[] hash = SHA256.HashData(data);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
