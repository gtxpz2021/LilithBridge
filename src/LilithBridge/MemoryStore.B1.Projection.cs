using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Only for the low-overlap fallback: a concrete token present in both a
    // retained explanation and its exact object source may be enough (for
    // example a short object name in a long new description). Common grammar
    // and reasoning words alone do not establish that object identity.
    private static readonly HashSet<string> B1WeakSearchTokens = new(StringComparer.OrdinalIgnoreCase)
    { "没有", "不同", "一个", "这个", "那个", "这些", "那些", "本次", "一次", "描述", "观察", "判断", "条件",
      "可能", "需要", "不能", "可以", "已经", "看到", "看见", "如果", "但是", "因为", "所以", "目前", "现在",
      "仍然", "是否", "不是", "并不", "不足", "认为", "说明", "证据", "线索", "情况", "问题", "状态", "记录",
      "莉莉", "莉丝", "莉莉丝", "lilith",
      "我的", "你的", "他的", "她的", "它的", "我们", "你们", "他们", "她们", "自己",
      "好吧", "好的", "当然", "其实", "觉得", "有点", "非常", "真的", "这里", "那里", "哪里",
      "这样", "那样", "这么", "那么", "怎么", "什么", "是什", "有什", "知道", "还是", "就是", "只是", "都是", "也是",
      "而且", "不过", "可是", "或者", "还有", "然后", "开始", "时候", "地方", "东西", "事情", "看法", "想法", "意见",
      "今晚", "今天", "昨晚", "昨天", "明天", "以后", "以前", "刚才", "一直", "一样", "一起",
      "应该", "好像", "大概", "也许", "或许", "反正", "总之", "果然", "确实", "原来", "本来",
      "不会", "不要", "不用", "不知", "不太", "有些", "很多", "比较", "特别",
      "差不", "不多", "差不多", "又有", "有谁", "谁能", "能知", "谁知", "分明", "里是", "是今", "可没", "没这",
      "我现", "我又", "我想", "我说", "我看", "我觉", "你在", "你说", "你看", "你觉" };
    private B1Packet CaptureB1View(DialogueRequest request, string query, IEnumerable<MemoryTurn> footprint,
        IReadOnlyList<RequestSourceBody>? hostBodies = null,
        IReadOnlyList<RequestSourceBody>? jsonFallbackHostBodies = null,
        bool naturalPresentation = false)
    {
        bool ordinary = !request.IsAutonomousImpulse && request.SharedTurn == null && request.UserEventId.Length > 0
            && !string.IsNullOrWhiteSpace(query) && !MemorySemantics.SkipAutomaticRecall(query)
            && !B1IsExplicitLookup(query) && !MemorySemantics.IsLowInfoGreetingOrFiller(query);
        return BuildB1View(request.Id, request.UserEventId, request.SemanticMaterial?.Result, query, footprint,
            false, null, true, B1ReadQueryPurpose.HistoricalQuery, hostBodies, jsonFallbackHostBodies, naturalPresentation,
            ordinary ? request.ReencounterForB1(naturalPresentation, hostBodies) : null);
    }

    // The ordinary dialogue wrapper supplies the same three scalar values. The
    // read-only caller has no current input, owner, result slot or write contract.
    private B1Packet CaptureB1View(string requestId, string userEventId, SemanticRecallResult? semantic,
        string query, IEnumerable<MemoryTurn> footprint, bool proactiveReadOnly = false, BridgeConfig? config = null, bool includeHistoricalProposals = true, B1ReadQueryPurpose readQueryPurpose = B1ReadQueryPurpose.HistoricalQuery,
        IReadOnlyList<RequestSourceBody>? hostBodies = null, IReadOnlyList<RequestSourceBody>? jsonFallbackHostBodies = null, bool naturalPresentation = false)
        => BuildB1View(requestId, userEventId, semantic, query, footprint, proactiveReadOnly, config,
            includeHistoricalProposals, readQueryPurpose, hostBodies, jsonFallbackHostBodies, naturalPresentation,
            null);

    private B1Packet BuildB1View(string requestId, string userEventId, SemanticRecallResult? semantic,
        string query, IEnumerable<MemoryTurn> footprint, bool proactiveReadOnly, BridgeConfig? config,
        bool includeHistoricalProposals, B1ReadQueryPurpose readQueryPurpose,
        IReadOnlyList<RequestSourceBody>? hostBodies, IReadOnlyList<RequestSourceBody>? jsonFallbackHostBodies,
        bool naturalPresentation, B1Reencounter? ordinary)
    {
        lock (_experienceLock)
        {
            if (!proactiveReadOnly && semantic is { Unavailable.Length: 0 })
                _lastDialogueSemanticRecall = semantic;
            // Only the host shared-object reader treats quotations as document content.
            // Identifiers, relevance, source qualification and full raw query stay unchanged.
            bool MatchScope(B1Entry entry) => SemanticB1QueryScope(query, entry,
                requireLiteralQuotes: !proactiveReadOnly || readQueryPurpose != B1ReadQueryPurpose.SharedObjectContent);
            using var mention = BeginMentionRequest(query, !proactiveReadOnly);
            using var native = BeginNativeDialogueRequest(query, !proactiveReadOnly, config);
            BeginB1Read();
            var doc = proactiveReadOnly ? ReadB1Storage(initializeMissing: false) : LoadB1();
            var supplied = footprint.Where(t => t.EventId.Length > 0).GroupBy(t => t.EventId).Select(g => g.First()).ToList();
            var permissions = proactiveReadOnly ? new List<B1Ref>()
                : supplied.Select(t => new B1Ref(B1Kind(t), t.EventId, B1Hash(t.Text), "permission")).ToList();
            if (doc == null) return new() { ReadQueryPurpose = readQueryPurpose, Id = requestId + "/b1", UserEventId = userEventId,
                Availability = "unavailable", Diagnostic = B1StorageStatus, Footprint = permissions };
            // Exact supply is known; a deictic object is not. Recency and
            // invitation wording never manufacture semantic object bindings.
            var focus = new List<B1Ref>();
            string focusStatus = proactiveReadOnly ? "historical_material_only_not_current_interest"
                : "model_declared_about_required";
            var materials = new List<B1Material>();
            var omitted = new List<B1Omission>();
            var priority = new Dictionary<string, int>(StringComparer.Ordinal);
            void RegisterReplyRuns(MemoryTurn root, IReadOnlyList<MemoryTurn> qualified)
            {
                if (root.SessionId.Length == 0) return;
                // Reuse the proven request/chunk/session/origin projection, then
                // require adjacent archive sequence numbers as well. A gap,
                // unknown identity, or filtered record never becomes a whole reply.
                var rootRef = new B1Ref("utterance", root.EventId, B1Hash(root.Text), "history");
                var sameExchange = qualified.Where(t => t.SessionId == root.SessionId && t.SourceEventId == root.EventId).ToList();
                foreach (var projected in HistoryProjection.Build(sameExchange, int.MaxValue, true, false).Turns)
                {
                    var run = new List<MemoryTurn>();
                    void Publish()
                    {
                        if (run.Count < 2) return;
                        var first = new B1Ref("utterance", run[0].EventId, B1Hash(run[0].Text), "history");
                        foreach (var fragment in run)
                        {
                            string key = "utterance:" + fragment.EventId;
                            int at = materials.FindIndex(m => m.Ref.Key == key);
                            if (at < 0) continue;
                            materials[at] = materials[at] with { ReplyRunFirst = first, ReplyRoot = rootRef };
                        }
                    }
                    foreach (var fragment in projected.Records)
                    {
                        if (run.Count > 0 && fragment.Sequence != run[^1].Sequence + 1)
                        { Publish(); run.Clear(); }
                        run.Add(fragment);
                    }
                    Publish();
                }
            }
            var readingRoots = new List<B1Ref>();
            // Keep the current input and the supplied conversation available
            // for a new reading. A retained idea can also bring its historical
            // source words, independently of the ordinary experience search.
            bool skipArchive = !proactiveReadOnly && MemorySemantics.SkipAutomaticRecall(query);
            bool explicitB1SemanticLookup = !proactiveReadOnly && B1IsExplicitLookup(query);
            bool B1BlockedForView(string version)
            {
                string m = B1ManagementState(doc, version);
                if (m is "suppressed" or "withdrawn" or "deleting" or "deleted") return true;
                if (explicitB1SemanticLookup) return false;
                if (IsB1SettledState(m)) return true;
                // Setting aside the selected revision must not revive an older one.
                // Compare/qualify and independent hypotheses keep their own heads.
                return FindB1(doc, version) is { } entry
                    && doc.Current.TryGetValue(entry.LogicalId, out var head) && head != version
                    && IsB1SettledState(B1ManagementState(doc, head));
            }
            bool Add(B1Ref reference, string role = "context", bool quiet = false, B1Ref? discovery = null, int? order = null)
            {
                if (reference.Kind == "b1" && B1BlockedForView(reference.Version))
                { if (!quiet) omitted.Add(new(reference, "managed_not_for_automatic_supply")); return false; }
                if (proactiveReadOnly) reference = reference with { Purpose = "history" };
                var resolved = ResolveB1(reference, doc, new());
                if (proactiveReadOnly && resolved.Found && !B1ReadOnlyMaterialAllowed(resolved.Material!))
                    resolved = new(false, "permission_denied");
                if (!resolved.Found && reference.Purpose == "current")
                    resolved = ResolveB1(reference with { Purpose = "history" }, doc, new());
                if (!resolved.Found) { if (!quiet) omitted.Add(new(reference, resolved.Reason)); return false; }
                // A retained explanation is not a transcript. Actual display
                // records stay separately resolvable; they need not all be replayed.
                var material = resolved.Material! with { DependencyRole = role, DisplayedReplyFragments = null, DiscoverySource = discovery };
                if (reference.Kind == "utterance" && material.Text.Length >= 600)
                {
                    (int Start, int End)? focusHint = null;
                    if (semantic?.Candidates is { Count: > 0 } semCands)
                    {
                        var hit = semCands.FirstOrDefault(c => c.EventId == reference.Version
                            && c.CharStart.HasValue && c.CharEnd.HasValue && c.CharEnd.Value > c.CharStart.Value);
                        if (hit != null)
                        {
                            int s = Math.Clamp(hit.CharStart!.Value, 0, material.Text.Length);
                            int e = Math.Clamp(hit.CharEnd!.Value, s, material.Text.Length);
                            if (e > s) focusHint = (s, e);
                        }
                    }
                    if (focusHint == null && !string.IsNullOrWhiteSpace(query))
                        focusHint = LocateQueryFocusSpan(material.Text, query);
                    if (focusHint != null)
                        material = material with { EpisodeFocusHint = focusHint };
                }
                int rank = order ?? (role switch { "input" => 0, "original_utterance_candidate" => 10,
                    "judgment_source" => 12, "later_user_correction" => 14, "late_related_user_wording_unbound" => 25,
                    "late_public_reply" => 30, "historical_public_reply" => 45,
                    "related_exchange_user_wording_unbound" => 80, "recent_public_reply" => 90,
                    _ => material.Ref.Kind == "b1"
                        ? (material.State.StartsWith("current_retained", StringComparison.Ordinal)
                            || (material.LogicalId.Length > 0 && doc.Current.GetValueOrDefault(material.LogicalId) == material.Ref.Version)) ? 20 : 40
                        : 60 });
                int prior = materials.FindIndex(m => m.Ref.Key == reference.Key);
                if (prior >= 0)
                {
                    if (rank < priority[reference.Key]) { materials[prior] = material; priority[reference.Key] = rank; }
                    return true;
                }
                priority[reference.Key] = rank;
                materials.Add(material);
                return true;
            }
            void AddCorrections(string oldEvent)
            {
                var changes=B1CorrectingUtterances(oldEvent).ToList();
                // Latest changes first; one source cannot consume every slot.
                foreach (var change in changes.Take(4).Select((id, index) => (id, index)))
                {
                    string correction = change.id;
                    if (!Add(new("utterance", correction, "", "history"), "later_user_correction", order: change.index == 0 ? 14 : 28)) continue;
                    int at = materials.FindIndex(m => m.Ref.Key == "utterance:" + correction);
                    if (at < 0) continue;
                    bool recorded = _autonomous.Any(c => c.RequestKind == "correct" && IsAuthoritativeStoredCorrection(c) && c.SourceEventId == correction
                        && c.SourceEventIds.Contains(oldEvent) && IsActiveLifecycle(c));
                    bool exact=recorded||IsExactReadCorrection(oldEvent,correction);
                    materials[at] = materials[at] with { Relation = recorded ? "user_reported_source_correction"
                        : exact ? "literal_full_source_correction" : "possible_later_wording_unbound",
                        Target = exact ? "utterance:" + oldEvent : "",
                        DependencyRole=exact ? "later_user_correction" : "later_user_wording_candidate",
                        ReadOnlyCorrectionRoot = proactiveReadOnly ? oldEvent : "" };
                }
                if(changes.Count>4&&!omitted.Any(o=>o.Ref.Version==changes[4]))
                    omitted.Add(new(new("utterance",changes[4],"","history"),"older_related_changes_not_expanded;count="+(changes.Count-4)));
            }
            if (!proactiveReadOnly) Add(new("utterance", userEventId, ""), "input", true);
            // Reserve user roots before assistant bubble fragments. A long reply
            // cannot crowd the actual scene description out of the choice set.
            var recentRoots = supplied.Where(t => t.EventId != userEventId && t.Role == "user"
                && t.Origin == "user" && t.DeliveryState == "received").TakeLast(2).ToList();
            var rawDiscovery = proactiveReadOnly && string.IsNullOrWhiteSpace(query)
                ? Array.Empty<MemoryTurn>() : GetB1ExperienceDiscovery(query, userEventId, 2, semantic);
            if (rawDiscovery.Count == 0)
                rawDiscovery = B1ShownDiscoveryFallback(query, userEventId, supplied);
            // Recent chat is already present in the host messages. On an actual
            // archive recall, reserve this finite view for complete old exchanges
            // before duplicating current-session roots and bubble fragments.
            if (rawDiscovery.Count == 0)
                foreach (var recent in recentRoots)
                    Add(new(B1Kind(recent), recent.EventId, B1Hash(recent.Text)), quiet: true);
            var permittedDiscovery = new List<MemoryTurn>();
            foreach (var original in rawDiscovery)
            {
                if (!Add(new("utterance", original.EventId, B1Hash(original.Text), "history"), "original_utterance_candidate")) continue;
                permittedDiscovery.Add(original);
                readingRoots.Add(new("utterance", original.EventId, B1Hash(original.Text), "history"));
                AddCorrections(original.EventId);
            }

            FindB1(doc, "");
            var terms = B1SearchTokens(query);
            var discoveryTerms = terms.Where(B1DiscoveryContent).ToHashSet(StringComparer.Ordinal);
            var ranked = doc.Entries.Where(e => !skipArchive && !B1BlockedForView(e.Version))
                .Select(e => { var tokens = _b1SearchIndex[e.Version]; var objects = _b1SourceSearchIndex[e.Version];
                    int overlap = terms.Count(tokens.Contains), objectOverlap = terms.Count(objects.Contains);
                    double textScore = terms.Count == 0 || tokens.Count == 0 ? 0d
                        : overlap / (double)Math.Max(1, Math.Min(terms.Count, tokens.Count));
                    double objectScore = terms.Count == 0 || objects.Count == 0 ? 0d
                        : objectOverlap / (double)Math.Max(1, Math.Min(terms.Count, objects.Count));
                    var meaning = _b1MeaningSearchIndex[e.Version];
                    int meaningOverlap = terms.Count(meaning.Contains);
                    double meaningScore = terms.Count == 0 || meaning.Count == 0 ? 0d
                        : meaningOverlap / (double)Math.Max(1, Math.Min(terms.Count, meaning.Count));
                    // Conditions describe a thought, not a proved current situation.
                    // Use the existing relevance floor and exact query constraints;
                    // do not lower old body scores or expand footprint-source hints.
                    bool meaningDiscovered = e.Conditions.Length > 0
                        && meaningScore >= MemorySemantics.MinRecallSimilarity
                        && (meaningOverlap >= MemorySemantics.MinRecallOverlap || meaningScore >= 0.5)
                        && MatchScope(e);
                    bool corroborated = discoveryTerms.Any(t => tokens.Contains(t) && objects.Contains(t));
                    var hint = _b1DiscoveryIndex[e.Version]
                        .Select(h => {
                            int hintOverlap = discoveryTerms.Count(h.Tokens.Contains);
                            double hintScore = hintOverlap == 0 ? 0d
                                : hintOverlap / (double)Math.Max(1, Math.Min(discoveryTerms.Count, h.Tokens.Count));
                            // Prevent a single incidental bigram in a long historical paste
                            // from forcing Corroborated discovery, while preserving crisp
                            // 1-token concrete queries on short sources.
                            bool ok = hintOverlap > 0 && hintScore >= MemorySemantics.MinRecallSimilarity
                                && (hintOverlap >= MemorySemantics.MinRecallOverlap
                                    || (discoveryTerms.Count <= 2 && hintScore >= 0.5 && h.Tokens.Count <= 32));
                            return (h.Ref, Overlap:hintOverlap, Score:hintScore, Ok:ok);
                        })
                        .Where(h => h.Ok)
                        .OrderByDescending(h => h.Overlap)
                        .ThenByDescending(h => h.Score)
                        .FirstOrDefault();
                    var directDiscoveredAnchor = !hint.Ok && permittedDiscovery.Count > 0
                        && doc.Current.GetValueOrDefault(e.LogicalId) == e.Version
                        && MatchScope(e)
                        ? permittedDiscovery.FirstOrDefault(u =>
                            e.Packet.UserEventId == u.EventId
                            || e.ObjectAnchors.Any(r => r.Kind == "utterance" && r.Version == u.EventId)
                            || (e.ObjectAnchors.Count == 0 && e.Sources.Any(r => r.Kind == "utterance" && r.Version == u.EventId)))
                        : null;
                    B1Ref? directAnchorRef = directDiscoveredAnchor != null
                        ? new B1Ref("utterance", directDiscoveredAnchor.EventId, B1Hash(directDiscoveredAnchor.Text), "history")
                        : null;
                    bool discovered = hint.Ok || directAnchorRef != null;
                    double discoveredScore = hint.Ok ? Math.Max(MemorySemantics.MinRecallSimilarity, hint.Score)
                        : directAnchorRef != null ? 0.25d : 0d;
                    return (Entry:e, Score:Math.Max(Math.Max(Math.Max(textScore, objectScore),
                            corroborated ? MemorySemantics.MinRecallSimilarity : 0),
                            Math.Max(discoveredScore,
                                meaningDiscovered ? meaningScore : 0)),
                        Overlap:Math.Max(Math.Max(overlap, objectOverlap), meaningDiscovered ? meaningOverlap : 0), Corroborated:corroborated || discovered,
                        Discovery:hint.Ok ? hint.Ref : directAnchorRef); })
                .Where(x => x.Score >= MemorySemantics.MinRecallSimilarity
                    && (x.Corroborated || x.Overlap >= MemorySemantics.MinRecallOverlap || x.Score >= 0.5)).OrderByDescending(x => x.Score)
                .ThenByDescending(x => doc.Current.GetValueOrDefault(x.Entry.LogicalId) == x.Entry.Version)
                .ThenByDescending(x => x.Entry.At).ToList();
            var typed=!skipArchive && SemanticResultMatches(query,semantic,SemanticDomain.B1)&&semantic!.QueryId==requestId
                && B1SemanticDiscoveryPermitted(query, semantic)
                ? semantic.Candidates.Where(c=>c.Kind=="b1" && B1SemanticCandidatePermitted(c, semantic, explicitB1SemanticLookup))
                    .OrderByDescending(c=>c.Score)
                    .Select(c=>c.EventId != null && FindB1(doc,c.EventId) is { } e
                        && c.Version==e.Revision.ToString()&&c.TextHash==SemanticTextHash(B1DiscoveryText(e))
                        && !B1BlockedForView(e.Version)
                        && MatchScope(e) ? e : null)
                    .Where(e=>e!=null).Cast<B1Entry>()
                    .Select(e=>(Entry:e,Score:0d,Overlap:0,Corroborated:false,Discovery:(B1Ref?)null)).ToList()
                : ranked.Take(0).ToList();
            // Separate ranks, bounded union by immutable version identity. Typed
            // hits enter before lexical rejection; ResolveB1 still owns bodies.
            string relatedSeed = "";
            if (proactiveReadOnly)
            {
                // The query lane keeps the ordinary lexical rank and exact query
                // constraints. Eligibility is resolved under the actual false
                // player-directed permission scope, never an empty-query scope.
                // Keep the existing one-family supply budget. Separate ranks compete
                // before permission filtering; vector scores never become lexical scores.
                var related = ranked.Take(1).Concat(typed.Take(8)).Concat(ranked.Skip(1))
                    .DistinctBy(c => c.Entry.Version).Where(c => MatchScope(c.Entry))
                    .Where(c => { var r = ResolveB1(new("b1", c.Entry.Version, "", "history"), doc, new());
                        return r.Found && B1ReadOnlyMaterialAllowed(r.Material!); }).Take(1).ToList();
                relatedSeed = related.FirstOrDefault().Entry?.Version ?? "";
                // One historical idea/question lane, not inferred current desire.
                // Neutral supply rotation across all active retained thoughts without nature bias.
                var proposalNowUtc = DateTimeOffset.UtcNow;
                var proposals = doc.Entries.Where(e => doc.Current.GetValueOrDefault(e.LogicalId) == e.Version
                        && e.Nature is "inference" or "hypothesis" or "question"
                        && !IsB1ManagedInactiveState(B1ManagementState(doc, e.Version))
                        && IsB1ProactiveProposalEligible(e.Version, proposalNowUtc))
                    .OrderBy(e => GetB1ProactiveSuppliedCount(e.Version))
                    .ThenBy(e => B1Hash(requestId + "\n" + e.Version), StringComparer.Ordinal)
                    .ThenBy(e => e.Version, StringComparer.Ordinal)
                    .Select(e => (Entry:e, Score:0d, Overlap:0, Corroborated:false, Discovery:(B1Ref?)null));
                ranked = related.Concat(includeHistoricalProposals ? proposals : proposals.Take(0))
                    .DistinctBy(c => c.Entry.Version).Take(24).ToList();
            }
            else ranked=ranked.Take(1).Concat(typed.Take(8)).Concat(ranked.Skip(1))
                .DistinctBy(x=>x.Entry.Version).Take(24).ToList();
            PreparationTiming.Current?.Value("semantic_b1_candidates",typed.Count);
            PreparationTiming.Current?.Value("semantic_b1_rejected",Math.Max(0,(semantic?.Candidates.Count(c=>c.Kind=="b1")??0)-typed.Count));
            bool anyFound = false; int families = 0; var selectedFamily = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in ranked)
            {
                var seed = candidate.Entry;
                if (selectedFamily.Contains(seed.Version)) continue;
                var seedResolution = ResolveB1(new("b1", seed.Version, "", "history"), doc, new());
                if (!seedResolution.Found) { omitted.Add(new(new("b1", seed.Version, ""), seedResolution.Reason)); continue; }
                if (proactiveReadOnly && !B1ReadOnlyMaterialAllowed(seedResolution.Material!)) continue;
                string familyRole = !proactiveReadOnly ? "context"
                    : seed.Version == relatedSeed ? "opportunity_related_history" : "historical_proposal";
                anyFound = true;
                // Directional links are an index over existing immutable events.
                // Read selection never summarizes or invents a new historical event.
                var connected = new HashSet<string>(StringComparer.Ordinal) { seed.Version };
                if (doc.Current.TryGetValue(seed.LogicalId, out var head)) connected.Add(head);
                bool changed;
                do
                {
                    changed = false;
                    foreach (var e in doc.Entries.Where(e => e.Target.StartsWith("b1:", StringComparison.Ordinal)))
                    {
                        string parent = e.Target[3..];
                        if (connected.Contains(parent)) changed |= connected.Add(e.Version);
                        // Traverse relationship identities to find applicable
                        // sibling qualifications; this does not supply ancestor bodies.
                        if (connected.Contains(e.Version) && FindB1(doc, parent) != null) changed |= connected.Add(parent);
                    }
                } while (changed);
                selectedFamily.UnionWith(connected);
                var events = doc.Entries.Where(e => connected.Contains(e.Version)
                    && !B1BlockedForView(e.Version)).ToList();
                var hasSuccessor = events.Where(e => e.Target.StartsWith("b1:", StringComparison.Ordinal)).Select(e => e.Target[3..]).ToHashSet();
                var leaves = events.Where(e => !hasSuccessor.Contains(e.Version)).OrderByDescending(e => e.At).Take(3).ToList();
                var selected = leaves.Concat(events.Where(e => doc.Current.GetValueOrDefault(e.LogicalId) == e.Version)
                        .OrderByDescending(e => e.At).Take(1)).Append(seed).GroupBy(e => e.Version).Select(g => g.First()).ToList();
                // Latest events are attempted first; inability to fit is explicit,
                // never quietly advertised as successfully using an older current view.
                if (candidate.Discovery != null)
                {
                    Add(candidate.Discovery with { Purpose = "history" }, "original_utterance_candidate");
                    AddCorrections(candidate.Discovery.Version);
                }
                foreach (var e in selected) Add(new("b1", e.Version, ""), familyRole, discovery: candidate.Discovery);
                foreach (var e in selected.Take(3))
                    if (e.Target.StartsWith("b1:", StringComparison.Ordinal)) Add(new("b1", e.Target[3..], "", "history"), familyRole, quiet: true);
                var sourceOwners = selected.Concat(selected.Take(3).Where(e => e.Target.StartsWith("b1:", StringComparison.Ordinal))
                        .Select(e => FindB1(doc, e.Target[3..])).Where(e => e != null).Cast<B1Entry>())
                    .GroupBy(e => e.Version).Select(g => g.First());
                foreach (var e in sourceOwners)
                {
                    var roots = e.ObjectAnchors.Concat(e.Sources.Where(r => r.Kind != "b1"))
                        .GroupBy(r => r.Key).Select(g => g.First()).Take(2).ToList();
                    foreach (var source in roots)
                    {
                        bool sourceReady = Add(source with { Purpose = "history" }, "judgment_source");
                        var original = source.Kind == "utterance" ? B1Turn(source.Kind, source.Version) : null;
                        if (sourceReady && original != null)
                        {
                            if (original.Role == "user") readingRoots.Add(source with { Purpose = "history" });
                            AddCorrections(source.Version);
                        }
                    }
                }
                foreach (var e in events.Where(e => !materials.Any(m => m.Ref.Kind == "b1" && m.Ref.Version == e.Version)))
                    omitted.Add(new(new("b1", e.Version, "", "history"), "history_not_expanded"));
                if (++families >= (proactiveReadOnly && relatedSeed.Length == 0 ? 1 : 2)) break;
            }
            var lateWords = B1LateRelatedWords(readingRoots, query, userEventId, doc);
            foreach (var later in lateWords)
            {
                var reference = new B1Ref("utterance", later.Turn.EventId, B1Hash(later.Turn.Text), "history");
                if (!Add(reference, "late_related_user_wording_unbound", discovery: later.Root)) continue;
                int at = materials.FindIndex(m => m.Ref.Key == reference.Key);
                if (materials[at].DependencyRole == "late_related_user_wording_unbound")
                    materials[at] = materials[at] with { Relation = "possible_later_wording_unbound", Target = "" };
            }
            void AddPublicReply(MemoryTurn original, string role, bool queryRestricted)
            {
                var group = B1OriginalPublicReply(original)
                    .Where(t => !queryRestricted || B1QueryAllowsWord(t, query))
                    .Where(t => !materials.Any(m => m.Ref.Key == "utterance:" + t.EventId)).ToList();
                var qualified = new List<MemoryTurn>();
                foreach (var fragment in group)
                    if (Add(new("utterance", fragment.EventId, B1Hash(fragment.Text), "history"), role,
                        discovery: new("utterance", original.EventId, B1Hash(original.Text), "history")))
                        qualified.Add(fragment);
                RegisterReplyRuns(original, qualified);
            }
            foreach (var later in lateWords) AddPublicReply(later.Turn, "late_public_reply", true);
            // Historical public replies are separate immutable display records,
            // never a reconstructed private reasoning source. Whole groups are
            // attempted after retained judgments but before redundant recent bubbles.
            foreach (var original in permittedDiscovery.OrderBy(t => t.Timestamp))
                AddPublicReply(original, "historical_public_reply", false);
            foreach (var recent in recentRoots)
                Add(new(B1Kind(recent), recent.EventId, B1Hash(recent.Text)), quiet: true);
            // Expand a complete delivered reply group only when it fits. Roots
            // and retained/source versions have priority over bubble count.
            foreach (var root in recentRoots.AsEnumerable().Reverse())
            {
                var reply = supplied.Where(t => t.Role == "assistant" && t.SourceEventId == root.EventId
                    && t.DeliveryState == "delivered" && !materials.Any(m => m.Ref.Version == t.EventId)).ToList();
                foreach (var fragment in reply) Add(new(B1Kind(fragment), fragment.EventId, B1Hash(fragment.Text)), quiet: true);
                foreach (var fragment in reply)
                {
                    string key = B1Kind(fragment) + ":" + fragment.EventId;
                    if (priority.TryGetValue(key, out int rank) && rank == 60)
                    { priority[key] = 90; }
                }
                RegisterReplyRuns(root, reply.Where(t => materials.Any(m => m.Ref.Key == B1Kind(t) + ":" + t.EventId)).ToList());
            }
            foreach (var neighbor in B1RelatedExchangeWords(permittedDiscovery))
                Add(new("utterance", neighbor.EventId, B1Hash(neighbor.Text), "history"), "related_exchange_user_wording_unbound");
            foreach (var candidate in ranked.Where(c => !selectedFamily.Contains(c.Entry.Version)))
                omitted.Add(new(new("b1", candidate.Entry.Version, "", "history"), "candidate_not_expanded"));
            // One local bounded projection. Discovery pool members are not yet
            // supplied and never enter the final permission footprint by search.
            var plan = materials.Select((material, index) => (material, index))
                .OrderBy(x => priority[x.material.Ref.Key]).ThenBy(x => x.index).Select(x => x.material).ToList();
            materials.Clear();
            var packet = new B1Packet { ReadQueryPurpose = readQueryPurpose, Id = requestId + "/b1", UserEventId = userEventId, Materials = materials,
                SemanticAnchors = focus, FocusStatus = focusStatus, Footprint = permissions.Distinct().ToList(),
                Omissions = omitted.Distinct().ToList(), SearchCandidates = ranked.Count,
                SuppliedChars = materials.Sum(m => m.Text.Length), SearchMode = proactiveReadOnly
                    ? "opportunity_related_history_and_request_local_historical_proposal"
                    : "lexical_and_typed_entry_with_related_current_view",
                Diagnostic = ranked.Count == 0 ? permittedDiscovery.Count > 0 ? "source_view_selected" : "not_found"
                    : anyFound ? "view_selected" : "qualification_restricted" };
            if(packet.Diagnostic=="not_found"&&semantic!=null&&(semantic.Unavailable.Length>0||!semantic.IndexComplete))
                packet.Diagnostic="discovery_incomplete";
            B1ProjectionBudget.Select(packet, plan, proactiveReadOnly, hostBodies, jsonFallbackHostBodies, naturalPresentation);
            if (ordinary != null)
            {
                int before = packet.Materials.Count;
                RejoinB1(doc, packet, query, ordinary.Config, ordinary.Quotes, hostBodies, jsonFallbackHostBodies);
                if (ordinary.CanLookUp && before == packet.Materials.Count)
                    RejoinReportedReply(doc, packet, query, ordinary, semantic, hostBodies, jsonFallbackHostBodies);
                if (ordinary.CanLookUp) LocateB1Formation(doc, packet);
            }
            PreparationTiming.Current?.Value("semantic_b1_supplied",materials.Count(m=>m.Ref.Kind=="b1"));
            packet.Footprint.Clear();
            packet.Footprint.AddRange((proactiveReadOnly ? Enumerable.Empty<B1Ref>()
                    : supplied.Select(t => new B1Ref(B1Kind(t), t.EventId, B1Hash(t.Text), "permission")))
                .Concat(materials.Select(m => m.Ref with { Purpose = "permission" })).Distinct());
            B1ProjectionBudget.Trace(packet);
            return packet;
        }
    }

    // This check does not depend on a readable B store. It re-resolves every
    // actual non-B host/review input before a B-disabled ordinary request.
    internal bool B1FallbackInputsPermitted(DialogueRequest request, string query)
        => B1InputsPermitted(request,query,request.B1HostFootprint.Concat(request.ReviewSourceRecords.Values));

    internal bool B1ProtocolInputsPermitted(DialogueRequest request,string query)
        => ReviewRecordsStillPermitted(request.ReviewSourceRecords.Values.ToArray())
            && B1InputsPermitted(request,query,request.ReviewSourceRecords.Values);

    private bool B1InputsPermitted(DialogueRequest request,string query,IEnumerable<MemoryTurn> inputs)
    {
        lock (_experienceLock)
        {
            using var mention = BeginMentionRequest(query);
            using var native = BeginNativeDialogueRequest(query, true);
            BeginB1Read();
            var input = B1Turn("utterance", request.UserEventId);
            if (input == null || input.Role != "user" || input.Origin != "user" || input.DeliveryState != "received"
                || Clean(input.Text) != Clean(query) || !IsMentionAllowed(input) || !IsNativeSupplyAllowed(input)
                || SuppressedExperienceIds().Contains(input.EventId) || SuppressedTextMatches(input.Text, input.Timestamp)) return false;
            return ReviewRecordsCurrentLocked(inputs);
        }
    }

    // A spontaneous read has no player utterance. Only the owning, on-demand
    // read path can use it. Never grant B1 writes, query exceptions or reconsider.
    private bool OrdinaryReviewInputsPermitted(DialogueRequest request)
    {
        if (!request.ScopedParticipationRead || request.ReviewCurrentText.Length != 0
            || request.ReconsiderCalls != 0
            || !ReferenceEquals(request.ReviewStore,this) || request.ReviewSessionIdentity != ReviewSessionIdentity
            || request.ReviewDataRoot != DataPaths.Root() || request.ReviewConfigRoot != request.RequestConfig.DataDirectory)
            return false;
        var records = request.ReviewSourceRecords.Values.ToArray();
        if (!ReviewRecordsStillPermitted(records)) return false;
        lock (_experienceLock)
        {
            BeginB1Read();
            return ReviewRecordsCurrentLocked(records);
        }
    }

    private bool ReviewRecordsCurrentLocked(IEnumerable<MemoryTurn> inputs)
    {
        var records = inputs
            .GroupBy(t => B1Kind(t) + ":" + t.EventId).Select(g => g.First()).ToList();
        var suppressed = SuppressedExperienceIds();
        foreach (var old in records)
        {
            var current = B1Turn(B1Kind(old), old.EventId);
            if (current == null || current.Text != old.Text || current.Revision!=old.Revision
                ||current.LifecycleState!=old.LifecycleState||current.Validity!=old.Validity
                || current.Role!=old.Role || current.Origin!=old.Origin || current.DeliveryState!=old.DeliveryState || suppressed.Contains(current.EventId)
                || suppressed.Contains(current.SourceEventId) || SuppressedTextMatches(current.Text, current.Timestamp)
                || !IsMentionAllowed(current) || !IsNativeSupplyAllowed(current)) return false;
            if (current.SourceEventIds.Any(suppressed.Contains) || current.ContextDependencies.Any(d => !_b1Permission(d))) return false;
            if (B1Kind(current) is "note" or "lesson" or "reading" or "day"
                && !_b1Permission(new(B1Kind(current), current.EventId, ""))) return false;
        }
        return true;
    }

    private static (int Start, int End)? LocateQueryFocusSpan(string text, string query)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(query))
            return null;
        var qTokens = B1SearchTokens(query).Where(B1DiscoveryContent).Where(t => t.Length >= 2).ToArray();
        if (qTokens.Length == 0)
            return null;
        int bestPos = -1;
        int bestDensity = 0;
        foreach (string tok in qTokens)
        {
            int idx = text.IndexOf(tok, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                int winStart = Math.Max(0, idx - 120);
                int winLen = Math.Min(text.Length - winStart, 260);
                string window = text.Substring(winStart, winLen);
                int density = qTokens.Count(qt => window.Contains(qt, StringComparison.OrdinalIgnoreCase));
                if (density > bestDensity)
                {
                    bestDensity = density;
                    bestPos = idx;
                }
                idx = text.IndexOf(tok, idx + tok.Length, StringComparison.OrdinalIgnoreCase);
            }
        }
        if (bestPos < 0)
            return null;
        return (bestPos, Math.Min(text.Length, bestPos + 16));
    }
}
