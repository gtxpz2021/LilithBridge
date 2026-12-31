using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LilithBridge;

// Only this identity survives in the B1 journal. The paper body stays in the
// existing paper store; a different unread paper is never a replacement.
internal sealed record PaperRevisionTarget(string Id, DateTimeOffset DeliveredAt, string TextHash)
{
    internal static PaperRevisionTarget From(DeliveredPaperRecord paper) =>
        new(paper.Id, paper.DeliveredAt, MemoryStore.SemanticTextHash(paper.Text));
}

// Minimal persisted revalidation reference for delayed paper delivery and
// subsequent on-demand paper reading. Never stores raw conversation bodies or
// private model reasoning.
internal sealed record PaperSourceRecordRef(
    string Kind,
    string EventId,
    int Revision,
    string TextHash,
    DaySourceDependency[]? Dependencies = null,
    string[]? SourceEventIds = null)
{
    // Only a pair which distinguished the two submissions needs this.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SubmissionVersion { get; init; }
}

internal sealed record PaperSourceB1Ref(
    string Kind,
    string Version,
    string Fingerprint);

internal sealed record PersistedPaperSourceProof(
    string State,
    PaperSourceRecordRef[] Records,
    PaperSourceB1Ref[] B1Refs,
    string[] SceneIds)
{
    public const string StateNoHistory = "no_history";
    public const string StateTracked = "tracked";
    public const string StateUnverifiable = "unverifiable";

    internal static PersistedPaperSourceProof NoHistory() =>
        new(StateNoHistory, Array.Empty<PaperSourceRecordRef>(), Array.Empty<PaperSourceB1Ref>(), Array.Empty<string>());
}

internal sealed class PendingPaperRecord
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public string Origin { get; set; } = "reply";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string RevisesPaperId { get; set; } = "";
    public PaperRevisionTarget? RevisionTarget { get; set; }
    public PersistedPaperSourceProof? SourceProof { get; set; }
    public string QuarantineReason { get; set; } = "";
    // Keep older, unpaused queues byte-compatible on the next save.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AwaitingReview { get; set; }
}

internal sealed class DeliveredPaperRecord
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public string ImagePath { get; set; } = "";
    public string Origin { get; set; } = "reply";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset DeliveredAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ReadAt { get; set; }
    public string RevisesPaperId { get; set; } = "";
    public PersistedPaperSourceProof? SourceProof { get; set; }
}

internal sealed class PaperTraceDocument
{
    public int Version { get; set; } = 1;
    public List<PendingPaperRecord> Pending { get; set; } = new();
    public List<PendingPaperRecord> UnverifiablePending { get; set; } = new();
    public List<DeliveredPaperRecord> Delivered { get; set; } = new();
}

/// <summary>
/// Persists Lilith's AI paper notes (pending queue + delivered bodies + read receipts)
/// in v4-ai-papers.json so she remembers what she left on the desk corner while strictly
/// distinguishing Saved/Delivered from Player-Opened/Read.
/// </summary>
internal sealed class PaperTraceStore
{
    private const string FileName = "v4-ai-papers.json";
    // Holding a full queue must leave room for new notes. All ten can be
    // paused together, but at most five can be ready at any one time.
    internal const int MaxReadyPending = 5;
    internal const int MaxStoredPending = MaxReadyPending + 5;
    internal static bool CanEnqueue(int total, int ready) =>
        total < MaxStoredPending && ready < MaxReadyPending;
    private const int MaxDelivered = 32;
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _lock = new();
    private readonly string _path;
    private PaperTraceDocument _doc = new();

    public PaperTraceStore(string dataRoot)
    {
        _path = Path.Combine(dataRoot, FileName);
        Load();
    }

    public void Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_path))
            {
                _doc = new PaperTraceDocument();
                return;
            }
            try
            {
                string raw = File.ReadAllText(_path, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<PaperTraceDocument>(raw);
                _doc = loaded ?? new PaperTraceDocument();
                _doc.Pending ??= new List<PendingPaperRecord>();
                _doc.UnverifiablePending ??= new List<PendingPaperRecord>();
                _doc.Delivered ??= new List<DeliveredPaperRecord>();
            }
            catch
            {
                _doc = new PaperTraceDocument();
            }
        }
    }

    public IReadOnlyList<PendingPaperRecord> GetPendingSnapshot()
    {
        lock (_lock)
            return _doc.Pending.Select(ClonePending).ToArray();
    }

    public IReadOnlyList<PendingPaperRecord> GetQuarantinedPendingSnapshot()
    {
        lock (_lock)
            return _doc.UnverifiablePending.Select(ClonePending).ToArray();
    }

    private static PendingPaperRecord ClonePending(PendingPaperRecord p) => new()
    {
        Id = p.Id,
        Text = p.Text,
        Origin = p.Origin,
        CreatedAt = p.CreatedAt,
        RevisesPaperId = p.RevisesPaperId,
        RevisionTarget = p.RevisionTarget,
        // The leaves are immutable records, but proof and dependency arrays
        // must not be shared with a turn's copy of the pending queue.
        SourceProof = p.SourceProof is not { } proof ? null : proof with
        {
            Records = proof.Records?.Select(r => r == null ? null! : r with
            {
                Dependencies = r.Dependencies?.ToArray(),
                SourceEventIds = r.SourceEventIds?.ToArray()
            }).ToArray()!,
            B1Refs = proof.B1Refs?.ToArray()!,
            SceneIds = proof.SceneIds?.ToArray()!
        },
        QuarantineReason = p.QuarantineReason,
        AwaitingReview = p.AwaitingReview
    };

    public IReadOnlyList<DeliveredPaperRecord> GetDeliveredSnapshot()
    {
        lock (_lock)
            return _doc.Delivered.Select(d => new DeliveredPaperRecord
            {
                Id = d.Id,
                Text = d.Text,
                ImagePath = d.ImagePath,
                Origin = d.Origin,
                CreatedAt = d.CreatedAt,
                DeliveredAt = d.DeliveredAt,
                ReadAt = d.ReadAt,
                RevisesPaperId = d.RevisesPaperId,
                SourceProof = d.SourceProof
            }).ToArray();
    }

    public bool IsDelivered(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (_lock)
            return _doc.Delivered.Any(d => string.Equals(d.Id, id, StringComparison.Ordinal));
    }

    public int UnreadDeliveredCount
    {
        get
        {
            lock (_lock)
                return _doc.Delivered.Count(d => d.ReadAt == null);
        }
    }

    internal bool IsUnread(string id)
    {
        lock (_lock)
            return _doc.Delivered.Exists(d => d.Id == id && d.ReadAt == null);
    }

    public int PendingCount
    {
        get
        {
            lock (_lock)
                return _doc.Pending.Count;
        }
    }

    internal DeliveredPaperRecord? FindRevisionPaper(MemoryStore memory, PaperRevisionTarget? expected = null,
        bool alreadyQueued = false)
    {
        // Copy under the store lock, then check permissions outside it. Never
        // inherit permission to discuss a topic from a foreground player query.
        var papers = GetDeliveredSnapshot();
        var paper = expected == null
            ? papers.LastOrDefault(p => p.ReadAt == null)
            : papers.FirstOrDefault(p => p.Id == expected.Id);
        if (paper == null || (!alreadyQueued && paper.ReadAt != null) || string.IsNullOrWhiteSpace(paper.Id)
            || string.IsNullOrWhiteSpace(paper.Text) || papers.Count(p => p.Id == paper.Id) != 1
            || (expected != null && PaperRevisionTarget.From(paper) != expected)
            || !memory.BackgroundPaperTextAllowed(paper.Text)
            || (paper.SourceProof != null && !memory.PaperSourcesPermitted(PaperSourceSnapshot.FromPersisted(paper.SourceProof)))) return null;
        return paper;
    }

    public PendingPaperRecord? EnqueuePending(string text, string origin = "reply", string revisesPaperId = "",
        PaperRevisionTarget? revisionTarget = null, PersistedPaperSourceProof? sourceProof = null)
    {
        string cleaned = MemoryStore.Clean(text);
        if (cleaned.Length == 0) return null;
        lock (_lock)
        {
            if (!CanEnqueue(_doc.Pending.Count, _doc.Pending.Count(p => !p.AwaitingReview))) return null;
            var record = new PendingPaperRecord
            {
                Id = "p_" + Guid.NewGuid().ToString("N")[..12],
                Text = cleaned,
                Origin = string.IsNullOrWhiteSpace(origin) ? "reply" : origin,
                CreatedAt = DateTimeOffset.UtcNow,
                RevisesPaperId = revisesPaperId ?? "",
                RevisionTarget = revisionTarget,
                SourceProof = sourceProof
            };
            _doc.Pending.Add(record);
            SaveLocked();
            return record;
        }
    }

    // Bound to the full snapshot offered on this turn. Record equality alone
    // would compare the arrays inside SourceProof by reference.
    private int MatchingPendingLocked(PendingPaperRecord expected)
    {
        if (_doc.Version != 1 || expected == null || string.IsNullOrWhiteSpace(expected.Id)
            || string.IsNullOrWhiteSpace(expected.Text) || !string.IsNullOrEmpty(expected.QuarantineReason)
            || _doc.Delivered.Any(d => d.Id == expected.Id)
            || _doc.UnverifiablePending.Any(p => p.Id == expected.Id)) return -1;
        int index = _doc.Pending.FindIndex(p => p.Id == expected.Id);
        if (index < 0 || _doc.Pending.FindIndex(index + 1, p => p.Id == expected.Id) >= 0) return -1;
        return JsonSerializer.Serialize(_doc.Pending[index], Json) == JsonSerializer.Serialize(expected, Json)
            ? index : -1;
    }

    internal bool PendingMatches(PendingPaperRecord expected)
    {
        lock (_lock)
        {
            try { return MatchingPendingLocked(expected) >= 0; }
            catch { return false; }
        }
    }

    // If the queue file was locked when the player spoke, an empty sidecar
    // keeps old entries from silently becoming sendable on the next launch.
    // Only a successful hold of the entire restored queue can clear it.
    internal bool RecoveryHoldRequired => File.Exists(_path + ".hold");

    internal void RecordFailedHold()
    {
        try { using var file = File.Open(_path + ".hold", FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read); }
        catch (Exception e) { NativeEventLog.Trace("note.hold_not_durable", "mod", "system", e.GetType().Name); }
    }

    internal bool ClearRecoveryHold()
    {
        lock (_lock)
        {
            if (!RecoveryHoldRequired) return true;
            if (_doc.Pending.Any(p => !p.AwaitingReview)) return false;
            try { File.Delete(_path + ".hold"); return true; }
            catch { return false; }
        }
    }

    // Only the supplied snapshots participate. A missing decision holds that
    // item for review, including across shutdown; later arrivals are untouched.
    internal bool TryDecidePending(PendingPaperRecord[] expected, string[] withdraw, string[] resume)
    {
        lock (_lock)
        {
            string tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool ownsTemp = false;
            try
            {
                if (expected == null || expected.Length == 0 || expected.Length > _doc.Pending.Count
                    || withdraw == null || resume == null) return false;
                var selected = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in expected)
                {
                    int index = MatchingPendingLocked(item);
                    if (index < 0 || !selected.Add(_doc.Pending[index].Id)) return false;
                }
                var remove = new HashSet<string>(withdraw, StringComparer.Ordinal);
                var release = new HashSet<string>(resume, StringComparer.Ordinal);
                if (remove.Count != withdraw.Length || release.Count != resume.Length
                    || remove.Overlaps(release) || !remove.IsSubsetOf(selected) || !release.IsSubsetOf(selected))
                    return false;
                var next = new PaperTraceDocument
                {
                    Version = _doc.Version,
                    UnverifiablePending = _doc.UnverifiablePending,
                    Delivered = _doc.Delivered
                };
                foreach (var item in _doc.Pending)
                {
                    if (remove.Contains(item.Id)) continue;
                    if (!selected.Contains(item.Id)) { next.Pending.Add(item); continue; }
                    var updated = ClonePending(item);
                    updated.AwaitingReview = !release.Contains(item.Id);
                    next.Pending.Add(updated);
                }
                // Include arrivals outside this turn's snapshot. Never apply
                // only part of a choice or evict older notes to make room.
                if (next.Pending.Count(p => !p.AwaitingReview) > MaxReadyPending) return false;
                // A stale scratch file from an older save must not block a hold.
                using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTemp = true;
                    JsonSerializer.Serialize(file, next, Json);
                    file.Flush(true);
                }
                // Check all records, including read receipts and unknown fields,
                // before replacing the file. A typed reload would discard extras.
                // Windows replacement also needs our own read handle closed.
                using (var current = File.OpenRead(_path))
                using (var disk = JsonDocument.Parse(current))
                    if (JsonSerializer.Serialize(disk.RootElement, Json) != JsonSerializer.Serialize(_doc, Json))
                        return false;
                PortCompat.MoveFile(tmp, _path, true);
                ownsTemp = false;
                _doc = next;
                return true;
            }
            catch { return false; }
            finally
            {
                if (ownsTemp) try { File.Delete(tmp); } catch { }
            }
        }
    }

    public bool RemovePending(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (_lock)
        {
            int removed = _doc.Pending.RemoveAll(p => string.Equals(p.Id, id, StringComparison.Ordinal));
            if (removed > 0) SaveLocked();
            return removed > 0;
        }
    }

    public bool QuarantineUnverifiablePending(string id, string reason)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (_lock)
        {
            PendingPaperRecord? item = _doc.Pending.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
            if (item == null) return false;
            _doc.Pending.Remove(item);
            item.QuarantineReason = reason ?? "unverifiable";
            if (!_doc.UnverifiablePending.Any(p => string.Equals(p.Id, item.Id, StringComparison.Ordinal)))
            {
                _doc.UnverifiablePending.Add(item);
                if (_doc.UnverifiablePending.Count > MaxDelivered)
                    _doc.UnverifiablePending.RemoveRange(0, _doc.UnverifiablePending.Count - MaxDelivered);
            }
            SaveLocked();
            return true;
        }
    }

    public DeliveredPaperRecord RecordDelivered(string text, string imagePath, string origin = "reply",
        DateTimeOffset? createdAt = null, string revisesPaperId = "", string pendingId = "",
        PersistedPaperSourceProof? sourceProof = null)
    {
        string cleaned = MemoryStore.Clean(text);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            PersistedPaperSourceProof? inheritedProof = sourceProof;
            if (!string.IsNullOrWhiteSpace(pendingId))
            {
                PendingPaperRecord? pending = _doc.Pending.FirstOrDefault(p => string.Equals(p.Id, pendingId, StringComparison.Ordinal));
                if (inheritedProof == null && pending != null)
                    inheritedProof = pending.SourceProof;
                int removedPending = _doc.Pending.RemoveAll(p => string.Equals(p.Id, pendingId, StringComparison.Ordinal));
                DeliveredPaperRecord? existing = _doc.Delivered.FirstOrDefault(d => string.Equals(d.Id, pendingId, StringComparison.Ordinal));
                if (existing != null)
                {
                    if (removedPending > 0) SaveLocked();
                    return existing;
                }
            }
            var record = new DeliveredPaperRecord
            {
                Id = string.IsNullOrWhiteSpace(pendingId) ? "p_" + Guid.NewGuid().ToString("N")[..12] : pendingId,
                Text = cleaned,
                ImagePath = imagePath ?? "",
                Origin = string.IsNullOrWhiteSpace(origin) ? "reply" : origin,
                CreatedAt = createdAt ?? now,
                DeliveredAt = now,
                ReadAt = null,
                RevisesPaperId = revisesPaperId ?? "",
                SourceProof = inheritedProof
            };
            _doc.Delivered.Add(record);
            if (_doc.Delivered.Count > MaxDelivered)
                _doc.Delivered.RemoveRange(0, _doc.Delivered.Count - MaxDelivered);
            SaveLocked();
            return record;
        }
    }

    public int MarkAllUnreadAsRead(DateTimeOffset readAtUtc)
    {
        lock (_lock)
        {
            int changed = 0;
            foreach (DeliveredPaperRecord item in _doc.Delivered)
            {
                if (item.ReadAt == null && item.DeliveredAt <= readAtUtc.AddSeconds(2))
                {
                    item.ReadAt = readAtUtc;
                    changed++;
                }
            }
            if (changed > 0) SaveLocked();
            return changed;
        }
    }

    /// <summary>
    /// Reconciles local read receipts with the original game's NoteInbox.GetLastReadTicks()
    /// without ever fabricating a read when the player has not opened the native inbox.
    /// </summary>
    public int SyncReadFromNativeTicks(long nativeLastReadTicks)
    {
        if (nativeLastReadTicks <= 0) return 0;
        DateTimeOffset? parsedReadUtc = ResolveNativeReadTicksUtc(nativeLastReadTicks);
        if (parsedReadUtc == null) return 0;
        lock (_lock)
        {
            int changed = 0;
            foreach (DeliveredPaperRecord item in _doc.Delivered)
            {
                if (item.ReadAt != null) continue;
                DateTimeOffset itemTime = item.DeliveredAt;
                if (!string.IsNullOrWhiteSpace(item.ImagePath))
                {
                    try
                    {
                        if (File.Exists(item.ImagePath))
                            itemTime = new DateTimeOffset(File.GetLastWriteTimeUtc(item.ImagePath), TimeSpan.Zero);
                    }
                    catch
                    {
                        // Fall back to DeliveredAt.
                    }
                }
                if (itemTime <= parsedReadUtc.Value.AddSeconds(2))
                {
                    item.ReadAt = parsedReadUtc.Value;
                    changed++;
                }
            }
            if (changed > 0) SaveLocked();
            return changed;
        }
    }

    private static DateTimeOffset? ResolveNativeReadTicksUtc(long ticks)
    {
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            return null;
        try
        {
            var asUtc = new DateTimeOffset(ticks, TimeSpan.Zero);
            var nowUtc = DateTimeOffset.UtcNow;
            // Native Unity NoteInbox stores File.GetLastWriteTimeUtc(path).Ticks (UTC ticks).
            if (asUtc >= new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero) && asUtc <= nowUtc.AddDays(1))
                return asUtc;
            var asLocal = new DateTimeOffset(new DateTime(ticks, DateTimeKind.Local)).ToUniversalTime();
            if (asLocal >= new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero) && asLocal <= nowUtc.AddDays(1))
                return asLocal;
        }
        catch
        {
            // Ignore malformed ticks.
        }
        return null;
    }

    public string BuildContextBlock(MemoryStore memory, int maxItems = 3)
        => BuildForTurn(memory, maxItems, null);

    // null means that this turn has no verified paper reader. Preserve the
    // previous presentation for background requests and unsupported clients.
    internal string BuildForTurn(MemoryStore memory, int maxItems, bool? slimReader)
    {
        List<DeliveredPaperRecord> selected;
        int totalQualifiedDelivered;
        lock (_lock)
        {
            if (_doc.Delivered.Count == 0) return "";
            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-7);
            var qualifiedAll = _doc.Delivered
                .Where(d => !string.IsNullOrWhiteSpace(d.Text)
                    && memory.IsDeliveredPaperPermitted(d))
                .ToList();
            totalQualifiedDelivered = qualifiedAll.Count;
            selected = qualifiedAll
                .Where(d => d.ReadAt == null || d.DeliveredAt >= cutoff)
                .TakeLast(Math.Clamp(maxItems, 1, 5))
                .ToList();
        }
        if (selected.Count == 0) return "";
        var builder = new StringBuilder();
        bool Indexed(DeliveredPaperRecord item) => slimReader.HasValue && item.ReadAt.HasValue
            && System.Text.RegularExpressions.Regex.IsMatch(item.Id ?? "", @"\A[A-Za-z0-9_.:-]{1,128}\z");
        if (selected.Any(Indexed))
        {
            string lookup = slimReader == true ? "scope=papers，ref 填完整 paper: 编号"
                : "mode=paper，history_scope=record，history_ref 填完整 paper: 编号";
            builder.AppendLine($"[你最近留在桌角的纸条（开箱不代表读过或认同。原文可用 review_context 翻查，填写问题和 {lookup}）]");
        }
        else builder.AppendLine("[你最近留在桌角的纸条（搁在纸条箱里；是否已被打开见状态，未打开不代表他看过）]");
        foreach (DeliveredPaperRecord item in selected)
        {
            string stamp = item.DeliveredAt.ToLocalTime().ToString("MM-dd HH:mm");
            string status = item.ReadAt == null
                ? "尚未被点开"
                : "纸条箱已被打开过";
            string noteTag = "";
            if (item.RevisesPaperId.Length > 0)
            {
                int parent = selected.FindIndex(p => p.Id == item.RevisesPaperId);
                noteTag = parent < 0 ? "·补记（原纸条未列出）" : $"·补记本列表第{parent + 1}张";
            }
            string locator = string.IsNullOrWhiteSpace(item.Id) ? "" : $"paper:{item.Id} · ";
            builder.Append($"- [{locator}{stamp}{noteTag} | {status}]");
            if (!Indexed(item))
                builder.Append(" 「").Append(item.Text.Length > 140 ? item.Text[..140] + "…" : item.Text).Append('」');
            builder.AppendLine();
        }
        int hiddenCount = totalQualifiedDelivered - selected.Count;
        if (hiddenCount > 0)
            builder.AppendLine($"（纸条箱里另有 {hiddenCount} 张更早的已投递纸条未在此列出；确需核对原文时可按需用 review_context 翻查）");
        return builder.ToString().TrimEnd();
    }

    private void SaveLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_doc, Json), new UTF8Encoding(false));
            PortCompat.MoveFile(tmp, _path, true);
        }
        catch
        {
            // Persistence failure must never crash the game loop.
        }
    }
}
