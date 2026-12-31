using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// A reverse reading of finite, saved formation packets. An opportunity to
// see an idea is different from citing it. Neither establishes agreement.
internal sealed record ThoughtTrail(string Json, PrivateLineDependency[] Evidence, bool PersonalTime)
{
    internal TrailAnchor[] Anchors { get; init; } = Array.Empty<TrailAnchor>();
    internal CitationPage? Citations { get; init; }
    internal TrailPlace[] Places { get; init; } = Array.Empty<TrailPlace>();
    internal TrailHistoryPage? HistoryPage { get; init; }
    // A page may outlive a boundary change, a later bubble or a second attempt.
    internal sealed record Reply(string First, string Version, bool Linked, DateTimeOffset InputTime);
    internal Reply[] Replies { get; init; } = Array.Empty<Reply>();
    internal TrailAnchor? OpenedBefore { get; init; }
    internal string? CorrectionId { get; init; }
}

internal sealed partial class DialogueRequest
{
    internal bool CanReadTrail => CanReadPreviousConversation && SharedTurn == null
        && !B1DisabledForRequest && B1CapabilityOwner.Enabled(RequestConfig)
        && (!IsAutonomousImpulse || B1CapabilityOwner.ReadOnlyEnabled(RequestConfig));
}

internal sealed partial class MemoryStore
{
    private bool TrailAllowed(BridgeConfig config, string text, bool alone) =>
        B1CapabilityOwner.Enabled(config) && config.B1CapabilityOwner is { } capability
        && capability.Permits(config.B1CapabilityGeneration)
        && (!alone || B1CapabilityOwner.ReadOnlyEnabled(config)
            && capability.ReadOnlyPermits(config.B1ReadOnlyCapabilityGeneration))
        && ChatHistoryReadAllowed(text, config, out _) && ConversationReadAllowed(text, config, alone);

    private B1Material? TrailMaterial(B1Document doc, string kind, string version)
    {
        if (kind == "b1" && B1ManagementState(doc, version) is "withdrawn" or "suppressed") return null;
        var hit = ResolveB1(new(kind, version, "", "history"), doc, new());
        return hit.Found && hit.Material is { } m && B1ReadOnlyMaterialAllowed(m) ? m : null;
    }

    private static bool CitedIdea(B1Entry e, string v) =>
        e.Sources.Concat(e.ObjectAnchors).Any(s => s.Kind == "b1" && s.Version == v)
        || e.Target == "b1:" + v;

    internal ThoughtTrail? ReadThoughtTrail(DialogueRequest owner, string subject, string question)
    {
        string text = owner.ReviewCurrentText;
        bool alone = owner.IsAutonomousImpulse;
        var cfg = owner.RequestConfig;
        if (!owner.CanReadTrail || !TrailAllowed(cfg, text, alone)) return null;
        lock (_experienceLock)
        {
            using var mention = ForWorkIn(owner);
            using var native = BeginNativeDialogueRequest(text, !alone, cfg);
            using var session = BeginOrReuseB1ReadSession();
            BeginB1Read(borrowArchive: true);
            if (LoadB1(true) is not { } doc) return null;

            // Only qualified ideas can contribute to an order or a count.
            // A bare "where did this come from?" favours a returning thought.
            var ideas = doc.Entries.Select(e => (Entry: e, Body: TrailMaterial(doc, "b1", e.Version)))
                .Where(x => x.Body != null).ToDictionary(x => x.Entry.Version,
                    x => (x.Entry, Body: x.Body!), StringComparer.Ordinal);
            if (ideas.Count == 0) return null;
            var offers = new Dictionary<string,List<B1Entry>>(StringComparer.Ordinal);
            foreach (var item in ideas.Values.OrderBy(x => x.Entry.At))
            {
                foreach (var m in item.Entry.Packet.Materials.Where(p => p.Ref.Kind == "b1")
                    .DistinctBy(p => p.Ref.Version))
                {
                    if (!ideas.TryGetValue(m.Ref.Version, out var old) || old.Entry == item.Entry
                        || old.Entry.At > item.Entry.At || m.Text.Length == 0
                        || !B1ReadOnlyMaterialAllowed(m) || old.Entry.Text != m.Text) continue;
                    if (!offers.TryGetValue(m.Ref.Version, out var list))
                        offers[m.Ref.Version] = list = new List<B1Entry>();
                    list.Add(item.Entry);
                }
            }
            string query = subject.Length == 0 ? question : subject;
            var words = MemorySemantics.MatchingTokens(query);
            const double exactMatch = 100;
            double Match(string body)
            {
                if (query.Length > 0 && body.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return exactMatch;
                var hits = MemorySemantics.CompareMatchingTokens(words, MemorySemantics.MatchingTokens(body));
                return hits.Overlap + hits.Similarity;
            }
            var denied = SuppressedExperienceIds();
            B1Material? ReadPlayer(string id)
            {
                if (id == owner.UserEventId || B1Turn("utterance", id) is not { Role: "user", Origin: "user" } p
                    || !IsConversationRecord(p) || !IsRequestHistoryRecordAllowed(p, denied)) return null;
                return TrailMaterial(doc, "utterance", id);
            }

            var catalog = CurrentLogicalMessageCatalog();
            var speech = catalog.Units;
            var replyAllowed = B1ReplyPermission(doc);
            var replies = speech.Where(u => u.Role == "assistant" && u.Origin == "model")
                .ToLookup(u => u.SourceEventId, StringComparer.Ordinal);
            // A search and a display must agree on which reply can actually be read.
            // A shared request alone cannot identify an HTTP attempt.
            (LogicalDialogueUnit Unit, B1Material[] Parts, bool Linked)? CheckedReply(B1Entry entry, B1Material body, B1Material player)
            {
                var candidates = replies[player.Ref.Version].Where(u => u.Timestamp >= player.At).ToArray();
                var linked = candidates.Where(u => entry.GeneratedBy == "main_reply"
                    && entry.Packet.UserEventId == player.Ref.Version && u.IsMessage && u.HeadKnown && !u.HasGaps
                    && u.RequestId.Length > 0 && entry.StepId == u.RequestId + "/b1"
                    && body.DisplayedReplyFragments is { Count: > 0 } fragments
                    && u.Members.All(row => fragments.Any(d => d.StepId == entry.StepId && d.RequestId == u.RequestId
                        && d.Outcome == "shown" && d.EventId == row.EventId && d.Text == row.Text))).ToArray();
                if (linked.Length != 1 && candidates.Length != 1) return null;
                var reply = linked.Length == 1 ? linked[0] : candidates[0];
                if (reply is not { IsMessage: true, HasGaps: false, HeadKnown: true }
                    || catalog.FindByEvent(player.Ref.Version) is not { } parent
                    || parent.SessionId.Length == 0 || parent.SessionId != reply.SessionId
                    || reply.FirstSequence <= parent.LastSequence || !TrailAnswerAllowed(reply)
                    || !replyAllowed(reply.AnchorEventId)) return null;
                var rows = reply.Members;
                if (!rows.All(m => m.SourceEventId == player.Ref.Version && m.DeliveryState == "delivered"
                    && IsConversationRecord(m) && IsRequestHistoryRecordAllowed(m, denied))) return null;
                var shown = rows.Select(m => TrailMaterial(doc, "utterance", m.EventId)).OfType<B1Material>().ToArray();
                if (shown.Length != rows.Count) return null;
                return (reply, shown, linked.Length == 1);
            }
            static IEnumerable<string> PlayerIds(B1Material body) => body.OriginKeys.Split('\u001f')
                .Where(k => k.StartsWith("u")).Select(k => k.Substring(1));
            // Only an explicit phrase can locate a thought via a displayed reply.
            // Keep that input in the two origins shown beside the thought.
            bool ContainsPhrase(string text) => text.IndexOf(subject, StringComparison.OrdinalIgnoreCase) >= 0;
            string? ViaReply(B1Entry entry, B1Material body) => subject.Length == 0 ? null :
                PlayerIds(body).FirstOrDefault(id => replies[id].Any(u => ContainsPhrase(u.Text))
                    && ReadPlayer(id) is { } player && CheckedReply(entry, body, player) is { } reply
                    && ContainsPhrase(reply.Unit.Text));
            // Search the thought itself first. A later correction can quote
            // the entire old thought in a longer utterance. The unrelated
            // idea kept beside that utterance is a secondary way in.
            double Fit(B1Entry e)
            {
                double fit = Match(e.Text);
                foreach (var s in e.Sources.Concat(e.ObjectAnchors).Where(r => r.Kind == "utterance").Distinct())
                    if (B1Turn("utterance", s.Version) is { Origin: "user" } turn)
                        fit = Math.Max(fit, .5 * Match(turn.Text));
                return fit;
            }
            var picked = ideas.Values.Select(x => (x.Entry, x.Body, Fit: Fit(x.Entry), Reply: ViaReply(x.Entry, x.Body),
                    Returns: offers.TryGetValue(x.Entry.Version, out var found) ? found : new List<B1Entry>()))
                .Where(x => subject.Length == 0 || x.Fit > 0 || x.Reply != null)
                .OrderByDescending(x => x.Reply == null ? x.Fit : Math.Max(x.Fit, .5 * exactMatch))
                .ThenByDescending(x => x.Returns.Count > 0)
                .ThenByDescending(x => x.Returns.LastOrDefault()?.At ?? x.Entry.At).FirstOrDefault();
            if (picked.Entry == null) return null;
            var root = picked.Entry;
            var evidence = new Dictionary<string,PrivateLineDependency>(StringComparer.Ordinal);
            void Bind(B1Material m) => evidence[m.Ref.Key] =
                new(m.Ref.Kind == "b1" ? "trail_idea" : m.Ref.Kind, m.Ref.Version, m.VersionFingerprint);
            Bind(picked.Body);
            string Time(B1Material m) => m.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

            var origins = PlayerIds(picked.Body).ToHashSet(StringComparer.Ordinal);
            var then = origins.Select(ReadPlayer).OfType<B1Material>()
                .OrderByDescending(m => m.Ref.Version == picked.Reply).ThenByDescending(m => Match(m.Text))
                .Take(2).OrderBy(m => m.At).ToList();
            foreach (var m in then) Bind(m);

            // One later human utterance outside the original sources. It
            // could qualify, extend, or have nothing to do with the thought.
            // Its presence does not edit either belief or history.
            B1Material? later = null;
            var corrections = origins.SelectMany(id => B1CorrectingUtterances(id)).ToHashSet(StringComparer.Ordinal);
            var anchorWords = MemorySemantics.MatchingTokens(root.Text);
            foreach (var unit in speech.Reverse())
            {
                if (unit.Role != "user" || unit.Timestamp <= root.At || unit.Origin != "user"
                    || origins.Contains(unit.AnchorEventId) || unit.AnchorEventId == owner.UserEventId) continue;
                bool linked = corrections.Contains(unit.AnchorEventId);
                if (!linked && !MemorySemantics.CompareMatchingTokens(words, unit.MatchingTokens).Relevant
                    && MemorySemantics.CompareMatchingTokens(anchorWords, unit.MatchingTokens).Overlap < 2) continue;
                if (ReadPlayer(unit.AnchorEventId) is not { } laterWords) continue;
                later ??= laterWords;
                if (linked) { later = laterWords; break; }
                if (corrections.Count == 0) break;
            }
            if (later != null) Bind(later);

            var seen = picked.Returns.TakeLast(12).ToArray();
            foreach (var other in seen) Bind(ideas[other.Version].Body);
            var relied = seen.Where(e => CitedIdea(e, root.Version)).ToArray();
            var cited = relied.TakeLast(3).ToArray();
            var original = then.Select(m => m.Ref.Key).ToHashSet(StringComparer.Ordinal);
            var wordsInTime = then.ToList();

            // Keep the relationship navigable from either page. A cue may
            // point to the relevant player speech without having been shown
            // in the rereading. Do not increment the direct-exposure count.
            static string? OccasionOf(B1Entry e)=>e.Packet.SearchMode==AnotherReadingMode
                ? e.Packet.Footprint.FirstOrDefault(f=>f.Kind=="b1")?.Version : null;
            string? earlierVersion=OccasionOf(root);
            var pair=earlierVersion!=null
                ? ideas.Values.FirstOrDefault(t=>t.Entry.Version==earlierVersion).Entry
                : ideas.Values.Where(t=>OccasionOf(t.Entry)==root.Version).OrderByDescending(t=>t.Entry.At)
                    .Select(t=>t.Entry).FirstOrDefault();
            if(pair!=null)
            {
                Bind(ideas[pair.Version].Body);
                foreach (var src in pair.Sources.Where(v=>v.Kind=="utterance"))
                {
                    if(ReadPlayer(src.Version) is not {} p || wordsInTime.Any(m=>m.Ref.Key==p.Ref.Key))continue;
                    wordsInTime.Add(p);
                    Bind(p);
                }
            }
            foreach (var next in cited)
            {
                foreach (var src in next.Sources.Concat(next.ObjectAnchors).Where(s => s.Kind == "utterance"))
                {
                    if (ReadPlayer(src.Version) is not { } player || wordsInTime.Any(m => m.Ref.Key == player.Ref.Key)) continue;
                    wordsInTime.Add(player);
                    Bind(player);
                    break;
                }
            }
            bool nearby = later != null && !wordsInTime.Any(m => m.Ref.Key == later.Ref.Key);
            if (nearby) wordsInTime.Add(later!);

            var journal = new List<(DateTimeOffset At, string Row)>();
            void Add(B1Material m, string name, int max, bool focusReply = false)
            {
                int start = 0;
                if (focusReply && m.Text.Length > max)
                {
                    int hit = m.Text.IndexOf(subject, StringComparison.OrdinalIgnoreCase);
                    if (hit + subject.Length > max)
                        start = Math.Min(m.Text.Length - max, hit - Math.Max(0, max - subject.Length) / 2);
                    if (start > 0 && char.IsLowSurrogate(m.Text[start])) start--;
                }
                string quote = ChatHistoryPrefix(m.Text[start..], max);
                journal.Add((m.At, Time(m) + "　" + name + "　" + (start > 0 ? "〔前略〕" : "")
                    + quote + (m.Text.Length > start + quote.Length ? "〔以下略〕" : "")));
            }
            var places = new List<TrailPlace>();
            var anchors = new List<TrailAnchor>();
            var quoted = new List<ThoughtTrail.Reply>();
            foreach (var player in wordsInTime.OrderBy(p => p.At))
            {
                var input = B1Turn("utterance", player.Ref.Version);
                string source = UtteranceAttribution.InputEvidence(input) ?? "玩家（输入方式未记录）";
                string when = original.Contains(player.Ref.Key) ? "当时" :
                    nearby && player == later ? "后来，可能有关" : "后来笔记提到";
                string marker = "";
                if (original.Contains(player.Ref.Key) && owner.CanStartReviewRead && owner.CanHearAgain
                    && ExchangeReadAllowed(text, cfg, alone)
                    && TrailAnchor.Capture(owner, catalog, player) is { } anchor
                    && anchor.Resolve(catalog) is { } scene && TrailSpanAllowed(scene)
                    && scene.Records.All(row => row.EventId != owner.UserEventId
                        && TrailRecord(doc, row, denied) != null))
                {
                    anchors.Add(anchor);
                    marker = " · 前句 " + anchor.Ref;
                }
                if (owner.RequestConfig.ReviewContextSlimSchema && owner.CanStartReviewRead
                    && player.Text.Length <= 400 && catalog.FindByEvent(player.Ref.Version) is { } unit
                    && MayOpenTrailPlace(unit, player, owner.UserEventId))
                {
                    var place = new TrailPlace(unit, owner.ReserveVisibleArchiveAlias());
                    places.Add(place);
                    marker += "　" + place.Alias; // Separate the locator from the original speaker attribution.
                }
                Add(player, when + " · " + source + marker, 400);
                if (CheckedReply(root, picked.Body, player) is not { } reply) continue;
                foreach (var part in reply.Parts) Bind(part);
                quoted.Add(new(reply.Unit.AnchorEventId, reply.Unit.VersionFingerprint, reply.Linked, player.At));
                Add(reply.Parts[0] with { Text = reply.Unit.Text }, reply.Linked
                    ? "我的气泡原话（与这条笔记同一轮）" : "我的气泡原话（只核对了所答的那句话）", 240,
                    player.Ref.Version == picked.Reply);
            }
            static string Origin(B1Entry e) => e.GeneratedBy switch
            {
                "main_reply" => "我答话时留的笔记",
                "b1_reconsideration" when e.Packet.SearchMode == AnotherReadingMode => "我的笔记（后台重读了两次提交的记录）",
                "b1_reconsideration" => "我的笔记（后台重读）",
                _ => "我的笔记（写下的过程不详）"
            };
            Add(picked.Body, "这次翻到 · " + Origin(root), 420);
            if (pair != null) Add(ideas[pair.Version].Body, Origin(pair), 420);
            foreach (var e in cited) Add(ideas[e.Version].Body, Origin(e) + "（引用或对照了这条笔记）", 230);
            string json = ReviewContext.Serialize(new
            {
                status = "ok", scope = "my_trail",
                按当时先后 = journal.OrderBy(item => item.At).Select(item => item.Row).ToArray(),
                前句 = anchors.Count == 0 ? null : cfg.ReviewContextSlimSchema
                    ? "想单看那次提交前显示的答话，可用 my_trail，ref 填该行的前句编号。"
                    : "想单看那次提交前显示的答话，可用 read，source_refs 只填该行的前句编号。",
                两次读法 = pair==null ? null : "先前的想法帮忙找到了当时提交的文字。另一次动笔时，手边没有那段旧解释。两次有共同的来处。",
                来路 = seen.Length == 0 ? "在能翻到的后续笔记里，没有找到这段想法再次被带入的记录。"
                    : (seen.Length < picked.Returns.Count ? "只看最近的几次。" : "")
                    + "在能翻到的后续笔记里，这段想法进过 " + seen.Length + " 次材料，其中有 " + relied.Length + " 次被直接引用或拿来比较。",
                范围 = "笔记单独保存。只有标作气泡原话的部分能确认曾显示给对方。没记下来的事照样可能发生过。",
                翻当时 = places.Count == 0 ? null : TrailPlace.Navigation,
                沿这篇翻版次 = cfg.ReviewContextSlimSchema ? "history:b1:" + root.Version : null,
                读原笔记的材料 = "b1:" + root.Version
            });
            return new(json, evidence.Values.ToArray(), alone)
                { Anchors = anchors.ToArray(), Replies = quoted.ToArray(), Places = places.ToArray() };
        }
    }

    internal bool TryUseThoughtTrail(ThoughtTrail trail, string query, BridgeConfig cfg, Func<bool> use)
    {
        if (!TrailAllowed(cfg, query, trail.PersonalTime)) return false;
        lock (_experienceLock)
        {
            using var mention = BeginMentionRequest(query, !trail.PersonalTime);
            using var native = BeginNativeDialogueRequest(query, !trail.PersonalTime, cfg);
            if (trail.Citations is { } citations)
                return TryUseCitations(citations, query, cfg, use);
            using var session = BeginOrReuseB1ReadSession();
            BeginB1Read(borrowArchive: true);
            if (LoadB1(true) is not { } doc) return false;
            if (trail.HistoryPage is { } page && !HistoryPageStillReadable(page, doc, cfg)) return false;
            if (trail.OpenedBefore is { } prior && (cfg.ReviewMaxRecords < 2
                || !ExchangeReadAllowed(query, cfg, trail.PersonalTime)
                || prior.Resolve(CurrentLogicalMessageCatalog()) is not { } scene
                || !TrailSpanAllowed(scene)
                || trail.CorrectionId != null && !IsExactReadCorrection(prior.Input, trail.CorrectionId)))
                return false;
            var denied = SuppressedExperienceIds();
            foreach (var d in trail.Evidence)
            {
                string kind = d.Kind == "trail_idea" ? "b1" : d.Kind;
                if (TrailMaterial(doc, kind, d.Id)?.VersionFingerprint != d.Fingerprint) return false;
                if (kind == "utterance" && (B1Turn(kind, d.Id) is not { } t
                    || !IsConversationRecord(t) || !IsRequestHistoryRecordAllowed(t, denied))) return false;
            }
            if (trail.Replies.Length > 0)
            {
                var catalog = CurrentLogicalMessageCatalog();
                var replyAllowed = B1ReplyPermission(doc);
                foreach (var saved in trail.Replies)
                {
                    if (catalog.FindByEvent(saved.First) is not { } reply
                        || reply.VersionFingerprint != saved.Version || !TrailAnswerAllowed(reply)
                        || !replyAllowed(saved.First)) return false;
                    // An unlinked quote was offered only because it was the sole candidate.
                    if (!saved.Linked && catalog.Units.Any(u => u.Role == "assistant" && u.Origin == "model"
                        && u.SourceEventId == reply.SourceEventId && u.Timestamp >= saved.InputTime
                        && u.AnchorEventId != saved.First)) return false;
                }
            }
            return use();
        }
    }
}
