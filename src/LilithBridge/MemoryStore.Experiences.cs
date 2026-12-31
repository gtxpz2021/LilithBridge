using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LilithBridge;

/// <summary>
/// A recognized question about past player speech, with the original utterances
/// supplied for source checking. Candidates are possible sources, not
/// evidence of agreement or of who authored a submitted choice.
/// </summary>
internal sealed record ClaimRecallBoundary(bool RequiresSourceCheck, string Claim)
{
    public IReadOnlyList<MemoryTurn> Sources { get; init; } = Array.Empty<MemoryTurn>();
}

internal sealed partial class MemoryStore
{
    private readonly object _experienceLock = new();
    private bool _experienceArchiveEnabled;
    private List<MemoryTurn>? _experienceCache;
    private readonly Dictionary<string, DateTimeOffset?> _experienceRecordedTimes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _experienceExplicitDialogueMetadata = new(StringComparer.Ordinal);
    private int _experienceMalformedRecords;
    private int _experienceReadFailures;
    /// <summary>Earliest time a failed archive write may retry its back-fill.</summary>
    private DateTimeOffset _nextArchiveReconcileAt = DateTimeOffset.MinValue;
    /// <summary>Set while a history record is still missing from the archive.</summary>
    private bool _archiveReconcilePending;
    private string ExperienceDirectory => Path.Combine(_root, "sessions", "experiences-v1");

    private void InitializeExperiences(BridgeConfig config)
    {
        _experienceArchiveEnabled = config.LongTermMemoryEnabled && config.ExperienceArchiveEnabled;
        if (!_experienceArchiveEnabled)
            return;
        try
        {
            Directory.CreateDirectory(ExperienceDirectory);
            string legacyPath = Path.Combine(ExperienceDirectory, "legacy-import.jsonl");
            if (!File.Exists(legacyPath))
            {
                // Old assistant records were written before delivery. Preserve their
                // provenance without admitting them to the verified utterance index.
                var legacy = _history.Select((turn, index) =>
                {
                    MemoryTurn copy = turn.Copy();
                    copy.EventId = "legacy-" + index;
                    copy.SessionId = "legacy-import";
                    copy.Sequence = index + 1;
                    copy.DeliveryState = "legacy_unknown";
                    copy.Origin = "legacy";
                    return JsonSerializer.Serialize(copy);
                });
                string temp = legacyPath + ".tmp";
                File.WriteAllLines(temp, legacy, new UTF8Encoding(false));
                PortCompat.MoveFile(temp, legacyPath, false);
            }
        }
        catch (Exception error)
        {
            _experienceArchiveEnabled = false;
            NativeEventLog.Trace("experience.init_error","mod","system","experience archive unavailable",error.GetType().Name);
        }
    }

    private bool AppendExperience(MemoryTurn turn)
    {
        if (!_experienceArchiveEnabled)
            return false;
        lock (_experienceLock)
        {
            try
            {
                Directory.CreateDirectory(ExperienceDirectory);
                string path = Path.Combine(ExperienceDirectory, "session-" + _sessionId + ".jsonl");
                using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                // Recover only an incomplete trailing write; completed records
                // are newline-delimited and remain intact after an interruption.
                long end = file.Length;
                while (end > 0)
                {
                    file.Position = end - 1;
                    if (file.ReadByte() == '\n')
                        break;
                    end--;
                }
                if (end != file.Length)
                    file.SetLength(end);
                file.Position = end;
                byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(turn) + "\n");
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
                _experienceCache?.Add(turn.Copy());
                InvalidateExperienceValidationView(preserveFingerprints: true);
                _experienceRecordedTimes[turn.EventId] = turn.Timestamp;
                _experienceExplicitDialogueMetadata.Add(turn.EventId);
                return true;
            }
            catch (Exception error)
            {
                NativeEventLog.Trace("experience.save_error", "mod", "system", "experience write failed", error.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// Re-appends history records that never reached the experience archive,
    /// either because a write failed or because a session ended before it could
    /// retry. Idempotent by design: records already archived are skipped by
    /// event id, deleted or suppressed material is never restored, and a
    /// recovered record is only written to the archive — it is not displayed
    /// again, not re-queued and not added to the utterance index.
    /// </summary>
    private bool ReconcileExperienceArchive(string reason)
    {
        if (!_experienceArchiveEnabled)
            return false;
        lock (_experienceLock)
        {
            try
            {
                HashSet<string> archived = ReadExperiences(includeSuppressed: true)
                    .Where(turn => turn.EventId.Length > 0)
                    .Select(turn => turn.EventId)
                    .ToHashSet(StringComparer.Ordinal);
                HashSet<string> suppressed = SuppressedExperienceIds();
                List<MemoryTurn> missing = _history
                    .Where(turn => turn.EventId.Length > 0
                        && turn.DeliveryState is "received" or "delivered"
                        && !archived.Contains(turn.EventId)
                        && !suppressed.Contains(turn.EventId)
                        && !suppressed.Contains(turn.SourceEventId)
                        && !turn.SourceEventIds.Any(suppressed.Contains)
                        && !SuppressedTextMatches(turn.Text))
                    .ToList();
                if (missing.Count == 0)
                    return true;
                int restored = missing.Count(AppendExperience);
                bool complete = restored == missing.Count;
                NativeEventLog.Trace(
                    "experience.reconcile",
                    "mod",
                    "system",
                    "history records restored to the experience archive",
                    "reason=" + reason + ";missing=" + missing.Count + ";restored=" + restored
                    + ";complete=" + complete);
                return complete;
            }
            catch (Exception error)
            {
                NativeEventLog.Trace("experience.reconcile_error", "mod", "system",
                    "experience reconciliation failed", error.GetType().Name);
                return false;
            }
        }
    }

    private List<MemoryTurn> ReadExperiences(bool includeSuppressed = false, bool logErrors = true)
    {
        lock (_experienceLock)
        {
            if (!_experienceArchiveEnabled || !Directory.Exists(ExperienceDirectory)) return new();
            if (_experienceCache == null) LoadExperienceCache(logErrors);
            var view = GetExperienceValidationView();
            HashSet<string>? denied = includeSuppressed ? null : SuppressedExperienceIds();
            return view.Turns.Where(t => denied == null || !denied.Contains(t.EventId)).Select(t => t.Copy()).ToList();
        }
    }

    // Caller holds _experienceLock. Cache records are owned by this store and
    // are never returned by a public reader without Copy().
    private void LoadExperienceCache(bool logErrors = true)
    {
        var result = new List<MemoryTurn>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        _experienceMalformedRecords = 0;
        _experienceReadFailures = 0;
        _experienceRecordedTimes.Clear();
        _experienceExplicitDialogueMetadata.Clear();
        foreach (string path in Directory.EnumerateFiles(ExperienceDirectory, "session-*.jsonl").OrderBy(p => p, StringComparer.Ordinal))
        {
            try
            {
                foreach (string line in File.ReadLines(path))
                {
                    try
                    {
                        using var source = JsonDocument.Parse(line);
                        MemoryTurn? turn = source.RootElement.Deserialize<MemoryTurn>();
                        if (turn != null && (turn.SourceEventIds == null || turn.SourceNoteIds == null
                            || turn.SourceDayIds == null || turn.SourceDependencies == null || turn.ContextDependencies == null || turn.DayCoveredEventIds == null))
                        { _experienceMalformedRecords++; continue; }
                        if (turn == null || turn.SchemaVersion != 1 || string.IsNullOrEmpty(turn.EventId)
                            || turn.DeliveryState is not ("received" or "delivered")
                            || !seen.Add(turn.EventId))
                            continue;
                        result.Add(turn);
                        if (new[] { "Role", "Origin", "Kind", "DeliveryState" }.All(key =>
                            source.RootElement.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String))
                            _experienceExplicitDialogueMetadata.Add(turn.EventId);
                        _experienceRecordedTimes[turn.EventId] = source.RootElement.TryGetProperty("Timestamp", out var time)
                            && time.ValueKind == JsonValueKind.String && time.TryGetDateTimeOffset(out var recorded) ? recorded : null;
                    }
                    catch (JsonException)
                    {
                        _experienceMalformedRecords++;
                        // An incomplete/corrupt record cannot become evidence.
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _experienceReadFailures++;
                if (logErrors) NativeEventLog.Trace("experience.read_error", "mod", "system", "experience read failed", error.Message);
            }
        }
        _experienceCache = result;
        InvalidateExperienceValidationView();
    }

    public bool VerifyUserEvidence(string eventId, string quote)
    {
        if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(quote))
            return false;
        lock (_experienceLock)
        {
            // Avoid copying the entire archive to test one user event. Keep
            // the old Any semantics for duplicate ids in legacy imports.
            if (IsExperienceSuppressed(eventId)) return false;
            var view = GetExperienceValidationView();
            return view.TryGetUnique(eventId, out var turn) ? MatchesUserEvidence(turn, quote)
                : view.HasAmbiguousEventIds && view.Turns.Any(t => t.EventId == eventId && MatchesUserEvidence(t, quote));
        }
    }

    private static bool MatchesUserEvidence(MemoryTurn turn, string quote) =>
        turn.Role == "user" && turn.Origin == "user" && turn.DeliveryState == "received"
        && string.Equals(Clean(turn.Text), Clean(quote), StringComparison.Ordinal);

    public IReadOnlyList<MemoryTurn> GetExperienceCandidates(string? query, int max, IEnumerable<string>? excludedIds = null, bool previousSession = false, string requestedRole = "", string? acceptedBridgeAnchorId = null, string? scoringQueryOverride = null, Action<IReadOnlyList<MemoryTurn>>? onAnchorSelection = null, Action<IReadOnlyList<MemoryTurn>>? onDirectSelection = null)
        => GetContextExperiences(null, query, max, excludedIds, previousSession, requestedRole,
            acceptedBridgeAnchorId, scoringQueryOverride, onAnchorSelection, onDirectSelection);

    internal IReadOnlyList<MemoryTurn> GetContextExperiences(IReadOnlyList<MemoryTurn>? history,
        string? query, int max, IEnumerable<string>? excludedIds = null, bool previousSession = false,
        string requestedRole = "", string? acceptedBridgeAnchorId = null, string? scoringQueryOverride = null,
        Action<IReadOnlyList<MemoryTurn>>? onAnchorSelection = null, Action<IReadOnlyList<MemoryTurn>>? onDirectSelection = null)
        => SelectContextExperiences(history, query, max, 0, excludedIds, previousSession, requestedRole,
            acceptedBridgeAnchorId, scoringQueryOverride, onAnchorSelection, onDirectSelection);

    // Only the live conversation reserves seven more units. Callers with
    // a strict maximum (including tools and offline scoring) retain that cap.
    internal IReadOnlyList<MemoryTurn> GetDialogueExperiences(IReadOnlyList<MemoryTurn>? history,
        string? query, IEnumerable<string> excludedIds, bool previousSession,
        Action<IReadOnlyList<MemoryTurn>>? onAnchorSelection, Action<IReadOnlyList<MemoryTurn>>? onDirectSelection)
        => SelectContextExperiences(history, query, 9, 7, excludedIds, previousSession, "", null, null,
            onAnchorSelection, onDirectSelection);

    private IReadOnlyList<MemoryTurn> GetRelationshipAnchors(string query)
        => SelectContextExperiences(null, query, 6, 0, null, false, "", null, null, null, null, anchorsOnly: true);

    private IReadOnlyList<MemoryTurn> SelectContextExperiences(IReadOnlyList<MemoryTurn>? history,
        string? query, int max, int followUpReserve, IEnumerable<string>? excludedIds, bool previousSession,
        string requestedRole, string? acceptedBridgeAnchorId, string? scoringQueryOverride,
        Action<IReadOnlyList<MemoryTurn>>? onAnchorSelection, Action<IReadOnlyList<MemoryTurn>>? onDirectSelection,
        bool anchorsOnly = false)
    {
        if (max <= 0 || MemorySemantics.DeclinesArchiveRecall(_nativeDialoguePolicy.Value?.Query ?? query))
            return Array.Empty<MemoryTurn>();
        using var _matchPrep = BeginExperienceMatchingPreparation();
        var excluded = new HashSet<string>(excludedIds ?? Array.Empty<string>(), StringComparer.Ordinal);
        var relativeRecall = scoringQueryOverride == null ? MemorySemantics.ParseSpeechRelativeRecall(query) : null;
        string requestedSpeaker = requestedRole.Length > 0 ? requestedRole : relativeRecall?.Speaker ?? MemorySemantics.RequestedHistorySpeaker(query);
        var catalog = GetExperienceLogicalCatalog();
        // The explicit override is for bounded offline scoring comparisons only.
        // Original query and every eligibility filter above remain authoritative.
        ExperienceRecallQuery? recallQuery = scoringQueryOverride == null ? MemorySemantics.ParseExperienceRecallQuery(query) : null;
        string contentQuery = MemorySemantics.ExperienceContentQuery(query);
        bool contentView = scoringQueryOverride == null && contentQuery != (query ?? "");
        string scoringQuery = scoringQueryOverride ?? relativeRecall?.AnchorText ?? recallQuery?.ScoringQuery ?? (contentView ? contentQuery : MemorySemantics.ExperienceScoringQuery(query));
        // The same scope owns anchors, adjacency and linked expansion. Applying
        // it after every eligibility filter cannot grant a withdrawn source.
        string[] identifiers = MemorySemantics.RecallIdentifiers(query);
        string[] literalQuotes = UtteranceAttribution.LiteralQuotes(query);
        var available = new List<LogicalDialogueUnit>(catalog.Units.Count);
        var availableMask = new bool[catalog.Units.Count];
        for (int i = 0; i < catalog.Units.Count; i++)
        {
            var u = catalog.Units[i];
            // The first member is always a source span. Only an excluded
            // first member can require checking the remainder of a reply.
            if ((!excluded.Contains(u.AnchorEventId) || !u.SourceSpans.All(t => excluded.Contains(t.EventId)))
                && (!previousSession || u.SessionId != _sessionId)
                && (relativeRecall != null || requestedSpeaker.Length == 0 || u.Role == requestedSpeaker)
                && LogicalUnitScopeAllowed(u, recallQuery, discoveryTerms: false))
            {
                available.Add(u);
                availableMask[i] = true;
            }
        }
        bool unrestricted = requestedSpeaker.Length == 0 && recallQuery == null
            && identifiers.Length == 0 && literalQuotes.Length == 0;
        var discoverable = unrestricted ? available : available.Where(u =>
            (requestedSpeaker.Length == 0 || u.Role == requestedSpeaker)
            && LogicalUnitScopeAllowed(u, recallQuery, discoveryTerms: true)
            && identifiers.All(id => u.Runs.Any(run => MemorySemantics.ContainsRecallIdentifier(run.Text, id)))
            && literalQuotes.All(u.ContainsExact)).ToList();
        // Reuse tokens only within this candidate pass. Ranking and the ordinary
        // relevance floor use the same overlap; no source permission is cached.
        var scoringTokens = MemorySemantics.MatchingTokens(scoringQuery);
        bool emptyScoringQuery = string.IsNullOrWhiteSpace(scoringQuery);
        bool isExactLookup = relativeRecall != null || literalQuotes.Length > 0 || identifiers.Length > 0
            || recallQuery != null || contentView || acceptedBridgeAnchorId != null;
        // Always build corpus DF across available units so rare content words
        // outrank high-frequency fillers and associative 1-hop bridges have real weights.
        // Only measure tokens actually inspected by the query (and later ~20-30 bridge tokens).
        var documentFrequency = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tokenIndex = catalog.TokenIndex;
        void EnsureDocumentFrequencies(IEnumerable<string> tokensToMeasure, bool[]? matches = null)
        {
            foreach (string token in tokensToMeasure)
            {
                if (!documentFrequency.TryAdd(token, 0)) continue;
                if (!tokenIndex.TryGetValue(token, out int[]? indices)) continue;
                int count = 0;
                foreach (int idx in indices)
                    if (availableMask[idx])
                    {
                        count++;
                        if (matches != null) matches[idx] = true;
                    }
                documentFrequency[token] = count;
            }
        }
        double TokenIdf(string word) => Math.Log((available.Count + 1d) / (documentFrequency.GetValueOrDefault(word) + 1d));
        bool pureFillerQuery = !isExactLookup && !emptyScoringQuery && MemorySemantics.IsLowInfoGreetingOrFiller(scoringQuery);
        bool mentionRecallPolicyActive = _mentionReadPolicy.Value?.Rules.Any(r => r.RecallAllowed) == true;
        // Ordinary direct relevance requires a shared token. Mark its
        // eligible postings during the existing frequency pass, preserving
        // catalog order. Pair, spark and follow-up searches still see the
        // entire eligible set, even when no direct match exists.
        bool[]? matchingRows = unrestricted && !isExactLookup && !mentionRecallPolicyActive
            && !pureFillerQuery && !emptyScoringQuery && scoringTokens.Count > 0
            ? new bool[catalog.Units.Count] : null;
        if (!emptyScoringQuery && scoringTokens.Count > 0 && (!pureFillerQuery || mentionRecallPolicyActive))
            EnsureDocumentFrequencies(scoringTokens, matchingRows);
        double queryIdfSum = scoringTokens.Count == 0 ? 0d : Math.Max(1e-6, scoringTokens.Sum(TokenIdf));
        var scored = new List<(LogicalDialogueUnit Unit, double Score, double WeightedScore, double RelativeScore, int QuoteMatch, bool ExplicitMention, bool IsFiller)>();
        var scoringRows = matchingRows == null ? discoverable : catalog.Units;
        for (int row = 0; row < scoringRows.Count; row++)
        {
            if (matchingRows != null && !matchingRows[row]) continue;
            var unit = scoringRows[row];
            bool explicitMention = mentionRecallPolicyActive && unit.Members.Any(IsExplicitMentionRecall);
            if (pureFillerQuery && !explicitMention)
            {
                bool fillerMatched = recallQuery != null ? recallQuery.MatchesContent(unit.Text)
                    : contentView && MemorySemantics.IsContentRecallMatch(scoringQuery, unit.Text);
                if (fillerMatched)
                    scored.Add((unit, 0d, 0d, 0d, 0, false, true));
                continue;
            }
            int overlap = 0;
            double score = 0d, relativeScore = 0d, weightedScore = 0d;
            // Empty tokens still follow the blank/punctuation, quote and
            // scope rules below; only unnecessary body tokenization stops.
            if (scoringTokens.Count > 0)
            {
                var tokens = unit.MatchingTokens;
                if (tokens.Count > 0)
                {
                    double idfSum = 0d;
                    if (tokens.Count <= scoringTokens.Count)
                    {
                        foreach (string token in tokens)
                        {
                            if (!scoringTokens.Contains(token)) continue;
                            overlap++;
                            double idf = TokenIdf(token);
                            idfSum += idf;
                            if (relativeRecall != null) relativeScore += idf * idf;
                        }
                    }
                    else
                    {
                        foreach (string token in scoringTokens)
                        {
                            if (!tokens.Contains(token)) continue;
                            overlap++;
                            double idf = TokenIdf(token);
                            idfSum += idf;
                            if (relativeRecall != null) relativeScore += idf * idf;
                        }
                    }
                    if (overlap > 0)
                    {
                        double baseDenom = Math.Max(1, Math.Min(tokens.Count, scoringTokens.Count));
                        double excessDocDamp = !isExactLookup && tokens.Count > 36 && tokens.Count > scoringTokens.Count * 2
                            ? Math.Max(0d, Math.Sqrt(tokens.Count) - 6d)
                            : 0d;
                        score = overlap / (baseDenom + excessDocDamp);
                        double rawWeighted = (idfSum / queryIdfSum) * 0.70d + (overlap / (double)Math.Max(1, scoringTokens.Count)) * 0.30d;
                        weightedScore = excessDocDamp > 0d
                            ? rawWeighted / (1d + excessDocDamp / 15d)
                            : rawWeighted;
                    }
                }
            }
            int quoteMatch = 0;
            if (literalQuotes.Length > 0)
                foreach (string q in literalQuotes)
                    if (unit.ContainsExact(q) && q.Length > quoteMatch)
                        quoteMatch = q.Length;
            bool relevant = emptyScoringQuery || (score >= MemorySemantics.MinRecallSimilarity
                && (overlap >= MemorySemantics.MinRecallOverlap || score >= 0.5));
            bool accepted = (recallQuery != null ? recallQuery.MatchesContent(unit.Text) || relevant
                : contentView ? MemorySemantics.IsContentRecallMatch(scoringQuery, unit.Text)
                : relevant) || explicitMention || quoteMatch > 0;
            if (!accepted) continue;
            scored.Add((unit, score, weightedScore, relativeScore, quoteMatch, explicitMention, unit.IsLowInfoFiller));
        }
        bool hasNonFiller = scored.Any(item => !item.IsFiller || item.ExplicitMention || item.QuoteMatch > 0);
        if (!isExactLookup && hasNonFiller)
            scored = scored.Where(item => !item.IsFiller || item.ExplicitMention || item.QuoteMatch > 0).ToList();
        var rawCandidates = scored
            // A broad question about a correction can have several verbatim
            // copies in the archive. Their lexical score must not consume all
            // anchors ahead of an eligible original correction declaration.
            // This is source-form preference, not a judgment that it is true;
            // questions and assistant history remain available and expandable.
            .OrderByDescending(item => item.QuoteMatch)
            .ThenByDescending(item => relativeRecall != null ? (MemorySemantics.ParseSpeechRelativeRecall(item.Unit.Text)==null ? 1 : 0) : recallQuery != null ? recallQuery.SourcePreference(item.Unit.Text) : contentView && MemorySemantics.IsCorrectionDeclaration(item.Unit.Text) ? 2 : 0)
            .ThenBy(item => !isExactLookup && item.IsFiller ? 1 : 0)
            .ThenByDescending(item => relativeRecall != null ? item.RelativeScore : 0d)
            .ThenByDescending(item => isExactLookup ? item.Score : item.WeightedScore)
            .ThenByDescending(item => item.Score)
            .ThenByDescending(item => item.Unit.Timestamp)
            // Independent user submissions retain independent identities even
            // when their wording is identical (including clarifications/retries).
            .Select(item => item.Unit).DistinctBy(unit => unit.Key).ToList();
        bool needDedup = !isExactLookup && rawCandidates.Count > 1;
        var deduped = needDedup ? new List<LogicalDialogueUnit>(Math.Min(rawCandidates.Count, 32)) : rawCandidates;
        var dedupedKeys = new HashSet<string>(StringComparer.Ordinal);
        // The exact-match shortcut must agree with AreNearDuplicateUnits.
        var dedupedComparable = new HashSet<(string Role, string Origin, string? Input, string Text)>();
        int dedupCursor = 0;
        bool IsNearDupInList(List<LogicalDialogueUnit> list, LogicalDialogueUnit candidate)
        {
            foreach (var existing in list)
                if (MemorySemantics.AreNearDuplicateUnits(existing, candidate))
                    return true;
            return false;
        }
        bool AlreadyRepresented(LogicalDialogueUnit unit)
        {
            if (mentionRecallPolicyActive && unit.Members.Any(IsExplicitMentionRecall)) return false;
            string text = unit.ComparableText;
            return text.Length > 0 && (dedupedComparable.Contains((unit.Role, unit.Origin, UtteranceAttribution.SingleInputEvidence(unit.Members), text))
                || IsNearDupInList(deduped, unit));
        }
        bool PullNextDeduped()
        {
            if (!needDedup) return false;
            while (dedupCursor < rawCandidates.Count)
            {
                var unit = rawCandidates[dedupCursor++];
                if (AlreadyRepresented(unit)) continue;
                deduped.Add(unit);
                dedupedKeys.Add(unit.Key);
                if (unit.ComparableText.Length > 0) dedupedComparable.Add((unit.Role, unit.Origin, UtteranceAttribution.SingleInputEvidence(unit.Members), unit.ComparableText));
                return true;
            }
            return false;
        }
        LogicalDialogueUnit? GetDedupedAt(int index)
        {
            while (deduped.Count <= index && PullNextDeduped()) { }
            return index < deduped.Count ? deduped[index] : null;
        }
        // A speech-relative lookup reserves its capacity for one located
        // occurrence and its surrounding exchanges. Alternatives remain readable;
        // this lexical choice is never a proof of uniqueness or factual support.
        int anchorBudget = relativeRecall != null ? 1 : Math.Max(1, max / 3);
        var ranked = new List<LogicalDialogueUnit>();
        if (recallQuery?.CompareVersions == true && anchorBudget >= 2)
        {
            // Reserve one source of each explicit version form before echoes
            // compete for slots. These are wording cues, not certified versions.
            LogicalDialogueUnit? earlier = null;
            if (rawCandidates.Any(t => System.Text.RegularExpressions.Regex.IsMatch(t.Text, "原始|最初|更正前|改正前|原来")))
                for (int i = 0; GetDedupedAt(i) is { } unit; i++)
                    if (System.Text.RegularExpressions.Regex.IsMatch(unit.Text, "原始|最初|更正前|改正前|原来"))
                    { earlier = unit; break; }
            LogicalDialogueUnit? changed = null;
            if (rawCandidates.Any(t => MemorySemantics.IsCorrectionDeclaration(t.Text)))
                for (int i = 0; GetDedupedAt(i) is { } unit; i++)
                    if (MemorySemantics.IsCorrectionDeclaration(unit.Text))
                    { changed = unit; break; }
            if (earlier != null) ranked.Add(earlier);
            if (changed != null && ranked.All(t => t.Key != changed.Key)) ranked.Add(changed);
        }
        bool multipleSessions = false;
        if (!isExactLookup && rawCandidates.Count > 1)
        {
            string firstRawSession = rawCandidates[0].SessionId;
            bool rawHasMultiple = false;
            for (int k = 1; k < rawCandidates.Count; k++)
                if (!string.Equals(rawCandidates[k].SessionId, firstRawSession, StringComparison.Ordinal))
                { rawHasMultiple = true; break; }
            if (rawHasMultiple && GetDedupedAt(0) is { } firstDeduped)
                for (int i = 1; GetDedupedAt(i) is { } unit; i++)
                    if (!string.Equals(unit.SessionId, firstDeduped.SessionId, StringComparison.Ordinal))
                    { multipleSessions = true; break; }
        }
        if (isExactLookup || !multipleSessions)
        {
            var seenRanked = ranked.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
            for (int i = 0; ranked.Count < anchorBudget && GetDedupedAt(i) is { } c; i++)
                if (seenRanked.Add(c.Key))
                    ranked.Add(c);
            if (ranked.Count > anchorBudget) ranked = ranked.Take(anchorBudget).ToList();
        }
        else
        {
            var seenRanked = ranked.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
            var perSessionAnchors = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; ranked.Count < anchorBudget && GetDedupedAt(i) is { } c; i++)
            {
                if (seenRanked.Contains(c.Key)) continue;
                int count = perSessionAnchors.GetValueOrDefault(c.SessionId);
                if (count >= 2)
                {
                    bool otherUnderCap = false;
                    for (int j = i + 1; GetDedupedAt(j) is { } other; j++)
                    {
                        if (!seenRanked.Contains(other.Key)
                            && perSessionAnchors.GetValueOrDefault(other.SessionId) < 2)
                        {
                            otherUnderCap = true;
                            break;
                        }
                    }
                    if (otherUnderCap) continue;
                }
                seenRanked.Add(c.Key);
                ranked.Add(c);
                perSessionAnchors[c.SessionId] = count + 1;
            }
        }
        // Isolated RFC experiment only: the driver owns the decision. MemoryStore
        // validates eligibility and retains ownership of expansion/cap semantics.
        if (acceptedBridgeAnchorId != null)
        {
            LogicalDialogueUnit anchor = available.Single(t => t.Members.Any(m => m.EventId == acceptedBridgeAnchorId));
            if (max != 9 || MemorySemantics.IsRelevantRecall(query, anchor.Text))
                throw new InvalidOperationException("Bridge rescue requires one gate-rejected eligible anchor with the frozen max=9");
            ranked = ranked.Take(2).Append(anchor).ToList();
        }
        // Relationship source matching consumes exactly these members.
        // It never uses the expanded selection or its presentation context.
        if (anchorsOnly) return ranked.SelectMany(t => t.Members).ToList();
        onAnchorSelection?.Invoke(ranked.SelectMany(t => t.Members).ToList());
        // A source-free question does not authorize unrelated recent records.
        // Reserve every ranked anchor before allocating adjacency/link budget.
        bool reserveSparkSlot = !isExactLookup && max >= 6 && !pureFillerQuery && !emptyScoringQuery && ranked.Count > 0;
        int directFillCap = reserveSparkSlot ? Math.Max(1, max - 1) : max;
        var ordered = ranked.ToList();
        var selected = new HashSet<string>(ranked.Select(t => t.Key), StringComparer.Ordinal);
        // Near-duplicate diversity is useful for ranking, but small edits can
        // matter. Spend at most one ordinary expansion slot on another direct
        // match. Keep explicit source links, the anchors and the spark budget.
        var alternate = needDedup && !emptyScoringQuery && !pureFillerQuery && ordered.Count < directFillCap
            ? AlternateWording(ranked, rawCandidates) : null;
        bool pairOnly = false;
        // A pair can jointly explain a weak match even if neither message
        // passed the single-line threshold. Use ordinary context slots only.
        // Exact/source-constrained searches and explicit alternate wording
        // keep their own priorities. Do not promote neighbours to anchors.
        if (!isExactLookup && !pureFillerQuery && requestedSpeaker.Length == 0 && max >= 6
            && !MemorySemantics.SkipAutomaticRecall(query) && scoringQueryOverride == null)
        {
            var lead = history == null ? null : RepeatedDetail(history, catalog, scoringTokens, discoverable);
            var pair = ReadTogether(catalog, scoringTokens, discoverable, focus: lead);
            var context = pair != null ? new[] { pair.First, pair.Second }
                : lead != null ? new[] { lead } : Array.Empty<LogicalDialogueUnit>();
            var extra = context.Where(u => !selected.Contains(u.Key)).ToArray();
            int reserved = alternate != null && !selected.Contains(alternate.Key) && !extra.Contains(alternate) ? 1 : 0;
            if (ordered.Count + extra.Length + reserved <= directFillCap)
            {
                pairOnly = pair != null && ranked.Count == 0;
                foreach (var unit in extra)
                    if (selected.Add(unit.Key)) ordered.Add(unit);
            }
        }
        foreach (LogicalDialogueUnit anchor in ranked)
        {
            var sameSession = available.Where(t => t.SessionId == anchor.SessionId).OrderBy(t => t.FirstSequence).ToList();
            int at = sameSession.FindIndex(t => t.Key == anchor.Key);
            foreach (int index in new[] { at - 1, at + 1 })
            {
                int adjacentCap = alternate != null && !selected.Contains(alternate.Key) ? directFillCap - 1 : directFillCap;
                if (index >= 0 && index < sameSession.Count && ordered.Count < adjacentCap && selected.Add(sameSession[index].Key))
                    ordered.Add(sameSession[index]);
            }
            var anchorIds = anchor.Members.Select(t => t.EventId).ToHashSet(StringComparer.Ordinal);
            foreach (MemoryTurn current in _autonomous.Where(t => IsActiveLifecycle(t) && t.SourceEventIds.Any(anchorIds.Contains)))
                foreach (string id in current.SourceEventIds)
                    if (ordered.Count < directFillCap && available.FirstOrDefault(t => t.Members.Any(m => m.EventId == id)) is { } linked && selected.Add(linked.Key)) ordered.Add(linked);
        }
        if (alternate != null && ordered.Count < directFillCap && selected.Add(alternate.Key))
            ordered.Add(alternate);
        LogicalDialogueUnit? sparkUnit = null;
        LogicalDialogueUnit[] otherReplies = Array.Empty<LogicalDialogueUnit>();
        int maxBridgeDf = Math.Max(4, available.Count / 14);
        var sparkEventIds = new List<string>();
        if (reserveSparkSlot && ordered.Count < max)
        {
            var directKeys = rawCandidates.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
            var anchorSessions = ranked.Select(a => a.SessionId).ToHashSet(StringComparer.Ordinal);
            var bridgeCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var anchor in ranked)
                foreach (var token in anchor.MatchingTokens)
                    if (!scoringTokens.Contains(token))
                        bridgeCandidates.Add(token);
            EnsureDocumentFrequencies(bridgeCandidates);
            var bridgeTokens = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var token in bridgeCandidates)
            {
                int df = documentFrequency.GetValueOrDefault(token);
                if (df >= 2 && df <= maxBridgeDf)
                    bridgeTokens[token] = TokenIdf(token);
            }
            if (bridgeTokens.Count > 0)
            {
                var bridgeScores = new Dictionary<int, double>();
                foreach (var kv in bridgeTokens)
                {
                    if (!tokenIndex.TryGetValue(kv.Key, out int[]? indices)) continue;
                    foreach (int idx in indices)
                    {
                        if (!availableMask[idx]) continue;
                        bridgeScores[idx] = bridgeScores.GetValueOrDefault(idx) + kv.Value;
                    }
                }
                var bridgeOrdered = bridgeScores.ToList();
                bridgeOrdered.Sort((a, b) => a.Key.CompareTo(b.Key));
                var bridgeMatches = new List<(LogicalDialogueUnit Unit, double BridgeScore, int CrossSession, int Novel)>(bridgeOrdered.Count);
                foreach (var kv in bridgeOrdered)
                {
                    var u = catalog.Units[kv.Key];
                    if (selected.Contains(u.Key)
                        || u.Text.Trim().Length < 8
                        || (requestedSpeaker.Length > 0 && u.Role != requestedSpeaker)
                        || !LogicalUnitScopeAllowed(u, recallQuery, discoveryTerms: true)
                        || u.IsLowInfoFiller)
                        continue;
                    double normBridgeScore = kv.Value / Math.Sqrt(Math.Max(16, u.MatchingTokens.Count));
                    bridgeMatches.Add((
                        u,
                        normBridgeScore,
                        !anchorSessions.Contains(u.SessionId) ? 1 : 0,
                        !directKeys.Contains(u.Key) ? 1 : 0));
                }
                sparkUnit = bridgeMatches
                    .OrderByDescending(x => x.CrossSession)
                    .ThenByDescending(x => x.Novel)
                    .ThenByDescending(x => x.BridgeScore)
                    .ThenByDescending(x => x.Unit.Timestamp)
                    .Select(x => x.Unit)
                    .FirstOrDefault(u => !IsNearDupInList(ordered, u));
                if (sparkUnit != null && selected.Add(sparkUnit.Key))
                {
                    ordered.Add(sparkUnit);
                    sparkEventIds.AddRange(sparkUnit.Members.Select(m => m.EventId));
                    if (history != null && followUpReserve > 0 && requestedSpeaker.Length == 0)
                        otherReplies = bridgeMatches.Where(x => x.CrossSession != 0 && x.Unit.Role == "assistant"
                            && x.Unit != sparkUnit).Select(x => x.Unit).ToArray();
                }
            }
        }
        // Existing anchors and their expansion keep priority; unused slots take
        // the remaining eligible lexical candidates in their original order.
        for (int i = 0; ordered.Count < max && GetDedupedAt(i) is { } candidate; i++)
            if (selected.Add(candidate.Key)
                && (isExactLookup || !IsNearDupInList(ordered, candidate)))
                ordered.Add(candidate);
        var rawCandidateIndex = new Dictionary<string, int>(rawCandidates.Count, StringComparer.Ordinal);
        for (int i = 0; i < rawCandidates.Count; i++) rawCandidateIndex[rawCandidates[i].Key] = i;
        // Advancing the lazy dedup cursor is stateful. Do it in the selected
        // order before restoring the rank order used for direct-hit evidence.
        var directUnits = new List<LogicalDialogueUnit>(ordered.Count);
        foreach (var unit in ordered)
        {
            if (!rawCandidateIndex.TryGetValue(unit.Key, out int rawIdx)
                || unit.Members.Any(m => sparkEventIds.Contains(m.EventId))) continue;
            if (needDedup && unit != alternate && !dedupedKeys.Contains(unit.Key))
            {
                if (rawIdx < 64)
                {
                    while (dedupCursor <= rawIdx && PullNextDeduped()) { }
                    if (!dedupedKeys.Contains(unit.Key)) continue;
                }
                else if (AlreadyRepresented(unit)) continue;
            }
            directUnits.Add(unit);
        }
        var direct = directUnits.OrderBy(t => rawCandidateIndex[t.Key]).SelectMany(t => t.Members).ToArray();
        onDirectSelection?.Invoke(direct);
        var followUp = Array.Empty<LogicalDialogueUnit>();
        // Only the ordinary player-directed reading may fill spare seats.
        // Keep the original anchors, alternate wording, spark and direct
        // ranks exactly as selected; a continuation cannot seed a search.
        if (history != null && ordered.Count < max + followUpReserve && max >= 3 && !isExactLookup && !pureFillerQuery
            && requestedSpeaker.Length == 0 && scoringQueryOverride == null && !MemorySemantics.SkipAutomaticRecall(query))
        {
            var pivots = ranked.Where(u => u.Role == "user").Select(u => u.Key).ToHashSet(StringComparer.Ordinal);
            var present = ordered.Select(u => u.Key).ToHashSet(StringComparer.Ordinal);
            var passage = ordered.Count < max ? ReadThroughReply(catalog, scoringTokens, pivots, present, excluded,
                i => availableMask[i], max - ordered.Count) : Array.Empty<LogicalDialogueUnit>();
            ordered.AddRange(passage);
            if (!previousSession && ordered.Count < max + followUpReserve)
            {
                foreach (var part in passage) present.Add(part.Key);
                followUp = FollowUpCues(history, query, catalog, i => availableMask[i], excluded,
                    present, max + followUpReserve - ordered.Count);
                ordered.AddRange(followUp);
            }
            // Two jointly selected player lines may enclose one complete
            // reply, even with no independent hit. Fill only that gap, after
            // every other choice. It cannot seed a new retrieval or crowd out
            // an independently found semantic message.
            if (pairOnly && present.Count == 2 && ordered.Count < max + followUpReserve)
            {
                var between = ReadThroughReply(catalog, scoringTokens, pivots, present, excluded,
                    i => availableMask[i], 1, closePair: true);
                if (between.Length == 1 && !ordered.Any(u => u.Key == between[0].Key))
                {
                    ordered.Add(between[0]);
                    followUp = followUp.Concat(between).ToArray();
                }
            }
            // A spark arrives after ordinary adjacency was selected. If its
            // exact input still fits, supply it as context only, never as a
            // direct hit or a new search seed. Keep the original spark intact.
            if (followUpReserve > 0 && ordered.Count < max && sparkUnit is { Role: "assistant" }
                && !excluded.Contains(sparkUnit.SourceEventId)
                && !ordered.Any(u => u.AnchorEventId == sparkUnit.SourceEventId)
                && PassageInput(catalog, sparkUnit, excluded, available.Contains) is { } input
                && input.Members[0] is { RequestKind: "input:direct" or "choice:input", PageReference: null, ResultReference: null })
            {
                ordered.Add(input);
                followUp = followUp.Append(input).ToArray();
            }
            // The spark is still free to take a different direction. Among
            // the same candidates an exchange can independently connect both
            // speakers: each uses a detail from the other's earlier line.
            if (otherReplies.Length != 0 && ordered.Count + 2 <= max)
            {
                // A short fragment containing "I" or "you" changes its
                // referent when speakers swap. Don't count it as a shared detail.
                bool Rare(string word) => documentFrequency.TryGetValue(word, out int df)
                    && df >= 2 && df <= maxBridgeDf && B1DiscoveryContent(word)
                    && !(word.Length == 2 && word.Any(c => c is '我' or '你' or '您'));
                foreach (var first in ranked.Where(IsCuePlayer))
                {
                    var answer = ordered.FirstOrDefault(u => selected.Contains(u.Key) && IsPassageReply(first, u));
                    if (answer == null) continue;
                    EnsureDocumentFrequencies(answer.MatchingTokens);
                    // Keep the spark's independent bridge. The return cue
                    // may also be named by the player in today's question.
                    var theirs = first.MatchingTokens.Where(w => !scoringTokens.Contains(w)
                        && Rare(w) && !answer.MatchingTokens.Contains(w)).ToArray();
                    var ours = answer.MatchingTokens.Where(w => Rare(w) && !first.MatchingTokens.Contains(w)).ToArray();
                    if (theirs.Length == 0 || ours.Length == 0) continue;
                    var echo = new List<LogicalDialogueUnit>();
                    foreach (var reply in otherReplies)
                    {
                        if (ordered.Contains(reply) || reply.SessionId == first.SessionId
                            || !theirs.Any(reply.MatchingTokens.Contains)
                            || catalog.FindByEvent(reply.SourceEventId) is not { } player
                            || ordered.Contains(player) || echo.Contains(player) || !ours.Any(player.MatchingTokens.Contains)
                            || !DirectPair(player, reply)) continue;
                        echo.Add(player);
                        echo.Add(reply);
                        if (ordered.Count + echo.Count > max) break;
                    }
                    // Never split a pair or pick a winner among competing readings.
                    if (echo.Count == 0 || ordered.Count + echo.Count > max || !DirectPair(first, answer)) continue;
                    ordered.AddRange(echo);
                    followUp = followUp.Concat(echo).ToArray();
                    break;
                }
                bool DirectPair(LogicalDialogueUnit player, LogicalDialogueUnit reply) =>
                    player.Members[0] is { RequestKind: "input:direct" or "choice:input", PageReference: null, ResultReference: null }
                    && !excluded.Contains(player.AnchorEventId)
                    && PassageInput(catalog, reply, excluded, available.Contains) == player;
            }
        }
        Dictionary<string, string>? queryCues = null;
        if (history != null && followUpReserve > 0 && requestedSpeaker == "assistant" && requestedRole.Length == 0
            && !isExactLookup && !pureFillerQuery && scoringQueryOverride == null
            && !MemorySemantics.SkipAutomaticRecall(query))
        {
            queryCues = new(StringComparer.Ordinal);
            var viaInput = RepliesByQuestion(catalog, query ?? "", excluded, i => availableMask[i],
                max + followUpReserve - ordered.Count, queryCues);
            followUp = viaInput.Where(reply => !ordered.Any(u => u.Key == reply.Key)).ToArray();
            ordered.AddRange(followUp);
        }
        return new LogicalDialogueSelection(ordered.OrderBy(t => t.Timestamp)
            .ThenBy(t => t.SessionId,StringComparer.Ordinal).ThenBy(t => t.FirstSequence),
            direct.Select(t => t.EventId), WithNaturalMemoryContext, sparkEventIds)
        {
            ReplySearchCues = queryCues,
            FollowUpEventIds = followUp.Length == 0 ? Array.Empty<string>()
                : followUp.SelectMany(u => u.SourceSpans).Select(s => s.EventId).ToArray()
        };
    }

    // Matching words choose a message; they never trim the other clauses of
    // that message. Actual permission and explicit source/speaker restrictions
    // remain separate from discovery. Time selects an owned message by an
    // actual member timestamp; every member keeps its own original timestamp.
    private static bool LogicalUnitScopeAllowed(LogicalDialogueUnit unit, ExperienceRecallQuery? scope, bool discoveryTerms)
    {
        if (scope == null) return true;
        if (scope.UnresolvedTime || scope.ExcludedSubjects.Any(unit.ContainsExact)) return false;
        var temporal = new ExperienceRecallQuery { From = scope.From, Until = scope.Until,
            FromMinute = scope.FromMinute, UntilMinute = scope.UntilMinute, UnresolvedTime = scope.UnresolvedTime };
        if (!unit.Members.Any(temporal.AllowsSourceScope)) return false;
        return !discoveryTerms || (scope.Subject.Length == 0 || unit.ContainsExact(scope.Subject))
            && scope.Quotes.All(unit.ContainsExact) && scope.Titles.All(unit.ContainsExact);
    }

    /// <summary>
    /// Full similarity for "does what the player says he once said actually
    /// appear in his own words" — the support bar for the observation line.
    /// </summary>
    public const double PlayerClaimSupportThreshold = 0.5;
    /// <summary>
    /// Lower share that still counts as support when at least two content tokens are
    /// shared, so a paraphrase of something he really said is not read as a gap.
    /// </summary>
    public const double PlayerClaimPartialThreshold = 0.30;

    /// <summary>
    /// Captures original utterances for every recognized claim question.
    /// Read-only: similarity ranks candidates but does not establish support.
    /// </summary>
    public ClaimRecallBoundary CaptureClaimBoundary(string message)
    {
        string claim = MemorySemantics.ExtractPlayerClaim(message);
        if (claim.Length == 0)
            return new ClaimRecallBoundary(false, "");
        // Similarity selects candidates, never establishes semantic support.
        // Retain negations, questions and other-speaker references verbatim so
        // the model can distinguish them from the proposition being checked.
        var tokens = MemorySemantics.MatchingTokens(claim);
        var candidates = ReadExperiences().Where(t => !IsLocalManagementInput(t) && IsMentionAllowed(t)
                && IsNativeSupplyAllowed(t) && t.Role == "user" && t.Origin is "user" or "game"
                && t.DeliveryState == "received" && UtteranceAttribution.GestureKind(t) == null
                && Clean(t.Text) != Clean(message))
            .Select(t => (Turn: t, Score: MemorySemantics.CompareMatchingTokens(ExperienceBodyTokens(t.Text), tokens).Similarity))
            .Where(x => x.Score > 0 && MemorySemantics.PlayerClaimInSpeech(x.Turn.Text).Length == 0)
            .OrderByDescending(x => x.Score).ThenByDescending(x => x.Turn.Timestamp)
            .Take(12).Select(x => x.Turn).ToList();
        return new ClaimRecallBoundary(true, claim) { Sources = candidates.AsReadOnly() };
    }

    internal bool ClaimSourcesCurrent(ClaimRecallBoundary boundary, string query)
    {
        if (boundary.Sources.Count == 0) return true;
        lock (_experienceLock)
        {
            if (!_experienceArchiveEnabled || MemorySemantics.SkipAutomaticRecall(query)) return false;
            using var mention = BeginMentionRequest(query);
            var view = GetExperienceValidationView();
            return boundary.Sources.All(old => view.TryGetUnique(old.EventId, out var current)
                && IsMentionAllowed(current) && IsNativeSupplyAllowed(current) && !HasReviewRetractionFact(current)
                && LogicalDialogueCatalog.RawFingerprint(old) == LogicalDialogueCatalog.RawFingerprint(current));
        }
    }

    /// <summary>
    /// Observation only. How well the player's own archived words support a claim
    /// he says he once made, and how many turns clear the support bar. Read-only:
    /// nothing in the runtime acts on the result; it exists so the frequency of
    /// unsupported claims can be measured in real play before any boundary is
    /// designed (see PRJL-PLAYER-CLAIM-OBSERVATION-20260919.md).
    /// </summary>
    public (double Best, int Matches) MeasurePlayerClaimSupport(string claim, string? excludeText = null)
    {
        double best = 0d;
        int matches = 0;
        if (string.IsNullOrWhiteSpace(claim))
            return (best, matches);
        // The turn that makes the claim is already archived by the time this runs,
        // so without excluding it the claim matched its own sentence and every claim
        // looked supported (found 2026-09-20: "我怕黑" scored 0.67 against the very
        // question that asked about it).
        string exclude = Clean(excludeText ?? "");

        void Consider(IEnumerable<MemoryTurn> turns)
        {
            foreach (MemoryTurn turn in turns)
            {
                if (string.IsNullOrWhiteSpace(turn.Text))
                    continue;
                if (exclude.Length > 0
                    && string.Equals(Clean(turn.Text), exclude, StringComparison.Ordinal))
                    continue;
                // A turn that is itself a claim ("你还记得我说过 X 吗" / "我刚才说过 X 吧")
                // is not a record of him saying X. Without this, asking twice made the
                // claim look supported by the earlier question (found 2026-09-20).
                if (MemorySemantics.PlayerClaimInSpeech(turn.Text).Length > 0)
                    continue;
                double score = MemorySemantics.Similarity(turn.Text, claim);
                if (score > best)
                    best = score;
                // Two shared tokens count as support even when he phrased it
                // differently: "喜欢窦唯的歌的事情" against the real line "其实我也挺喜欢
                // 窦唯的" scores 0.44, and the strict 0.5 bar made her deny a memory she
                // actually had (found in play 2026-09-20, 02:27).
                int overlap = MemorySemantics.MatchingOverlap(turn.Text, claim);
                if (score >= PlayerClaimSupportThreshold
                    || (score >= PlayerClaimPartialThreshold && overlap >= 2))
                    matches++;
            }
        }

        Consider(ReadExperiences().Where(t => t.Role == "user" && !IsLocalManagementInput(t)));
        Consider(GetUserRequestedMemories(claim, 8));
        return (best, matches);
    }

    public static string BuildExperienceContext(IReadOnlyList<MemoryTurn> turns)
    {
        return RenderExperienceBodyView(turns).Block;
    }
}
