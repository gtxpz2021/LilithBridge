using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Text;
using System.Net.Http;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed record B1ReflectionWork(string Kind, string OperationId, string DataRoot,
    string OriginalSession, long OriginalGeneration, string InputStamp, string[] WindowIds,
    B1Ref Target, string TargetFingerprint, string[] PermissionIds, string LogicalId,
    B1ReflectionAccepted? Accepted = null, long ControlGeneration = 0)
{
    public PaperRevisionTarget? OfferedPaper { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? EarlierPlayer {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LaterPlayer {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FollowingInput {get;init;}
    // Resolved identity of the optional slot, even when the response didn't cite it.
    // Neither the source text nor the other semantic hits belong in this journal.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public B1Ref? Spark { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MaterialHash { get; init; }
}
internal sealed record B1ReflectionJournal(int Version = 1, bool NormalTurnDue = false,
    string LastLogicalId = "", string LastOperationId = "", string LastOutcome = "",
    B1ReflectionWork? Work = null, Dictionary<string, long>? UsedProgress = null, long UsedModelSerial = 0);

internal sealed partial class MemoryStore
{
    private string B1ReflectionPath => Path.Combine(_root, "v4-b1-reflection-work.json");
    private readonly HashSet<string> _invalidatedB1Reflections = new(StringComparer.Ordinal);
    private SemanticRecallResult? _lastDialogueSemanticRecall;
    internal static bool InvalidatePersistedB1Reflection(string root, string reason)
    {
        if (string.IsNullOrWhiteSpace(root)) return true;
        string journal = Path.Combine(root, "v4-b1-reflection-work.json");
        if (!File.Exists(journal)) return true;
        try
        {
            var state = JsonSerializer.Deserialize<B1ReflectionJournal>(File.ReadAllText(journal));
            if (state == null || state.Version != 1) return false;
            if (state.Work is not {} work) return true;
            string marker = Path.Combine(root, "v4-b1-reflection-invalidated.json");
            File.WriteAllText(marker + ".tmp", JsonSerializer.Serialize(new { operation = work.OperationId, reason }));
            PortCompat.MoveFile(marker + ".tmp", marker, true);
            return true;
        }
        catch { return false; }
    }
    internal bool B1ReflectionWasInvalidated(string operation)
    {
        if (_invalidatedB1Reflections.Contains(operation)) return true;
        string path = Path.Combine(_root, "v4-b1-reflection-invalidated.json");
        if (!File.Exists(path)) return false;
        try
        {
            using var marker = JsonDocument.Parse(File.ReadAllText(path));
            return marker.RootElement.GetProperty("operation").GetString() == operation;
        }
        catch { return true; }
    }
    internal bool InvalidateB1Reflection(string operation, string reason, string originalRoot)
    {
        _invalidatedB1Reflections.Add(operation);
        bool marked = InvalidatePersistedB1Reflection(originalRoot, reason);
        bool ended = originalRoot == _root && EndB1ReflectionWork(operation, "invalidated_" + reason);
        return marked || ended;
    }
    internal B1ReflectionJournal? ReadB1ReflectionJournal()
    {
        lock (_experienceLock)
        {
            if (!File.Exists(B1ReflectionPath)) return new();
            try
            {
                if (new FileInfo(B1ReflectionPath).Length > 131072) return null;
                var state = JsonSerializer.Deserialize<B1ReflectionJournal>(File.ReadAllText(B1ReflectionPath));
                if (state == null || state.Version != 1 || state.LastLogicalId == null || state.LastOutcome == null
                    || state.Work is {} w && (w.Kind != "b1_only_reconsideration" || string.IsNullOrWhiteSpace(w.OperationId)
                        || w.DataRoot != _root || w.WindowIds == null || w.WindowIds.Length == 0
                        || w.Target == null || w.Target.Kind != "b1" || w.PermissionIds == null
                        || w.TargetFingerprint == null || w.InputStamp == null || !state.NormalTurnDue
                        || w.Accepted is {} a && (a.Outcome != "accepted" || a.HttpAttempts != 1
                            || string.IsNullOrWhiteSpace(a.RequestId) || string.IsNullOrWhiteSpace(a.AttemptId)
                            || a.RawContent == null || a.RawContent.Length > 32768))) return null;
                return state;
            }
            catch { return null; }
        }
    }
    private bool WriteB1ReflectionJournal(B1ReflectionJournal state)
    {
        try
        {
            Directory.CreateDirectory(_root);
            string serialized = JsonSerializer.Serialize(state);
            if (Encoding.UTF8.GetByteCount(serialized) > 131072) return false;
            File.WriteAllText(B1ReflectionPath + ".tmp", serialized);
            PortCompat.MoveFile(B1ReflectionPath + ".tmp", B1ReflectionPath, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
    // Session sequence high-water marks, not a hash of the currently permitted
    // set. Deletion, withdrawal, reordering, or the B1 write cannot advance them.
    private Dictionary<string, long> B1ReflectionProgress() => ReadExperiences(includeSuppressed: true)
        .Where(t => t.Role is "user" or "assistant" && t.DeliveryState is "received" or "delivered"
            && t.SessionId.Length > 0 && t.Sequence > 0)
        .GroupBy(t => t.SessionId).ToDictionary(g => g.Key, g => g.Max(t => t.Sequence), StringComparer.Ordinal);
    private bool B1ReflectionProgressAdvanced(B1ReflectionJournal state, ReflectionWindowCursor cursor)
        => state.UsedProgress == null || cursor.ModelRequestVersion > state.UsedModelSerial
            || B1ReflectionProgress().Any(p => p.Value > state.UsedProgress.GetValueOrDefault(p.Key));
    internal bool B1ReflectionOpportunityAlreadyUsed(ReflectionWindowCursor cursor)
    {
        var state = ReadB1ReflectionJournal();
        // A corrupt/unreadable journal pauses new reflection scheduling; a completed
        // B1 pass (NormalTurnDue=true, Work=null) yields the next idle pass to normal
        // 3-chain reflection, which then clears NormalTurnDue and locks UsedProgress.
        return state == null;
    }
    internal bool B1ReflectionMaySelect(ReflectionWindowCursor cursor)
    {
        var state = ReadB1ReflectionJournal();
        return state is { NormalTurnDue: false, Work: null } && B1ReflectionProgressAdvanced(state, cursor);
    }
    internal string B1ReflectionInputStamp() => SemanticTextHash(string.Join("\n", ReadExperiences(includeSuppressed: true)
        .Where(t => t.Role == "user" && t.DeliveryState == "received").Select(t => t.EventId)));

    // FindB1 caches source tokens for the entry list. At startup no earlier
    // read may have populated B1Turn yet. Borrow only while indexing under
    // _experienceLock. Selection still resolves each source with full checks.
    private void IndexReflectionSources(B1Document doc)
    {
        if (doc.Entries.Count == 0 || ReferenceEquals(_b1IndexedEntries, doc.Entries)) return;
        var previousTurns = _b1ReadTurns;
        var previousArchive = _b1BorrowedArchive;
        try
        {
            _b1ReadTurns = B1TurnMap(Enumerable.Empty<MemoryTurn>());
            _b1BorrowedArchive = GetExperienceValidationView();
            FindB1(doc, "");
        }
        finally
        {
            _b1ReadTurns = previousTurns;
            _b1BorrowedArchive = previousArchive;
        }
    }

    internal B1ReconsiderationOwner? SelectB1Reflection(BridgeConfig config, ReflectionPreparation preparation,
        string lastLogicalId)
    {
        if (config.B1CapabilityOwner == null) return null;
        return config.B1CapabilityOwner.WithBoundary(() =>
        {
          lock (_experienceLock)
          {
            var doc = ReadB1Storage(true, initializeMissing: false);
            if (doc == null) return null;
            var window = preparation.Window;
            if (window == null || window.Count == 0)
            {
                // Legacy fallback when no dialogue window is supplied: deterministic rotation over Current heads.
                var candidates = doc.Entries.Where(e => doc.Current.GetValueOrDefault(e.LogicalId) == e.Version
                        && !IsB1ManagedInactiveState(B1ManagementState(doc, e.Version)))
                    .OrderBy(e => string.CompareOrdinal(e.LogicalId, lastLogicalId) <= 0 ? 1 : 0)
                    .ThenBy(e => e.LogicalId, StringComparer.Ordinal).Take(32);
                foreach (var entry in candidates)
                {
                    var captured = CaptureB1Reconsideration(config, preparation.Id,
                        new("b1", entry.Version, "", "history"), preparation.Token);
                    if (captured == null) continue;
                    if (B1ReflectionMaterial(captured).Length <= B1MaterialLimit) return captured;
                    captured.Dispose();
                }
                return null;
            }

            // The player's words and our own formulations have different
            // causal roles. Keep the latter in the actual conversation below,
            // but never seed a fresh match with our gloss of that conversation.
            var userTurns = window.Where(t => t.Role == "user" && t.Origin == "user" && t.DeliveryState == "received"
                && !string.IsNullOrWhiteSpace(t.Text)).ToList();
            if (userTurns.Count == 0) return null;
            var windowEventIds = window.Select(t => t.EventId).ToHashSet(StringComparer.Ordinal);
            string userQuery = string.Join(" ", userTurns.Select(t => t.Text));

            // 2. Dual-lane association search (lexical + Conditions meaning + semantic)
            //    and mandatory resolution to each family's latest Current head (.43 R-01).
            IndexReflectionSources(doc);
            var userDiscoveryTerms = B1SearchTokens(userQuery).Where(B1DiscoveryContent).ToHashSet(StringComparer.Ordinal);
            bool allFiller = userTurns.All(t => MemorySemantics.IsLowInfoGreetingOrFiller(t.Text));
            var semantic = preparation.SemanticResult;
            if (semantic != null && !userTurns.Any(t => SemanticTextHash(t.Text) == semantic.QueryHash)
                && SemanticTextHash(userQuery) != semantic.QueryHash) semantic = null;
            if (semantic == null && _lastDialogueSemanticRecall is { Unavailable.Length: 0 } cached
                && userTurns.Any(t => SemanticTextHash(t.Text) == cached.QueryHash))
                semantic = cached;
            if (allFiller && userDiscoveryTerms.Count < 2 && semantic == null)
            {
                NativeEventLog.Trace("b1.retrospective.salience_skipped", "mod", "system", "B1 reflection skipped by salience gate",
                    "operation=" + preparation.Id + ";user_turns=" + userTurns.Count + ";content_tokens=" + userDiscoveryTerms.Count);
                return null;
            }
            var semanticScores = new Dictionary<string, double>(StringComparer.Ordinal);
            if (semantic != null)
            {
                foreach (var c in semantic.Candidates.Where(c => c.Kind == "b1"
                    && c.Score >= MinB1SemanticScore
                    && ((c.DomainRank > 0 ? c.DomainRank : c.Rank) <= 0
                        || (c.DomainRank > 0 ? c.DomainRank : c.Rank) <= MaxB1SemanticGlobalRank)))
                {
                    if (!semanticScores.TryGetValue(c.EventId, out double prev) || c.Score > prev)
                        semanticScores[c.EventId] = c.Score;
                }
            }

            var familyBest = new Dictionary<string, (B1Entry Head, double Score, string Channel)>(StringComparer.Ordinal);
            foreach (var e in doc.Entries)
            {
                if (IsB1ManagedInactiveState(B1ManagementState(doc, e.Version))) continue;
                // Always resolve to the family's current head and exclude B1 families created inside this very window
                if (!doc.Current.TryGetValue(e.LogicalId, out string? headVersion) || string.IsNullOrEmpty(headVersion)) continue;
                var head = FindB1(doc, headVersion);
                if (head == null || head.Packet.SearchMode==AnotherReadingMode || windowEventIds.Contains(head.Packet.UserEventId)
                    || userTurns.All(turn => head.Sources.Any(r => r.Kind == "utterance" && r.Version == turn.EventId))
                    || IsB1ManagedInactiveState(B1ManagementState(doc, head.Version))) continue;

                var tokens = _b1SearchIndex[e.Version];
                var meaning = _b1MeaningSearchIndex[e.Version];
                var objects = _b1SourceSearchIndex[e.Version];
                int userTextOverlap = userDiscoveryTerms.Count(tokens.Contains);
                int userMeaningOverlap = userDiscoveryTerms.Count(meaning.Contains);
                int userObjOverlap = userDiscoveryTerms.Count(objects.Contains);
                int textOverlap = userTextOverlap;
                int meaningOverlap = userMeaningOverlap;
                int objOverlap = userObjOverlap;
                static double UserLexScore(int overlap, int userCount, int docCount)
                {
                    if (overlap <= 0 || userCount <= 0 || docCount <= 0) return 0d;
                    double minSide = Math.Min(userCount, docCount);
                    double docDamp = docCount > 36 && docCount > userCount * 2
                        ? Math.Sqrt(docCount) - 6d : 0d;
                    return Math.Min(1d, overlap / Math.Max(3d, minSide + docDamp));
                }
                static double OchiaiScore(int overlap, int queryCount, int docCount)
                {
                    if (overlap <= 0 || queryCount <= 0 || docCount <= 0) return 0d;
                    double denom = Math.Max(4d, Math.Sqrt((double)queryCount * docCount));
                    return Math.Min(1d, overlap / denom);
                }
                double userTextScore = UserLexScore(userTextOverlap, userDiscoveryTerms.Count, tokens.Count);
                double userMeaningScore = UserLexScore(userMeaningOverlap, userDiscoveryTerms.Count, meaning.Count);
                double userObjScore = UserLexScore(userObjOverlap, userDiscoveryTerms.Count, objects.Count);
                double textScore = OchiaiScore(textOverlap, userDiscoveryTerms.Count, tokens.Count);
                double meaningScore = OchiaiScore(meaningOverlap, userDiscoveryTerms.Count, meaning.Count);
                double objScore = OchiaiScore(objOverlap, userDiscoveryTerms.Count, objects.Count);
                const double MinWindowOchiaiScore = 0.18d;
                bool lexHit = (userTextScore >= MemorySemantics.MinRecallSimilarity
                        && (userTextOverlap >= MemorySemantics.MinRecallOverlap || (userDiscoveryTerms.Count <= 2 && userTextScore >= 0.5)))
                    || (userObjScore >= MemorySemantics.MinRecallSimilarity && userObjOverlap >= MemorySemantics.MinRecallOverlap)
                    || (textScore >= MinWindowOchiaiScore && textOverlap >= 4)
                    || (objScore >= MinWindowOchiaiScore && objOverlap >= 4);
                bool condHit = e.Conditions.Length > 0
                    && ((userMeaningScore >= MemorySemantics.MinRecallSimilarity && userMeaningOverlap >= MemorySemantics.MinRecallOverlap)
                        || (meaningScore >= MinWindowOchiaiScore && meaningOverlap >= 3));
                bool semHit = semanticScores.TryGetValue(e.Version, out double semScore);
                if (!lexHit && !condHit && !semHit) continue;

                double lexCombined = Math.Max(Math.Max(userTextScore, userObjScore), Math.Max(textScore, objScore));
                double condCombined = condHit ? Math.Max(userMeaningScore, meaningScore) : 0d;
                double combined = Math.Max(lexCombined, Math.Max(condCombined, semHit ? semScore : 0d));
                string channel = lexHit && semHit ? "lexical+semantic" : condHit ? "conditions" : lexHit ? "lexical" : "semantic";
                if (!familyBest.TryGetValue(head.LogicalId, out var prior) || combined > prior.Score)
                    familyBest[head.LogicalId] = (head, combined, channel);
            }

            var rankedHeads = familyBest.Values
                .OrderBy(x => x.Head.LogicalId == lastLogicalId ? 1 : 0)
                .ThenByDescending(x => x.Score)
                .ThenByDescending(x => x.Head.At)
                .ToList();

            foreach (var candidate in rankedHeads)
            {
                var captured = CaptureB1Reconsideration(config, preparation.Id,
                    new("b1", candidate.Head.Version, "", "history"), preparation.Token, window, semantic);
                if (captured == null) continue;
                if (AnotherReading(doc,captured,preparation.Token) is {} fresh)
                {
                    captured.Dispose();
                    NativeEventLog.Trace("b1.retrospective.original_words","mod","system","original words on two occasions",
                        "operation="+preparation.Id+";user_utterances="+fresh.Packet.Materials.Count);
                    return fresh;
                }
                if (B1ReflectionMaterial(captured).Length <= B1MaterialLimit)
                {
                    NativeEventLog.Trace("b1.retrospective.selected", "mod", "system", "Experience-anchored B1 retrospective target selected",
                        "operation=" + preparation.Id + ";target=" + candidate.Head.Version + ";logical_id=" + candidate.Head.LogicalId
                        + ";channel=" + candidate.Channel + ";score=" + candidate.Score.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
                    return WithFollowingLine(captured, preparation);
                }
                captured.Dispose();
            }

            // 3. Salience Gate for new formation when no existing B1 family matched:
            //    Skip pure greetings / low-info filler windows with zero HTTP cost.
            if (allFiller || userDiscoveryTerms.Count < 2)
            {
                NativeEventLog.Trace("b1.retrospective.salience_skipped", "mod", "system", "B1 reflection skipped by salience gate",
                    "operation=" + preparation.Id + ";user_turns=" + userTurns.Count + ";content_tokens=" + userDiscoveryTerms.Count);
                return null;
            }

            var formation = CaptureB1Reconsideration(config, preparation.Id, null, preparation.Token, window, semantic);
            if (formation != null)
            {
                if (B1ReflectionMaterial(formation).Length <= B1MaterialLimit)
                {
                    NativeEventLog.Trace("b1.retrospective.selected", "mod", "system", "Experience-anchored B1 formation window selected",
                        "operation=" + preparation.Id + ";target=none;content_tokens=" + userDiscoveryTerms.Count);
                    return WithFollowingLine(formation, preparation);
                }
                formation.Dispose();
            }
            return null;
          }
        });
    }
    private const int B1MaterialLimit = 8000;
    internal static string B1ReflectionMaterial(B1ReconsiderationOwner owner)
    {
        if (owner.OriginalWordsOnly)return OriginalWords(owner);
        if (owner.PaperOffer is { } offer) return offer.Material;
        if (!owner.ExperienceAnchored)
        {
            var m = owner.Packet.Materials.Single();
            return JsonSerializer.Serialize(new { work_kind = "b1_only_reconsideration", source_ref = owner.SourceRef,
                original_identity = new { m.Ref.Kind, m.Ref.Version, m.LogicalId, m.Revision, m.Origin, m.At },
                text = m.Text, scope = m.Scope, conditions = m.Conditions, nature = m.Nature,
                qualification = "prior_reasoning_not_new_external_evidence" });
        }
        var byKey = owner.Packet.ShortRefs.ToDictionary(kv => kv.Value.Key, kv => kv.Key, StringComparer.Ordinal);
        var targetMat = owner.TargetMaterial;
        object Utterance(IGrouping<string, B1Material> group)
        {
            var m = group.First();
            bool isPlayer = m.Origin == "user" || m.Scope.Contains(";role=user;", StringComparison.Ordinal);
            return new
            {
                source_ref = byKey[m.Ref.Key],
                role = m.DependencyRole,
                speaker = isPlayer ? "user" : "assistant",
                speaker_label = m.Origin switch
                {
                    LocalFallbackOrigin => "莉莉丝（程序兜底）",
                    "game" => isPlayer ? "玩家（游戏选项）" : "莉莉丝（原生台词）",
                    _ => isPlayer ? m.InputSource ?? "玩家" : "莉莉丝"
                },
                at = m.At,
                text = string.Concat(group.Select(p => p.Text))
            };
        }
        var utterances = owner.Packet.Materials.Where(m => m.Ref.Kind == "utterance")
            .GroupBy(ReflectionUnitKey).ToArray();
        foreach (var group in utterances)
            foreach (var part in group) byKey[part.Ref.Key] = byKey[group.Key];
        string rendered = JsonSerializer.Serialize(new
        {
            work_kind = "experience_anchored_b1_retrospective",
            target_source_ref = targetMat != null ? byKey.GetValueOrDefault(targetMat.Ref.Key) : null,
            shared_origin = utterances.Where(g => g.First().DependencyRole == "shared_origin").Select(Utterance).FirstOrDefault(),
            prior_source_anchor = utterances.Where(g => g.First().DependencyRole == "prior_source_anchor").Select(Utterance).FirstOrDefault(),
            shared_sources = B1SourceRelations.Describe(owner.Packet, byKey),
            prior_b1_lineage = owner.Packet.Materials.Where(m => m.Ref.Kind == "b1").Select(m => new
            {
                source_ref = byKey[m.Ref.Key],
                role = m.DependencyRole,
                revision = m.Revision,
                at = m.At,
                text = m.Text,
                scope = m.Scope,
                conditions = m.Conditions,
                nature = m.Nature,
                relation = m.Relation,
                target = m.Target.Length > 0 ? byKey.GetValueOrDefault(m.Target, "") : ""
            }).ToArray(),
            // The window may be backlog. Neither an earlier judgment's source nor an
            // associative hit is part of that exchange just because it is readable.
            latent_spark_candidate = utterances.Where(g => g.First().DependencyRole == "latent_spark_candidate").Select(Utterance).FirstOrDefault(),
            recent_utterances = utterances.Where(g => g.First().DependencyRole is "trigger" or "context" or FollowingRole).Select(Utterance).ToArray()
        }, DialogueMaterialEnvelope.DataJson);
        var following = B1Following(owner.Packet);
        if (owner.BeforeReply == null && following == null && owner.Overlap == null) return rendered;
        var root = System.Text.Json.Nodes.JsonNode.Parse(rendered)!.AsObject();
        if (following != null)
        {
            var reply = utterances.Last(g => g.First().DependencyRole == "context");
            root["after_window"] = JsonSerializer.SerializeToNode(new {
                after_reply_ref = byKey[reply.Key], input_ref = byKey[following.Ref.Key],
                record = "这段交谈只接到紧随的那句来话，可能已换题。"
            },DialogueMaterialEnvelope.DataJson);
        }
        if (owner.Overlap is {} earlier)
            root["same_input"] = JsonSerializer.SerializeToNode(new {
                thought_ref = byKey[earlier.ThoughtKey], input_ref = byKey[earlier.InputKey],
                record = "当时那段交谈的材料止于本页这同一次来话。" + (earlier.Cited ? "旧想法也直接引了它。" : "旧想法未直接引它。")
            },DialogueMaterialEnvelope.DataJson);
        if (owner.BeforeReply is not {} proof) return root.ToJsonString(DialogueMaterialEnvelope.DataJson);
        root["before_reply"] = JsonSerializer.SerializeToNode(new {
            reply_ref = byKey[proof.ReplyRef],
            说明 = "这条旧话随生成该答话的请求送到。" + SuppliedLine.Note,
            old_utterance = Utterance(utterances.Single(g => g.First().DependencyRole == "answer_supply"))
        }, DialogueMaterialEnvelope.DataJson);
        if (proof.Old.LabelDay is {} day) root["before_reply"]!["当时长期记录上的日期"] = day;
        return root.ToJsonString(DialogueMaterialEnvelope.DataJson);
    }
    internal bool B1ReflectionSourceCurrent(B1ReconsiderationOwner owner)
        => owner.Boundary(() =>
        {
            if (!owner.Live()) return false;
            lock (_experienceLock)
            {
                return owner.ControlGeneration == CurrentB1SelectionGeneration()
                    && AnswerProofCurrent(owner)
                    && B1ReadOnlyPacketPermitted(owner.Packet, "", owner.Config);
            }
        });
    private string[] B1ReflectionPermissionIds(B1ReconsiderationOwner owner)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<B1Ref>(owner.Packet.Footprint);
        var doc = ReadB1Storage(true, initializeMissing: false);
        if (doc == null) return Array.Empty<string>();
        while (pending.Count > 0)
        {
            var reference = pending.Dequeue();
            if (!ids.Add(reference.Version) || reference.Kind != "b1") continue;
            var entry = FindB1(doc, reference.Version);
            if (entry != null) foreach (var source in entry.Sources.Concat(entry.ObjectAnchors).Concat(entry.Packet.Footprint).Concat(B1DisplayFootprint(entry.Packet))) pending.Enqueue(source);
        }
        return ids.OrderBy(v => v, StringComparer.Ordinal).ToArray();
    }
    // PacketFingerprint alone does not cover the rendered roles, source_ref
    // bindings or optional paper. Also bind the readable state at dispatch:
    // a later correction can change it without changing the original prose.
    private static string ReflectionMaterialHash(B1ReconsiderationOwner owner)
        => B1Hash(JsonSerializer.Serialize(new
        {
            owner.OpportunityId, owner.ControlGeneration,
            material = B1Hash(B1ReflectionMaterial(owner)),
            paper = owner.PaperOffer?.Target,
            rows = owner.Packet.Materials.Select(m => new
            {
                m.Ref, m.VersionFingerprint, m.DependencyRole, m.Origin, m.State, m.Scope, m.InputSource
            }),
            bindings = owner.Packet.ShortRefs.OrderBy(kv => kv.Key, StringComparer.Ordinal)
        }));

    private static B1Ref? ReflectionSpark(B1ReconsiderationOwner owner)
        => owner.Packet.Materials.FirstOrDefault(m => m.DependencyRole == "latent_spark_candidate")?.Ref;

    internal bool BeginB1ReflectionWork(ReflectionPreparation preparation, B1ReconsiderationOwner owner, ReflectionWindowCursor cursor)
    {
        return owner.Boundary(() =>
        {
          lock (_experienceLock)
          {
            var state = ReadB1ReflectionJournal();
            if (state == null || state.NormalTurnDue || state.Work != null || preparation.Id != owner.OpportunityId
                || !ReflectionPreparationCurrent(preparation)
                || !B1ReflectionSourceCurrent(owner)) return false;
            var pointed=owner.ReadingCue ?? owner.TargetMaterial;
            var targetRef = pointed?.Ref ?? new B1Ref("b1", "", "", "history");
            string targetLogicalId = pointed?.LogicalId ?? "";
            var work = new B1ReflectionWork("b1_only_reconsideration", preparation.Id, _root, _sessionId,
                preparation.Generation, B1ReflectionInputStamp(), preparation.Window.Select(t => t.EventId).ToArray(),
                targetRef, owner.PacketFingerprint, B1ReflectionPermissionIds(owner), targetLogicalId,
                ControlGeneration: owner.ControlGeneration) { OfferedPaper = owner.PaperOffer?.Target,
                    FollowingInput = B1Following(owner.Packet)?.Ref.Version,
                    Spark = ReflectionSpark(owner), MaterialHash = ReflectionMaterialHash(owner),
                    EarlierPlayer=owner.OriginalWordsOnly?owner.Packet.Materials[0].Ref.Version:null,
                    LaterPlayer=owner.OriginalWordsOnly?owner.Packet.Materials[1].Ref.Version:null };
            return WriteB1ReflectionJournal(state with { NormalTurnDue = true, Work = work,
                UsedProgress = B1ReflectionProgress(), UsedModelSerial = cursor.ModelRequestVersion });
          }
        });
    }
    internal Task<HttpResponseMessage>? DispatchB1Reflection(ReflectionPreparation preparation,
        B1ReconsiderationOwner owner, ReflectionWindowCursor cursor, string expectedInput, Func<Task<HttpResponseMessage>> send)
        => owner.Boundary(() =>
        {
            lock (_experienceLock)
            {
                if (expectedInput != B1ReflectionInputStamp()
                    || !owner.Capability.ReflectionPermits(owner.Config.B1ReflectionCapabilityGeneration)
                    || !BeginB1ReflectionWork(preparation, owner, cursor)) return null;
                var targetRef = owner.TargetMaterial?.Ref ?? new B1Ref("b1", "", "", "history");
                ReflectionIntentTrace.Emit(() => ReflectionIntentTrace.B1Dispatch(preparation,
                    targetRef, owner.PacketFingerprint,
                    B1ReflectionMaterial(owner)));
                VisitDiagnostics.Emit("reflection","b1_dispatch",preparation.Id,offered:owner.Packet.Materials.Count);
                return send();
            }
        });
    internal bool SaveB1ReflectionAccepted(string operationId, B1ReflectionAccepted accepted)
    {
        lock (_experienceLock)
        {
            var state = ReadB1ReflectionJournal();
            if (state?.Work is not {} work || work.OperationId != operationId || work.Accepted != null
                || work.ControlGeneration != CurrentB1SelectionGeneration()
                || accepted.SelectionGeneration != work.ControlGeneration) return false;
            bool written = WriteB1ReflectionJournal(state with { Work = work with { Accepted = accepted } });
            VisitDiagnostics.Emit("reflection", !written ? "b1_journal_failed" : !accepted.ParsedChoice
                ? "b1_journal_invalid" : accepted.Choice == null ? "b1_journal_no_choice" : "b1_journal_choice",operationId);
            return written;
        }
    }
    internal bool EndB1ReflectionWork(string operationId, string outcome)
    {
        lock (_experienceLock)
        {
            var state = ReadB1ReflectionJournal();
            if (state?.Work is not {} work || work.OperationId != operationId) return false;
            return WriteB1ReflectionJournal(state with { Work = null, LastLogicalId = work.LogicalId,
                LastOperationId = operationId, LastOutcome = outcome, NormalTurnDue = true });
        }
    }
    internal bool CompleteB1ReflectionNormalTurn(ReflectionWindowCursor cursor)
    {
        lock (_experienceLock)
        {
            var state = ReadB1ReflectionJournal();
            if (state == null) return false;
            if (!state.NormalTurnDue || state.Work != null) return true;
            return WriteB1ReflectionJournal(state with { NormalTurnDue = false, UsedProgress = B1ReflectionProgress(), UsedModelSerial = cursor.ModelRequestVersion });
        }
    }
    internal IReadOnlyList<MemoryTurn> B1ReflectionRecoveryWindow(B1ReflectionWork work)
    {
        lock (_experienceLock)
        {
            if (work.DataRoot != _root || work.InputStamp != B1ReflectionInputStamp()) return Array.Empty<MemoryTurn>();
            var byId = ReadExperiences().ToDictionary(t => t.EventId, StringComparer.Ordinal);
            return work.WindowIds.All(id => !string.IsNullOrEmpty(id) && byId.ContainsKey(id))
                ? work.WindowIds.Select(id => byId[id].Copy()).ToArray() : Array.Empty<MemoryTurn>();
        }
    }
    internal B1ReconsiderationOwner? RecaptureB1Reflection(BridgeConfig config,
        ReflectionPreparation preparation, B1ReflectionWork work)
    {
        if (work.Accepted is not {} accepted || accepted.SelectionGeneration != work.ControlGeneration
            || !B1CapabilityOwner.ReflectionEnabled(config) || config.B1CapabilityOwner?.ReflectionPermits(config.B1ReflectionCapabilityGeneration) != true
            || B1ReflectionWasInvalidated(work.OperationId) || !ReflectionPreparationCurrent(preparation) || work.InputStamp != B1ReflectionInputStamp()
            || !work.WindowIds.SequenceEqual(preparation.Window.Select(t => t.EventId))
            || work.ControlGeneration != CurrentB1SelectionGeneration()) return null;
        var window = B1ReflectionRecoveryWindow(work);
        if (window.Count == 0 || work.Target.Version == null || work.Target.Sha256 == null
            || (work.Spark != null && (work.MaterialHash == null || work.EarlierPlayer != null))) return null;
        B1Ref? targetRef = work.Target.Version.Length > 0 ? work.Target : null;
        var captured = CaptureB1ReconsiderationCore(config, work.OperationId, targetRef, preparation.Token,
            window, null, work.Spark);
        if(work.EarlierPlayer is {} original)
        {
            // Recovery binds the exact pair that was sent, without trying to
            // decide anew which reading an already accepted reply belongs to.
            if(captured==null)return null;
            using(captured)
            {
                var then=captured.Packet.Materials.FirstOrDefault(m=>m.Ref.Kind=="utterance" && m.Ref.Version==original);
                if(then==null)return null;
                var now=captured.Packet.Materials.Where(m=>m.Ref.Kind=="utterance" && m.DependencyRole=="trigger"
                    && m.Ref.Version==work.LaterPlayer).ToArray();
                var pair=FromOriginalWords(captured,then,now,preparation.Token);
                return CheckRecoveredReflection(pair, work);
            }
        }
        if (work.FollowingInput != null && captured != null)
            captured = WithFollowingLine(captured, preparation, work);
        if (work.MaterialHash != null || captured?.PacketFingerprint == work.TargetFingerprint)
            return CheckRecoveredReflection(captured, work);
        // Fallback for legacy single-B1 work items that stored only the single target fingerprint
        if (captured != null) captured.Dispose();
        if (targetRef != null)
        {
            var legacyCaptured = CaptureB1Reconsideration(config, work.OperationId, targetRef, preparation.Token);
            if (legacyCaptured != null && legacyCaptured.PacketFingerprint == work.TargetFingerprint) return legacyCaptured;
            legacyCaptured?.Dispose();
        }
        return null;
    }

    private B1ReconsiderationOwner? CheckRecoveredReflection(B1ReconsiderationOwner? owner, B1ReflectionWork work)
    {
        if (owner == null) return null;
        if (owner.PacketFingerprint == work.TargetFingerprint && ReflectionSpark(owner) == work.Spark
            && B1Following(owner.Packet)?.Ref.Version == work.FollowingInput)
        {
            // Older work has only the ordered packet fingerprint. Never guess
            // a missing spark from its unordered, transitive permission IDs.
            if (work.MaterialHash == null) return owner;
            if (work.OfferedPaper is {} expected && owner.Config.NoteSupplementEnabled
                && new PaperTraceStore(_root).FindRevisionPaper(this, expected) is {} paper)
                owner.OfferPaperForRevision(paper);
            if (owner.PaperOffer?.Target == work.OfferedPaper && ReflectionMaterialHash(owner) == work.MaterialHash
                && B1ReflectionSourceCurrent(owner))
            {
                lock (_experienceLock)
                    if (B1ReflectionPermissionIds(owner).SequenceEqual(work.PermissionIds)) return owner;
            }
        }
        owner.Dispose();
        return null;
    }

    internal B1Commit ApplyB1ReflectionAccepted(B1ReconsiderationOwner owner, B1ReflectionWork work, ReflectionPreparation preparation)
    {
        var commit = owner.Boundary(() =>
        {
          lock (_experienceLock)
          {
        if (B1ReflectionWasInvalidated(work.OperationId) || work.InputStamp != B1ReflectionInputStamp() || !ReflectionPreparationCurrent(preparation)
            || !owner.Capability.ReflectionPermits(owner.Config.B1ReflectionCapabilityGeneration))
            return new B1Commit(false, "opportunity_or_mode_invalidated");
        if (work.ControlGeneration != owner.ControlGeneration
            || work.ControlGeneration != CurrentB1SelectionGeneration()) return new(false, "selection_generation_changed");
        if (work.Accepted is not {} accepted || work.OperationId != owner.OpportunityId
            || accepted.SelectionGeneration != work.ControlGeneration)
            return new(false, "accepted_journal_required");
        if (owner.PacketFingerprint != work.TargetFingerprint || ReflectionSpark(owner) != work.Spark
            || (work.Spark != null && work.MaterialHash == null)
            || (work.MaterialHash != null && ReflectionMaterialHash(owner) != work.MaterialHash))
            return new(false, "source_permission_or_version_changed");
        if (!accepted.ParsedChoice) return new(false, "invalid_response_shape");
        if (!owner.Accept(accepted.Choice, accepted.Outcome, false, accepted.AttemptId, accepted.HttpAttempts))
            return new(false, "accepted_owner_invalidated");
        return CommitB1Reconsideration(owner);
          }
        });
        VisitReflectionTrace.Applied(work.OperationId, work.Accepted, commit);
        return commit;
    }
    // Physical deletion removes response copies too, even if this feature is
    // disabled. Permission IDs are body-free graph indices, not supplied text.
    private bool PurgeB1ReflectionWork(HashSet<string> ids)
    {
        foreach (string path in new[] { B1ReflectionPath, B1ReflectionPath + ".tmp" })
        {
            if (!File.Exists(path)) continue;
            try
            {
                var state = JsonSerializer.Deserialize<B1ReflectionJournal>(File.ReadAllText(path));
                if (state == null || state.Version != 1) return false;
                if (state.Work is {} work && (work.PermissionIds.Any(ids.Contains) || work.WindowIds.Any(ids.Contains)
                    || work.Spark is {} spark && ids.Contains(spark.Version)))
                {
                    if (path.EndsWith(".tmp", StringComparison.Ordinal)) File.Delete(path);
                    else if (!WriteB1ReflectionJournal(state with { Work = null, NormalTurnDue = true,
                        LastOperationId = work.OperationId, LastOutcome = "source_deleted" })) return false;
                }
            }
            catch { return false; }
        }
        return true;
    }
}
