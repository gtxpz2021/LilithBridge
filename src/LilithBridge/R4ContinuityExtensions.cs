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
    // One reply can span many displayed bubbles. Budget the owner once, but
    // keep and recheck every constituent identity and version independently.
    // Leave space for a whole ordinary 48-turn window plus a previous
    // line's inherited references. Never truncate the withdrawal proof.
    internal const int MaxDependencies = 96;
    private const int MaxSourceRecords = 256;
    private static bool WithinBudget(IReadOnlyCollection<PrivateLineDependency> dependencies)
    {
        if (dependencies.Count > MaxSourceRecords || dependencies.Any(d => d == null
            || string.IsNullOrWhiteSpace(d.Id) || string.IsNullOrWhiteSpace(d.Kind) || d.Fingerprint == null)) return false;
        if (dependencies.Count <= MaxDependencies) return true;
        var owners = new HashSet<(string, string)>();
        foreach (var dep in dependencies)
        {
            if (dep == null || string.IsNullOrWhiteSpace(dep.Id)) return false;
            owners.Add(dep.Kind == "utterance" && dep.Fingerprint?.Length == 64
                && HistoryBoundary.TryReplyId(dep.Id, out string owner, out _)
                    ? ("reply_owner", owner) : (dep.Kind, dep.Id));
            if (owners.Count > MaxDependencies) return false;
        }
        return true;
    }

    internal static bool IsDraftEdition(PrivateLineDependency source) =>
        source.Kind == "encounter_draft" && source.Id is { Length: 64 } && source.Id.All(Uri.IsHexDigit)
        && source.Fingerprint is { Length: 64 } && source.Fingerprint.All(Uri.IsHexDigit);

    // Selection never grants access on its own. The exact edition must pass
    // all ordinary source checks, including withdrawal and mention pauses.
    internal static bool ValidDraftSelection(SessionState.PrivateLine line) =>
        line.ChosenDraft is not { } chosen || (line.When == "quiet" && line.ProposedAct == "" && line.AfterEvidence == ""
            && IsDraftEdition(chosen) && line.Dependencies?.Contains(chosen) == true);

    internal static PrivateLineDependency[]? CaptureDependencies(
        DialogueRequest request,
        MemoryStore? store,
        string draftText,
        string? roomRootPath = null,
        PrivateLineDependency? chosenDraft = null)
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
            if (list.Count >= MaxSourceRecords) { incomplete = true; return; }
            list.Add(new PrivateLineDependency(kind, id, fp ?? ""));
        }

        // 1. Carry forward dependencies of the previous self-line read at turn start ("来源与上一稿有关").
        if (request.DraftAtHand?.Dependencies is { Length: > 0 } inherited)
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
            string fp = request.ReviewSourceVersions.TryGetValue(kv.Key, out var version) ? version
                : store?.PrivateLineSuppliedVersion(kind, kv.Value) ?? "";
            Add(kind, kv.Value.EventId, fp);
        }

        // 4. Narrowly bind any supplied focus/note/utterance whose content tokens overlap the draft text
        // (catches paraphrased references to a source that gets retracted before delivery, without hanging full session graphs).
        if (store != null && !string.IsNullOrWhiteSpace(draftText))
        {
            var draftTokens = MemorySemantics.MatchingTokens(draftText);
            bool MayDependOn(string text) => text.Length > 0 && (draftText.Contains(text, StringComparison.Ordinal)
                || draftTokens.Count > 0 && MemorySemantics.MatchingTokens(text).Any(draftTokens.Contains));
            // A search page is an offer, not a claim of reliance. Bind a
            // possible reuse of a returned excerpt just like automatic supply.
            foreach (var item in request.DayExcerptsForLine)
                if (MayDependOn(item.Text)) Add(item.SourceKind, item.Turn.EventId, item.Version);
            foreach (var turn in request.MethodRuntimeSources.Concat(request.B1HostFootprint))
            {
                if (incomplete) return null;
                if (string.IsNullOrWhiteSpace(turn.EventId) || string.IsNullOrWhiteSpace(turn.Text)) continue;
                if (!MayDependOn(turn.Text)) continue;
                string kind = MemoryStore.PrivateLineTurnKind(turn);
                string fp = store.PrivateLineSuppliedVersion(kind, turn);
                Add(kind, turn.EventId, fp);
            }
        }

        // A write, unlike a read, may have put an edition in hand without
        // adding it to the tool sources. Count it once and reject conflicts.
        if (chosenDraft != null)
        {
            if (!IsDraftEdition(chosenDraft)) return null;
            Add(chosenDraft.Kind, chosenDraft.Id, chosenDraft.Fingerprint);
        }

        // The fingerprint observed at the read must still be current at staging.
        foreach (var dep in list.Where(d => d.Kind == "room_file"))
            if (string.IsNullOrWhiteSpace(roomRootPath)
                || dep.Fingerprint != ComputeRoomFileFingerprint(roomRootPath, dep.Id)) return null;
        return incomplete || !WithinBudget(list) ? null : list.ToArray();
    }

    // Only bind actual body supply, after fitting and permission checks. Read-only
    // archive hits cannot become writable aliases, but withdrawals still matter.
    internal static void ObserveReview(DialogueRequest request, ReviewToolOutcome outcome)
    {
        if (!request.CanLeaveLine || outcome.IsControlReceipt || outcome.InspectionBodiesOmitted) return;
        var seen = request.PrivateLineToolDependencies;
        void Add(string kind, string id, string version)
        {
            var dep = new PrivateLineDependency(kind, id, version);
            if (!seen.Contains(dep)) seen.Add(dep);
        }
        if (outcome.LogicalMessage?.Then?.SelfQuestion is { } exposed
            && request.EarlierQuestion?.Note is { Dependencies: { } sources } earlier && earlier.Text == exposed)
            foreach (var d in sources) Add(d.Kind, d.Id, d.Fingerprint);
        if (outcome.OpenedTrail is { } trail)
            foreach (var d in trail.Evidence) Add(d.Kind, d.Id, d.Fingerprint);
        if (outcome.DayArtifacts is {} days)
            foreach (var item in days.Items.Where(i => i.Text.Length > 0))
            {
                if (days.Options.Scope == "record") Add(item.SourceKind, item.Turn.EventId, item.Version);
                else request.DayExcerptsForLine.Add(item);
            }
        if (outcome.RevisitRead is {} visit)
        {
            foreach (var item in visit.Items.Where(i => i.Text.Length > 0))
                Add(item.Material.Ref.Kind, item.Turn.EventId, item.Material.VersionFingerprint);
            if (visit.Purpose != null && visit.Completion is {} receipt)
                Add("revisit_purpose", receipt.OperationId, MemoryStore.RevisitPurposeFingerprint(receipt));
        }
        if (outcome.ExperienceTraversal is { } page)
        {
            if (page.PersonalReading is {} reading)
            {
                Add("trail_idea", reading.Note.NoteVersion, reading.Note.Fingerprint);
                foreach (var t in reading.Other.ActualSourceRecords)
                    Add("utterance", t.EventId, reading.Other.MemberVersions[t.EventId]);
            }
            foreach (var t in page.ReadTurns())
                Add("utterance", t.EventId, page.Graph.LogicalMessages.MemberVersions[t.EventId]);
            foreach (var range in page.Returned)
                if (range.Node.Generated is { } generated)
                    Add("generated", generated.Key, generated.VersionFingerprint);
        }
        else if (outcome.LogicalMessage is {} packet)
            foreach (var turn in packet.ActualSourceRecords)
                Add("utterance", turn.EventId, packet.MemberVersions[turn.EventId]);
        else if (outcome.SourceVersions is {} versions)
            foreach (var version in versions)
                Add(version.Kind, version.EventId, version.Fingerprint);
        if (outcome.GeneratedReply is {} exact)
            Add("generated", exact.Key, exact.VersionFingerprint);
        if (outcome.ContextDiscovery is not {} discovery) return;
        var hashes = discovery.LogicalMessages.MemberVersions;
        foreach (var item in discovery.Items)
        {
            if (item.Unit is {} unit)
                foreach (var span in unit.SourceSpans.Where(s => s.OffsetInUnit < item.Offset + item.Text.Length
                    && s.OffsetInUnit + s.Chars > item.Offset))
                    Add("utterance", span.EventId, hashes[span.EventId]);
            if (item.Generated is {} raw)
                Add("generated", raw.Key, raw.VersionFingerprint);
            if (item.SourceQuestionBodyIncluded && item.SourceQuestion is {} question)
                foreach (var source in question.Members)
                    Add("utterance", source.EventId, hashes[source.EventId]);
        }
    }

    internal static void ObserveRoomRead(DialogueRequest request, string relativePath)
    {
        if (!request.CanLeaveLine || string.IsNullOrWhiteSpace(relativePath)) return;
        if (request.SelectedManuscript?.Meta.Work is { Valid: true } work)
        {
            if (relativePath == "#page") relativePath = work.PathInRoom;
            else if (relativePath == "#working") relativePath = work.OriginalPath;
        }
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
        if (!ValidDraftSelection(line))
            return new(PrivateLineValidity.PermanentlyInvalidated, "invalid_draft_selection");
        if (line.ReflectionBasis is {} proof)
        {
            var source = store.CheckReflectionIdea(proof);
            if (source.Validity != PrivateLineValidity.Valid) return source;
        }
        if (line.Origin.Length > 0 && store.IsExperienceSuppressed(line.Origin))
            return new(PrivateLineValidity.PermanentlyInvalidated, "origin_withdrawn");
        if (store.IsTextSuppressedAt(line.Text, line.WrittenAt))
            return new(PrivateLineValidity.PermanentlyInvalidated, "text_retracted");

        if (line.Dependencies is { Length: > 0 } deps)
        {
            if (!WithinBudget(deps))
                return new(PrivateLineValidity.PermanentlyInvalidated, "invalid_source_count");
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
            }
            var status = store.EvaluatePrivateLineDependencies(deps);
            if (status.Validity != PrivateLineValidity.Valid) return status;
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
        public string OriginSession { get; set; } = "";
        public string OriginRequest { get; set; } = "";
        public PersistedPaperSourceProof? ReflectionBasis { get; set; }
        public string ProposedAct { get; set; } = "";
        public bool WaitForPlayer { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? NotBeforeUtc { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? RetryAfterUtc { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SessionState.Renewal? Pace { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? OpeningAfterUtc { get; set; }
        public PrivateLineDependency[] Dependencies { get; set; } = Array.Empty<PrivateLineDependency>();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PrivateLineDependency? ChosenDraft { get; set; }
    }

    internal static string FilePath(string dataRoot) => Path.Combine(dataRoot, FileName);

    // One atomic document. Keep v1-v4 for ordinary singletons and v5
    // for bundles and revisit proofs. A v6 envelope protects timing and
    // sheet-aware fingerprints from readers that only understand v5.
    private sealed class Bundle
    {
        public int Version { get; set; } = 5;
        public PersistedPayload[] Lines { get; set; } = Array.Empty<PersistedPayload>();
    }

    private static PersistedPayload Encode(SessionState.PrivateLine line)
    {
        bool needsV3 = line.NotBeforeUtc != null || line.RetryAfterUtc != null
            || line.Dependencies?.Any(d => d.Kind is "encounter_draft" or "draft_clip") == true;
        return new PersistedPayload
        {
            // Older plugins must not silently drop a selection or a source proof.
            Version = line.ChosenDraft != null ? 4 : needsV3 ? 3 : line.ReflectionBasis == null ? 1 : 2,
            ChosenDraft = line.ChosenDraft,
            NotBeforeUtc = line.NotBeforeUtc, RetryAfterUtc = line.RetryAfterUtc, Pace = line.Pace,
            OpeningAfterUtc = line.OpeningAfterUtc,
            ReflectionBasis = line.ReflectionBasis, ProposedAct = line.ProposedAct,
            Text = line.Text,
            WrittenAt = line.WrittenAt,
            When = line.When,
            Origin = line.Origin,
            OriginSession = line.OriginSession,
            OriginRequest = line.OriginRequest,
            WaitForPlayer = line.WaitForPlayer,
            Dependencies = line.Dependencies ?? Array.Empty<PrivateLineDependency>()
        };
    }

    private static SessionState.PrivateLine? Decode(PersistedPayload payload)
    {
        if (payload == null || payload.Version is not (1 or 2 or 3 or 4) || string.IsNullOrWhiteSpace(payload.Text)
            || (payload.Version == 4) != (payload.ChosenDraft != null)
            || (payload.Version < 3 && (payload.Version == 2) != (payload.ReflectionBasis != null))
            || payload.RetryAfterUtc is { } retry && (payload.Version < 3 || payload.When != "quiet" || retry <= payload.WrittenAt)
            || payload.NotBeforeUtc is { } due && (payload.Version < 3 || payload.When != "quiet" || due <= payload.WrittenAt)
            || payload.OpeningAfterUtc is { } floor && (floor == default || payload.When != "quiet"
                || payload.NotBeforeUtc == null && payload.RetryAfterUtc == null)
            || payload.Pace is { } pace && (payload.NotBeforeUtc == null || pace.Count is < 1 or > 5
                || pace.EarliestUtc == default)
            || payload.ProposedAct is not ("" or "craft" or "forage")
            || payload.ProposedAct.Length > 0 && (payload.ReflectionBasis == null || payload.When != "quiet")
            || payload.Text.Length > (payload.ProposedAct.Length == 0 ? 240 : LilithRoomTool.MaxIdeaChars)
            || payload.When is not ("next_exchange" or "quiet"))
            return null;
        return new SessionState.PrivateLine(payload.Text, payload.WrittenAt, payload.When, payload.Origin ?? "")
        {
            ReflectionBasis = payload.ReflectionBasis, ProposedAct = payload.ProposedAct,
            OriginSession = Guid.TryParseExact(payload.OriginSession, "N", out _) ? payload.OriginSession : "",
            OriginRequest = Guid.TryParseExact(payload.OriginRequest, "N", out _) ? payload.OriginRequest : "",
            WaitForPlayer = payload.WaitForPlayer, NotBeforeUtc = payload.NotBeforeUtc, RetryAfterUtc = payload.RetryAfterUtc,
            Pace = payload.Pace, OpeningAfterUtc = payload.OpeningAfterUtc,
            ChosenDraft = payload.ChosenDraft,
            Dependencies = payload.Dependencies ?? Array.Empty<PrivateLineDependency>()
        };
    }

    internal static bool Save(string dataRoot, SessionState.PrivateLine? line) =>
        SaveAll(dataRoot, line == null ? Array.Empty<SessionState.PrivateLine>() : new[] { line });

    internal static bool SaveAll(string dataRoot, SessionState.PrivateLine[] lines)
    {
        string path = FilePath(dataRoot);
        string tmp = path + ".tmp";
        try
        {
            if (lines.Length == 0)
            {
                File.Delete(path);
                return true;
            }
            if (lines.Any(line => !PrivateLineSourceGuard.ValidDraftSelection(line))) return false;
            var entries = lines.Select(Encode).ToArray();
            // Even a single receipt-dependent line needs the bundle reader.
            // Legacy code would treat the unfamiliar source as a deleted note.
            // With no readable card, never assume the old fingerprint is safe.
            bool needsV6 = entries.Any(e => e.Pace != null || e.OpeningAfterUtc != null
                || e.Dependencies.Any(d => d.Kind == "game_card"
                    && new GameCardBook(dataRoot).Read(d.Id) is not { sheet: null }));
            bool legacy = !needsV6 && entries.Length == 1 && !entries[0].Dependencies.Any(d => d.Kind == "revisit_purpose");
            string json = legacy ? JsonSerializer.Serialize(entries[0], DialogueMaterialEnvelope.DataJson)
                : JsonSerializer.Serialize(new Bundle { Version = needsV6 ? 6 : 5, Lines = entries }, DialogueMaterialEnvelope.DataJson);
            Directory.CreateDirectory(dataRoot);
            File.WriteAllText(tmp, json, Encoding.UTF8);
            PortCompat.MoveFile(tmp, path, true);
            return true;
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            return false;
        }
    }

    // Null means unknown or unreadable. An unsupported file is never treated
    // as an empty collection that can be overwritten by this session.
    private static SessionState.PrivateLine[]? ReadAll(string dataRoot)
    {
        try
        {
            string path = FilePath(dataRoot);
            if (!File.Exists(path)) return Array.Empty<SessionState.PrivateLine>();
            string json = File.ReadAllText(path, Encoding.UTF8);
            var first = JsonSerializer.Deserialize<PersistedPayload>(json);
            if (first == null) return null;
            var entries = first.Version is 5 or 6 ? JsonSerializer.Deserialize<Bundle>(json)?.Lines : new[] { first };
            if (entries == null || entries.Length == 0) return null;
            var result = new List<SessionState.PrivateLine>();
            foreach (var entry in entries)
            {
                if (Decode(entry) is not { } line) return null;
                result.Add(line);
            }
            return result.ToArray();
        }
        catch { return null; }
    }

    // Do not load/qualify lines here: validation needs the very receipt being
    // rotated. This view is for proof lifetimes only and cannot supply a body.
    internal static IEnumerable<PrivateLineDependency> RevisitReferences(string dataRoot) =>
        (ReadAll(dataRoot) ?? Array.Empty<SessionState.PrivateLine>())
            .SelectMany(l => l.Dependencies ?? Array.Empty<PrivateLineDependency>())
            .Where(d => d?.Kind == "revisit_purpose");

    internal static SessionState.PrivateLine[]? LoadLines(string dataRoot, MemoryStore store, string? roomRootPath)
    {
        try
        {
            var lines = ReadAll(dataRoot);
            if (lines == null) return null;
            var kept = lines.Where(line => !(line.When == "quiet" && store.AlreadyDeferred(line.OriginRequest))
                && PrivateLineSourceGuard.Evaluate(line, store, roomRootPath).Validity
                    != PrivateLineValidity.PermanentlyInvalidated).ToArray();
            if (kept.Length != lines.Length) SaveAll(dataRoot, kept);
            return kept;
        }
        catch { return null; }
    }

    internal static SessionState.PrivateLine? LoadValidated(string dataRoot, MemoryStore store, string? roomRootPath = null) =>
        LoadLines(dataRoot, store, roomRootPath)?.FirstOrDefault();

    internal static bool Withdrawn(SessionState.PrivateLine line, HashSet<string> ids, IReadOnlyCollection<string>? quotes)
    {
        var proof = line.ReflectionBasis;
        return line.Origin.Length > 0 && ids.Contains(line.Origin)
            || line.Dependencies?.Any(d => ids.Contains(d.Id)) == true
            || proof?.SceneIds?.Any(ids.Contains) == true
            || proof?.B1Refs?.Any(b => ids.Contains(b.Version)) == true
            || proof?.Records?.Any(r => ids.Contains(r.EventId) || r.SourceEventIds?.Any(ids.Contains) == true
                || r.Dependencies?.Any(d => ids.Contains(d.EventId)) == true) == true
            || quotes?.Any(q => q.Length > 0 && line.Text.Contains(q, StringComparison.Ordinal)) == true;
    }

    internal static bool PurgeForDeletedSources(string dataRoot, HashSet<string> deletedIds,
        IReadOnlyCollection<string>? deletedQuotes = null)
    {
        // A crash may have left a previous snapshot just before atomic rename.
        string tmp = FilePath(dataRoot) + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp);
        var lines = ReadAll(dataRoot);
        if (lines == null) return false;
        var kept = lines.Where(line => !Withdrawn(line, deletedIds, deletedQuotes)).ToArray();
        return kept.Length == lines.Length || SaveAll(dataRoot, kept);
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
    bool Discarded = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Occasion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClipSha256 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SharedAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedWork? Work { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModelReceipt? StoredBy { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EditionWritingTurn? WritingTurn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? OpenedAtUtc { get; init; }
    // A private line can depend on one exact edition. Never persist its title
    // or text with the line. A later edition does not invalidate the old one.
    internal string SourceKey => PersonaSourceDiagnostics.ComputeSha256Hex(JsonSerializer.Serialize(
        new { Name, Revision, written = SavedAtUtc.UtcDateTime.Ticks }));
}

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

internal sealed partial class SealedEncounterWorkspace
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
        RememberShelf(doc);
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

    internal string BuildUnexpandedNoticeLine(DialogueRequest owner)
    {
        try { return DescribeIncomingAndOpened(owner); }
        catch { return "[来稿目录与打开记录暂不可用]"; }
    }

    // Check the request policy outside the workspace lock. Reading a title
    // here must not open any manuscript body.
    private string DescribeIncomingAndOpened(DialogueRequest owner)
    {
        LedgerDoc doc;
        lock (_gate) doc = LoadLedgerUnsafe();
        if (!doc.SealedItems.Any(s => !s.Opened) && !doc.DraftVersions.Any(v => v.OpenedAtUtc != null)) return "";
        if (owner.ReviewStore is not { } memory) return "";
        using var scope = memory.ForWorkIn(owner);
        var unopened = doc.SealedItems.Where(s => !s.Opened && memory.IsMentionTextAllowed(s.Name)).ToArray();
        var sb = new StringBuilder();
        foreach (var item in unopened.TakeLast(6))
        {
            string state = item.Deferred ? "已暂搁未拆" : "未展开正文";
            sb.AppendLine($"[未展开来稿] 名称：{item.Name}（编号 {item.SealedId}，共 {item.CharCount} 字，{state}；程序尚未向你披露正文，可按需用 encounter_text 拆读、先另写一份短稿、暂放或直接在对话中商量做法）");
        }
        var opened = doc.DraftVersions.Where(v => !v.Discarded && v.SharedAtUtc != null && v.OpenedAtUtc != null)
            .OrderByDescending(v => v.OpenedAtUtc).FirstOrDefault();
        if (opened?.OpenedAtUtc is { } at && DateTimeOffset.UtcNow - at is { TotalMinutes: >= 0 and < 20 })
        {
            // The latest opening is a fact about that edition only. If hidden,
            // do not bring a different, older opening to the foreground.
            if (memory.IsMentionTextAllowed(opened.Name))
                sb.AppendLine("[对方最近打开过的稿页，无法判断读到哪里] " + ReviewContext.Serialize(
                    new { title = opened.Name, revision = opened.Revision, opened = at.ToLocalTime().ToString("O") }));
        }
        if (unopened.Length > 6)
            sb.AppendLine("[这里仅列最近的条目，完整目录可用 encounter_text list_state 查阅]");
        return sb.ToString().TrimEnd();
    }

    internal (bool Ok, string Status, string Reason, EncounterDraftVersionMeta? Meta) WriteDraft(
        string name, string content, DateTimeOffset? atUtc = null, string? occasion = null,
        DraftWebClipping? clipping = null) => WriteEdition(name, content, atUtc, occasion, clipping, null);

    internal (bool Ok, string Status, string Reason, EncounterDraftVersionMeta? Meta) WriteEdition(
        string name, string content, DateTimeOffset? atUtc, string? occasion, DraftWebClipping? clipping, SharedWork? work,
        ModelReceipt? storedBy = null, DialogueRequest? author = null, EncounterDraftVersionMeta? expected = null)
    {
        string slug = SafeFileSlug(name);
        if (slug.Length == 0 || string.IsNullOrWhiteSpace(content) || content.Length > 16000)
            return (false, "failed", "invalid_name_or_content", null);
        // Resolve the input before taking the ledger lock. Archive readers
        // acquire the memory lock first, then the manuscript lock.
        var writing = occasion == "dialogue" && work == null && author != null
            && ReferenceEquals(author.EncounterWorkspace, this)
            ? author.ReviewStore?.CaptureEditionWritingTurn(author) : null;
        lock (_gate)
        {
            if (SimulateWriteFailureForTests)
                return (false, "failed", "simulated_io_write_failure", null);
            try
            {
                Directory.CreateDirectory(DraftsDir);
                var doc = LoadLedgerUnsafe();
                // Check and advance under the same ledger lock. A parallel save cannot
                // silently move a continuation onto another head.
                if (expected != null && (ReadDraft(name, null) is not { } head
                    || head.Meta.SourceKey != expected.SourceKey || head.Meta.Sha256 != expected.Sha256))
                    return (false, "not_executed", "edition_changed", null);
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
                    Discarded: false) { StoredBy = storedBy, WritingTurn = writing,
                        Occasion = occasion is "own_draft" or "dialogue" ? occasion : null };
                if (work != null)
                    meta = meta with { Work = work, SharedAtUtc = meta.SavedAtUtc, Occasion = "shared_work" };
                string? clipJson = null, clipFile = null;
                if (clipping != null)
                {
                    if (!clipping.Valid()) return (false, "failed", "invalid_clipping", null);
                    clipJson = JsonSerializer.Serialize(clipping);
                    meta = meta with { ClipSha256 = PersonaSourceDiagnostics.ComputeSha256Hex(clipJson) };
                    clipFile = ClipPath(meta);
                    Directory.CreateDirectory(Path.GetDirectoryName(clipFile)!);
                    if (File.Exists(clipFile)) return (false, "failed", "clipping_conflict", null);
                }
                doc.DraftVersions.Add(meta);
                File.WriteAllText(revPath, content, Encoding.UTF8);
                try
                {
                    if (clipFile != null) File.WriteAllText(clipFile, clipJson!, Encoding.UTF8);
                    SaveLedgerUnsafe(doc);
                }
                catch
                {
                    File.Delete(revPath);
                    if (clipFile != null) File.Delete(clipFile);
                    throw;
                }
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

    internal string? ReadDraftBody(string name, int? revision = null) => ReadDraft(name, revision)?.Text;

    // Contents and provenance must refer to the same verified version, even
    // if another write happens between a directory listing and this read.
    internal (EncounterDraftVersionMeta Meta, string Text)? ReadDraft(string name, int? revision)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        lock (_gate)
        {
            var doc = LoadLedgerUnsafe();
            var match = doc.DraftVersions.LastOrDefault(d => !d.Discarded
                && string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)
                && (!revision.HasValue || d.Revision == revision.Value));
            if (match == null) return null;
            string p = Path.Combine(DraftsDir, $"{SafeFileSlug(match.Name)}.r{match.Revision}.txt");
            if (!File.Exists(p)) return null;
            var body = File.ReadAllText(p, Encoding.UTF8);
            if (body.Length != match.CharCount || PersonaSourceDiagnostics.ComputeSha256Hex(body) != match.Sha256) return null;
            return (match, body);
        }
    }

    internal (EncounterDraftVersionMeta Meta, string Text)? ResolveDraftSource(PrivateLineDependency source)
    {
        lock (_gate)
        {
            var match = LoadLedgerUnsafe().DraftVersions.SingleOrDefault(d =>
                !d.Discarded && d.SourceKey == source.Id
                && (source.Kind == "draft_clip" ? d.ClipSha256 : d.Sha256) == source.Fingerprint);
            if (match == null) return null;
            var read = ReadDraft(match.Name, match.Revision);
            return read?.Meta.SourceKey == source.Id && read?.Meta.Sha256 == match.Sha256
                && read?.Meta.ClipSha256 == match.ClipSha256 ? read : null;
        }
    }

    private (string Error, string Body) ReadEnvelopeUnsafe(SealedTextEnvelopeMeta item)
    {
        if (item.SealedId.Length != 17 || !item.SealedId.StartsWith("seal_", StringComparison.Ordinal)
            || !item.SealedId[5..].All(Uri.IsHexDigit))
            return ("invalid_sealed_id", "");
        string path = Path.Combine(SealedDir, item.SealedId + ".txt");
        if (!File.Exists(path)) return ("sealed_body_missing", "");
        string body = File.ReadAllText(path, Encoding.UTF8);
        return PersonaSourceDiagnostics.ComputeSha256Hex(body) == item.Sha256
            ? ("", body) : ("sealed_body_changed", "");
    }

    // Never look up the newest file with this name or mark anything opened.
    internal CellInput? ReopenForWork(SealedTextEnvelopeMeta expected)
    {
        lock (_gate)
        {
            if (!expected.Opened || !LoadLedgerUnsafe().SealedItems.Contains(expected)) return null;
            var (reason, body) = ReadEnvelopeUnsafe(expected);
            return reason.Length == 0 ? new CellInput(expected.Name, body) : null;
        }
    }

    // Resolve first, check the name outside the ledger lock, then commit only
    // against that exact envelope. A later file with the same name cannot take its place.
    internal SealedTextEnvelopeMeta? FindEnvelope(string target)
    {
        string key = target.Trim();
        if (key.Length == 0) return null;
        var items = ListSealedItems();
        return items.LastOrDefault(s => string.Equals(s.SealedId, key, StringComparison.OrdinalIgnoreCase))
            ?? items.LastOrDefault(s => string.Equals(s.Name, key, StringComparison.OrdinalIgnoreCase));
    }

    internal (bool Ok, string Status, string Reason, SealedTextEnvelopeMeta? Meta, string Body) OpenSealed(
        SealedTextEnvelopeMeta item, DateTimeOffset? atUtc = null)
    {
        lock (_gate)
        {
            var doc = LoadLedgerUnsafe();
            int idx = doc.SealedItems.IndexOf(item);
            if (idx < 0) return (false, "not_found", "sealed_item_not_found", null, "");
            var (reason, body) = ReadEnvelopeUnsafe(item);
            if (reason.Length > 0) return (false, "unavailable", reason, null, "");
            if (!item.Opened)
            {
                item = item with { Opened = true, OpenedAtUtc = atUtc ?? DateTimeOffset.UtcNow, Deferred = false };
                doc.SealedItems[idx] = item;
                SaveLedgerUnsafe(doc);
            }
            return (true, "opened", "", item, body);
        }
    }

    internal (bool Ok, string Status, string Reason) DeferOrDiscard(string action, string targetNameOrId, SealedTextEnvelopeMeta? selected)
    {
        string key = (targetNameOrId ?? "").Trim();
        if (key.Length == 0) return (false, "invalid_arguments", "missing_target");
        lock (_gate)
        {
            var doc = LoadLedgerUnsafe();
            if (action == "defer")
            {
                int idx = selected == null ? -1 : doc.SealedItems.IndexOf(selected);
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

internal sealed record EncounterTextToolArgs(string Action, string Target, string Content, int? Revision = null, bool WithWeb = false)
{
    internal int? ContinueFrom { get; init; }
    internal string ResultRef { get; init; } = "";
    internal ModelReceipt? StoredBy { get; init; }
}

internal static class EncounterTextTool
{
    internal const string ToolName = "encounter_text";

    internal static object ToolDefinition() => Definition(false);
    internal static object OwnDraftDefinition() => Definition(true);
    internal static object DefinitionForTurn(DialogueRequest owner)
    {
        var tool = Definition(owner.IsAutonomousImpulse, owner.CanHandOverPage,
            !owner.IsUnpromptedQuiet && owner.SharedTurn == null && !owner.HandedOverPage, owner.KeptEdition != null,
            owner.RequestConfig.IsOpenAI && owner.RequestConfig.ReadOnlyToolBatchEnabled && owner.CanChooseNativeTool);
        bool result = owner.CanCompute && owner.DraftResults.Count > 0;
        if (!result && !owner.OffersContinuation) return tool;
        var fresh = System.Text.Json.Nodes.JsonNode.Parse(ReviewContext.Serialize(tool))!;
        if (owner.OffersContinuation)
            fresh["function"]!["parameters"]!["properties"]!["continue_from"] = System.Text.Json.Nodes.JsonNode.Parse(
                ReviewContext.Serialize(new { type = "integer", minimum = 1,
                    description = "仅 write_draft 续写留话夹的同题稿。留话后有新输入时须填本轮读到的最新 revision。若单独存放，另取新题名并省略本项。" }));
        if (result) fresh["function"]!["parameters"]!["properties"]!["result_ref"] = System.Text.Json.Nodes.JsonNode.Parse(
            owner.RequestConfig.ModelProvider == "deepseek"
                ? ReviewContext.Serialize(new { type = "string", description = "write_draft 可代替 content，填本轮程序回执中可存稿的 result_ref，直接存成原稿。不自动递出。" })
                : ReviewContext.Serialize(new { type = "string", @enum = owner.DraftResults.Keys.ToArray(),
                    description = "write_draft 可代替 content，直接把这次程序返回或刚取回的整段文字存成原稿。不自动递出。" }));
        return JsonSerializer.SerializeToElement(fresh);
    }
    private static object Definition(bool ownOnly, bool inHand = false, bool allowSharing = false,
        bool hasKept = false, bool batchReads = false) => new
    {
        type = "function",
        function = new
        {
            name = ToolName,
            description = (ownOnly
                ? "你自己的本地存稿。list_state 查看目录，read_draft 按题名取原文或指定旧版，write_draft 同名成为该稿最新版，另起一稿用新题名。不会自动发给对方。"
                : "给自己保留以后能取回的原文或选择，也能与对方交换来稿。write_draft 把内容存到本地，跨会话保留，同名另存新版。"
                + "read_draft 按题名读最新版或指定 revision，可只看不说。list_state 查目录。open_sealed 拆来稿，defer 暂放来稿，discard 收起最新一版。"
                + "不自动发送给对方，也不定时提醒。这里只收专门存下的版本，不含聊天记录或中断的回话。")
                + (batchReads ? "已知题名且各次读取互不依赖时，可在同一回复并列调用多个 read_draft。写入和递稿请分开。" : "")
                + (hasKept ? "read_kept 只翻留话旁那一版，不填题名和版号。" : "")
                + (inHand ? "share_draft 把本轮已读或写的一版原稿递到对方游戏里的稿页。只含题名和正文，不带查网附件，不弹窗。"
                    : allowSharing ? "递稿分两步，先读或写下那一版，再用 share_draft 递到对方游戏内的稿页。" : ""),
            parameters = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "action" },
                properties = new
                {
                    action = new { type = "string", @enum = (ownOnly ? new[] { "list_state", "read_draft", "write_draft" }
                        : new[] { "list_state", "write_draft", "open_sealed", "defer", "discard", "read_draft" })
                        .Concat(inHand ? new[] { "share_draft" } : Array.Empty<string>())
                        .Concat(hasKept ? new[] { "read_kept" } : Array.Empty<string>()).ToArray() },
                    target = new { type = "string", description = (ownOnly ? "自己的存稿题名。" : "来稿名称/编号，或自己的存稿题名。")
                        + "题名会列在目录里，需留到以后揭晓的内容放正文。" },
                    revision = new { type = "integer", minimum = 1, description = (inHand ? "read_draft 或 share_draft。" : "仅 read_draft。") + "1 为初稿，省略指最新版。" },
                    content = new { type = "string", description = "仅 write_draft，填写这版实际要保留的内容。" },
                    with_web = new { type = "boolean", description = "可选。写稿时 true 把本轮至今查网实际返回的各份摘录单独夹在这一版；读稿时 true 同看那份旧摘录。不填只存取自己的正文。" }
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
            if (action is not ("list_state" or "write_draft" or "open_sealed" or "defer" or "discard" or "read_draft" or "read_kept" or "share_draft"))
                return null;
            string target = root.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? "").Trim() : "";
            string content = root.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String ? (cEl.GetString() ?? "") : "";
            if (action is "open_sealed" or "defer" or "discard" or "read_draft" or "share_draft" && target.Length == 0)
                return null;
            string resultRef = "";
            if (root.TryGetProperty("result_ref", out var result))
            {
                if (action != "write_draft" || root.TryGetProperty("content", out _)
                    || result.ValueKind != JsonValueKind.String || result.GetString() is not { Length: > 2 and <= 256 } key
                    || !(key.StartsWith("#r", StringComparison.Ordinal) || key.StartsWith("shelf/", StringComparison.Ordinal))) return null;
                resultRef = key;
            }
            if (action == "write_draft" && (target.Length == 0 || resultRef.Length == 0 && string.IsNullOrWhiteSpace(content)))
                return null;
            int? revision = null;
            if (root.TryGetProperty("revision", out var rev))
            {
                if (action is not ("read_draft" or "share_draft") || rev.ValueKind != JsonValueKind.Number
                    || !rev.TryGetInt32(out int number) || number < 1) return null;
                revision = number;
            }
            int? continuation = null;
            if (root.TryGetProperty("continue_from", out var prior))
            {
                if (action != "write_draft" || prior.ValueKind != JsonValueKind.Number
                    || !prior.TryGetInt32(out int number) || number < 1) return null;
                continuation = number;
            }
            if (action == "share_draft" && content.Length > 0) return null;
            if (action == "read_kept" && root.EnumerateObject().Any(p => p.Name is not ("action" or "with_web")))
                return null;
            bool withWeb = false;
            if (root.TryGetProperty("with_web", out var clip))
            {
                if (action is not ("read_draft" or "read_kept" or "write_draft")
                    || clip.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
                withWeb = clip.GetBoolean();
            }
            // Never silently read today's draft when a different edition was requested.
            if (root.EnumerateObject().Any(p => p.Name is not ("action" or "target" or "revision" or "content" or "with_web" or "result_ref" or "continue_from"))
                || root.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)) return null;
            error = "";
            return new EncounterTextToolArgs(action, target, content, revision, withWeb) { ResultRef = resultRef, ContinueFrom = continuation };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string Execute(SealedEncounterWorkspace workspace, EncounterTextToolArgs args, DialogueRequest? owner = null)
    {
        try { return ExecuteChecked(workspace, args, owner); }
        catch { return ReviewContext.Serialize(new { status="unavailable", reason="workspace_unavailable" }); }
    }

    private static string ExecuteChecked(SealedEncounterWorkspace workspace, EncounterTextToolArgs args, DialogueRequest? owner)
    {
        using var access = owner?.ReviewStore?.ForWorkIn(owner);
        bool ownOnly = owner?.IsAutonomousImpulse == true;
        if (owner != null && (!owner.AcceptsEncounterAction(args.Action)
            || !ReferenceEquals(owner.EncounterWorkspace, workspace)
            || (ownOnly && owner.PrivateLinePermission?.Invoke() == false)))
            return ReviewContext.Serialize(new { status = "not_executed", reason = "action_not_offered" });
        if (args.Action == "share_draft")
        {
            if (owner?.CanHandOverPage != true || args.WithWeb || args.Content.Length > 0
                || workspace.ReadDraft(args.Target, args.Revision) is not { } selected
                || !owner.DraftsInHand.TryGetValue(selected.Meta.SourceKey, out var fingerprint)
                || fingerprint != selected.Meta.Sha256
                || !owner.ReviewStore!.AllowsOwnDraft(selected.Meta.Name, selected.Text, selected.Meta.SavedAtUtc))
                return ReviewContext.Serialize(new { status = "not_executed", reason = "edition_not_in_hand",
                    meaning = "尚未递出。只能递出本轮亲自读到或写下的那一版正文。" });
            if (owner.IsCancelled || workspace.Publish(selected.Meta) is not { } shared)
                return ReviewContext.Serialize(new { status = "not_executed", reason = "edition_unavailable" });
            owner.HandedOverPage = true;
            owner.NoteEncounter(LookupReceipt.PageShared);
            return ReviewContext.Serialize(new { status = selected.Meta.SharedAtUtc == null ? "shared" : "already_shared",
                action = "share_draft", name = shared.Name, revision = shared.Revision, shared_at = shared.SharedAtUtc,
                last_opened_at = shared.OpenedAtUtc,
                meaning = "这一版已完整放进对方游戏内「⋯ → 历史记录与稿页 → 稿页」，不必再念全文。未弹窗，打开记录不表示已读完。" });
        }
        if (args.Action == "list_state")
        {
            var workbench = owner?.CanCompute == true ? owner.WorkInbox?.Invoke() : null;
            object Listed(EncounterDraftVersionMeta edition, object row) =>
                owner?.CanCompute == true && owner.HasDraftProgram?.Invoke(edition) == true
                    ? ContextDiscoveryScope.Attach(row, "has_program", true) : row;
            var visible = workspace.ListDraftVersions()
                .Where(d => owner == null || owner.ReviewStore?.IsMentionTextAllowed(d.Name) == true);
            if (ownOnly)
            {
                var own = visible
                    .Select(d => Listed(d, new { name = d.Name, revision = d.Revision, char_count = d.CharCount,
                        saved_at = d.SavedAtUtc.ToLocalTime().ToString("O"), occasion = d.Occasion, has_web = d.ClipSha256 != null,
                        shared_at = d.SharedAtUtc, last_opened_at = d.OpenedAtUtc, has_work = d.Work != null })).ToArray();
                return ReviewContext.Serialize(new { status = "ok", action = "list_state", workbench, saved_drafts = own });
            }
            var sealedItems = workspace.ListSealedItems()
                .Where(s => owner == null || owner.ReviewStore?.IsMentionTextAllowed(s.Name) == true).Select(s => new
            {
                sealed_id = s.SealedId,
                name = s.Name,
                char_count = s.CharCount,
                status = s.Opened ? "opened" : (s.Deferred ? "deferred_unopened" : "unopened"),
                opened_at = s.OpenedAtUtc?.ToString("O")
            }).ToArray();
            var drafts = visible.Select(d => Listed(d, new
            {
                name = d.Name,
                revision = d.Revision,
                char_count = d.CharCount,
                sha256 = d.Sha256[..12],
                saved_at = d.SavedAtUtc.ToString("O"),
                occasion = d.Occasion, has_web = d.ClipSha256 != null,
                shared_at = d.SharedAtUtc, last_opened_at = d.OpenedAtUtc, has_work = d.Work != null, sealed_opened_before_write = d.SealedOpenedBeforeWrite
            })).ToArray();
            return ReviewContext.Serialize(new { status = "ok", action = "list_state", workbench, sealed_items = sealedItems, saved_drafts = drafts });
        }
        if (args.Action == "write_draft")
        {
            if (args.ResultRef.Length > 0)
            {
                if (owner?.CanPlaceProgram == true && owner.PageResults.Contains(args.ResultRef)
                    && !owner.DraftResults.ContainsKey(args.ResultRef))
                    return ReviewContext.Serialize(new { status = "not_executed", reason = "page_in_hand", file_saved = false,
                        meaning = $"整张网页还在你手里。用 lilith_room 的 compose，result_ref 填 {args.ResultRef}，title 给它起个名，就能原样存进小房间。" });
                if (owner?.CanCompute != true || !owner.SelectedPagePermitted()
                    || !owner.DraftResults.TryGetValue(args.ResultRef, out var resolve)
                    || resolve() is not { } text || owner.ReviewStore?.AllowsOwnDraft(args.Target, text, DateTimeOffset.UtcNow) != true)
                    return ReviewContext.Serialize(new { status = "not_executed", reason = "result_unavailable", file_saved = false });
                args = args with { Content = text };
            }
            if (ownOnly && !owner!.ReviewStore!.AllowsOwnDraft(args.Target, args.Content, DateTimeOffset.UtcNow))
                return ReviewContext.Serialize(new { status = "not_executed", reason = "source_unavailable" });
            var clip = args.WithWeb && owner?.WebExcerpts.Count > 0 ? new DraftWebClipping(owner.WebExcerpts.ToArray()) : null;
            if (args.WithWeb && (clip == null || owner?.WebForageHandler == null
                || !owner.RequestConfig.EmbodiedWebForageEnabled
                || clip.Results.Any(r => owner.ReviewStore?.AllowsOwnDraft(args.Target, r.Material(), r.ObservedAt) != true)))
                return ReviewContext.Serialize(new { status = "not_executed", action = "write_draft", reason = "no_available_web_excerpt",
                    file_saved = false, meaning = "未能夹入本轮查网摘录，未写文件。可以单独保存正文。" });
            EncounterDraftVersionMeta? expected = null;
            string? denied = ownOnly ? owner!.CheckContinuation(args, out expected)
                : args.ContinueFrom.HasValue ? "action_not_offered" : null;
            if (denied != null)
                return ReviewContext.Serialize(new { status = "not_executed", action = "write_draft", reason = denied,
                    file_saved = false, meaning = denied == "edition_choice_required"
                        ? "尚未写入。同名会改变这部稿子的最新版。续写用 read_draft 读到的最新 revision 填 continue_from，另存独立稿用新题名。" : null });
            var res = workspace.WriteEdition(args.Target, args.Content, null,
                owner == null ? null : ownOnly ? "own_draft" : "dialogue", clip, null, args.StoredBy, owner, expected);
            if (res.Status == "not_executed")
                return ReviewContext.Serialize(new { status = res.Status, action = "write_draft", reason = res.Reason,
                    file_saved = false, meaning = "所接版号已不是最新版，未写入。可用 read_draft 重读。" });
            if (!res.Ok || res.Meta == null)
                return ReviewContext.Serialize(new { status = "failed", action = "write_draft", target = args.Target, reason = res.Reason, file_saved = false });
            string? craftRef = owner?.HoldCraftEdition(res.Meta);
            bool? originLinked = args.ResultRef.Length > 0
                ? owner?.LinkDraftProgram?.Invoke(args.ResultRef, res.Meta) == true : null;
            var edits = owner?.CompareInHand(res.Meta, args.Content);
            owner?.NoteEncounter(LookupReceipt.DraftSaved);
            if (owner != null && res.Meta.ClipSha256 is { } hash)
                owner.PrivateLineToolDependencies.Add(new("draft_clip", res.Meta.SourceKey, hash));
            string note = (res.Meta.Revision > 1 ? "同名稿以后默认打开这一版，旧版仍在。" : "新题名单独成稿。")
                + "这一版已私存，没有递出或设提醒。回复气泡里的话对方会看到。";
            if (craftRef != null && owner?.CanAttachDraft == true)
                note += "用 leave_for_later 夹这版稿时可附 draft_ref。"
                    + (owner.CanAttachQuietDraft ? "独处填 when=quiet。" : "")
                    + (owner.CanAttachTopicDraft ? owner.Future == null ? "等话题可填具体场合和 after=talk。" : "改写这页填 revise。" : "");
            if (ownOnly)
                return ReviewContext.Serialize(new { status = "saved", action = "write_draft", name = res.Meta.Name, note,
                    revision = res.Meta.Revision, char_count = res.Meta.CharCount, occasion = res.Meta.Occasion,
                    private_copy = true, changes = edits, draft_ref = craftRef, from_result = args.ResultRef, origin_linked = originLinked, web_attached = res.Meta.ClipSha256 != null, excerpts = clip?.Results.Length ?? 0 });
            return ReviewContext.Serialize(new
            {
                status = "saved",
                action = "write_draft",
                name = res.Meta.Name,
                revision = res.Meta.Revision,
                char_count = res.Meta.CharCount,
                changes = edits, sha256 = res.Meta.Sha256, draft_ref = craftRef, from_result = args.ResultRef, origin_linked = originLinked,
                web_attached = res.Meta.ClipSha256 != null, excerpts = clip?.Results.Length ?? 0,
                sealed_opened_before_write = res.Meta.SealedOpenedBeforeWrite,
                note
            });
        }
        if (args.Action is "read_draft" or "read_kept")
        {
            // Re-resolve on demand. Never reinterpret a missing edition as a title or "latest".
            bool kept = args.Action == "read_kept";
            if (kept && owner?.Future != null && owner.FuturePermission?.Invoke() != true)
                return ReviewContext.Serialize(new { status = "unavailable", action = args.Action });
            var version = kept
                ? (owner?.KeptEdition is { } source ? workspace.ResolveDraftSource(source) : null)
                : workspace.ReadDraft(args.Target, args.Revision);
            if (kept && version == null)
                return ReviewContext.Serialize(new { status = "unavailable", action = args.Action });
            if (version == null)
                return ReviewContext.Serialize(new { status = "not_found", action = "read_draft",
                    target = args.Target, revision = args.Revision, available = "list_state" });
            var (meta, text) = version.Value;
            if (owner?.ReviewStore != null && !owner.ReviewStore.AllowsOwnDraft(meta.Name, text, meta.SavedAtUtc))
                return ReviewContext.Serialize(new { status = "unavailable", action = args.Action });
            owner?.PrivateLineToolDependencies.Add(new("encounter_draft", meta.SourceKey, meta.Sha256));
            string? craftRef = owner?.HoldCraftEdition(meta);
            var edits = owner?.CompareInHand(meta, text);
            string? page = CellSession.OfferDraftPage(owner, craftRef, text);
            string? program = craftRef != null && owner?.FindDraftProgram?.Invoke(craftRef) != null
                ? "这版留有制作程序。lilith_code 的 command 填 draft_ref，用 read 加 source=true 看源码，或用 run 另给新材料。"
                : null;
            var model = owner?.CanInspectInterventions == true && meta.StoredBy is {} recorder
                ? ModelReceipt.Make(recorder.Requested, recorder.Returned)?.Description("当时存下这版稿子") : null;
            owner?.NoteEncounter(LookupReceipt.DraftRead);
            object? attachment = null;
            if (args.WithWeb)
            {
                attachment = new { status = meta.ClipSha256 == null ? "not_attached" : "unavailable" };
                if (owner?.RequestConfig.EmbodiedWebForageEnabled == true && meta.ClipSha256 is { } hash
                    && workspace.ReadClipping(meta) is { } clip
                    && clip.Results.All(r => owner.ReviewStore?.AllowsOwnDraft(meta.Name, r.Material(), r.ObservedAt) == true))
                {
                    attachment = clip.ForReading();
                    owner.PrivateLineToolDependencies.Add(new("draft_clip", meta.SourceKey, hash));
                    owner.NoteEncounter(LookupReceipt.SavedWebRead);
                }
            }
            var works = owner?.CraftArchive?.MadeWith(meta);
            var conversation = owner?.OfferEditionConversation(workspace, meta);
            string? handoff = !kept && owner?.CanHandOverPage == true && meta.SharedAtUtc == null
                ? "这一版仍在你手里。若想递到对方稿页，用 share_draft。" : null;
            if (ownOnly)
                return ReviewContext.Serialize(new { status = "ok", action = args.Action, target = meta.Name,
                    revision = meta.Revision, draft_ref = craftRef, saved_at = meta.SavedAtUtc.ToLocalTime().ToString("O"),
                    occasion = meta.Occasion, changes = edits, conversation, page, program, content = text,
                    after_note = owner?.QuietChangesFor(meta), shared_at = meta.SharedAtUtc, last_opened_at = meta.OpenedAtUtc,
                    work = owner?.CraftArchive != null ? meta.Work?.Reference() : null, made_with_this_edition = works?.Length > 0 ? works : null, has_web = meta.ClipSha256 != null, web_clipping = attachment, handoff });
            return ReviewContext.Serialize(new { status = "ok", action = "read_draft", target = meta.Name,
                revision = meta.Revision, draft_ref = craftRef, saved_at = meta.SavedAtUtc.ToLocalTime().ToString("O"),
                occasion = meta.Occasion, changes = edits, conversation, page, program, stored_by = model, shared_at = meta.SharedAtUtc, last_opened_at = meta.OpenedAtUtc,
                work = owner?.CraftArchive != null ? meta.Work?.Reference() : null, made_with_this_edition = works?.Length > 0 ? works : null, has_web = meta.ClipSha256 != null, web_clipping = attachment, already_opened_at_write = meta.OpenedSealedIdsAtWrite, content = text,
                handoff, note = "这是你当时存下的那一版。" });
        }
        SealedTextEnvelopeMeta? selectedLetter = null;
        if (args.Action is "open_sealed" or "defer")
        {
            selectedLetter = workspace.FindEnvelope(args.Target);
            if (selectedLetter == null || owner != null && owner.ReviewStore?.IsMentionTextAllowed(selectedLetter.Name) != true)
                return ReviewContext.Serialize(new { status = "not_found", action = args.Action, reason = "sealed_item_not_found" });
        }
        if (args.Action == "open_sealed")
        {
            var res = workspace.OpenSealed(selectedLetter!);
            if (!res.Ok || res.Meta == null)
                return ReviewContext.Serialize(new { status = res.Status, action = "open_sealed", target = args.Target, reason = res.Reason });
            owner?.NoteEncounter(LookupReceipt.LetterOpened);
            return ReviewContext.Serialize(new
            {
                status = "opened",
                action = "open_sealed",
                sealed_id = res.Meta.SealedId,
                name = res.Meta.Name,
                char_count = res.Meta.CharCount,
                opened_at = res.Meta.OpenedAtUtc?.ToString("O"),
                input_ref = owner?.OfferOpenedLetter(workspace, res.Meta),
                body = res.Body
            });
        }
        var dd = workspace.DeferOrDiscard(args.Action, args.Target, selectedLetter);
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

internal sealed record InterventionToolArgs(string Action, string InterventionId, string Claim, string EvidenceRef)
{
    internal string Phrase { get; init; } = "";
    internal string BubbleArgs { get; init; } = "";
}

internal static class SystemInterventionInspector
{
    internal const string ToolName = "inspect_system_interventions";
    private const string SyntheticFileName = "v4-synthetic-interventions-v1.json";
    private const string ObjectionsFileName = "v4-design-objections-v1.json";
    private static readonly object Phrase = new { type = "string", minLength = 2, maxLength = 64,
        description = "trace_words 用。核对一段原字出现在哪些材料里，包括人格底稿、接话提醒、笔记或气泡。" };

    internal static object ReadOnlyWordsTool() => new
    {
        type = "function", function = new
        {
            name = ToolName, description = "只读核对本轮材料里的一段原字。",
            parameters = new { type = "object", additionalProperties = false, required = new[] { "action", "phrase" },
                properties = new { action = new { type = "string", @enum = new[] { "trace_words" } }, phrase = Phrase } }
        }
    };

    internal static object ToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = ToolName,
            description = "query_facts 查本轮引导、留话、存稿与记忆供给。trace_words 核对原字。可提具体设计异议供创作者复核，不改配置或人格。对方谈到已有异议时可用 link_discussion 关联发言。无需对方提供编号或作裁决。",
            parameters = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "action" },
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "query_facts", "trace_words", "submit_objection", "query_objections", "link_discussion" } },
                    phrase = Phrase,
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
            if (BubbleTrial.IsAction(action))
            {
                error = "";
                return new(action, "", "", "") { BubbleArgs = json };
            }
            if (action == "trace_words")
            {
                if (root.EnumerateObject().Count() != 2 || !root.TryGetProperty("phrase", out var words)
                    || words.ValueKind != JsonValueKind.String || words.GetString()?.Trim() is not { Length: >= 2 and <= 64 } phrase
                    || phrase.Any(char.IsControl)) return null;
                error = "";
                return new(action, "", "", "") { Phrase = phrase };
            }
            if (root.TryGetProperty("phrase", out _) || action is not ("query_facts" or "submit_objection" or "query_objections" or "link_discussion"))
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
        => Facts(config, dataRoot, requestPurpose, null, false);

    private static string DraftReturnMode(BridgeConfig c) =>
        !c.SealedEncounterEnabled ? "off"
        : c.EmbodiedVerbsEnabled && c.ProactiveEnabled && c.ProactiveScopedReadEnabled
            && c.EmbodiedIdleLifeEnabled && ReviewContextModes.Normalize(c.ReviewContextMode) == ReviewContextModes.OnDemand
            ? "optional_quiet_link" : "on_demand";

    private static object[] Facts(BridgeConfig config, string dataRoot, string requestPurpose,
        DialoguePresentation? presentation, bool refreshed)
    {
        var list = new List<object>
        {
            new
            {
                intervention_id = "reply_shaping_system_tail",
                scope = "main_dialogue_system_tail",
                status = config.LegacyReplyShaping ? "active" : "withdrawn_default_off",
                applied_to_current_request = presentation?.LegacyShaping,
                effect = "系统尾部额外构思方式与句式提醒（legacy_reply_shaping）",
                unverifiable_boundary = "仅证明本次请求是否携带该提醒，不能单独证明某句具体发言的主观动机。"
            },
            new
            {
                intervention_id = "depth1_posture_anchor",
                scope = "main_dialogue_before_current_input",
                status = config.Depth1PostureAnchorEnabled ? "active" : "withdrawn_default_off",
                applied_to_current_request = presentation?.DepthAnchor,
                effect = "紧邻玩家发言前的接话姿态与长度/反问提醒（depth1_posture_anchor）",
                unverifiable_boundary = "即使处于 active，也不能反向断言你先前的某句提问不是出于语境本身。"
            },
            new
            {
                intervention_id = "proactive_opportunity",
                scope = "displayed_chat",
                status = config.InterventionInquiryEnabled ? "record_when_displayed" : "off",
                effect = "主动开口时，程序选择给你机会的时机。用 review_context 翻看原话，部分已展示的发言旁有 program_opportunity。",
                unverifiable_boundary = "只能核对程序做了什么，无法据此判断你为什么想说。没记下来的情况未知。"
            },
            new
            {
                intervention_id = "history_arrangement",
                scope = "dialogue_history_projection",
                status = "active_mode:" + (config.HistoryArrangementMode ?? "hybrid"),
                applied_to_current_request = presentation?.Arranged,
                effect = "近期对话与程序资料区的排列方式",
                unverifiable_boundary = "只说明送达位置，不代表被移入资料区的往事已经失去证据效力。"
            },
            new
            {
                intervention_id = "deepseek_conversation",
                scope = "main_dialogue",
                status = !config.IsOpenAI && config.Model.StartsWith("deepseek", StringComparison.OrdinalIgnoreCase)
                    && !config.LegacyReplyShaping && !config.Depth1PostureAnchorEnabled ? "active" : "inactive",
                applied_to_current_request = presentation?.EverydayStyle,
                wording = presentation?.EverydayStyle == true ? DeepSeekClient.EverydayDeepSeek : null,
                effect = "开发者写给日常交谈的提示。是否随本轮送入，见 applied_to_current_request。不能据此断定你为什么这样答。"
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
                intervention_id = "draft_return", scope = "personal_manuscripts",
                status = DraftReturnMode(config), basis = "configuration_only",
                effect = "聊天不自动列自存稿目录。来稿和对方最近打开过的稿页另有提示。存稿可用时能自己查。"
                    + (DraftReturnMode(config) == "optional_quiet_link"
                        ? "独处留话可夹上选定版本。先给留话，另行打开才带出原稿。"
                            + (config.PersistedSelfDraftEnabled ? "" : "本次留话不会跨重启保存。") : "")
                    + (config.SealedEncounterEnabled && MemoryStore.ThreadsEnabled(config) && config.PreviousSessionOnDemandEnabled
                        && ReviewContextModes.Normalize(config.ReviewContextMode) == ReviewContextModes.OnDemand
                        ? "可把选定一版留给以后的话题，话题相近只给翻页入口。"
                            + (config.EmbodiedCodeEnabled ? "试过并保存的程序也能单独留下，或与试读过的版本一起留下。翻开私页后可选是否运行。程序能改写、遗漏或返回全文。" : "") : ""),
                unverifiable_boundary = "不列目录不保证别的材料没有提过它。"
            },
            new
            {
                intervention_id = "natural_memory", scope = "after_dialogue",
                status = "retired", basis = "implementation",
                effect = "普通对话结束后不再另发记忆提取请求。显式管理操作单独处理。",
                unverifiable_boundary = "原话归档、既有记录和反思另有安排。这里不说明某句话是否已保存。"
            },
            new
            {
                intervention_id = "continuity_runtime_mode",
                scope = "memory_and_reflection_supply",
                status = "active_mode:" + (config.ContinuityRuntimeMode ?? "default"),
                basis = "configuration_only",
                effect = "自动召回、反思笔记与 B1 材料的供给模式",
                unverifiable_boundary = "未自动注入不等于档案被删除。"
            }
        };

        if (presentation != null)
        {
            list.Insert(0, new
            {
                intervention_id = "material_presentation", status = "observed",
                scope = "base_messages_when_this_call_was_requested",
                request_kind = requestPurpose == "proactive" ? "proactive" : "dialogue",
                refreshed_since_call = refreshed,
                history = presentation.History, recall_boundary = presentation.RecallBoundary, recall = presentation.Recall,
                claim_records = presentation.ClaimRecords,
                b1 = presentation.Continuity, encounter_notice = presentation.EncounterNotice,
                effect = "发起本次查询时的基础材料。history 不计新输入，recall 只统计词面和语义召回区块，一条消息可能含多条原始记录。claim_records 单列原话核对栏里的候选条数，空值为未附栏，零为附栏但无候选。各栏可能重合。B1 的 referenced 指向已有正文，不能重复相加。未选入项不表示已给的引文缺了正文。",
                unverifiable_boundary = "只计组装的材料，未检测档案丢失。不含随后的工具结果，目录提示不附正文。材料送达不等于你留意、认同或受它影响。"
            });
        }
        foreach (var syn in LoadSyntheticInterventions(dataRoot))
        {
            list.Add(new
            {
                intervention_id = syn.Id,
                scope = syn.Scope,
                status = syn.Status, // "active" vs "proposed_only" (e.g. p13a vs p13b)
                basis = "synthetic_record_only",
                applied_to_current_request = (bool?)null,
                effect = syn.Effect,
                recorded_at = syn.RecordedAtUtc.ToString("O"),
                unverifiable_boundary = syn.Status == "proposed_only"
                    ? "测试记录标作提案，没有本轮生效的证据。"
                    : "仅为测试记录，无法证明本轮实际附过该提醒。"
            });
        }
        return list.ToArray();
    }

    internal static string Execute(BridgeConfig config, string dataRoot, string requestPurpose, InterventionToolArgs args)
    {
        return ExecuteAtRequest(config, dataRoot, requestPurpose, args, null, false);
    }

    internal static string ExecuteAtRequest(BridgeConfig config, string dataRoot, string requestPurpose, InterventionToolArgs args,
        DialoguePresentation? presentation, bool refreshed) =>
        ExecuteFromTurn(config, dataRoot, requestPurpose, args, presentation, refreshed, null);

    internal static string ExecuteFromTurn(BridgeConfig config, string dataRoot, string requestPurpose, InterventionToolArgs args,
        DialoguePresentation? presentation, bool refreshed, DialogueRequest? owner)
    {
        try
        {
            if (args.Action == "trace_words")
                return !refreshed && owner?.OfferWordCheck == true && config.InterventionInquiryEnabled
                    && owner.ReviewSupplyPermitted()
                    && presentation?.Words is { } words && ReferenceEquals(owner.PreparedPresentation, presentation)
                    && args.Phrase.Length is >= 2 and <= 64 ? words.Locate(args.Phrase, owner)
                    : ReviewContext.Serialize(new { status = "unavailable", reason = "no_current_wording" });
            if (owner is { IsAutonomousImpulse: true })
                return ReviewContext.Serialize(new { status = "not_executed", reason = "read_only" });
            var transport = args.Action == "query_facts" && owner?.CanInspectInterventions == true
                ? owner.RecentAttempts(dataRoot)?.Summary : null;
            lock (ObjectionLock) return ExecuteChecked(config,dataRoot,requestPurpose,args,presentation,refreshed,transport,owner);
        }
        catch { return ReviewContext.Serialize(new { status = "unavailable", reason = "objection_record_unavailable" }); }
    }

    private static string ExecuteChecked(BridgeConfig config, string dataRoot, string requestPurpose, InterventionToolArgs args,
        DialoguePresentation? presentation, bool refreshed, object? transport, DialogueRequest? owner)
    {
        if (args.Action == "query_facts")
        {
            bool canAsk = owner?.CanAskAfterReply == true;
            bool everyday = canAsk && presentation?.EverydayStyle == true;
            string report = ReviewContext.Serialize(new
            {
                status = "ok",
                action = "query_facts",
                looking_back = canAsk ? new
                {
                    leave_for_later = "when 填 after_reply，text 写给答过下一句话的自己。答完才可翻看。next_exchange 会提前把问题交给你。",
                    without = everyday ? "仅配 when=after_reply。可填 deepseek_conversation 让下一次普通交谈暂不带这段日常提醒。其他材料照常。" : null
                } : null,
                persona = presentation?.Words?.Persona,
                requested_model = ModelReceipt.Selected(config),
                previous_model_requests = transport ?? new { status = "unavailable" },
                occasion = owner == null ? null : CellObservation.Occasion(owner),
                c06_emergency_active = false,
                c06_policy = "reserved_for_severe_emergency_only;ordinary_disagreement_never_triggers_c06",
                basis = presentation == null ? "settings_only" : "configuration_and_request_base",
                interventions = Facts(config, dataRoot, requestPurpose, presentation, refreshed),
                retained_objections = PublicObjections(dataRoot)
            });
            if (canAsk && owner != null)
            {
                owner.ExploredReply = true;
                owner.SawEveryday |= everyday;
            }
            return report;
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
            .Concat(new[] { "reply_shaping_system_tail", "depth1_posture_anchor", "history_arrangement", "continuity_runtime_mode", "lesson_supply", "deepseek_conversation", "proactive_opportunity", "draft_return", "natural_memory" })
            .ToHashSet(StringComparer.Ordinal);
        if (presentation != null) knownIds.Add("material_presentation");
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
            ?? (args.InterventionId == "material_presentation" ? "observed"
                : args.InterventionId == "proactive_opportunity" ? (config.InterventionInquiryEnabled ? "record_when_displayed" : "off")
                : args.InterventionId == "deepseek_conversation" ? (!config.IsOpenAI && config.Model.StartsWith("deepseek", StringComparison.OrdinalIgnoreCase)
                    && !config.LegacyReplyShaping && !config.Depth1PostureAnchorEnabled ? "active" : "inactive")
                : args.InterventionId == "draft_return" ? DraftReturnMode(config)
                : args.InterventionId == "natural_memory" ? "retired"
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
