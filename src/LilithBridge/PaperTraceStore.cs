using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LilithBridge;

internal sealed class PendingPaperRecord
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public string Origin { get; set; } = "reply";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string RevisesPaperId { get; set; } = "";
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
}

internal sealed class PaperTraceDocument
{
    public int Version { get; set; } = 1;
    public List<PendingPaperRecord> Pending { get; set; } = new();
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
    private const int MaxPending = 5;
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
            return _doc.Pending.Select(p => new PendingPaperRecord
            {
                Id = p.Id,
                Text = p.Text,
                Origin = p.Origin,
                CreatedAt = p.CreatedAt,
                RevisesPaperId = p.RevisesPaperId
            }).ToArray();
    }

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
                RevisesPaperId = d.RevisesPaperId
            }).ToArray();
    }

    public int UnreadDeliveredCount
    {
        get
        {
            lock (_lock)
                return _doc.Delivered.Count(d => d.ReadAt == null);
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_lock)
                return _doc.Pending.Count;
        }
    }

    public string LatestUnreadPaperId
    {
        get
        {
            lock (_lock)
                return _doc.Delivered.LastOrDefault(d => d.ReadAt == null)?.Id ?? "";
        }
    }

    public PendingPaperRecord? EnqueuePending(string text, string origin = "reply", string revisesPaperId = "")
    {
        string cleaned = MemoryStore.Clean(text);
        if (cleaned.Length == 0) return null;
        lock (_lock)
        {
            if (_doc.Pending.Count >= MaxPending) return null;
            var record = new PendingPaperRecord
            {
                Id = "p_" + Guid.NewGuid().ToString("N")[..12],
                Text = cleaned,
                Origin = string.IsNullOrWhiteSpace(origin) ? "reply" : origin,
                CreatedAt = DateTimeOffset.UtcNow,
                RevisesPaperId = revisesPaperId ?? ""
            };
            _doc.Pending.Add(record);
            SaveLocked();
            return record;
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

    public DeliveredPaperRecord RecordDelivered(string text, string imagePath, string origin = "reply",
        DateTimeOffset? createdAt = null, string revisesPaperId = "", string pendingId = "")
    {
        string cleaned = MemoryStore.Clean(text);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(pendingId))
                _doc.Pending.RemoveAll(p => string.Equals(p.Id, pendingId, StringComparison.Ordinal));
            var record = new DeliveredPaperRecord
            {
                Id = string.IsNullOrWhiteSpace(pendingId) ? "p_" + Guid.NewGuid().ToString("N")[..12] : pendingId,
                Text = cleaned,
                ImagePath = imagePath ?? "",
                Origin = string.IsNullOrWhiteSpace(origin) ? "reply" : origin,
                CreatedAt = createdAt ?? now,
                DeliveredAt = now,
                ReadAt = null,
                RevisesPaperId = revisesPaperId ?? ""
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
    {
        List<DeliveredPaperRecord> selected;
        lock (_lock)
        {
            if (_doc.Delivered.Count == 0) return "";
            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-7);
            selected = _doc.Delivered
                .Where(d => !string.IsNullOrWhiteSpace(d.Text)
                    && (d.ReadAt == null || d.DeliveredAt >= cutoff)
                    && memory.IsMentionTextAllowed(d.Text))
                .TakeLast(Math.Clamp(maxItems, 1, 5))
                .ToList();
        }
        if (selected.Count == 0) return "";
        var builder = new StringBuilder();
        builder.AppendLine("[你最近留在桌角的纸条]");
        foreach (DeliveredPaperRecord item in selected)
        {
            string stamp = item.DeliveredAt.ToLocalTime().ToString("MM-dd HH:mm");
            string status = item.ReadAt == null
                ? "搁在纸条箱里，他还没点开看；绝不主动催问或当他已经看过"
                : "他已打开纸条箱看过；他提不提都随他，不必追问";
            string noteTag = item.RevisesPaperId.Length > 0 ? "·补记" : "";
            string body = item.Text.Length > 140 ? item.Text[..140] + "…" : item.Text;
            builder.AppendLine($"- [{stamp}{noteTag} | {status}] 「{body}」");
        }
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
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // Persistence failure must never crash the game loop.
        }
    }
}
