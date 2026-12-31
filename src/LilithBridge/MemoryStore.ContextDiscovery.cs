using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    private static int DiscoveryHitOffset(string text, string query, SemanticRecallCandidate? hit)
    {
        if (hit != null)
        {
            if (hit.CharStart.HasValue) return Math.Clamp(hit.CharStart.Value, 0, text.Length);
            int at = 0;
            for (int n = 0; n < hit.ChunkStart && at < text.Length; n++, at++)
                if (char.IsHighSurrogate(text[at]) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1])) at++;
            return at;
        }
        int exact = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (query.Length > 0 && exact >= 0) return exact;
        foreach (string term in MemorySemantics.MatchingTokens(query).OrderByDescending(t => t.Length).ThenBy(t => t, StringComparer.Ordinal))
        {
            int at = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (at >= 0) return at;
        }
        return 0;
    }
    private static ContextDiscoveryItem DiscoveryExcerpt(ContextDiscoveryItem source, int hit, int chars = ReviewContext.MaxRecordChars)
    {
        string body = source.Body;
        int start = Math.Clamp(hit - chars / 3, 0, Math.Max(0, body.Length - chars));
        if (start > 0 && char.IsLowSurrogate(body[start])) start--;
        int count = Math.Min(chars, body.Length - start);
        if (count > 0 && start + count < body.Length && char.IsHighSurrogate(body[start + count - 1])) count--;
        return source with { Offset = start, Text = body.Substring(start, count) };
    }

    // One opening of the archive. Worker projection and browsing keep their
    // own policies. Only immutable material crosses the worker await. The page
    // still goes through TryUseContextDiscovery at supply time.
    private sealed record ArchiveOpening(string PermissionQuery, BridgeConfig Config)
    {
        public long Stamp;
        public BridgeConfig? Published;
        public IReadOnlyList<GeneratedReplySnapshot>? Replies;
    }

    private IReadOnlyList<GeneratedReplySnapshot> ReadWithArchive(ArchiveOpening opening, CancellationToken token)
    {
        lock (_experienceLock)
        lock (_generatedRepliesLock)
        {
            using var check = BeginSourceValidation();
            var published = ConfigStore.PublishedForInitialExperience;
            var stamp = ContextMutationStamp;
            var index = ReadGeneratedReplyGroups(null, null, token);
            var config = opening.Config;
            var permission = opening.PermissionQuery;
            if (_nativeDialoguePolicy.Value?.Authorization != null
                || !LogicalMessageReadAllowed(permission, config, crossSession: true)
                || !GeneratedConfigAllows(config) || MemorySemantics.DeclinesArchiveRecall(permission)) return index;
            using var select = PreparationTiming.Measure("sem.snap.archive");
            bool shared = _mentionReadPolicy.Value != null && _nativeDialoguePolicy.Value != null;
            using var mention = BeginMentionRequest(permission, true);
            using var native = BeginNativeDialogueRequest(permission, true, config);
            opening.Replies = shared ? index : ReadGeneratedReplyGroups(null, null, token);
            opening.Stamp = stamp;
            opening.Published = published;
            return index;
        }
    }

    internal async Task<(ContextDiscoverySnapshot? Page, string Reason)> OpenArchiveAsync(string owner,
        string permission, string query, BridgeConfig config, ContextDiscoveryOptions options,
        DateTimeOffset deadline, CancellationToken token)
    {
        var opening = new ArchiveOpening(permission, config);
        var semantic = config.SemanticRecallEnabled
            ? await DiscoverCore(owner, 0, options.Meaning(query), SemanticDomain.Events, deadline, token, opening,
                enableGeometry: options.Reading && config.SemanticGeometryEnabled).ConfigureAwait(false)
            : null;
        var page = BuildDiscoveryPage(permission, query, config, semantic, options, token, opening, out var reason);
        return (page, reason);
    }

    // MAIN chooses the search query. Only the actual current player utterance
    // supplies mention/native permissions. Semantic results order qualified
    // candidates; neither that worker nor the automatic judge can veto this path.
    internal ContextDiscoverySnapshot? CaptureContextDiscovery(string permissionQuery, string query,
        BridgeConfig config, SemanticRecallResult? semantic, ContextDiscoveryOptions options,
        CancellationToken token, out string reason)
        => BuildDiscoveryPage(permissionQuery, query, config, semantic, options, token, null, out reason);

    private ContextDiscoverySnapshot? BuildDiscoveryPage(string permissionQuery, string query,
        BridgeConfig config, SemanticRecallResult? semantic, ContextDiscoveryOptions options,
        CancellationToken token, ArchiveOpening? opening, out string reason)
    {
        using var pageTime = PreparationTiming.Measure("archive.total");
        reason = "";
        if (options.Scope is {} invalid && !invalid.Valid) { reason = "invalid_discovery_scope"; return null; }
        lock (_experienceLock)
        lock (_generatedRepliesLock)
        {
            token.ThrowIfCancellationRequested();
            if (!LogicalMessageReadAllowed(permissionQuery, config, crossSession: true))
            { reason = "archive_discovery_not_allowed"; return null; }
            using var mention = BeginMentionRequest(permissionQuery, true);
            using var native = BeginNativeDialogueRequest(permissionQuery, true, config);
            var catalog = PreparationTiming.Run("archive.catalog", CurrentLogicalMessageCatalog);
            var clue = options.Clue == null ? null : catalog.FindByKey(options.Clue.Reference);
            if (options.Clue != null && (clue == null || clue.VersionFingerprint != options.Clue.Version
                || !DialogueRequest.CanLocateVisibleArchiveUnit(clue) || !options.Reading
                || options.Scope != null || options.ExchangeRef != null || options.Cursor.Length != 0
                || config.ReviewMaxRecords < 1 || query.Length == 0 || !clue.Text.Contains(query, StringComparison.Ordinal)))
            { reason = "archive_clue_changed"; return null; }
            var generated = clue != null ? Array.Empty<GeneratedReplySnapshot>() : PreparationTiming.Run("archive.generated", () =>
                opening?.Replies is { } rows && opening.Stamp == ContextMutationStamp
                    && ReferenceEquals(opening.Published, ConfigStore.PublishedForInitialExperience)
                    && GeneratedConfigAllows(config) && Directory.Exists(GeneratedRepliesDirectory)
                    ? rows : GetQualifiedGeneratedReplies(permissionQuery, config));
            var meaning = options.Meaning(query);
            bool semanticValid = SemanticResultMatches(meaning, semantic, SemanticDomain.Events);
            var hits = semanticValid ? semantic!.Candidates.GroupBy(c => c.EventId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(c => c.Score).ToArray(), StringComparer.Ordinal)
                : new Dictionary<string, SemanticRecallCandidate[]>(StringComparer.Ordinal);
            // The player input is already in this request. Do not return it
            // as its own historical evidence. Identical older utterances stay.
            bool IsCurrent(string id) => options.CurrentInputId.Length > 0 && id == options.CurrentInputId;
            LogicalDialogueUnit? SourceQuestion(string id) => !IsCurrent(id) && catalog.FindByEvent(id) is { Role: "user" } source
                && source.SourceSpans.Count == 1 && source.AnchorEventId == id ? source : null;
            // The semantic index sometimes stores only the generated owner.
            // Reuse its rank solely for a verified identical displayed reply.
            var mapped = new Dictionary<string, SemanticRecallCandidate>(StringComparer.Ordinal);
            if (clue != null && semanticValid)
                foreach (var h in semantic!.Candidates.Where(h => h.Kind == "generated_reply").OrderByDescending(h => h.Score))
                    if (DisplayedAnswer(catalog, h, permissionQuery) is { } shown)
                        mapped.TryAdd(shown.Key, h);
            var candidates = catalog.Units.Where(u => u.Role != "user" || !IsCurrent(u.AnchorEventId))
                .Where(u => clue == null || u.Key != clue.Key && !options.Clue!.Ancestors.Contains(u.Key))
                .Select(u => new ContextDiscoveryItem(u.Key, u, null, 0, "", SourceQuestion(u.SourceEventId)))
                .Concat(generated.Select(g => new ContextDiscoveryItem("generated/" + g.Key, null, g, 0, "", SourceQuestion(g.SourceUserId)))).ToArray();
            if (options.Scope is {} scope)
                candidates = candidates.Select(item => item with { ScopeMatch = scope.Match(item, _experienceRecordedTimes) })
                    .Where(item => item.ScopeMatch != null).ToArray();
            SemanticRecallCandidate? Hit(ContextDiscoveryItem item)
            {
                string id = item.Unit is { IsMessage: false } u ? u.AnchorEventId : item.Reference;
                if (!hits.TryGetValue(id, out var matches)) return mapped.GetValueOrDefault(item.Reference);
                return matches.FirstOrDefault(h => item.Unit is {} unit
                    ? unit.IsMessage ? SemanticMessageCandidateMatches(h, unit) : unit.MatchesRaw(h)
                    : h.Kind == "generated_reply" && h.TextHash == SemanticTextHash(item.Body) && h.Version == item.Version);
            }
            var terms = MemorySemantics.MatchingTokens(query);
            if (meaning != query) terms.UnionWith(MemorySemantics.MatchingTokens(meaning));
            var ranked = PreparationTiming.Run("archive.match", () => candidates.Select(item => new
            {
                Item = item, Hit = Hit(item),
                Lexical = MemorySemantics.CompareMatchingTokens(terms, item.Unit?.MatchingTokens ?? item.Generated!.MatchingTokens).Similarity
            }).ToArray());
            // In the conversational tool read by date, a specific clue may
            // open a second part of the same story. The complete union stays
            // pageable. Neither a fixed rank nor a score cuts off the search.
            var order = options.Reading && options.Scope == null
                ? OrderForReading(terms, catalog, ranked.Select(r => (r.Item, r.Hit, r.Lexical)),
                    semanticValid ? semantic : null)
                : null;
            if (order != null && options.ExchangeRef == null && semanticValid && clue == null)
                AnotherWayIn(options.Initial, permissionQuery, terms, catalog, order);
            var lexRanks = order == null ? ranked.OrderByDescending(r => r.Lexical).ThenBy(r => r.Item.Reference, StringComparer.Ordinal)
                .Select((r, i) => (r.Item.Reference, Rank: i + 1)).ToDictionary(r => r.Reference, r => r.Rank, StringComparer.Ordinal) : null;
            var semRanks = order == null ? ranked.Where(r => r.Hit != null).OrderByDescending(r => r.Hit!.Score)
                .ThenBy(r => r.Item.Reference, StringComparer.Ordinal).Select((r, i) => (r.Item.Reference, Rank: i + 1))
                .ToDictionary(r => r.Reference, r => r.Rank, StringComparer.Ordinal) : null;
            var ordered = ranked.OrderByDescending(r => order != null ? order[r.Item.Reference] : 1d / (60 + lexRanks![r.Item.Reference])
                    + (semRanks!.TryGetValue(r.Item.Reference, out int rank) ? 1d / (60 + rank) : 0))
                .ThenBy(r => r.Item.Reference, StringComparer.Ordinal).ToArray();
            // Let at most one pair share the opening page with the strongest
            // individual leads. Both are real, independent rows. Keep their
            // original identity, any better rank and the complete pageable tail.
            if (order != null && options.ExchangeRef == null && clue == null && terms.Count > 0 &&
                !MemorySemantics.IsLowInfoGreetingOrFiller(query))
            {
                var people = ranked.Where(r => r.Item.Unit is { Role: "user" }).ToArray();
                var scores = people.Where(r => r.Hit != null)
                    .ToDictionary(r => r.Item.Reference, r => r.Hit!.Score, StringComparer.Ordinal);
                if (ReadTogether(catalog, terms, people.Select(r => r.Item.Unit!), scores) is {} pair)
                {
                    bool Member(ContextDiscoveryItem row) => row.Unit == pair.First || row.Unit == pair.Second;
                    var tail = ordered.Skip(2);
                    ordered = ordered.Take(2).Concat(tail.Where(row => Member(row.Item)))
                        .Concat(tail.Where(row => !Member(row.Item))).ToArray();
                }
            }
            // This is one voluntary detour. Give exact details (even a single
            // character) a place ahead of approximate matches. Keep alternative
            // origins separate and leave ordinary exhaustive search unchanged.
            if (clue != null)
            {
                bool Exact(ContextDiscoveryItem i) => i.Body.Contains(query, StringComparison.OrdinalIgnoreCase);
                ordered = ordered.Where(r => Exact(r.Item) || r.Lexical > 0 || r.Hit?.Score >= .45)
                    .OrderByDescending(r => Exact(r.Item))
                    .Where(r => DialogueRequest.CanLocateVisibleArchiveUnit(r.Item.Unit!))
                    .Take(Math.Min(ReviewContext.MaxRecords, config.ReviewMaxRecords)).ToArray();
            }
            // An exchange lookup returns one scene, not a browseable archive.
            // If an exact clue occurs only in an unshown attempt, do not let
            // a lower-ranked, unrelated scene stand in for it. Keep ordinary
            // archive_search pageable and unchanged.
            if (options.ExchangeRef != null && query.Length > 0)
            {
                var exact = ordered.Where(row => row.Item.Body.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
                ordered = exact.Length > 0 ? exact : ordered.Where(row => row.Lexical > 0 || row.Hit != null).ToArray();
            }
            // Each immutable logical version already covers its ordered raw
            // event fingerprints. Bind the *additional* mutable inputs of
            // SourceVersion (corrections) and NaturalMemoryContext below.
            // Only the small final page needs actual per-event dependencies.
            string fingerprint = PreparationTiming.Run("archive.identity", () =>
                DiscoveryIdentity(catalog, permissionQuery, meaning == query ? query : JsonSerializer.Serialize(new[]{query,meaning}), ordered.Select(row => row.Item), options.Scope));
            int start = 0;
            if (options.Cursor.Length > 0)
            {
                string[] cursor = options.Cursor.Split(':');
                if (cursor.Length != 2 || cursor[0] != fingerprint || !int.TryParse(cursor[1], out start)
                    || start < 0 || start > ordered.Length)
                { reason = "discovery_cursor_stale_or_invalid"; return null; }
            }
            string semanticStatus = semantic == null ? "not_requested;lexical_available_snapshot"
                : !semanticValid ? (semantic.Unavailable.Length > 0 ? semantic.Unavailable : "semantic_result_scope_or_version_mismatch")
                : semantic.IndexComplete ? "complete_for_worker_snapshot;ordering_only" : "partial_worker_index;lexical_available_snapshot";
            int limit = Math.Clamp(options.PageBytes, ContextDiscoverySnapshot.MinPageBytes, ContextDiscoverySnapshot.MaxPageBytes);
            bool reading = options.Reading && options.Scope == null;
            if (reading) limit = Math.Min(limit, 8192);
            var items = new List<ContextDiscoveryItem>();
            var measuring = LogicalMessagePacket(Array.Empty<LogicalDialogueUnit>(), crossSession: true, writable: false);
            ContextDiscoverySnapshot Packet(bool sizeOnly = false) => new(_root, _sessionId, permissionQuery, query, fingerprint,
                semanticStatus, ordered.Length, start, items.ToArray(),
                sizeOnly ? measuring : LogicalMessagePacket(items.Where(i => i.Unit != null).Select(i => i.Unit!)
                    .Concat(items.Where(i => i.SourceQuestion != null).Select(i => i.SourceQuestion!))
                    .Concat(clue == null ? Array.Empty<LogicalDialogueUnit>() : new[] { clue })
                    .DistinctBy(u => u.Key).ToArray(), crossSession: true, writable: false),
                clue == null && start + items.Count < ordered.Length ? fingerprint + ":" + (start + items.Count) : "", limit,
                _experienceReadFailures + _experienceMalformedRecords + catalog.Omissions.Count, options.Scope)
                { Reading = reading, Clue = options.Clue };
            // Measure the complete prospective bounded page: item metadata can
            // change status/cursor/count widths, so a fixed header reserve is not
            // an exact capacity test. Only this <=64KiB page is serialized here,
            // never the complete archive or the remaining deferred candidates.
            int PageBytesWith(ContextDiscoveryItem candidate)
            {
                items.Add(candidate);
                try{return Encoding.UTF8.GetByteCount(Packet(true).Json);}
                finally{items.RemoveAt(items.Count-1);}
            }
            using var fittingTime = PreparationTiming.Measure("archive.fit");
            for (int at = start; at < ordered.Length && (!reading || items.Count < 12); at++)
            {
                token.ThrowIfCancellationRequested();
                var row = ordered[at];
                int exactClue = clue == null ? -1 : row.Item.Body.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                int hit = exactClue >= 0 ? exactClue : row.Item.ScopeMatch?.Offset ?? DiscoveryHitOffset(row.Item.Body, query, row.Hit);
                var item = DiscoveryExcerpt(row.Item, hit);
                if (config.InterventionInquiryEnabled && UtteranceAttribution.ProgramOpportunity(item.Unit) is {} opportunity)
                    item = item with { ProgramOpportunity = opportunity };
                if (reading && config.InterventionInquiryEnabled && item.Generated?.ReadMetadata.Model is {} model)
                    item = item with { RecordedModel = ModelReceipt.Make(model.Requested,model.Returned) };
                int bytes = PageBytesWith(item);
                if (bytes > limit)
                {
                    if (items.Count > 0) break;
                    // Preserve the candidate when its full original question
                    // cannot fit even on an otherwise empty page. The omission
                    // is typed, exact-located and never presented as continuity.
                    if (item.SourceQuestion != null)
                    {
                        item = item with { SourceQuestionBodyIncluded = false };
                        bytes = PageBytesWith(item);
                    }
                    // A very large identity can reduce excerpt capacity, but
                    // never silently discard this candidate or loop the cursor.
                    for (int chars = 350; chars >= 32 && bytes > limit; chars /= 2)
                    {
                        item = DiscoveryExcerpt(item, hit, chars);
                        bytes = PageBytesWith(item);
                    }
                    if (bytes > limit) { reason = "discovery_page_metadata_exceeds_capacity"; return null; }
                }
                items.Add(item);
            }
            var packet = Packet();
            if (Encoding.UTF8.GetByteCount(packet.Json) > limit)
            { reason = "discovery_page_exceeds_capacity"; return null; }
            return packet;
        }
    }

    private string DiscoveryIdentity(LogicalDialogueCatalog catalog, string permissionQuery, string query,
        IEnumerable<ContextDiscoveryItem> ordered, ContextDiscoveryScope? scope)
    {
        // No text from the ledger is copied to the wire. Raw membership,
        // presentation, current scope and order all invalidate a cursor.
        // Include even inactive corrections just as DayDependency does.
        var corrections = _autonomous.Where(a => a.RequestKind == "correct" && IsAuthoritativeStoredCorrection(a))
            .Select(a => new { a.EventId, a.Revision, a.Text, a.SourceEventIds }).ToArray();
        var revisions = _autonomous.Where(t => t.Kind == NaturalRevisionKind)
            .SelectMany(t => t.SourceEventIds.Append(t.SourceEventId)).Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal).Select(id => catalog.FindByEvent(id)).OfType<LogicalDialogueUnit>()
            .DistinctBy(u => u.Key).SelectMany(u => u.Members)
            .Select(t => new { t.EventId, context = NaturalMemoryContext(t) }).ToArray();
        // Unscoped ordering includes the complete qualified catalog. Scoped
        // pages also bind records outside their filter, as in the full path.
        var basis = new
        {
            root = _root, session = _sessionId, permissionQuery, query,
            schema = ContextRelevanceViewIdentity.Schema, corrections, revisions,
            scope = scope?.Wire(),
            all = scope == null ? null : catalog.Units.Select(u => u.VersionFingerprint),
            ordered = ordered.Select(i => new { i.Reference, i.Version, match = i.ScopeMatch })
        };
        return PortCompat.ToHexString(PortCompat.Sha256(JsonSerializer.SerializeToUtf8Bytes(basis,
            DialogueMaterialEnvelope.DataJson))).ToLowerInvariant();
    }

    internal bool TryUseContextDiscovery(ContextDiscoverySnapshot snapshot, string permissionQuery,
        BridgeConfig config, Func<bool> use)
    {
        lock (_experienceLock)
        lock (_generatedRepliesLock)
        {
            if (snapshot.Root != _root || snapshot.Session != _sessionId || snapshot.PermissionQuery != permissionQuery
                || snapshot.FollowingClue && (config.ReviewMaxRecords < 1 || snapshot.Items.Count > config.ReviewMaxRecords)
                || !LogicalMessageReadAllowed(permissionQuery, config, crossSession: true)) return false;
            using var mention = BeginMentionRequest(permissionQuery, true);
            using var native = BeginNativeDialogueRequest(permissionQuery, true, config);
            foreach (var item in snapshot.Items)
            {
                if (item.RecordedModel != null && !config.InterventionInquiryEnabled) return false;
                if (item.ProgramOpportunity != null && (!config.InterventionInquiryEnabled
                    || item.ProgramOpportunity != UtteranceAttribution.ProgramOpportunity(item.Unit))) return false;
                if (snapshot.Scope != null && snapshot.Scope.Match(item, _experienceRecordedTimes) != item.ScopeMatch) return false;
                if (item.Offset < 0 || item.Offset > item.Body.Length || item.Text.Length > item.Body.Length - item.Offset
                    || item.Body.Substring(item.Offset, item.Text.Length) != item.Text) return false;
                if (item.Generated is {} generated && (GetExactGeneratedReply(generated.Key, permissionQuery, config) is not {} current
                    || current.VersionFingerprint != generated.VersionFingerprint || !QualifyGeneratedReply(generated).Permitted)) return false;
            }
            return TryUseLogicalMessageRead(snapshot.LogicalMessages, permissionQuery, config, use);
        }
    }
}
