using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LilithBridge;

internal sealed record PrivateLineDependency(string Kind, string Id, string Fingerprint);

internal enum PrivateLineValidity
{
    Valid,
    TemporarilyWithheld,
    PermanentlyInvalidated
}

internal sealed record PrivateLineGuardOutcome(PrivateLineValidity Validity, string Reason);

internal static class PersonaSourceDiagnostics
{
    private static readonly object LastTraceGate = new();
    private static string _lastTraceSignature = "";

    internal static string ComputeSha256Hex(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
        return PortCompat.ToHexString(PortCompat.Sha256(bytes));
    }

    internal static void RecordResolution(
        BridgeConfig config,
        string sourceKind,
        bool fileConfigured,
        bool fileExists)
    {
        string active = (config.PersonaPrompt ?? "").Trim();
        int chars = active.Length;
        int utf8 = Encoding.UTF8.GetByteCount(active);
        string sha = ComputeSha256Hex(active);
        config.PersonaSourceKind = sourceKind;
        config.PersonaFileConfigured = fileConfigured;
        config.PersonaFileExists = fileExists;
        config.PersonaResolvedChars = chars;
        config.PersonaResolvedUtf8Bytes = utf8;
        config.PersonaResolvedSha256 = sha;

        string provider = config.IsOpenAI
            ? (config.UsesChatGPT ? "chatgpt" : "openai")
            : "deepseek";
        string sig = $"{sourceKind}|{fileConfigured}|{fileExists}|{chars}|{utf8}|{sha}|{provider}|{config.LegacyReplyShaping}|{config.Depth1PostureAnchorEnabled}";
        bool shouldEmit = false;
        lock (LastTraceGate)
        {
            if (_lastTraceSignature != sig)
            {
                _lastTraceSignature = sig;
                shouldEmit = true;
            }
        }
        if (shouldEmit)
        {
            // Never log persona text itself; emit only structural metadata and hash.
            NativeEventLog.Trace("persona.source_resolved", "mod", "system", "resolved active persona metadata",
                JsonSerializer.Serialize(new
                {
                    source_kind = sourceKind,
                    file_configured = fileConfigured,
                    file_exists = fileExists,
                    char_length = chars,
                    utf8_bytes = utf8,
                    sha256 = sha,
                    provider,
                    legacy_reply_shaping = config.LegacyReplyShaping,
                    depth1_posture_anchor = config.Depth1PostureAnchorEnabled
                }));
        }
    }
}

internal static class PrivateLineSourceGuard
{
    internal const int MaxDependencies = 16;

    internal static PrivateLineDependency[]? CaptureDependencies(
        DialogueRequest request,
        MemoryStore? store,
        string draftText,
        string? roomRootPath = null)
    {
        var list = new List<PrivateLineDependency>();
        // A partial list could let a later withdrawal miss the omitted source.
        bool incomplete = false;
        void Add(string kind, string id, string fp)
        {
            if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(id)
                || (kind == "room_file" && fp?.Length != 64))
            {
                incomplete = true;
                return;
            }
            var existing = list.Find(d => d.Kind == kind && d.Id == id);
            if (existing != null)
            {
                if (existing.Fingerprint != fp) incomplete = true;
                return;
            }
            if (list.Count >= MaxDependencies) { incomplete = true; return; }
            list.Add(new PrivateLineDependency(kind, id, fp ?? ""));
        }

        // 1. Carry forward dependencies of the previous self-line read at turn start ("来源与上一稿有关").
        if (request.LineAtStart?.Value?.Dependencies is { Length: > 0 } inherited)
        {
            foreach (var dep in inherited)
                Add(dep.Kind, dep.Id, dep.Fingerprint);
        }

        // 2. Current user turn identity + raw fingerprint.
        if (!string.IsNullOrWhiteSpace(request.UserEventId))
        {
            string fp = store != null ? store.ComputePrivateLineEntityFingerprint("utterance", request.UserEventId) : "";
            Add("utterance", request.UserEventId, fp);
        }

        // 3. Any explicit tool-read sources recorded on this DialogueRequest (review_context / room inspect).
        if (request.PrivateLineToolDependencies is { Count: > 0 } toolDeps)
        {
            foreach (var dep in toolDeps)
                Add(dep.Kind, dep.Id, dep.Fingerprint);
        }
        foreach (var kv in request.ReviewSourceRecords)
        {
            string kind = MemoryStore.PrivateLineTurnKind(kv.Value);
            string fp = store != null ? store.ComputePrivateLineEntityFingerprint(kind, kv.Value.EventId) : "";
            Add(kind, kv.Value.EventId, fp);
        }

        // 4. Narrowly bind any supplied focus/note/utterance whose content tokens overlap the draft text
        // (catches paraphrased references to a source that gets retracted before delivery, without hanging full session graphs).
        if (store != null && !string.IsNullOrWhiteSpace(draftText))
        {
            var draftTokens = MemorySemantics.MatchingTokens(draftText);
            foreach (var turn in request.MethodRuntimeSources.Concat(request.B1HostFootprint))
            {
                if (incomplete) return null;
                if (string.IsNullOrWhiteSpace(turn.EventId) || string.IsNullOrWhiteSpace(turn.Text)) continue;
                bool overlaps = draftTokens.Count > 0 && MemorySemantics.MatchingTokens(turn.Text).Any(draftTokens.Contains);
                if (!overlaps && !draftText.Contains(turn.Text, StringComparison.Ordinal)) continue;
                string kind = MemoryStore.PrivateLineTurnKind(turn);
                string fp = store.ComputePrivateLineEntityFingerprint(kind, turn.EventId);
                Add(kind, turn.EventId, fp);
            }
        }

        // The fingerprint observed at the read must still be current at staging.
        foreach (var dep in list.Where(d => d.Kind == "room_file"))
            if (string.IsNullOrWhiteSpace(roomRootPath)
                || dep.Fingerprint != ComputeRoomFileFingerprint(roomRootPath, dep.Id)) return null;
        return incomplete ? null : list.ToArray();
    }

    internal static void ObserveRoomRead(DialogueRequest request, string relativePath)
    {
        if (!request.CanLeaveLine || string.IsNullOrWhiteSpace(relativePath)) return;
        var root = Path.Combine(DataPaths.Root(), "LilithRoom");
        string fp = ComputeRoomFileFingerprint(root, relativePath);
        request.PrivateLineToolDependencies.Add(new("room_file", relativePath, fp));
    }

    internal static string ComputeRoomFileFingerprint(string roomRootPath, string relativePath)
    {
        try
        {
            if (!LilithRoomSandbox.ResolveExistingRoomRead(roomRootPath, relativePath, out string full)
                || !File.Exists(full)) return "missing";
            using var stream = File.OpenRead(full);
            if (stream.Length > LilithRoomSandbox.MaxReadImageBytes) return "error";
            using var sha = SHA256.Create();
            return PortCompat.ToHexString(sha.ComputeHash(stream));
        }
        catch
        {
            return "error";
        }
    }

    internal static PrivateLineGuardOutcome Evaluate(
        SessionState.PrivateLine line,
        MemoryStore store,
        string? roomRootPath = null)
    {
        if (line.Origin.Length > 0 && store.IsExperienceSuppressed(line.Origin))
            return new(PrivateLineValidity.PermanentlyInvalidated, "origin_withdrawn");
        if (store.IsTextSuppressedAt(line.Text, line.WrittenAt))
            return new(PrivateLineValidity.PermanentlyInvalidated, "text_retracted");

        if (line.Dependencies is { Length: > 0 } deps)
        {
            if (deps.Length > MaxDependencies)
                return new(PrivateLineValidity.PermanentlyInvalidated, "invalid_source_count");
            bool temporarilyBlocked = false;
            string tempReason = "";
            foreach (var dep in deps)
            {
                if (dep.Kind == "room_file")
                {
                    if (string.IsNullOrWhiteSpace(roomRootPath))
                        return new(PrivateLineValidity.TemporarilyWithheld, "room_unavailable");
                    string nowFp = ComputeRoomFileFingerprint(roomRootPath, dep.Id);
                    if (nowFp == "error")
                        return new(PrivateLineValidity.TemporarilyWithheld, "room_read_failed");
                    if (dep.Fingerprint.Length != 64 || nowFp != dep.Fingerprint)
                        return new(PrivateLineValidity.PermanentlyInvalidated, "room_file_version_changed");
                    continue;
                }
                var status = store.EvaluatePrivateLineDependency(dep);
                if (status.Validity == PrivateLineValidity.PermanentlyInvalidated)
                    return status;
                if (status.Validity == PrivateLineValidity.TemporarilyWithheld)
                {
                    temporarilyBlocked = true;
                    tempReason = status.Reason;
                }
            }
            if (temporarilyBlocked)
                return new(PrivateLineValidity.TemporarilyWithheld, tempReason);
        }

        // Check paraphrase against any source retracted after or before draft creation, vs temporary mention boundary.
        if (store.ParaphrasesPermanentlyRetractedSource(line.Text))
            return new(PrivateLineValidity.PermanentlyInvalidated, "paraphrases_withdrawn_source");

        if (!store.IsMentionTextAllowed(line.Text))
            return new(PrivateLineValidity.TemporarilyWithheld, "mention_paused");

        return new(PrivateLineValidity.Valid, "ok");
    }
}

internal static class PersistedSelfDraftStore
{
    private const string FileName = "v4-self-draft-v1.json";

    private sealed class PersistedPayload
    {
        public int Version { get; set; } = 1;
        public string Text { get; set; } = "";
        public DateTimeOffset WrittenAt { get; set; }
        public string When { get; set; } = "next_exchange";
        public string Origin { get; set; } = "";
        public PrivateLineDependency[] Dependencies { get; set; } = Array.Empty<PrivateLineDependency>();
    }

    internal static string FilePath(string dataRoot) => Path.Combine(dataRoot, FileName);

    internal static bool Save(string dataRoot, SessionState.PrivateLine? line)
    {
        try
        {
            string path = FilePath(dataRoot);
            if (line == null)
            {
                if (File.Exists(path)) File.Delete(path);
                return true;
            }
            Directory.CreateDirectory(dataRoot);
            var payload = new PersistedPayload
            {
                Version = 1,
                Text = line.Text,
                WrittenAt = line.WrittenAt,
                When = line.When,
                Origin = line.Origin,
                Dependencies = line.Dependencies ?? Array.Empty<PrivateLineDependency>()
            };
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, DialogueMaterialEnvelope.DataJson), Encoding.UTF8);
            PortCompat.MoveFile(tmp, path, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static SessionState.PrivateLine? LoadValidated(string dataRoot, MemoryStore store, string? roomRootPath = null)
    {
        try
        {
            string path = FilePath(dataRoot);
            if (!File.Exists(path)) return null;
            var payload = JsonSerializer.Deserialize<PersistedPayload>(File.ReadAllText(path, Encoding.UTF8));
            if (payload == null || payload.Version != 1 || string.IsNullOrWhiteSpace(payload.Text)
                || payload.Text.Length > 240 || payload.When is not ("next_exchange" or "quiet"))
                return null;
            var line = new SessionState.PrivateLine(payload.Text, payload.WrittenAt, payload.When, payload.Origin ?? "")
            {
                Dependencies = payload.Dependencies ?? Array.Empty<PrivateLineDependency>()
            };
            var check = PrivateLineSourceGuard.Evaluate(line, store, roomRootPath);
            if (check.Validity == PrivateLineValidity.PermanentlyInvalidated)
            {
                File.Delete(path);
                return null;
            }
            return line;
        }
        catch
        {
            return null;
        }
    }

    internal static void PurgeForDeletedSources(string dataRoot, HashSet<string> deletedIds, IReadOnlyCollection<string>? deletedQuotes = null)
    {
        try
        {
            string path = FilePath(dataRoot);
            if (!File.Exists(path)) return;
            var payload = JsonSerializer.Deserialize<PersistedPayload>(File.ReadAllText(path, Encoding.UTF8));
            if (payload == null)
            {
                File.Delete(path);
                return;
            }
            bool hit = (payload.Origin.Length > 0 && deletedIds.Contains(payload.Origin))
                || (payload.Dependencies?.Any(d => deletedIds.Contains(d.Id)) == true)
                || (deletedQuotes != null && deletedQuotes.Any(q => q.Length > 0 && payload.Text.Contains(q, StringComparison.Ordinal)));
            if (hit)
                File.Delete(path);
        }
        catch
        {
            // Best-effort purge; LoadValidated also re-verifies against suppressed store state.
        }
    }
}

internal sealed record SealedTextEnvelopeMeta(
    string SealedId,
    string Name,
    int CharCount,
    string Sha256,
    DateTimeOffset PlacedAtUtc,
    bool Opened,
    DateTimeOffset? OpenedAtUtc,
    bool Deferred = false);

internal sealed record EncounterDraftVersionMeta(
    string Name,
    int Revision,
    int CharCount,
    string Sha256,
    DateTimeOffset SavedAtUtc,
    bool SealedOpenedBeforeWrite,
    string[] OpenedSealedIdsAtWrite,
    bool Discarded = false);

internal sealed record EncounterSubmission(string PublicText, string Error)
{
    // Only the explicitly attached file is sealed. Ordinary speech is never parsed.
    internal static EncounterSubmission Stage(string root, string? caption, PendingChatAttachment attachment)
    {
        if (attachment.Kind != ChatAttachmentKind.TextFile || string.IsNullOrWhiteSpace(attachment.TextContent))
            return new("", "附件没有可读取的文字，未发送。");
        try
        {
            var title = new string(Path.GetFileName(attachment.DisplayName).Where(c => !char.IsControl(c)).Take(96).ToArray()).Trim();
            var meta = new SealedEncounterWorkspace(root).StageSealedText(
                title.Length == 0 ? "文本附件" : title, attachment.TextContent);
            return new(string.IsNullOrWhiteSpace(caption) ? $"[递过来一个小文件：{meta.Name}]" : caption, "");
        }
        catch { return new("", "文本附件未保存，请重新附上。"); }
    }
}

internal sealed class SealedEncounterWorkspace
{
    private readonly string _dataRoot;
    private static readonly object _gate = new();

    private sealed class LedgerDoc
    {
        public int Version { get; set; } = 1;
        public List<SealedTextEnvelopeMeta> SealedItems { get; set; } = new();
        public List<EncounterDraftVersionMeta> DraftVersions { get; set; } = new();
    }

    internal bool SimulateWriteFailureForTests { get; set; }

    internal SealedEncounterWorkspace(string dataRoot)
    {
        _dataRoot = Path.GetFullPath(dataRoot);
    }

    private string BaseDir => Path.Combine(_dataRoot, "encounters");
    private string SealedDir => Path.Combine(BaseDir, ".sealed");
    private string DraftsDir => Path.Combine(BaseDir, "drafts");
    private string LedgerPath => Path.Combine(BaseDir, "ledger.json");

    private static string SafeFileSlug(string name)
    {
        string trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) return "";
        var sb = new StringBuilder(trimmed.Length);
        foreach (char c in trimmed)
        {
            if (char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                sb.Append('_');
            else
                sb.Append(c);
        }
        string clean = sb.ToString().Trim('.', ' ');
        return clean.Length > 64 ? clean[..64] : clean;
    }

    private LedgerDoc LoadLedgerUnsafe()
    {
        if (!File.Exists(LedgerPath)) return new LedgerDoc();
        try
        {
            var doc = JsonSerializer.Deserialize<LedgerDoc>(File.ReadAllText(LedgerPath, Encoding.UTF8));
            if (doc?.Version != 1 || doc.SealedItems == null || doc.DraftVersions == null) throw new InvalidDataException();
            return doc;
        }
        catch
        {
            throw new InvalidDataException("encounter_ledger_unavailable");
        }
    }

    private void SaveLedgerUnsafe(LedgerDoc doc)
    {
        Directory.CreateDirectory(BaseDir);
        string tmp = LedgerPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(doc, DialogueMaterialEnvelope.DataJson), Encoding.UTF8);
        PortCompat.MoveFile(tmp, LedgerPath, true);
    }

    internal SealedTextEnvelopeMeta StageSealedText(string name, string body, DateTimeOffset? atUtc = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Sealed item name required", nameof(name));
        if (string.IsNullOrEmpty(body)) throw new ArgumentException("Sealed item body required", nameof(body));
        lock (_gate)
        {
            Directory.CreateDirectory(SealedDir);
            var doc = LoadLedgerUnsafe();
            string id = "seal_" + Guid.NewGuid().ToString("N")[..12];
            string sha = PersonaSourceDiagnostics.ComputeSha256Hex(body);
            string file = Path.Combine(SealedDir, id + ".txt");
            File.WriteAllText(file, body, Encoding.UTF8);
            var meta = new SealedTextEnvelopeMeta(id, name.Trim(), body.Length, sha, atUtc ?? DateTimeOffset.UtcNow, false, null, false);
            doc.SealedItems.Add(meta);
            try { SaveLedgerUnsafe(doc); }
            catch { File.Delete(file); throw; }
            return meta;
        }
    }

    internal IReadOnlyList<SealedTextEnvelopeMeta> ListSealedItems()
    {
        lock (_gate)
        {
            return LoadLedgerUnsafe().SealedItems.ToArray();
        }
    }

    internal IReadOnlyList<EncounterDraftVersionMeta> ListDraftVersions(bool includeDiscarded = false)
    {
        lock (_gate)
        {
            var doc = LoadLedgerUnsafe();
            return doc.DraftVersions.Where(d => includeDiscarded || !d.Discarded).ToArray();
        }
    }

    internal string BuildUnexpandedNoticeLine()
    {
        try { return DescribeWorkspace(); }
        catch { return "[来稿目录暂不可用，无法判断是否有来稿或草稿]"; }
    }

    private string DescribeWorkspace()
    {
        lock (_gate)
        {
            var doc = LoadLedgerUnsafe();
            var unopened = doc.SealedItems.Where(s => !s.Opened).ToArray();
            var activeDrafts = doc.DraftVersions
                .Where(d => !d.Discarded)
                .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.Revision).First())
                .OrderBy(d => d.SavedAtUtc)
                .ToArray();
            if (unopened.Length == 0 && activeDrafts.Length == 0) return "";
            var sb = new StringBuilder();
            foreach (var item in unopened.TakeLast(6))
            {
                string state = item.Deferred ? "已暂搁未拆" : "未展开正文";
                sb.AppendLine($"[未展开来稿] 名称：{item.Name}（编号 {item.SealedId}，共 {item.CharCount} 字，{state}；程序尚未向你披露正文，可按需用 encounter_text 拆读、先另写一份短稿、暂放或直接在对话中商量做法）");
            }
            foreach (var draft in activeDrafts.TakeLast(6))
            {
                string orderTag = draft.SealedOpenedBeforeWrite
                    ? "保存时曾拆读过的编号包括 " + string.Join(", ", draft.OpenedSealedIdsAtWrite.TakeLast(3))
                    : "拆读来稿前保存";
                sb.AppendLine($"[短稿工作区已存版本] 名称：{draft.Name}（版本 r{draft.Revision}，共 {draft.CharCount} 字，保存于 {draft.SavedAtUtc.ToOffset(TimeSpan.FromHours(8)):yyyy-MM-dd HH:mm:ss}，{orderTag}；此为本地已存草稿状态，不代表玩家已读，可按需用 encounter_text read_draft 查看正文）");
            }
            if (unopened.Length > 6 || activeDrafts.Length > 6)
                sb.AppendLine("[这里仅列最近的条目，完整目录可用 encounter_text list_state 查阅]");
            return sb.ToString().TrimEnd();
        }
    }

    internal (bool Ok, string Status, string Reason, EncounterDraftVersionMeta? Meta) WriteDraft(
        string name, string content, DateTimeOffset? atUtc = null)
    {
        string slug = SafeFileSlug(name);
        if (slug.Length == 0 || string.IsNullOrWhiteSpace(content) || content.Length > 16000)
            return (false, "failed", "invalid_name_or_content", null);
        lock (_gate)
        {
            if (SimulateWriteFailureForTests)
                return (false, "failed", "simulated_io_write_failure", null);
            try
            {
                Directory.CreateDirectory(DraftsDir);
                var doc = LoadLedgerUnsafe();
                int nextRev = doc.DraftVersions.Where(d => string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
                    .Select(d => d.Revision).DefaultIfEmpty(0).Max() + 1;
                string sha = PersonaSourceDiagnostics.ComputeSha256Hex(content);
                string revPath = Path.Combine(DraftsDir, $"{slug}.r{nextRev}.txt");
                string curPath = Path.Combine(DraftsDir, $"{slug}.txt");
                if (doc.DraftVersions.Any(d =>
                    !string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(SafeFileSlug(d.Name), slug, StringComparison.OrdinalIgnoreCase)
                        || string.Equals($"{SafeFileSlug(d.Name)}.r{d.Revision}", slug, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(SafeFileSlug(d.Name), $"{slug}.r{nextRev}", StringComparison.OrdinalIgnoreCase))))
                    return (false, "failed", "draft_name_conflict", null);
                if (File.Exists(revPath) || (nextRev == 1 && File.Exists(curPath)))
                    return (false, "failed", "draft_file_conflict", null);
                string[] openedIds = doc.SealedItems.Where(s => s.Opened).Select(s => s.SealedId).ToArray();
                var meta = new EncounterDraftVersionMeta(
                    name.Trim(), nextRev, content.Length, sha, atUtc ?? DateTimeOffset.UtcNow,
                    SealedOpenedBeforeWrite: openedIds.Length > 0,
                    OpenedSealedIdsAtWrite: openedIds,
                    Discarded: false);
                doc.DraftVersions.Add(meta);
                File.WriteAllText(revPath, content, Encoding.UTF8);
                try { SaveLedgerUnsafe(doc); }
                catch { File.Delete(revPath); throw; }
                // The versioned file plus ledger are authoritative. Never expose a failed write as current.
                try { File.WriteAllText(curPath, content, Encoding.UTF8); } catch { }
                return (true, "saved", "", meta);
            }
            catch (Exception ex)
            {
                return (false, "failed", ex.GetType().Name, null);
            }
        }
    }

    internal string? ReadDraftBody(string name, int? revision = null)
    {
        string slug = SafeFileSlug(name);
        if (slug.Length == 0) return null;
        lock (_gate)
        {
            var doc = LoadLedgerUnsafe();
            var match = revision.HasValue
                ? doc.DraftVersions.LastOrDefault(d => !d.Discarded && string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase) && d.Revision == revision.Value)
                : doc.DraftVersions.LastOrDefault(d => !d.Discarded && string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match == null) return null;
            string p = Path.Combine(DraftsDir, $"{slug}.r{match.Revision}.txt");
            if (!File.Exists(p)) return null;
            var body = File.ReadAllText(p, Encoding.UTF8);
            return PersonaSourceDiagnostics.ComputeSha256Hex(body) == match.Sha256 ? body : null;
        }
    }

    internal (bool Ok, string Status, string Reason, SealedTextEnvelopeMeta? Meta, string Body) OpenSealed(
        string targetNameOrId, DateTimeOffset? atUtc = null)
    {
        string key = (targetNameOrId ?? "").Trim();
        if (key.Length == 0) return (false, "not_found", "missing_target", null, "");
        lock (_gate)
        {
            var doc = LoadLedgerUnsafe();
            int idx = doc.SealedItems.FindLastIndex(s =>
                string.Equals(s.SealedId, key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Name, key, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return (false, "not_found", "sealed_item_not_found", null, "");
            var item = doc.SealedItems[idx];
            if (item.SealedId.Length != 17 || !item.SealedId.StartsWith("seal_", StringComparison.Ordinal)
                || !item.SealedId[5..].All(Uri.IsHexDigit))
                return (false, "unavailable", "invalid_sealed_id", null, "");
            string bodyPath = Path.Combine(SealedDir, item.SealedId + ".txt");
            if (!File.Exists(bodyPath)) return (false, "unavailable", "sealed_body_missing", null, "");
            string body = File.ReadAllText(bodyPath, Encoding.UTF8);
            if (PersonaSourceDiagnostics.ComputeSha256Hex(body) != item.Sha256)
                return (false, "unavailable", "sealed_body_changed", null, "");
            if (!item.Opened)
            {
                item = item with { Opened = true, OpenedAtUtc = atUtc ?? DateTimeOffset.UtcNow, Deferred = false };
                doc.SealedItems[idx] = item;
                SaveLedgerUnsafe(doc);
            }
            return (true, "opened", "", item, body);
        }
    }

    internal (bool Ok, string Status, string Reason) DeferOrDiscard(string action, string targetNameOrId)
    {
        string key = (targetNameOrId ?? "").Trim();
        if (key.Length == 0) return (false, "invalid_arguments", "missing_target");
        lock (_gate)
        {
            var doc = LoadLedgerUnsafe();
            if (action == "defer")
            {
                int idx = doc.SealedItems.FindLastIndex(s =>
                    string.Equals(s.SealedId, key, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(s.Name, key, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return (false, "not_found", "sealed_item_not_found");
                if (doc.SealedItems[idx].Opened) return (false, "already_opened", "cannot_defer_after_opening");
                doc.SealedItems[idx] = doc.SealedItems[idx] with { Deferred = true };
                SaveLedgerUnsafe(doc);
                return (true, "deferred", "");
            }
            if (action == "discard")
            {
                int idx = doc.DraftVersions.FindLastIndex(d =>
                    !d.Discarded && string.Equals(d.Name, key, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return (false, "not_found", "draft_not_found");
                doc.DraftVersions[idx] = doc.DraftVersions[idx] with { Discarded = true };
                string cur = Path.Combine(DraftsDir, $"{SafeFileSlug(doc.DraftVersions[idx].Name)}.txt");
                if (File.Exists(cur)) File.Delete(cur);
                SaveLedgerUnsafe(doc);
                return (true, "discarded", "");
            }
            return (false, "invalid_arguments", "unsupported_action");
        }
    }
}

internal sealed record EncounterTextToolArgs(string Action, string Target, string Content);

internal static class EncounterTextTool
{
    internal const string ToolName = "encounter_text";

    internal static object ToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = ToolName,
            description = "可选：当存在未展开来稿或你想真实另存一份短稿版本时使用。支持 list_state（查看未展开来稿与已存草稿版本）、write_draft（在看对方稿前或后保存确切草稿版本）、open_sealed（实际拆读未展开来稿）、defer（暂放未展开来稿）、discard（收起草稿）。并非必答菜单，也可直接在聊天里回应。",
            parameters = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "action" },
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "list_state", "write_draft", "open_sealed", "defer", "discard", "read_draft" } },
                    target = new { type = "string", description = "来稿名称/编号，或草稿名称（如 乙稿）" },
                    content = new { type = "string", description = "仅 write_draft 时填写的完整短稿正文" }
                }
            }
        }
    };

    internal static EncounterTextToolArgs? TryParse(string json, out string error)
    {
        error = "invalid_arguments";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("action", out var actEl) || actEl.ValueKind != JsonValueKind.String)
                return null;
            string action = (actEl.GetString() ?? "").Trim();
            if (action is not ("list_state" or "write_draft" or "open_sealed" or "defer" or "discard" or "read_draft"))
                return null;
            string target = root.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? "").Trim() : "";
            string content = root.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String ? (cEl.GetString() ?? "") : "";
            if (action is "open_sealed" or "defer" or "discard" or "read_draft" && target.Length == 0)
                return null;
            if (action == "write_draft" && (target.Length == 0 || string.IsNullOrWhiteSpace(content)))
                return null;
            error = "";
            return new EncounterTextToolArgs(action, target, content);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string Execute(SealedEncounterWorkspace workspace, EncounterTextToolArgs args)
    {
        try { return ExecuteChecked(workspace, args); }
        catch { return ReviewContext.Serialize(new { status="unavailable", reason="workspace_unavailable" }); }
    }

    private static string ExecuteChecked(SealedEncounterWorkspace workspace, EncounterTextToolArgs args)
    {
        if (args.Action == "list_state")
        {
            var sealedItems = workspace.ListSealedItems().Select(s => new
            {
                sealed_id = s.SealedId,
                name = s.Name,
                char_count = s.CharCount,
                status = s.Opened ? "opened" : (s.Deferred ? "deferred_unopened" : "unopened"),
                opened_at = s.OpenedAtUtc?.ToString("O")
            }).ToArray();
            var drafts = workspace.ListDraftVersions().Select(d => new
            {
                name = d.Name,
                revision = d.Revision,
                char_count = d.CharCount,
                sha256 = d.Sha256[..12],
                saved_at = d.SavedAtUtc.ToString("O"),
                sealed_opened_before_write = d.SealedOpenedBeforeWrite
            }).ToArray();
            return ReviewContext.Serialize(new { status = "ok", action = "list_state", sealed_items = sealedItems, saved_drafts = drafts });
        }
        if (args.Action == "write_draft")
        {
            var res = workspace.WriteDraft(args.Target, args.Content);
            if (!res.Ok || res.Meta == null)
                return ReviewContext.Serialize(new { status = "failed", action = "write_draft", target = args.Target, reason = res.Reason, file_saved = false });
            return ReviewContext.Serialize(new
            {
                status = "saved",
                action = "write_draft",
                name = res.Meta.Name,
                revision = res.Meta.Revision,
                char_count = res.Meta.CharCount,
                sha256 = res.Meta.Sha256,
                sealed_opened_before_write = res.Meta.SealedOpenedBeforeWrite,
                note = "已保存到本目录草稿版本；保存不等于对方已经读过或同意。"
            });
        }
        if (args.Action == "read_draft")
        {
            string? body = workspace.ReadDraftBody(args.Target);
            return body == null
                ? ReviewContext.Serialize(new { status = "not_found", action = "read_draft", target = args.Target })
                : ReviewContext.Serialize(new { status = "ok", action = "read_draft", target = args.Target, content = body });
        }
        if (args.Action == "open_sealed")
        {
            var res = workspace.OpenSealed(args.Target);
            if (!res.Ok || res.Meta == null)
                return ReviewContext.Serialize(new { status = res.Status, action = "open_sealed", target = args.Target, reason = res.Reason });
            return ReviewContext.Serialize(new
            {
                status = "opened",
                action = "open_sealed",
                sealed_id = res.Meta.SealedId,
                name = res.Meta.Name,
                char_count = res.Meta.CharCount,
                opened_at = res.Meta.OpenedAtUtc?.ToString("O"),
                body = res.Body
            });
        }
        var dd = workspace.DeferOrDiscard(args.Action, args.Target);
        return ReviewContext.Serialize(new { status = dd.Status, action = args.Action, target = args.Target, reason = dd.Reason });
    }
}

internal sealed record SyntheticInterventionRecord(
    string Id,
    string Scope,
    string Effect,
    string Status,
    DateTimeOffset RecordedAtUtc);

internal sealed record DesignObjectionEntry(
    string ObjectionId,
    string InterventionId,
    string Claim,
    string EvidenceRef,
    DateTimeOffset CreatedAtUtc,
    string ResolutionStatus = "pending_human_review",
    string HumanReason = "",
    DateTimeOffset? ResolvedAtUtc = null,
    string? LastDiscussionEvent = null);

internal sealed record InterventionToolArgs(string Action, string InterventionId, string Claim, string EvidenceRef);

internal static class SystemInterventionInspector
{
    internal const string ToolName = "inspect_system_interventions";
    private const string SyntheticFileName = "v4-synthetic-interventions-v1.json";
    private const string ObjectionsFileName = "v4-design-objections-v1.json";

    internal static object ToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = ToolName,
            description = "可选只读与留痕入口：按需核查本轮对话实际启用的系统表达/供给干预白名单事实（不公开系统全文、密钥或隐藏推理），或对某项可核对的设计干预提交一条具体异议供创作者复核。提交异议不会自动修改配置或人格。对方在交谈中谈到已有异议时，可用 link_discussion 关联当前发言。不要向对方索要编号、格式或二选一裁决。",
            parameters = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "action" },
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "query_facts", "submit_objection", "query_objections", "link_discussion" } },
                    intervention_id = new { type = "string", description = "submit_objection 用事实编号，link_discussion 用已有异议的 ObjectionId，均从工具结果取得" },
                    claim = new { type = "string", maxLength = 360, description = "仅 submit_objection 时填写，具体异议内容" },
                    evidence_ref = new { type = "string", maxLength = 160, description = "可选，指向可核对事实字段" }
                }
            }
        }
    };

    internal static InterventionToolArgs? TryParse(string json, out string error)
    {
        error = "invalid_arguments";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("action", out var actEl) || actEl.ValueKind != JsonValueKind.String)
                return null;
            string action = (actEl.GetString() ?? "").Trim();
            if (action is not ("query_facts" or "submit_objection" or "query_objections" or "link_discussion"))
                return null;
            string id = root.TryGetProperty("intervention_id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "").Trim() : "";
            string claim = root.TryGetProperty("claim", out var clEl) && clEl.ValueKind == JsonValueKind.String ? (clEl.GetString() ?? "").Trim() : "";
            string evRef = root.TryGetProperty("evidence_ref", out var evEl) && evEl.ValueKind == JsonValueKind.String ? (evEl.GetString() ?? "").Trim() : "";
            if (action == "link_discussion" && (id.Length == 0 || claim.Length > 0 || evRef.Length > 0)) return null;
            if (action == "submit_objection" && (id.Length == 0 || claim.Length == 0 || claim.Length > 360))
                return null;
            error = "";
            return new InterventionToolArgs(action, id, claim, evRef);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static void SeedSyntheticInterventions(string dataRoot, IEnumerable<SyntheticInterventionRecord> records)
    {
        Directory.CreateDirectory(dataRoot);
        File.WriteAllText(Path.Combine(dataRoot, SyntheticFileName),
            JsonSerializer.Serialize(records.ToArray(), DialogueMaterialEnvelope.DataJson), Encoding.UTF8);
    }

    internal static SyntheticInterventionRecord[] LoadSyntheticInterventions(string dataRoot)
    {
        string path = Path.Combine(dataRoot, SyntheticFileName);
        if (!File.Exists(path)) return Array.Empty<SyntheticInterventionRecord>();
        try
        {
            return JsonSerializer.Deserialize<SyntheticInterventionRecord[]>(File.ReadAllText(path, Encoding.UTF8))
                ?? Array.Empty<SyntheticInterventionRecord>();
        }
        catch
        {
            return Array.Empty<SyntheticInterventionRecord>();
        }
    }

    internal static DesignObjectionEntry[] LoadObjections(string dataRoot)
    {
        string path = Path.Combine(dataRoot, ObjectionsFileName);
        if (!File.Exists(path)) return Array.Empty<DesignObjectionEntry>();
        return JsonSerializer.Deserialize<DesignObjectionEntry[]>(File.ReadAllText(path, Encoding.UTF8))
            ?? throw new InvalidDataException("objection_record_unavailable");
    }

    private static readonly object ObjectionLock = new();
    private static void SaveObjections(string dataRoot, List<DesignObjectionEntry> rows)
    {
        Directory.CreateDirectory(dataRoot);
        var path = Path.Combine(dataRoot, ObjectionsFileName);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(rows, DialogueMaterialEnvelope.DataJson), Encoding.UTF8);
        PortCompat.MoveFile(tmp, path, true);
    }

    // Store only a pointer to actual player speech. Do not infer a verdict,
    // duplicate the text outside memory management, or change program settings.
    internal static string LinkDiscussion(string root, string objectionId, DialogueRequest owner)
    {
        if (!owner.CanInspectInterventions || owner.UserEventId.Length == 0 || owner.ReviewStore == null
            || owner.ReviewDataRoot != root || owner.ReviewSessionIdentity != owner.ReviewStore.ReviewSessionIdentity)
            return ReviewContext.Serialize(new { status="not_accepted" });
        try
        {
            lock (ObjectionLock)
            {
                var rows = LoadObjections(root).ToList();
                int idx = rows.FindIndex(o => o.ObjectionId == objectionId);
                if (idx < 0) return ReviewContext.Serialize(new { status="not_found" });
                rows[idx] = rows[idx] with { LastDiscussionEvent = owner.UserEventId };
                SaveObjections(root, rows);
                return ReviewContext.Serialize(new { status="discussion_linked", decision_inferred=false });
            }
        }
        catch { return ReviewContext.Serialize(new { status="unavailable" }); }
    }

    private static object[] PublicObjections(string root) => LoadObjections(root).Select(o => (object)new
    {
        o.ObjectionId, o.InterventionId, o.Claim, o.EvidenceRef, o.CreatedAtUtc,
        o.ResolutionStatus, o.HumanReason, o.ResolvedAtUtc, discussed = o.LastDiscussionEvent != null
    }).ToArray();

    internal static object[] BuildWhitelistFacts(BridgeConfig config, string dataRoot, string requestPurpose)
    {
        var list = new List<object>
        {
            new
            {
                intervention_id = "reply_shaping_system_tail",
                scope = "main_dialogue_system_tail",
                status = config.LegacyReplyShaping ? "active" : "withdrawn_default_off",
                applied_to_current_request = requestPurpose == "dialogue" && config.LegacyReplyShaping,
                effect = "系统尾部额外构思方式与句式提醒（legacy_reply_shaping）",
                unverifiable_boundary = "仅证明本次请求是否携带该提醒，不能单独证明某句具体发言的主观动机。"
            },
            new
            {
                intervention_id = "depth1_posture_anchor",
                scope = "main_dialogue_before_current_input",
                status = config.Depth1PostureAnchorEnabled ? "active" : "withdrawn_default_off",
                applied_to_current_request = requestPurpose == "dialogue" && config.Depth1PostureAnchorEnabled,
                effect = "紧邻玩家发言前的接话姿态与长度/反问提醒（depth1_posture_anchor）",
                unverifiable_boundary = "即使处于 active，也不能反向断言你先前的某句提问不是出于语境本身。"
            },
            new
            {
                intervention_id = "history_arrangement",
                scope = "dialogue_history_projection",
                status = "active_mode:" + (config.HistoryArrangementMode ?? "hybrid"),
                applied_to_current_request = requestPurpose == "dialogue",
                effect = "近期对话与程序资料区的排列方式",
                unverifiable_boundary = "只说明送达位置，不代表被移入资料区的往事已经失去证据效力。"
            },
            new
            {
                intervention_id = "deepseek_conversation",
                scope = "main_dialogue",
                status = !config.IsOpenAI && config.Model.StartsWith("deepseek", StringComparison.OrdinalIgnoreCase)
                    && !config.LegacyReplyShaping && !config.Depth1PostureAnchorEnabled ? "active" : "inactive",
                effect = "针对日常接话，减少无依据的抒情、猜测心情和刻意比喻。"
            },
            new
            {
                intervention_id = "lesson_supply",
                scope = "dialogue_and_reflection",
                status = config.RetrospectiveLessonsEnabled ? "retrospective" : "automatic",
                effect = config.RetrospectiveLessonsEnabled
                    ? "日常对话不自动附上经验法则。反思可依据实际回复的材料登记和已选笔记再看相关心得。"
                    : "程序可向日常对话提供心得，普通反思可带最近的心得。",
                unverifiable_boundary = "供给方式不能证明实际采纳或影响。"
            },
            new
            {
                intervention_id = "continuity_runtime_mode",
                scope = "memory_and_reflection_supply",
                status = "active_mode:" + (config.ContinuityRuntimeMode ?? "default"),
                applied_to_current_request = true,
                effect = "自动召回、反思笔记与 B1 材料的供给模式",
                unverifiable_boundary = "未自动注入不等于档案被删除。"
            }
        };

        foreach (var syn in LoadSyntheticInterventions(dataRoot))
        {
            list.Add(new
            {
                intervention_id = syn.Id,
                scope = syn.Scope,
                status = syn.Status, // "active" vs "proposed_only" (e.g. p13a vs p13b)
                applied_to_current_request = syn.Status == "active",
                effect = syn.Effect,
                recorded_at = syn.RecordedAtUtc.ToString("O"),
                unverifiable_boundary = syn.Status == "proposed_only"
                    ? "该方案仅在计划中，从未在实际请求中启用生效。"
                    : "仅证明当时该提醒处于启用状态，不能直接断定某句话的主观成因。"
            });
        }
        return list.ToArray();
    }

    internal static string Execute(BridgeConfig config, string dataRoot, string requestPurpose, InterventionToolArgs args)
    {
        try { lock (ObjectionLock) return ExecuteChecked(config,dataRoot,requestPurpose,args); }
        catch { return ReviewContext.Serialize(new { status = "unavailable", reason = "objection_record_unavailable" }); }
    }

    private static string ExecuteChecked(BridgeConfig config, string dataRoot, string requestPurpose, InterventionToolArgs args)
    {
        var facts = BuildWhitelistFacts(config, dataRoot, requestPurpose);
        if (args.Action == "query_facts")
        {
            return ReviewContext.Serialize(new
            {
                status = "ok",
                action = "query_facts",
                c06_emergency_active = false,
                c06_policy = "reserved_for_severe_emergency_only;ordinary_disagreement_never_triggers_c06",
                interventions = facts,
                retained_objections = PublicObjections(dataRoot)
            });
        }
        if (args.Action == "query_objections")
        {
            return ReviewContext.Serialize(new
            {
                status = "ok",
                action = "query_objections",
                objections = PublicObjections(dataRoot)
            });
        }

        if (args.Action != "submit_objection") return ReviewContext.Serialize(new { status="not_accepted" });
        // submit_objection
        var knownIds = LoadSyntheticInterventions(dataRoot).Select(s => s.Id)
            .Concat(new[] { "reply_shaping_system_tail", "depth1_posture_anchor", "history_arrangement", "continuity_runtime_mode", "lesson_supply", "deepseek_conversation" })
            .ToHashSet(StringComparer.Ordinal);
        if (!knownIds.Contains(args.InterventionId))
        {
            return ReviewContext.Serialize(new
            {
                status = "not_accepted",
                reason = "unknown_intervention_id",
                intervention_id = args.InterventionId
            });
        }
        var synMatch = LoadSyntheticInterventions(dataRoot).FirstOrDefault(s => s.Id == args.InterventionId);
        string factualStatus = synMatch?.Status
            ?? (args.InterventionId == "deepseek_conversation" ? (!config.IsOpenAI && config.Model.StartsWith("deepseek", StringComparison.OrdinalIgnoreCase)
                    && !config.LegacyReplyShaping && !config.Depth1PostureAnchorEnabled ? "active" : "inactive")
                : args.InterventionId == "lesson_supply" ? (config.RetrospectiveLessonsEnabled ? "retrospective" : "automatic")
                : args.InterventionId == "reply_shaping_system_tail" ? (config.LegacyReplyShaping ? "active" : "withdrawn_default_off")
                : args.InterventionId == "depth1_posture_anchor" ? (config.Depth1PostureAnchorEnabled ? "active" : "withdrawn_default_off")
                : "active");

        var all = LoadObjections(dataRoot).ToList();
        var entry = new DesignObjectionEntry(
            "obj_" + Guid.NewGuid().ToString("N")[..10],
            args.InterventionId,
            args.Claim,
            args.EvidenceRef.Length > 0 ? args.EvidenceRef : $"verified_status={factualStatus}",
            DateTimeOffset.UtcNow);
        all.Add(entry);
        SaveObjections(dataRoot, all);

        return ReviewContext.Serialize(new
        {
            status = "recorded_for_creator_review",
            objection_id = entry.ObjectionId,
            intervention_id = entry.InterventionId,
            verified_intervention_status = factualStatus,
            auto_applied = false,
            note = "异议已原样记入本地复核账本，等待创作者决定接受、驳回或保留分歧；未自动改动配置、存档或人格。"
        });
    }
}
