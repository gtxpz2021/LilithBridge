using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LilithBridge;

// A speech locator is published only with the complete displayed record. The
// existing archive reader owns both directions and rechecks the actual span.
internal sealed record TrailPlace(LogicalDialogueUnit Unit, string Alias)
{
    internal const string Navigation = "只看那次交谈的前后，用 archive_search，ref 填 before:#v… 或 after:#v…。按可读顺序翻，话题可能已换。";
}

internal sealed record TrailHistoryPage(LogicalDialogueUnit? Anchor, B1Material[] Notes, LogicalDialogueUnit[] Inputs,
    LogicalDialogueUnit? Reply = null);

internal sealed partial class MemoryStore
{
    private static string TrailTime(DateTimeOffset t) => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    private static string TrailShort(string text, int max) =>
        text.Length <= max ? text : ChatHistoryPrefix(text, max) + "〔以下略〕";

    private bool MayOpenTrailPlace(LogicalDialogueUnit unit, B1Material input, string except) =>
        unit is { Role: "user", Origin: "user", Coverage: "single_user_record" }
        && unit.AnchorEventId == input.Ref.Version && unit.AnchorEventId != except
        && unit.Text == input.Text && DialogueRequest.CanLocateVisibleArchiveUnit(unit)
        && NaturalMemoryContext(unit.Members[0]).Length == 0;

    // A history resolution is not a current-claim lookup. A newer revision can
    // change the status of an older one without changing its stored fingerprint.
    private bool HistoryPageStillReadable(TrailHistoryPage page, B1Document doc, BridgeConfig config)
    {
        if (page.Notes.Length + page.Inputs.Length + (page.Reply == null ? 0 : 1) > config.ReviewMaxRecords
            || !config.ReviewContextSlimSchema) return false;
        var catalog = CurrentLogicalMessageCatalog();
        foreach (var input in page.Inputs)
            if (catalog.FindByKey(input.Key) is not { } now || now.VersionFingerprint != input.VersionFingerprint
                || NaturalMemoryContext(now.Members[0]).Length != 0) return false;
        if (page.Anchor is { } anchor && (catalog.FindByKey(anchor.Key) is not { } current
            || current.VersionFingerprint != anchor.VersionFingerprint || !TrailAnswerAllowed(current)
            || !B1ReplyPermission(doc)(current.AnchorEventId)))
            return false;
        if (page.Notes.Length == 1 && page.Notes[0] is { Ref.Kind: "note" } note)
        {
            if (page.Anchor is not { } at || B1Turn("note", note.Ref.Version) is not { } turn
                || DeclaredTrailNote(doc, turn, at)?.VersionFingerprint != note.VersionFingerprint) return false;
            return page.Inputs.Length == 0 || NextTrailInput(catalog, at)?.VersionFingerprint == page.Inputs[0].VersionFingerprint;
        }
        if (page.Reply is { } reply && (catalog.FindByKey(reply.Key) is not { } shown
            || shown.VersionFingerprint != reply.VersionFingerprint || !TrailAnswerAllowed(shown)
            || !B1ReplyPermission(doc)(shown.AnchorEventId)
            || shown.Members.Any(m => NaturalMemoryContext(m).Length > 0))) return false;
        return page.Notes.All(saved => TrailMaterial(doc, "b1", saved.Ref.Version) is { } now
            && now.State == saved.State && now.VersionFingerprint == saved.VersionFingerprint);
    }

    // A separate, explicit reading of the same B1 entries. The direct-citation
    // index intentionally remains current-only. No text search, timeline guess
    // or inferred causal edge is used to locate or connect revisions.
    internal ThoughtTrail? ReadTrailHistory(DialogueRequest owner, string locator)
    {
        var cfg = owner.RequestConfig;
        string query = owner.ReviewCurrentText;
        bool alone = owner.IsAutonomousImpulse;
        int cap = Math.Min(ReviewContext.MaxRecordsLimit, cfg.ReviewMaxRecords);
        if (!owner.CanReadTrail || !cfg.ReviewContextSlimSchema || cap < 1 || !owner.IsCitationReference(locator)
            || !TrailAllowed(cfg, query, alone)) return null;
        lock (_experienceLock)
        {
            using var isolated = IsolatePlayerDirectedReadPoliciesIfDifferentQuery(query, requireConfig: true);
            using var mention = ForWorkIn(owner);
            using var native = BeginNativeDialogueRequest(query, !alone, cfg);
            using var session = BeginOrReuseB1ReadSession();
            BeginB1Read(borrowArchive: true);
            if (LoadB1(true) is not { } doc) return null;
            var catalog = CurrentLogicalMessageCatalog();
            var denied = SuppressedExperienceIds();
            var evidence = new List<PrivateLineDependency>();
            LogicalDialogueUnit? anchor = null;
            if (locator.StartsWith('#'))
            {
                if (!owner.TryResolveReviewHandle(locator, out var handle) || handle == null
                    || catalog.FindByKey(handle.HistoryRef) is not { } opened
                    || opened.VersionFingerprint != handle.VersionFingerprint
                    || !DialogueRequest.CanLocateVisibleArchiveUnit(opened)
                    || !B1ReplyPermission(doc)(opened.AnchorEventId) || !TrailAnswerAllowed(opened)) return null;
                foreach (var row in opened.Members)
                {
                    if (row.EventId == owner.UserEventId || TrailRecord(doc, row, denied) is not { } dep) return null;
                    evidence.Add(dep);
                }
                anchor = opened;
            }
            // The saved source list, including automatic bindings, has tighter
            // meaning than a search hit or having once been in a prompt.
            static bool Bound(B1Entry e, string kind, string id, string text) =>
                e.Sources.Any(s => s.Kind == kind && s.Version == id && s.Sha256 == B1Hash(text));
            bool Located(B1Entry e) => anchor == null ? e.Version == locator[3..]
                : anchor.Members.Any(m => Bound(e, "utterance", m.EventId, m.Text));
            static bool To(B1Entry child, B1Entry parent) =>
                child.Relation is "compare" or "qualify" or "revises"
                && child.Target == "b1:" + parent.Version && child.Version != parent.Version
                && Bound(child, "b1", parent.Version, parent.Text);
            var entries = doc.Entries.OrderByDescending(e => e.At).ThenBy(e => e.Version, StringComparer.Ordinal).ToArray();
            var chosen = new List<(B1Entry Entry, B1Material Note)>();
            int noteLimit = Math.Min(4, cap > 2 ? cap - 1 : cap);
            bool Take(B1Entry e)
            {
                if (chosen.Count >= noteLimit || chosen.Any(x => x.Entry.Version == e.Version)
                    || e.Sources.Any(s => s.Kind == "utterance" && s.Version == owner.UserEventId)
                    || TrailMaterial(doc, "b1", e.Version) is not { } note) return false;
                chosen.Add((e, note));
                return true;
            }
            foreach (var entry in entries.Where(Located))
                if (Take(entry)) break;
            // Direct references keep priority. A saved, complete encounter
            // may serve as a weaker locator on this explicit history read only.
            if (chosen.Count == 0 && anchor != null)
            {
                foreach (var entry in entries)
                    if (InTrailWindow(entry, anchor) && SelectionTargetAvailable(doc, entry.Version, new())
                        && Take(entry)) break;
                if (chosen.Count == 0) return ReflectionAtPlace(owner, locator, doc, catalog, anchor, denied, evidence, cap);
            }
            if (chosen.Count == 0) return null;
            var focus = chosen[0].Entry;
            // Keep actual replacements ahead of independent readings. Further
            // steps can be opened by their own version, never by a paraphrase.
            foreach (var entry in entries.Where(e => To(e, focus) && e.Relation == "revises")) Take(entry);
            foreach (var entry in entries.Where(e => To(focus, e))) Take(entry);
            foreach (var entry in entries.Where(e => To(e, focus))) Take(entry);
            if (anchor != null)
                foreach (var entry in entries.Where(Located)) Take(entry);

            var words = new List<(LogicalDialogueUnit Unit, string? Alias)>();
            // One source per note first. A long original list should not
            // crowd the later speaker out of their own change of mind.
            foreach (var item in chosen)
                evidence.Add(new("trail_idea", item.Entry.Version, item.Note.VersionFingerprint));
            var sources = chosen.SelectMany(item => item.Entry.Sources.Where(s => s.Kind == "utterance")
                .OrderByDescending(s => s.Version == anchor?.AnchorEventId)
                .Select((s, rank) => (item.Entry, Source: s, Rank: rank))).OrderBy(x => x.Rank);
            foreach (var (entry, source, _) in sources)
            {
                if (words.Count + chosen.Count >= cap) break;
                if (catalog.FindByEvent(source.Version) is not { Role: "user", Origin: "user" } unit
                    || words.Any(x => x.Unit.Key == unit.Key)
                    || !Bound(entry, "utterance", source.Version, unit.Text)
                    || TrailMaterial(doc, "utterance", source.Version) is not { } input
                    || !MayOpenTrailPlace(unit, input, owner.UserEventId)
                    || TrailRecord(doc, unit.Members[0], denied) is not { } dep) continue;
                words.Add((unit, unit.Text.Length <= ReviewContext.MaxRecordChars && owner.CanStartReviewRead
                    ? owner.ReserveVisibleArchiveAlias() : null));
                evidence.Add(dep);
            }
            // The last complete answer at the selected place in this saved
            // window, if it fits after citations and versions. No text ranking.
            LogicalDialogueUnit? own = null;
            string? ownAlias = null;
            if (anchor?.Role != "assistant" && words.Count + chosen.Count < cap && HasTrailWindow(focus))
                foreach (var material in focus.Packet.Materials.AsEnumerable().Reverse())
                {
                    if (material.DependencyRole != "context" || material.Ref.Kind != "utterance"
                        || catalog.FindByEvent(material.Ref.Version) is not { Role: "assistant", Origin: "model" } reply
                        || reply.AnchorEventId != material.Ref.Version
                        || anchor != null && (reply.SourceEventId != anchor.AnchorEventId
                            || reply.SessionId != anchor.SessionId || reply.FirstSequence <= anchor.LastSequence)) continue;
                    if (reply.Text.Length > ReviewContext.MaxRecordChars || !DialogueRequest.CanLocateVisibleArchiveUnit(reply)
                        || !InTrailWindow(focus, reply) || !B1ReplyPermission(doc)(reply.AnchorEventId)
                        || !TrailAnswerAllowed(reply) || reply.Members.Any(m => NaturalMemoryContext(m).Length > 0)) break;
                    var deps = reply.Members.Select(m => TrailRecord(doc, m, denied)).ToArray();
                    if (deps.Any(d => d == null)) break;
                    evidence.AddRange(deps!);
                    own = reply;
                    if (owner.CanStartReviewRead) ownAlias = owner.ReserveVisibleArchiveAlias();
                    break;
                }
            string? Connection(B1Entry e)
            {
                var target = chosen.FirstOrDefault(x => To(e, x.Entry)).Entry;
                if (target == null) return null;
                return (e.Relation switch { "compare" => "对照 ", "qualify" => "补条件 ", _ => "修订 " })
                    + "b1:" + target.Version;
            }
            var places = words.Where(x => x.Alias != null).Select(x => new TrailPlace(x.Unit, x.Alias!)).ToArray();
            if (own != null && ownAlias != null) places = places.Append(new TrailPlace(own, ownAlias)).ToArray();
            string json = ReviewContext.Serialize(new
            {
                status = "ok", scope = "my_trail", @ref = "history:" + locator,
                落点 = "b1:" + focus.Version,
                留下的想法 = chosen.OrderBy(x => x.Entry.At).Select(x => new
                {
                    编号 = "b1:" + x.Entry.Version, 时间 = TrailTime(x.Entry.At),
                    版次 = x.Entry.Revision, 用途 = x.Note.State switch
                    {
                        "historical_retained" => "历史版本",
                        "historical_retained_settled" => "已经搁下",
                        "current_retained_not_endorsement" => "留存版本",
                        _ => "随当时一轮所记"
                    },
                    关联 = Connection(x.Entry),
                    所查发言列于来源 = anchor == null ? (bool?)null : Located(x.Entry),
                    所查整段在形成材料里 = anchor != null && InTrailWindow(x.Entry, anchor) ? true : (bool?)null,
                    当时 = x.Entry.GeneratedBy switch
                    {
                        "main_reply" => "答话时",
                        "b1_reconsideration" when x.Entry.Packet.SearchMode == AnotherReadingMode => "程序配了两次原话供我重读",
                        "b1_reconsideration" => "后台重读时",
                        _ => "写下的经过未记明"
                    },
                    想法 = TrailShort(x.Note.Text, x.Entry == focus ? B1Continuity.MaxResultChars : 320),
                    性质 = x.Note.Nature, 范围 = x.Note.Scope, 条件 = x.Note.Conditions,
                    本页来源 = words.Select((word, i) => Bound(x.Entry, "utterance", word.Unit.AnchorEventId,
                        word.Unit.Text) ? i + 1 : 0).Where(i => i > 0).ToArray()
                }).ToArray(),
                当时的提交 = words.Select((word, i) => new
                {
                    编号 = i + 1, 时间 = TrailTime(word.Unit.Timestamp), 来源 = UtteranceAttribution.ArchiveSpeaker(word.Unit),
                    文字 = TrailShort(word.Unit.Text, ReviewContext.MaxRecordChars), archive_search_ref = word.Alias
                }).ToArray(),
                这次回看材料里我说过的话 = own == null ? null : new {
                    时间 = TrailTime(own.Timestamp), 文字 = own.Text,
                    整段列于来源 = CitesTrailUnit(focus, own), archive_search_ref = ownAlias
                },
                翻当时 = places.Length == 0 ? null : TrailPlace.Navigation,
                范围 = "来源可能由程序随记，也可能只涉及其中一个气泡。按记录翻看我的想法，可能有省略。用 history: 接笔记编号可换一篇为落点。"
            });
            if (Encoding.UTF8.GetByteCount(json) > ChatHistoryMaterialBytes) return null;
            return new ThoughtTrail(json, evidence.Distinct().ToArray(), alone)
            {
                Places = places,
                HistoryPage = new(anchor, chosen.Select(x => x.Note).ToArray(), words.Select(x => x.Unit).ToArray(), own)
            };
        }
    }
}
