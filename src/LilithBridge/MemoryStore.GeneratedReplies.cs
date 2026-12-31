using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    private readonly object _generatedRepliesLock = new();
    // Parsed immutable storage only, never source qualification. Each load still
    // reads both current files and compares exact bytes, including same-size or
    // timestamp-preserving edits. Access is serialized by _generatedRepliesLock.
    // Consecutive checkpoints can contain the same large source list. Store
    // that immutable byte range once. No live permission or mutable metadata
    // travels with it. The hash only locates a candidate for exact comparison.
    private sealed class GeneratedBlock
    {
        internal readonly string Key;
        internal readonly byte[] Bytes;
        internal int Owners;
        internal GeneratedBlock(string key, byte[] bytes) { Key = key; Bytes = bytes; }
    }
    private readonly Dictionary<string, GeneratedBlock> _generatedBlocks = new(StringComparer.Ordinal);
    private static readonly byte[] GeneratedListStart = Encoding.UTF8.GetBytes("\"Sources\":[");
    private static bool GeneratedListRange(byte[] data, out int at, out int length)
    {
        // A storage hint for ordinary UTF-8 files only. Even a false boundary
        // is lossless because all three segments are matched on each read.
        at = length = 0;
        if (data.Length < 4096) return false;
        for (int pos = 0; (pos = Array.IndexOf(data, (byte)'[', pos)) >= 0; ++pos)
        {
            int from = pos + 1 - GeneratedListStart.Length;
            if (from < 0 || !PortCompat.BytesEqual(data, from, GeneratedListStart, 0, GeneratedListStart.Length)) continue;
            at = pos;
            length = Array.IndexOf(data, (byte)']', pos) - pos + 1;
            return length >= 4096;
        }
        return false;
    }
    private sealed record GeneratedReadCacheEntry(byte[] MetadataBytes, byte[] BodyBytes,
        GeneratedReplySnapshot Snapshot, GeneratedBlock? Block, int At, long Stamp)
    {
        internal long PrivateBytes => (long)MetadataBytes.Length + BodyBytes.Length;
        internal byte[] ExpandMetadata()
        {
            if (Block == null) return MetadataBytes;
            var bytes = new byte[MetadataBytes.Length + Block.Bytes.Length];
            Buffer.BlockCopy(MetadataBytes, 0, bytes, 0, At);
            Buffer.BlockCopy(Block.Bytes, 0, bytes, At, Block.Bytes.Length);
            Buffer.BlockCopy(MetadataBytes, At, bytes, At + Block.Bytes.Length, MetadataBytes.Length - At);
            return bytes;
        }
    }
    private readonly Dictionary<string, GeneratedReadCacheEntry> _generatedReadCache = new(StringComparer.Ordinal);
    // Overflow from the last complete read: identities only, never file bytes
    // or permission decisions. All supported keys bind request and input;
    // an answer's logical owner is usable only with the same exact revision.
    private readonly record struct GeneratedLocation(string Request, string Input, string Owner, string Version);
    private Dictionary<string, GeneratedLocation>? _generatedOverflow;

    private string? IndexedDisplayOwner(string key, string version)
    {
        lock (_generatedRepliesLock)
        {
            if (_generatedReadCache.TryGetValue(key, out var entry))
                return entry.Snapshot.VersionFingerprint == version ? entry.Snapshot.LogicalOwnerKey : null;
            return _generatedOverflow != null && _generatedOverflow.TryGetValue(key, out var prior)
                && prior.Version == version ? prior.Owner : null;
        }
    }
    private byte[]? _generatedCompareBuffer;
    private long _generatedReadCacheBytes;
    // Retain newer parsed records when unique content eventually fills the
    // cache. Never use this order for retrieval, evidence or qualifications.
    private static int CompareGeneratedRank((long Stamp, string Key) a, (long Stamp, string Key) b)
        => a.Stamp != b.Stamp ? a.Stamp.CompareTo(b.Stamp) : StringComparer.Ordinal.Compare(a.Key, b.Key);
    private readonly SortedSet<(long Stamp, string Key)> _generatedOrder = new(
        Comparer<(long Stamp, string Key)>.Create(CompareGeneratedRank));
    private bool MakeGeneratedRoom(long stamp, string key, long required, GeneratedBlock? incoming)
    {
        if (required <= 0 && _generatedReadCache.Count < 2048) return true;
        // Unity strips SortedSet.Min and Comparer. Use its ordered enumerator directly.
        // Bound work on a miss. Refuse an oversized displacement as a unit
        // rather than flushing a long prefix for one exceptional record.
        var victims = new List<string>();
        var released = new Dictionary<GeneratedBlock,int>();
        foreach (var rank in _generatedOrder)
        {
            if (victims.Count == 32 || CompareGeneratedRank(rank, (stamp, key)) >= 0) return false;
            var old = _generatedReadCache[rank.Key];
            victims.Add(rank.Key);
            required -= old.PrivateBytes;
            if (old.Block is { } block && block != incoming)
            {
                released.TryGetValue(block, out int count);
                released[block] = ++count;
                if (count == block.Owners) required -= block.Bytes.Length;
            }
            if (required <= 0) break;
        }
        if (victims.Count == 0 || required > 0) return false;
        foreach (string victim in victims) ForgetGeneratedRead(victim, _generatedReadCache[victim]);
        return true;
    }
    private void ForgetGeneratedRead(string key, GeneratedReadCacheEntry old)
    {
        _generatedReadCache.Remove(key);
        _generatedOrder.Remove((old.Stamp, key));
        _generatedReadCacheBytes -= old.PrivateBytes;
        if (old.Block is { } block && --block.Owners == 0)
        {
            _generatedBlocks.Remove(block.Key);
            _generatedReadCacheBytes -= block.Bytes.Length;
        }
    }
    private void RememberGeneratedRead(string key, byte[] metadataBytes, byte[] bodyBytes, GeneratedReplySnapshot snapshot)
    {
        // Cap retained file bytes per store separately from the entry bound.
        const long limit = 64 * 1024 * 1024;
        long bytes = (long)metadataBytes.Length + bodyBytes.Length;
        if (_generatedReadCache.TryGetValue(key, out var old)) ForgetGeneratedRead(key, old);
        if (bytes > 8 * 1024 * 1024) return;
        var m = snapshot.ReadMetadata;
        string? id = m.PublicExpression?.ImmutableSourceHash ?? m.PublicExpressionFinalSources?.ImmutableSourceHash;
        GeneratedBlock? shared = null;
        int at = 0, length = 0;
        bool split = !string.IsNullOrEmpty(id) && GeneratedListRange(metadataBytes, out at, out length);
        if (split && _generatedBlocks.TryGetValue(id!, out var prior))
        {
            split = length == prior.Bytes.Length && PortCompat.BytesEqual(metadataBytes, at, prior.Bytes, 0, length);
            if (split) { shared = prior; bytes -= length; }
        }
        long stamp = m.CapturedAtUtc > DateTimeOffset.UtcNow ? 0 : m.CapturedAtUtc.UtcDateTime.Ticks;
        if (!MakeGeneratedRoom(stamp, key, _generatedReadCacheBytes + bytes - limit, shared)) return;
        if (split)
        {
            if (shared == null)
            {
                shared = new GeneratedBlock(id!, new byte[length]);
                Buffer.BlockCopy(metadataBytes, at, shared.Bytes, 0, length);
            }
            else if (shared.Owners == 0) bytes += length; // Last prior owner just evicted.
            if (shared.Owners == 0) _generatedBlocks.Add(id!, shared);
            ++shared.Owners;
            var rest = new byte[metadataBytes.Length - length];
            Buffer.BlockCopy(metadataBytes, 0, rest, 0, at);
            Buffer.BlockCopy(metadataBytes, at + length, rest, at, rest.Length - at);
            metadataBytes = rest;
        }
        _generatedReadCache[key] = new(metadataBytes, bodyBytes, snapshot, shared, at, stamp);
        _generatedOrder.Add((stamp, key));
        _generatedReadCacheBytes += bytes;
    }
    private static readonly UTF8Encoding GeneratedUtf8 = new(false, true);
    private string GeneratedRepliesDirectory => Path.Combine(_root, "sessions", "generated-public-v1");
    internal static string GeneratedReplyKey(string session, string request, string attempt, string sourceUser)
        => "generated/" + SemanticTextHash(JsonSerializer.Serialize(new[] { session, request, attempt, sourceUser }));
    private string GeneratedKey(ApiResult reply) => GeneratedReplyKey(_sessionId, reply.RequestId,
        reply.Response.AttemptId, reply.SourceUserEventId);
    private static bool ValidGeneratedKey(string key)
    {
        if (key == null || key.Length != 74 || !key.StartsWith("generated/", StringComparison.Ordinal)) return false;
#if MONO
        for (int i = 10; i < key.Length; i++)
        {
            char c = key[i];
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        }
#else
        foreach (char c in key.AsSpan(10))
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
#endif
        return true;
    }
    private string GeneratedPath(string key, string extension) => Path.Combine(GeneratedRepliesDirectory, key[10..] + extension);
    private static string GeneratedHash(byte[] bytes) => PortCompat.ToHexString(PortCompat.Sha256(bytes)).ToLowerInvariant();

    // Call before Clean/rewrite. Only ApiResult.Text is accepted; provider raw
    // responses, transport buffers and ReasoningContent are never inspected.
    internal GeneratedReplyWriteResult CaptureGeneratedReply(ApiResult reply, BubbleDisplayPlan? plan = null)
    {
        if (!GeneratedCaptureScopeMatches(reply)) return new(false, "policy_scope_changed");
        if (!GeneratedConfigAllows(reply.GenerationConfig)) return new(false, "policy_storage_disabled");
        if (reply.IsLocalFallback) return new(false, "local_expression_not_provider_generation");
        if (string.IsNullOrEmpty(reply.Text)) return new(false, "no_received_public_text");
        if (string.IsNullOrEmpty(reply.RequestId) || string.IsNullOrEmpty(reply.Response.AttemptId)) return new(false, "identity_unavailable");
        string key = GeneratedKey(reply);
        lock (_experienceLock)
        lock (_generatedRepliesLock)
        {
            try
            {
                byte[] body = GeneratedUtf8.GetBytes(reply.Text); string hash = GeneratedHash(body);
                Directory.CreateDirectory(GeneratedRepliesDirectory);
                if (File.Exists(GeneratedPath(key, ".json")))
                {
                    var old = LoadGenerated(key);
                    if (old != null && old.BodyHash == hash && old.Body == reply.Text)
                    { LinkReflectionGeneratedPublic(reply, key); return new(true, "already_saved", key, hash); }
                    return new(false, "immutable_body_conflict_or_unreadable", key, hash);
                }
                string bodyPath = GeneratedPath(key, ".body.txt");
                bool sourceBound=reply.PublicExpressionFootprint?.GeneratedSources.Length>0;
                if (File.Exists(bodyPath))
                {
                    if (!File.ReadAllBytes(bodyPath).SequenceEqual(body)) return new(false, "orphan_body_conflict", key, hash);
                }
                else if(!sourceBound) AtomicGeneratedWrite(bodyPath, body, overwrite: false);
                var metadata = new GeneratedReplyMetadata {
                    SchemaVersion=sourceBound?2:1, Model=ModelReceipt.Capture(reply),
                    Conditions=AnswerConditions.Capture(reply),
                    Key = key, SessionId = _sessionId, RequestId = reply.RequestId, AttemptId = reply.Response.AttemptId,
                    SourceUserEventId = reply.SourceUserEventId, SourceUserFingerprint = GeneratedSourceUserFingerprint(reply.SourceUserEventId),
                    Origin = reply.IsLocalFallback ? LocalFallbackOrigin : "model",
                    BodyHash = hash, BodyChars = reply.Text.Length, BodyUtf8Bytes = body.Length,
                    CapturedAtUtc = DateTimeOffset.UtcNow, NetworkBodyComplete = reply.Response.BodyComplete,
                    NetworkOutcome = reply.Response.Outcome, NetworkTerminalEvent = reply.Response.TerminalEvent,
                    NetworkFinishReason = reply.Response.FinishReason, NetworkIncompleteReason = reply.Response.IncompleteReason,
                    PublicResponseItem=reply.PublicResponseItem,PublicResponseItems=reply.PublicResponseItems,FinalPublicCanonical=reply.Text==reply.FinalPublicDraft?.Body?reply.FinalPublicDraft.Canonical:null
                };
                if(sourceBound)metadata.PublicExpressionFinalSources=new(_root,reply.PublicExpressionFootprint!,SemanticTextHash(JsonSerializer.Serialize(reply.PublicExpressionFootprint)));
                if(sourceBound&&reply.PublicExpressionFootprint!.Complete&&!PublicExpressionCaptureSourcesCurrent(reply.PublicExpressionFootprint))
                    return new(false,"expression_sources_changed_before_final_archive",key);
                ApplyGeneratedPlan(metadata, reply.Text, plan);
                SaveGeneratedMetadata(metadata);
                if(sourceBound&&!File.Exists(bodyPath))AtomicGeneratedWrite(bodyPath,body,overwrite:false);
                LinkReflectionGeneratedPublic(reply, key);
                return new(true, "saved", key, hash);
            }
            catch (Exception error) { return GeneratedFailure("capture", key, error); }
        }
    }

    internal GeneratedReplyWriteResult RecordGeneratedDisplay(ApiResult reply, MemoryTurn? rawTurn, int chunkIndex, string actualText)
    {
        string key = GeneratedKey(reply);
        if (!GeneratedConfigAllows(reply.GenerationConfig)) return new(false, "policy_storage_disabled", key);
        lock (_generatedRepliesLock)
        {
            try
            {
                var snapshot = LoadGenerated(key);
                if (snapshot == null) return new(false, "body_not_saved", key);
                var metadata = snapshot.Metadata; var plan = reply.Delivery?.DisplayPlan;
                if(reply.Delivery?.ImportedStreamAppearance.Count>0)metadata.StreamAppearanceImports=reply.Delivery.ImportedStreamAppearance.ToArray();
                ApplyGeneratedPlan(metadata, snapshot.Body, plan);
                var shown = reply.Delivery?.ShownChunks.LastOrDefault(c => c.Index == chunkIndex && c.Text == actualText);
                bool exactRaw = rawTurn != null && rawTurn.EventId == reply.RequestId + ":" + chunkIndex
                    && rawTurn.SourceEventId == metadata.SourceUserEventId && rawTurn.SessionId == metadata.SessionId
                    && rawTurn.Role == "assistant" && rawTurn.DeliveryState == "delivered" && rawTurn.Text == actualText;
                bool mapped = plan is { IsValid: true } && plan.GeneratedText == snapshot.Body
                    && shown != null && shown.PlanVersion == plan.Version && shown.StartChar >= 0
                    && plan.Chunks.Any(c => c.Index == chunkIndex && c.Text == actualText && c.StartChar == shown.StartChar
                        && c.GeneratedChars == shown.GeneratedChars && c.DisplayStartChar == shown.DisplayStartChar);
                string state = !exactRaw ? "raw_event_identity_unverified" : mapped ? "exact_display_plan"
                    : plan != null && plan.GeneratedText != snapshot.Body ? "different_final_expression" : "display_mapping_unverified";
                string eventId = exactRaw ? rawTurn!.EventId : "";
                var range = new GeneratedReplyDisplayRange(eventId, exactRaw ? LogicalDialogueCatalog.RawFingerprint(rawTurn!) : "",
                    chunkIndex, GeneratedHash(GeneratedUtf8.GetBytes(actualText)), actualText.Length, shown?.PlanVersion ?? plan?.Version ?? "",
                    state, mapped ? shown!.StartChar : null, mapped ? shown!.GeneratedChars : null,
                    mapped ? shown!.DisplayStartChar : null, reply.Delivery?.ImportedStreamAppearance.FirstOrDefault(e=>e.Index==chunkIndex&&e.Text==actualText)?.ObservedAtUtc??DateTimeOffset.UtcNow);
                var same = metadata.ShownRanges.Where(r => r.ChunkIndex == range.ChunkIndex
                    && r.ActualTextHash == range.ActualTextHash && r.PlanVersion == range.PlanVersion).ToArray();
                if (same.Any(r => r.EventId == range.EventId && r.MappingState == range.MappingState)
                    || !exactRaw && same.Any(r => r.EventId.Length > 0))
                    return new(true, "display_already_recorded", key, snapshot.BodyHash);
                // A presenter callback can precede the raw archive callback.
                // Only that exact chunk/hash/plan can be upgraded; conflicting
                // shown evidence is retained independently and fails supply.
                var pending = exactRaw ? same.FirstOrDefault(r => r.EventId.Length == 0) : null;
                metadata.ShownRanges = pending != null
                    ? metadata.ShownRanges.Select(r => ReferenceEquals(r,pending) ? range with { RecordedAtUtc = r.RecordedAtUtc } : r).ToArray()
                    : metadata.ShownRanges.Append(range).ToArray(); metadata.Revision++;
                SaveGeneratedMetadata(metadata);
                return new(true, "display_recorded", key, snapshot.BodyHash);
            }
            catch (Exception error) { return GeneratedFailure("display", key, error); }
        }
    }

    internal GeneratedReplyWriteResult RecordGeneratedEnd(ApiResult reply, string outcome)
    {
        string key = GeneratedKey(reply);
        if (!GeneratedConfigAllows(reply.GenerationConfig)) return new(false, "policy_storage_disabled", key);
        lock (_generatedRepliesLock)
        {
            try
            {
                var snapshot = LoadGenerated(key); if (snapshot == null) return new(false, "body_not_saved", key);
                var metadata = snapshot.Metadata; var delivery = reply.Delivery;
                ApplyGeneratedPlan(metadata, snapshot.Body, delivery?.DisplayPlan);
                bool terminal = delivery?.IsTerminal == true || !string.IsNullOrEmpty(outcome);
                if (!terminal) return new(false, "terminal_not_observed", key, snapshot.BodyHash);
                string effectiveOutcome = delivery?.IsTerminal == true ? delivery.Outcome : outcome;
                if (metadata.DeliveryTerminal && metadata.DeliveryOutcome == effectiveOutcome
                    && metadata.DeliveryReason == (delivery?.Reason ?? "delivery_record_unavailable")
                    && metadata.UnknownChunks == (delivery?.UnknownChunks ?? 0) && metadata.UnknownChars == (delivery?.UnknownChars ?? 0)
                    && metadata.AbandonedChunks == (delivery?.AbandonedChunks ?? 0) && metadata.AbandonedChars == (delivery?.AbandonedChars ?? 0)
                    && snapshot.ReadMetadata.DisplayPlanVersion == metadata.DisplayPlanVersion
                    && snapshot.ReadMetadata.PresenterEffects == reply.PresenterEffects)
                    return new(true,"end_already_recorded",key,snapshot.BodyHash);
                metadata.DeliveryTerminal = true; metadata.DeliveryOutcome = effectiveOutcome;
                if (delivery is { IsFullyDelivered: true } && metadata.DisplayMappingState=="exact_display_plan"
                    && reply.DialogueRequest?.AppliedPhrasing is {} observed && observed.Version==metadata.DisplayPlanVersion)
                    metadata.BubbleUse=observed;
                metadata.DeliveryReason = delivery?.Reason ?? "delivery_record_unavailable";
                metadata.DeliveryEndedAtUtc = delivery?.CompletedAtUtc ?? DateTimeOffset.UtcNow;
                metadata.UnknownChunks = delivery?.UnknownChunks ?? 0; metadata.UnknownChars = delivery?.UnknownChars ?? 0;
                metadata.AbandonedChunks = delivery?.AbandonedChunks ?? 0; metadata.AbandonedChars = delivery?.AbandonedChars ?? 0;
                metadata.PresenterEffects=reply.PresenterEffects;
                metadata.Revision++; SaveGeneratedMetadata(metadata);
                return new(true, "end_recorded", key, snapshot.BodyHash);
            }
            catch (Exception error) { return GeneratedFailure("end", key, error); }
        }
    }

    private static void ApplyGeneratedPlan(GeneratedReplyMetadata metadata, string body, BubbleDisplayPlan? plan)
    {
        if (plan == null) return;
        metadata.DisplayPlanVersion = plan.Version;
        metadata.DisplayMappingState = plan.GeneratedText != body ? "different_final_expression"
            : plan.IsValid ? "exact_display_plan" : "display_plan_invalid";
        metadata.PlanChunks = plan.Chunks.Select(c => new GeneratedReplyPlanChunk(c.Index,c.StartChar,c.GeneratedChars,
            c.DisplayStartChar,c.Chars,SemanticTextHash(c.Text))).ToArray();
        metadata.WhitespaceOmissions = plan.WhitespaceOmissions.ToArray();
    }

    private void AtomicGeneratedWrite(string path, byte[] bytes, bool overwrite)
    {
        InvalidateSourceValidation();
        // A long data root plus the receipt id can already approach MAX_PATH.
        // Give the sibling temporary file its own short name.
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes,0,bytes.Length); file.Flush(true); }
            PortCompat.MoveFile(temporary, path, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private void SaveGeneratedMetadata(GeneratedReplyMetadata metadata) => AtomicGeneratedWrite(GeneratedPath(metadata.Key,".json"),
        GeneratedUtf8.GetBytes(JsonSerializer.Serialize(metadata)),true);
    private GeneratedReplyWriteResult GeneratedFailure(string stage, string key, Exception error)
    {
        // Diagnostic only; failures cannot block display or claim durable save.
        NativeEventLog.Trace("generated_reply.store_failure","mod","system","generated public reply storage failed",
            "stage="+stage+";key="+key+";error="+error.GetType().Name);
        return new(false,stage+"_io_or_validation_failure:"+error.GetType().Name,key);
    }
    private GeneratedReplySnapshot? LoadGenerated(string key) => LoadGeneratedForValidation(key);
    private GeneratedReplySnapshot? TryLoadGenerated(string key)
    {
        try { return LoadGenerated(key); }
        catch { return null; } // One unreadable record cannot suppress other generations.
    }
    private GeneratedReplySnapshot? LoadGeneratedCore(string key)
    {
        lock (_generatedRepliesLock) return LoadGeneratedCoreLocked(key);
    }
    // A stream's checkpoint metadata can exceed the large-object threshold.
    // Compare against the immutable bytes in bounded chunks instead of allocating
    // that whole file for every cache hit. Never trust size or mtime alone.
    private byte[] ReadGeneratedBytes(string path, byte[]? cached, byte[]? scratch = null,
        GeneratedReadCacheEntry? metadata = null)
    {
        if (cached == null) return File.ReadAllBytes(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        int length = checked((int)stream.Length);
        var block = metadata?.Block?.Bytes;
        if (length == cached.Length + (block?.Length ?? 0))
        {
            var buffer = scratch ?? (_generatedCompareBuffer ??= new byte[64 * 1024]);
            int offset = 0;
            while (offset < length)
            {
                // A shared block is a layout detail of the in-memory cache.
                // Read across its boundaries, then compare each slice of this
                // one buffer against the corresponding private or shared bytes.
                int count = stream.Read(buffer, 0, Math.Min(length - offset, buffer.Length));
                if (count == 0) throw new EndOfStreamException();
                if (!GeneratedChunkMatches(cached, metadata, buffer, offset, count)) break;
                offset += count;
            }
            if (offset == length) return cached;
            stream.Position = 0;
        }
        var bytes = new byte[length];
        for (int offset = 0; offset < length;)
        {
            int count = stream.Read(bytes, offset, length - offset);
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
        return bytes;
    }
    private static bool GeneratedChunkMatches(byte[] cached, GeneratedReadCacheEntry? metadata,
        byte[] buffer, int offset, int count)
    {
        var block = metadata?.Block?.Bytes;
        int consumed = 0;
        while (consumed < count)
        {
            var expected = cached;
            int index = offset, span = count - consumed;
            if (block != null)
            {
                int at = metadata!.At;
                if (offset < at) span = Math.Min(span, at - offset);
                else if (offset < at + block.Length)
                {
                    expected = block;
                    index -= at;
                    span = Math.Min(span, block.Length - index);
                }
                else index -= block.Length;
            }
#if MONO
            if (!PortCompat.BytesEqual(buffer, consumed, expected, index, span)) return false;
#else
            if (!buffer.AsSpan(consumed, span).SequenceEqual(expected.AsSpan(index, span))) return false;
#endif
            consumed += span;
            offset += span;
        }
        return true;
    }

#if MONO
    // Only the immutable byte comparison uses this fast path. A warm scan
    // otherwise constructs thousands of Mono FileStreams while holding both
    // store locks. Open the same local files for read sharing only, close
    // immediately and never cache a handle, timestamp or authorization.
    private static class WarmGeneratedFile
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint="CreateFileW",
            ExactSpelling=true, CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr Open(string path, uint access, uint share, IntPtr security,
            uint disposition, uint attributes, IntPtr template);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling=true)]
        private static extern bool GetFileSizeEx(IntPtr handle, out long size);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling=true)]
        private static extern unsafe bool ReadFile(IntPtr handle, byte* buffer,
            int count, out int read, IntPtr overlapped);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling=true)]
        private static extern bool CloseHandle(IntPtr handle);

        internal static bool Matches(string path, byte[] cached, byte[] buffer, GeneratedReadCacheEntry? metadata)
        {
            const uint GenericRead = 0x80000000, ShareRead = 1, OpenExisting = 3, Normal = 0x80;
            IntPtr handle = Open(path, GenericRead, ShareRead, IntPtr.Zero, OpenExisting, Normal, IntPtr.Zero);
            if (handle == new IntPtr(-1)) return false;
            try
            {
                long length = cached.Length + (long)(metadata?.Block?.Bytes.Length ?? 0);
                if (length > int.MaxValue || !GetFileSizeEx(handle, out long size) || size != length) return false;
                int offset = 0;
                while (offset < length)
                {
                    int take = Math.Min(buffer.Length, (int)length - offset);
                    int n;
                    unsafe
                    {
                        fixed (byte* dest = buffer)
                            if (!ReadFile(handle, dest, take, out n, IntPtr.Zero) || n <= 0 || n > take) return false;
                    }
                    if (!GeneratedChunkMatches(cached, metadata, buffer, offset, n)) return false;
                    offset += n;
                }
                return true;
            }
            finally { CloseHandle(handle); }
        }
    }
#endif

    // A warm semantic projection reads the complete store. Split only the
    // immutable byte comparisons across a bounded number of lanes. Each lane owns its buffer
    // and never enters the store or runs permission/canonical logic. The
    // caller owns both locks and installs matches in this one synchronous
    // read. Changed or missing files still take the ordinary path.
    private void CompareGeneratedBatch(string[] keys, CancellationToken token)
    {
        if (keys.Length < 128 || _generatedReadCache.Count < 128
            || CurrentSourceValidation is not { } state || Environment.ProcessorCount < 3) return;
        var reuse = new GeneratedReplySnapshot?[keys.Length];
        var entries = _generatedReadCache;
        var root = GeneratedRepliesDirectory;
#if MONO
        bool local = Environment.OSVersion.Platform == PlatformID.Win32NT && root.Length > 3
            && root[1] == ':' && root[2] == '\\' && root.IndexOf('\0') < 0 && root.Length < 180
            && Path.GetFullPath(root) == root;
#endif
        int lanes = Environment.ProcessorCount >= 8 ? 4 : 2;
        var options = new ParallelOptions { MaxDegreeOfParallelism = lanes, CancellationToken = token };
        Parallel.For(0, lanes, options, lane =>
        {
            var scratch = new byte[128 * 1024];
#if MONO
            bool fast = local;
#endif
            bool Matches(string path, byte[] bytes, GeneratedReadCacheEntry? meta = null)
            {
#if MONO
                if (fast)
                {
                    try { return WarmGeneratedFile.Matches(path, bytes, scratch, meta); }
                    catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException
                        or BadImageFormatException or System.Security.SecurityException
                        or System.Runtime.InteropServices.MarshalDirectiveException) { fast = false; }
                }
#endif
                return ReferenceEquals(ReadGeneratedBytes(path, bytes, scratch, meta), bytes);
            }
            for (int i = lane; i < keys.Length; i += lanes)
            {
                token.ThrowIfCancellationRequested();
                string key = keys[i];
                if (!entries.TryGetValue(key, out var cached)) continue;
                try
                {
                    string prefix = Path.Combine(root, key[10..]);
                    if (Matches(prefix + ".json", cached.MetadataBytes, cached)
                        && Matches(prefix + ".body.txt", cached.BodyBytes))
                        reuse[i] = cached.Snapshot;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        });
        var verified = new HashSet<GeneratedReplySnapshot>();
        for (int i = 0; i < keys.Length; ++i)
            if (reuse[i] is { } hit && hit.ReadMetadata.FinalPublicCanonical == null)
            {
                state.Loaded.TryAdd(keys[i], hit);
                if (hit.ReadMetadata.PublicExpression?.FinalProgress != null) verified.Add(hit);
            }
        // Storage published this immutable pair only after validating its
        // link. Reuse the relation only if BOTH files of BOTH records matched
        // and this read resolved the exact checkpoint instance. Otherwise
        // LoadGeneratedCoreLocked will revalidate the live link and rebuild
        // or reject the pair. Eligibility is always checked separately.
        for (int i = 0; i < keys.Length; ++i)
            if (reuse[i] is { FinalProgress: { } prior } final
                && final.ReadMetadata.FinalPublicCanonical is { } link && verified.Contains(prior)
                && state.Loaded.TryGetValue(link.CheckpointKey, out var current)
                && ReferenceEquals(current, prior))
                state.Loaded.TryAdd(keys[i], final);
    }

    private GeneratedReplySnapshot? LoadGeneratedCoreLocked(string key)
    {
        if (!ValidGeneratedKey(key)) return null;
        _generatedReadCache.TryGetValue(key, out var cached);
        byte[] metadataBytes = ReadGeneratedBytes(GeneratedPath(key,".json"), cached?.MetadataBytes, metadata: cached);
        byte[] bytes = ReadGeneratedBytes(GeneratedPath(key,".body.txt"), cached?.BodyBytes);
        if (cached != null && ReferenceEquals(metadataBytes, cached.MetadataBytes) && ReferenceEquals(bytes, cached.BodyBytes))
        {
            // Canonical links depend on another live file version. Revalidate
            // that link even when this record's own bytes are unchanged.
            if (!ValidatePublicFinalCanonical(cached.Snapshot.ReadMetadata, cached.Snapshot.Body, out var linked)) return null;
            if (linked?.VersionFingerprint == cached.Snapshot.FinalProgress?.VersionFingerprint)
                return cached.Snapshot;
            var revised = GeneratedReplySnapshot.FromStorage(cached.Snapshot.ReadMetadata, cached.Snapshot.Body, linked);
            if (_generatedReadCache.TryGetValue(key, out var current) && ReferenceEquals(current, cached))
                _generatedReadCache[key] = cached with { Snapshot = revised };
            return revised;
        }
        if (cached?.Block != null && ReferenceEquals(metadataBytes, cached.MetadataBytes))
            metadataBytes = cached.ExpandMetadata(); // Body changed. Revalidate both as before.
        // Preserve the original StreamReader BOM/encoding behavior on a miss.
        using var reader = new StreamReader(new MemoryStream(metadataBytes), GeneratedUtf8, true);
        var metadata = JsonSerializer.Deserialize<GeneratedReplyMetadata>(reader.ReadToEnd());
        if (metadata == null || metadata.SchemaVersion is not (1 or 2) || metadata.Key != key || metadata.Revision < 1
            || metadata.SessionId.Length == 0 || metadata.RequestId.Length == 0 || metadata.AttemptId.Length == 0
            || metadata.ShownRanges == null || metadata.PlanChunks == null || metadata.WhitespaceOmissions == null
            || (metadata.PublicExpression?.FinalProgress is {} progress?PublicFinalCheckpointKey(progress):metadata.SchemaVersion==2&&metadata.PublicExpression?.StreamItem is {} stream
                ?PublicStreamKey(metadata.SessionId,metadata.RequestId,metadata.AttemptId,metadata.SourceUserEventId,stream)
                :GeneratedReplyKey(metadata.SessionId,metadata.RequestId,metadata.AttemptId,metadata.SourceUserEventId)) != key) return null;
        string body = GeneratedUtf8.GetString(bytes);
        if (!(body.Length == metadata.BodyChars && bytes.Length == metadata.BodyUtf8Bytes && GeneratedHash(bytes) == metadata.BodyHash
            && ValidatePublicFinalCanonical(metadata,body,out var related)
            && (metadata.SchemaVersion == 1 ? metadata.PublicExpression == null&&metadata.PublicExpressionFinalSources==null
                : metadata.PublicExpression!=null&&metadata.PublicExpressionFinalSources==null?ValidatePublicExpression(metadata,body)
                : metadata.PublicExpression==null&&ValidatePublicExpressionFinalClosure(metadata)))) return null;
        // Stream revisions repeat the same immutable dependency list. Share
        // parsed records on a cold scan, never a permission result. Equality is
        // checked independently of the digest used to find a possible match.
        if (metadata.PublicExpression is { } expression && CurrentSourceValidation is { } validation)
        {
            var values = expression.Sources.Sources;
            if (validation.SourceLists.TryGetValue(expression.ImmutableSourceHash, out var earlier)
                && earlier.SequenceEqual(values))
                expression.Sources = expression.Sources with { Sources = earlier };
            else validation.SourceLists[expression.ImmutableSourceHash] = values;
        }
        var snapshot = GeneratedReplySnapshot.FromStorage(metadata, body, related);
        RememberGeneratedRead(key, metadataBytes, bytes, snapshot);
        return snapshot;
    }

    internal GeneratedReplySnapshot? ReadGeneratedReply(string key)
    {
        using var scope=BeginMentionRequest(null);
        lock (_experienceLock)
        lock (_generatedRepliesLock)
        {
            using var validation=BeginSourceValidation();
            try { var snapshot=LoadGenerated(key); return snapshot != null && _longTermEnabled && _historyArchiveRequired && QualifyGeneratedReplyInScope(snapshot, snapshot).Permitted ? snapshot : null; }
            catch { return null; }
        }
    }
    internal IReadOnlyList<GeneratedReplySnapshot> ReadGeneratedReplies()
        => ReadGeneratedReplyGroups(null, null);

    private IReadOnlyList<GeneratedReplySnapshot> GetWindowedGeneratedReplies(string query, BridgeConfig config,
        HashSet<string> historyIds, HashSet<string> requests)
    {
        if (!GeneratedConfigAllows(config) || MemorySemantics.DeclinesArchiveRecall(query))
            return Array.Empty<GeneratedReplySnapshot>();
        using var scope=BeginMentionRequest(query);
        return ReadGeneratedReplyGroups(historyIds, requests);
    }

    private IReadOnlyList<GeneratedReplySnapshot> ReadGeneratedReplyGroups(HashSet<string>? historyIds, HashSet<string>? requests,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!_longTermEnabled || !_historyArchiveRequired || !Directory.Exists(GeneratedRepliesDirectory)) return Array.Empty<GeneratedReplySnapshot>();
        using var wait = PreparationTiming.Measure("generated.lock_wait");
        lock (_experienceLock)
        lock (_generatedRepliesLock)
        {
            wait.Dispose();
            using var mention=BeginMentionRequest(null);
            using var validation=BeginSourceValidation();
            // Only a negative filter. All accepted key shapes bind the request
            // and source user. Canonicals also verify the same tuple against their
            // checkpoint. Origin, body, receipt, and permissions may all change.
            // Keep every matching generation member and re-read both files.
            bool InWindow(GeneratedReplySnapshot s) => historyIds == null || requests == null
                || requests.Contains(s.RequestId) || !string.IsNullOrEmpty(s.SourceUserId) && historyIds.Contains(s.SourceUserId);
            bool MayMatch(string key)
            {
                token.ThrowIfCancellationRequested();
                if (historyIds == null || requests == null) return true;
                if (_generatedReadCache.TryGetValue(key, out var entry)) return InWindow(entry.Snapshot);
                return _generatedOverflow == null || !_generatedOverflow.TryGetValue(key, out var prior)
                    || requests.Contains(prior.Request) || !string.IsNullOrEmpty(prior.Input) && historyIds.Contains(prior.Input);
            }
            GeneratedReplySnapshot? Qualify(GeneratedReplySnapshot candidate)
            {
                token.ThrowIfCancellationRequested();
                return ReadGeneratedReply(candidate.Key);
            }
            // Rank within the generation before qualification. Only the highest
            // eligible candidate can be returned. If its source was withdrawn,
            // try older checkpoints with their own complete permission checks.
            try
            {
                GeneratedReplySnapshot[] loaded;
                using (PreparationTiming.Measure("generated.read"))
                {
                    bool all = historyIds == null && requests == null;
                    var state = CurrentSourceValidation!;
                    if (all && state.CompleteScan is {} previous) loaded = previous;
                    else
                    {
                        var keys = Directory.EnumerateFiles(GeneratedRepliesDirectory, "*.json")
                            .Select(p => "generated/" + Path.GetFileNameWithoutExtension(p))
                            .Where(MayMatch).ToArray();
                        if (all) CompareGeneratedBatch(keys, token);
                        loaded = keys.Select(TryLoadGenerated).Where(s => s != null && InWindow(s)).Select(s => s!).ToArray();
                        if (all)
                        {
                            state.CompleteScan = loaded;
                            Dictionary<string, GeneratedLocation>? overflow = null;
                            foreach (var source in loaded)
                                if (!_generatedReadCache.ContainsKey(source.Key))
                                    (overflow ??= new(StringComparer.Ordinal))[source.Key] = new(source.RequestId,
                                        source.SourceUserId, source.LogicalOwnerKey, source.VersionFingerprint);
                            _generatedOverflow = overflow;
                        }
                    }
                }
                using var measure = PreparationTiming.Measure("generated.qualify");
                var result = loaded.GroupBy(s => s.ReadMetadata.FinalPublicCanonical?.GenerationId
                        ?? s.ReadMetadata.PublicExpression?.FinalProgress?.GenerationId ?? s.Key)
                    .Select(g => g.OrderByDescending(s => s.ReadMetadata.FinalPublicCanonical != null)
                        .ThenByDescending(s => s.ReadMetadata.PublicExpression?.FinalProgress?.Revision ?? 0)
                        .ThenByDescending(s => s.ReadMetadata.CapturedAtUtc)
                        .Select(Qualify).FirstOrDefault(s => s != null))
                    .Where(s => s != null).Select(s => s!)
                    .OrderBy(s => s.ReadMetadata.CapturedAtUtc).ToArray();
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { return Array.Empty<GeneratedReplySnapshot>(); }
        }
    }
    internal GeneratedReplyQualification QualifyGeneratedReply(GeneratedReplySnapshot snapshot)
    {
        if (!_longTermEnabled || !_historyArchiveRequired) return new(false,"policy_storage_disabled");
        using var scope=BeginMentionRequest(null);
        lock (_experienceLock)
        lock (_generatedRepliesLock)
        {
            using var validation=BeginSourceValidation();
            return QualifyGeneratedReplyInScope(snapshot);
        }
    }
    private sealed record QualifiedGeneratedMemo(long MutationStamp, string VersionFingerprint, string Body,
        MentionReadPolicy? MentionPolicy, NativeDialoguePolicy? NativePolicy, string DataRoot, GeneratedReplyQualification Result);
    private readonly Dictionary<string, QualifiedGeneratedMemo> _qualifiedGeneratedCache = new(StringComparer.Ordinal);

    private GeneratedReplyQualification QualifyGeneratedReplyCore(GeneratedReplySnapshot snapshot, GeneratedReplySnapshot? preloaded = null)
    {
            try
            {
                var fresh = preloaded ?? LoadGenerated(snapshot.Key);
                if (fresh == null || fresh.VersionFingerprint != snapshot.VersionFingerprint || fresh.Body != snapshot.Body)
                    return new(false,"stored_body_or_state_changed");
                long stamp = Volatile.Read(ref _sourceMutationStamp);
                bool canStoreMemo = _nativeDialoguePolicy.Value?.Authorization == null
                    && CurrentSourceValidation is not { Frames.Count: > 0 };
                var mentionPolicy = _mentionReadPolicy.Value;
                var nativePolicy = _nativeDialoguePolicy.Value;
                string dataRoot = DataPaths.Root();
                if (canStoreMemo && _qualifiedGeneratedCache.TryGetValue(snapshot.Key, out var cachedMemo)
                    && cachedMemo.MutationStamp == stamp && cachedMemo.VersionFingerprint == fresh.VersionFingerprint
                    && cachedMemo.Body == fresh.Body && Equals(cachedMemo.MentionPolicy, mentionPolicy)
                    && Equals(cachedMemo.NativePolicy, nativePolicy) && cachedMemo.DataRoot == dataRoot)
                    return cachedMemo.Result;
                var m = fresh.ReadMetadata;
                var denied = CurrentSourceValidation is { } read ? read.Denied ??= SuppressedExperienceIds() : SuppressedExperienceIds();
                if (m.SchemaVersion == 2 && !PublicExpressionSourcesPermitted(fresh))
                    return new(false,"public_expression_source_unavailable_or_not_transferable");
                var raw=GetExperienceValidationView();
                // Display metadata can fail independently after actual display.
                // Exact owner-linked raw events therefore remain a permission
                // closure even when their display receipt was not durable. This
                // does not invent an attempt-level display or read receipt.
                var ownerRaw=raw.GetOwnerReplyEvents(m.SessionId,m.SourceUserEventId,m.Origin,m.RequestId);
                var ids=m.ShownRanges.Select(r=>r.EventId).Concat(ownerRaw.Select(t=>t.EventId)).Append(m.SourceUserEventId)
                    .Where(id=>id.Length>0).Distinct(StringComparer.Ordinal).ToArray();
                if (ids.Any(denied.Contains) || denied.Any(id=>id.StartsWith(m.RequestId+":",StringComparison.Ordinal))
                    || SuppressedTextMatches(fresh.Body)) return new(false,"source_suppressed_or_withdrawn");
                if (m.ShownRanges.Any(r=>r.EventId.Length==0 || r.RawFingerprint.Length==0)) return new(false,"shown_source_identity_unverified");
                foreach(string id in ids)
                {
                    if(!raw.TryGetUnique(id,out var match) || !IsMentionAllowed(match) || !IsNativeSupplyAllowed(match)) return new(false,"source_unavailable_or_not_permitted");
                    string fingerprint=raw.GetRawFingerprint(match);
                    if (id == m.SourceUserEventId && (m.SourceUserFingerprint.Length == 0 || match.Role != "user"
                        || fingerprint != m.SourceUserFingerprint)) return new(false,"source_user_changed_or_unverified");
                    foreach(var shown in m.ShownRanges.Where(r=>r.EventId==id))
                        if (fingerprint!=shown.RawFingerprint) return new(false,"shown_source_changed");
                }
                var qualificationView=new MemoryTurn { EventId=m.Key,SourceEventId=m.SourceUserEventId,SourceEventIds=ids,
                    SessionId=m.SessionId,Role="assistant",Origin=m.Origin,Kind="generated.public",Text=fresh.Body,DeliveryState="generated_not_spoken" };
                var outcome = IsMentionAllowed(qualificationView)&&IsNativeSupplyAllowed(qualificationView)
                    ? new GeneratedReplyQualification(true,"generated_public_only;display_ranges_separate;not_told_or_read_receipt")
                    : new GeneratedReplyQualification(false,"body_not_permitted");
                if (canStoreMemo && stamp == Volatile.Read(ref _sourceMutationStamp))
                {
                    if (_qualifiedGeneratedCache.Count >= 1024) _qualifiedGeneratedCache.Clear();
                    _qualifiedGeneratedCache[snapshot.Key] = new(stamp, fresh.VersionFingerprint, fresh.Body,
                        mentionPolicy, nativePolicy, dataRoot, outcome);
                }
                return outcome;
            }
            catch { return new(false,"store_or_permission_unavailable"); }
    }

    private string GeneratedSourceUserFingerprint(string id)
    {
        if (id.Length == 0) return "";
        var fingerprints = _history.Concat(ReadExperiences(includeSuppressed:true)).Where(t=>t.EventId==id && t.Role=="user")
            .Select(LogicalDialogueCatalog.RawFingerprint).Distinct(StringComparer.Ordinal).ToArray();
        return fingerprints.Length == 1 ? fingerprints[0] : "";
    }
    private bool GeneratedConfigAllows(BridgeConfig? config)
    {
        if(!_longTermEnabled||!_historyArchiveRequired||config!=null&&(!config.LongTermMemoryEnabled||!config.ExperienceArchiveEnabled))return false;
        if(string.IsNullOrEmpty(config?.DataDirectory))return true;
        try{return GeneratedDirectoryMatches(config.DataDirectory);}
        catch{return false;}
    }
    private bool GeneratedDirectoryMatches(string directory)
    {
        var read = CurrentSourceValidation;
        if (read != null && read.MatchingRoot != null && read.MatchingRoot == _root && read.MatchingDataDirectory == directory) return true;
        bool same = string.Equals(DataPaths.CanonicalPath(directory), DataPaths.CanonicalPath(_root), StringComparison.OrdinalIgnoreCase);
        if (same && read != null)
        {
            read.MatchingDataDirectory = directory;
            read.MatchingRoot = _root;
        }
        return same;
    }
    private bool GeneratedCaptureScopeMatches(ApiResult reply)
    {
        if (!string.IsNullOrEmpty(reply.DialogueRequest?.ReviewSessionIdentity)
            && reply.DialogueRequest.ReviewSessionIdentity != _sessionId) return false;
        // Late callbacks may outlive a configuration/data-root switch. Explicit
        // request/config provenance may veto this store, never retarget it. Empty
        // evidence stays unknown; relative/invalid evidence is not resolved by
        // guessing a working directory or reviving an earlier store.
        foreach (string? sourceRoot in new[] { reply.DialogueRequest?.ReviewDataRoot,
            reply.DialogueRequest?.ReviewConfigRoot, reply.GenerationConfig?.DataDirectory })
        {
            if (string.IsNullOrEmpty(sourceRoot)) continue;
            try
            {
                if (!string.Equals(DataPaths.CanonicalPath(sourceRoot), DataPaths.CanonicalPath(_root), StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch { return false; }
        }
        return true;
    }
    internal IReadOnlyList<GeneratedReplySnapshot> GetQualifiedGeneratedReplies(string? query = null, BridgeConfig? config = null)
    {
        if (!GeneratedConfigAllows(config) || MemorySemantics.DeclinesArchiveRecall(query)) return Array.Empty<GeneratedReplySnapshot>();
        using var scope=BeginMentionRequest(query);
        return ReadGeneratedReplies();
    }
    internal GeneratedReplySnapshot? GetExactGeneratedReply(string key, string? query = null, BridgeConfig? config = null)
    {
        if (!GeneratedConfigAllows(config) || MemorySemantics.DeclinesArchiveRecall(query)) return null;
        using var scope=BeginMentionRequest(query);
        return ReadGeneratedReply(key);
    }
    internal bool TryUseGeneratedReply(GeneratedReplySnapshot snapshot, string? query, BridgeConfig? config, Func<bool> use)
    {
        if (!GeneratedConfigAllows(config)) return false;
        using var scope=BeginMentionRequest(query);
        // Same order as capture/read: source lifecycle then generated state.
        // Revalidate both under the final use boundary; no global last snapshot.
        lock (_experienceLock)
        lock (_generatedRepliesLock)
        {
            if (!QualifyGeneratedReply(snapshot).Permitted) return false;
            // The consumer can mutate memory or generated storage. Its nested
            // reads must start from that state, not this validation's memo.
            return UseAfterSourceValidation(use);
        }
    }
}
