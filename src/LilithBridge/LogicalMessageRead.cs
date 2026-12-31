using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LilithBridge;

internal sealed record ExperienceBodyView(string Block, string DataJson, IReadOnlyList<RequestSourceBody> Bodies)
{
    internal MemoryTurn[]? MappedCopies { get; init; }
    // Renderer-owned selection receipt. A rendered neighbour is body supply,
    // not another semantic seed. Never reconstruct this from free JSON/text.
    internal string ProgramBlockId { get; init; } = "";
    internal IReadOnlyList<LogicalDialogueUnit> Units { get; init; } = Array.Empty<LogicalDialogueUnit>();
    internal IReadOnlyList<string> DirectEventIds {get;init;} = Array.Empty<string>();
    internal IReadOnlyList<string> AnchorEventIds {get;init;} = Array.Empty<string>();
    internal IReadOnlyList<string> SparkEventIds {get;init;} = Array.Empty<string>();
    internal IReadOnlyList<string> ProbeEventIds {get;init;} = Array.Empty<string>();
}
// The two searches still own separate ranks, labels and source locations.
// When the stored order is unambiguous, both receipts describe one visible
// passage. Never split or parse the original words to reconstruct a row.
internal sealed class RecallPassage
{
    private readonly IReadOnlyList<LogicalDialogueUnit> _lexical, _semantic;
    private readonly LogicalDialogueUnit[] _order;
    private readonly Dictionary<string, int> _positions;
    private readonly string[] _lines;

    private RecallPassage(IReadOnlyList<LogicalDialogueUnit> lexical, IReadOnlyList<LogicalDialogueUnit> semantic,
        LogicalDialogueUnit[] order)
    {
        _lexical = lexical;
        _semantic = semantic;
        _order = order;
        _positions = order.Select((u, i) => (u.Key, i)).ToDictionary(t => t.Key, t => t.i, StringComparer.Ordinal);
        _lines = new string[order.Length];
    }

    internal static IReadOnlyList<LogicalDialogueUnit> UnitsOf(IReadOnlyList<MemoryTurn> turns) =>
        turns is LogicalDialogueSelection selected ? selected.Units : LogicalDialogueCatalog.Build(turns).Units;

    internal static RecallPassage? TryJoin(IReadOnlyList<MemoryTurn> lexical, IReadOnlyList<MemoryTurn> semantic)
    {
        if (lexical.Count == 0 || semantic.Count == 0) return null;
        var a = UnitsOf(lexical); var b = UnitsOf(semantic);
        var order = a.Concat(b).OrderBy(u => u.Timestamp).ThenBy(u => u.FirstSequence).ToArray();
        if (a.Count == 0 || b.Count == 0 || order.Any(u => u.Timestamp == default || u.FirstSequence <= 0
                || u.SessionId.Length == 0) || order.Sum(u => u.SourceSpans.Count) != lexical.Count + semantic.Count
            || order.Select(u => u.Key).Distinct(StringComparer.Ordinal).Count() != order.Length
            || order.SelectMany(u => u.SourceSpans).Select(s => s.EventId).Distinct(StringComparer.Ordinal).Count()
                != lexical.Count + semantic.Count) return null;
        // One message can span multiple bubbles. If the clocks overlap
        // across messages or disagree with the stored order, keep both
        // original readings. Do not invent a chronology across sessions.
        var last = new Dictionary<string, long>(StringComparer.Ordinal);
        MemoryTurn? prior = null;
        foreach (var unit in order)
        foreach (var turn in unit.Members)
        {
            if (turn.Timestamp == default || turn.Sequence <= last.GetValueOrDefault(unit.SessionId)
                || prior != null && (turn.Timestamp < prior.Timestamp
                    || turn.Timestamp == prior.Timestamp && unit.SessionId != prior.SessionId))
                return null;
            last[unit.SessionId] = turn.Sequence;
            prior = turn;
        }
        return new(a, b, order);
    }

    internal IReadOnlyList<LogicalDialogueUnit> Units(string id) => id == "lexical" ? _lexical : _semantic;
    internal LogicalDialogueUnit? Previous(LogicalDialogueUnit unit)
    {
        int i = _positions[unit.Key];
        return i > 0 ? _order[i - 1] : null;
    }
    internal void Record(LogicalDialogueUnit unit, string line) => _lines[_positions[unit.Key]] = line;
    internal string Body() => string.Join(Environment.NewLine, _lines) + Environment.NewLine;
}

internal sealed record ConversationWindowEdge(string Session, string EventId, long Sequence);
internal sealed record ConversationPageAnchor(string Key, string Version, ConversationWindowEdge? Window = null)
{
    internal string Reference => Window == null ? "#earlier" : "#older";
}
// Never serialize a generation key, body or the unconfirmed tail as a turn.
internal sealed record PreviousReplyReceipt(string Key, string Version, string Message, string Status);
internal sealed record LogicalMessageReadOptions(string Reference = "", string Cursor = "", int Offset = 0, int BodyChars = 0)
{
    // Set by the tool owner, never by the model's locator or question.
    [JsonIgnore] internal bool ReadPointedManuscript { get; init; }
}
internal sealed record LogicalMessagePage([property: JsonIgnore] LogicalDialogueUnit Unit,
    int Offset, string Text, bool BodyIncluded, int? NextOffset, string NextCursor,
    [property: JsonIgnore] IReadOnlyList<ReviewMaterialView> SourceViews);

// Full units and raw versions are private revalidation evidence. Render only the
// explicit page projection below; never serialize a unit's private member bodies.
internal sealed record LogicalMessageReadPacket(string Status, string Reason,
    [property: JsonIgnore] IReadOnlyList<LogicalDialogueUnit> Units,
    [property: JsonIgnore] IReadOnlyList<LogicalMessagePage> Pages,
    [property: JsonIgnore] IReadOnlyDictionary<string, string> MemberVersions,
    [property: JsonIgnore] IReadOnlyDictionary<string, string> SourceContexts,
    bool CrossSessionRead = true, bool WritableCurrentSession = false)
{
    [JsonIgnore] internal IReadOnlyList<ReplySetting>? ReplySettings { get; init; }
    [JsonIgnore] internal HeardThen? Then { get; init; }
    [JsonIgnore] internal LogicalMessagePage? ExchangeReply =>
        Then is { HasSpeech: true } focus && focus.InputIndex + 1 < Pages.Count ? Pages[focus.InputIndex + 1] : null;
    internal bool IncludeOpportunities { get; init; }
    [JsonIgnore] internal PointedManuscript? Pointed { get; init; }
    internal bool OfferPointed { get; init; }
    internal bool SlimSchema { get; init; }
    [JsonIgnore] internal DraftConversationRead? DraftRead { get; init; }
    [JsonIgnore] internal PendingConversation? PendingRead { get; init; }
    [JsonIgnore] internal EditionConversationRead? EditionRead { get; init; }
    [JsonIgnore] internal object? NextEditionRead { get; init; }
    internal bool DraftMaterialOmitted { get; init; }
    internal bool OfferMoreDraft { get; init; }
    internal bool PreviousSession { get; init; }
    [JsonIgnore] internal ConversationWindowEdge? Window { get; init; }
    [JsonIgnore] internal string WindowPhrase { get; init; } = "";
    [JsonIgnore] internal PreviousReplyReceipt? PreviousReply { get; init; }
    internal bool ProgramRead { get; init; }
    internal ConversationPageAnchor? Earlier { get; init; }
    internal bool OlderInConversation { get; init; }
    internal ConversationPageAnchor? Before { get; init; }
    internal DaySourceDependency? ThoughtSource { get; init; }
    internal IReadOnlyList<MemoryTurn> ActualSourceRecords => Pages.Where(p => p.BodyIncluded)
        .SelectMany(page => {
            var members = page.Unit.Members.ToDictionary(ReviewContext.ShortId, StringComparer.Ordinal);
            return page.SourceViews.Select(view => members[view.Id]);
        })
        .DistinctBy(t => t.EventId).ToArray();
    internal IReadOnlyList<ReviewMaterialView> ActualSourceViews => Pages.Where(p => p.BodyIncluded)
        .SelectMany(p => p.SourceViews).Distinct().ToArray();
    internal string Json => ReplySettings != null && Pages.All(p => p.BodyIncluded) ? ReplySetting.Render(this, ReplySettings)
        : Then != null && Pages.All(p => p.BodyIncluded) ? Then.Render(this)
        : (PreviousSession || Window != null || DraftRead != null || PendingRead != null && Status == "ok" || EditionRead != null) && Pages.All(p => p.BodyIncluded)
        ? LogicalMessageProjection.ConversationJson(this) : LogicalMessageProjection.PacketJson(this);
    internal LogicalMessageReadPacket ProjectBodies(IReadOnlyCollection<string> bodyKeys, string reason = "logical_message_count_budget") => this with {
        Pointed = Pages.Count == 1 && bodyKeys.Contains(Pages[0].Unit.Key) ? Pointed : null,
        Reason = Pages.Any(page => !bodyKeys.Contains(page.Unit.Key)) ? reason : Reason,
        Pages = Pages.Select(page => bodyKeys.Contains(page.Unit.Key) ? page : page with { Text = "", BodyIncluded = false,
            NextOffset = page.Offset, NextCursor = LogicalMessageProjection.Cursor(page.Unit, this, page.Offset),
            SourceViews = Array.Empty<ReviewMaterialView>() }).ToArray()
    };
    internal LogicalMessageReadPacket ProjectOmitted(string reason = "existing_request_budget") => this with {
        Status = "body_omitted", Reason = reason, Pointed = null,
        Pages = Pages.Select(page => page with { Text = "", BodyIncluded = false,
            NextOffset = page.Offset, NextCursor = LogicalMessageProjection.Cursor(page.Unit, this, page.Offset),
            SourceViews = Array.Empty<ReviewMaterialView>() }).ToArray()
    };
}

internal static class LogicalMessageProjection
{
    internal static string StateStamp(LogicalDialogueUnit unit, LogicalMessageReadPacket packet) =>
        MemoryStore.SemanticTextHash(JsonSerializer.Serialize(new { unit.VersionFingerprint,
            members = unit.Members.Select(t => new { t.EventId,
                version = packet.MemberVersions.GetValueOrDefault(t.EventId),
                context = packet.SourceContexts.GetValueOrDefault(t.EventId) }).ToArray() }, DialogueMaterialEnvelope.DataJson));

    internal static string Cursor(LogicalDialogueUnit unit, LogicalMessageReadPacket packet, int offset)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {
            v = 1, reference = unit.Key, fingerprint = StateStamp(unit, packet), offset }, DialogueMaterialEnvelope.DataJson));
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static bool ValidCursor(LogicalDialogueUnit unit, LogicalMessageReadPacket packet, string cursor, int offset)
    {
        if (cursor.Length == 0) return offset == 0;
        if (cursor.Length > 4096) return false;
        try
        {
            string value = cursor.Replace('-', '+').Replace('_', '/');
            value += new string('=', (4 - value.Length % 4) % 4);
            using var doc = JsonDocument.Parse(Convert.FromBase64String(value)); var root = doc.RootElement;
            return root.GetProperty("v").GetInt32() == 1 && root.GetProperty("reference").GetString() == unit.Key
                && root.GetProperty("fingerprint").GetString() == StateStamp(unit, packet)
                && root.GetProperty("offset").GetInt32() == offset;
        }
        catch (Exception error) when (error is FormatException or JsonException or InvalidOperationException or KeyNotFoundException) { return false; }
    }

    internal static IReadOnlyList<ReviewMaterialView> PageViews(LogicalDialogueUnit unit, int offset, int chars)
    {
        var byId = unit.Members.ToDictionary(t => t.EventId, StringComparer.Ordinal);
        var result = new List<ReviewMaterialView>();
        foreach (var span in unit.SourceSpans)
        {
            int start = Math.Max(offset, span.OffsetInUnit), end = Math.Min(offset + chars, span.OffsetInUnit + span.Chars);
            if (end <= start || !byId.TryGetValue(span.EventId, out var raw)) continue;
            int sourceStart = span.SourceOffset + start - span.OffsetInUnit, length = end - start;
            result.Add(new(ReviewContext.ShortId(raw), raw.Role == "user" ? "player" : "lilith", raw.Timestamp,
                raw.DeliveryState, sourceStart, raw.Text.Length, raw.Text.Substring(sourceStart, length),
                sourceStart != 0 || sourceStart + length != raw.Text.Length, RawTextPreserved: true));
        }
        return result;
    }

    // Autonomous slim recent_chat only. The packet retains all fingerprints,
    // source records and proof ranges. For a whole, contiguous message each
    // bubble maps to exactly one complete source. Give that mapping once.
    internal static object? CompactRecent(LogicalMessagePage page, LogicalMessageReadPacket packet)
    {
        var unit = page.Unit;
        if (!page.BodyIncluded || page.Offset != 0 || page.NextOffset != null || page.Text != unit.Text
            || unit.HasGaps || !unit.HeadKnown || page.SourceViews.Count != unit.SourceSpans.Count
            || unit.SourceSpans.Count != unit.Members.Count) return null;
        var members = unit.Members;
        if (members.Count == 1 && ManuscriptReference.RecordedOn(members[0])) return null;
        var index = new List<object>(members.Count);
        int at = 0;
        for (int i = 0; i < members.Count; i++)
        {
            var raw = members[i]; var span = unit.SourceSpans[i]; var view = page.SourceViews[i];
            if (raw.Origin != unit.Origin || raw.Role != unit.Role || raw.SessionId != unit.SessionId
                || raw.SourceEventId != unit.SourceEventId || raw.EventId != span.EventId
                || span.OffsetInUnit != at || span.SourceOffset != 0 || span.Chars != raw.Text.Length
                || view.Offset != 0 || view.Truncated || view.TotalChars != span.Chars
                || view.Text != raw.Text || view.Id != ReviewContext.ShortId(raw)) return null;
            index.Add(new {
                event_id = raw.EventId, source_ref = view.Id, offset_in_unit = at, chars = span.Chars,
                delivery_state = raw.DeliveryState, sequence = raw.Sequence, revision = raw.Revision,
                time = raw.Timestamp.ToString("O"),
                source_revision_association = packet.SourceContexts.TryGetValue(raw.EventId, out var context) && context.Length > 0
                    ? "natural_revision_link_present; earlier_wording_is_history_not_current_fact" : null,
                reported_speech = UtteranceAttribution.Reported(raw.Role, raw.Text)
            });
            at += span.Chars;
        }
        if (at != page.Text.Length) return null;
        var entry = new {
            message_ref = unit.Key, role = unit.Role, origin = unit.Origin, session_id = unit.SessionId,
            request_id = unit.RequestId, source_event_id = unit.SourceEventId,
            unit_kind = unit.IsMessage ? "message" : "independent_utterance",
            coverage = unit.Coverage, head_known = unit.HeadKnown, tail_known = unit.TailKnown, has_gaps = false,
            offset = 0, total_chars = page.Text.Length, speaker = UtteranceAttribution.ArchiveSpeaker(unit),
            text = page.Text, body_included = true, supplied_view_complete = true,
            next_offset = page.NextOffset, next_cursor = page.NextCursor,
            member_index = index, text_basis = "raw_utf16", program_gaps = Array.Empty<object>()
        };
        return packet.IncludeOpportunities && UtteranceAttribution.ProgramOpportunity(unit) is {} opportunity
            ? ContextDiscoveryScope.Attach(entry, "program_opportunity", opportunity) : entry;
    }

    internal static object Message(LogicalDialogueUnit unit, int offset, string text, bool bodyIncluded,
        int? nextOffset, string nextCursor, IReadOnlyList<ReviewMaterialView>? views = null, bool writable = false,
        IReadOnlyCollection<string>? revisionAssociations = null, bool includeOpportunities = false,
        PointedManuscript? pointed = null, bool offerPointed = false, bool slimSchema = false)
    {
        var members = unit.Members;
        var byId = members.ToDictionary(raw => raw.EventId, StringComparer.Ordinal);
        var entry = new {
        message_ref = unit.Key, version_fingerprint = unit.VersionFingerprint, text_sha256 = unit.TextHash,
        role = unit.Role, origin = unit.Origin, session_id = unit.SessionId, request_id = unit.RequestId,
        source_event_id = unit.SourceEventId, unit_kind = unit.IsMessage ? "message" : "independent_utterance",
        coverage = unit.Coverage, head_known = unit.HeadKnown, tail_known = unit.TailKnown, has_gaps = unit.HasGaps,
        offset, total_chars = unit.Text.Length, speaker = UtteranceAttribution.ArchiveSpeaker(unit), text, body_included = bodyIncluded,
        supplied_view_complete = bodyIncluded && offset == 0 && nextOffset == null,
        next_offset = nextOffset, next_cursor = nextCursor,
        member_index = members.Select(raw => new {
            event_id = raw.EventId, text_sha256 = RequestSourceBody.Hash(raw.Text),
            record_fingerprint = LogicalDialogueCatalog.RawFingerprint(raw), role = raw.Role, origin = raw.Origin,
            delivery_state = raw.DeliveryState, session_id = raw.SessionId, sequence = raw.Sequence,
            source_event_id = raw.SourceEventId, revision = raw.Revision, time = raw.Timestamp.ToString("O"),
            source_ref = writable && bodyIncluded && views?.Any(v => v.Id == ReviewContext.ShortId(raw)) == true ? ReviewContext.ShortId(raw) : null,
            source_revision_association = revisionAssociations?.Contains(raw.EventId) == true
                ? "natural_revision_link_present; earlier_wording_is_history_not_current_fact" : null,
            reported_speech = UtteranceAttribution.Reported(raw.Role, raw.Text)
        }).ToArray(),
        source_spans = unit.SourceSpans.Select(span => new {
            event_id = span.EventId, text_sha256 = RequestSourceBody.Hash(byId[span.EventId].Text),
            offset_in_unit = span.OffsetInUnit, source_offset = span.SourceOffset, chars = span.Chars }).ToArray(),
        program_gaps = unit.Gaps.Select(gap => new { offset_in_unit = gap.OffsetInUnit, chars = gap.Chars,
            reason = gap.Reason, before_event_id = gap.BeforeEventId, after_event_id = gap.AfterEventId,
            qualification = "program_marker_not_source_text" }).ToArray(),
        supplied_source_ranges = (views ?? Array.Empty<ReviewMaterialView>()).Select(view => new {
            source_ref = writable ? view.Id : null, offset = view.Offset, chars = view.Text.Length,
            total_chars = view.TotalChars, text_basis = "raw_utf16", truncated = view.Truncated }).ToArray()
        };
        if (bodyIncluded && members.Count == 1 && ManuscriptReference.RecordedOn(members[0]))
        {
            if (pointed?.EventId == members[0].EventId)
                return ContextDiscoveryScope.Attach(entry, "pointed_manuscript", pointed.Projection());
            if (offerPointed) return ContextDiscoveryScope.Attach(entry, "pointed_manuscript", PointedLocator(unit, slimSchema));
        }
        return bodyIncluded && includeOpportunities && UtteranceAttribution.ProgramOpportunity(unit) is {} opportunity
            ? ContextDiscoveryScope.Attach(entry, "program_opportunity", opportunity) : entry;
    }

    private static object PointedLocator(LogicalDialogueUnit unit, bool slimSchema) => new
    {
        note = "可用这条消息的定位符查当时所指的稿页选段，若仍可读。",
        read_with = slimSchema ? (object)new { scope = "archive_search", @ref = unit.Key }
            : new { mode = "message", message_ref = unit.Key }
    };

    // Keep the full proof in the local packet. On the wire, preserve the actual
    // text, gaps, reported speech, links and revision warnings without repeating
    // archive identifiers, character offsets and hashes for every bubble.
    internal static string ConversationJson(LogicalMessageReadPacket packet)
    {
        var labels = packet.Pages.Select((p, i) => (p.Unit, Position: i + 1))
            .Where(row => row.Unit.Role == "user")
            .ToDictionary(row => row.Unit.AnchorEventId, row => row, StringComparer.Ordinal);
        var messages = new List<object>();
        LogicalDialogueUnit? prior = null;
        foreach (var page in packet.Pages)
        {
            var unit = page.Unit;
            var members = unit.Members;
            var entry = new Dictionary<string, object>
            {
                ["role"] = unit.Role, ["origin"] = unit.Origin,
                ["time"] = unit.Timestamp.ToLocalTime().ToString("O"),
                ["speaker"] = UtteranceAttribution.ArchiveSpeaker(unit), ["text"] = page.Text
            };
            if (packet.PendingRead is {} note)
            {
                entry["page_position"] = messages.Count + 1;
                entry["relation_to_note"] = note.Original(unit) ? "写纸条所用材料里的交谈" : "写纸条之后的交谈";
            }
            else if (packet.EditionRead is {} edition)
            {
                entry["page_position"] = messages.Count + 1;
                entry["relation_to_edition"] = edition.Relation(unit);
            }
            else if (packet.DraftRead is {} draft)
            {
                entry["page_position"] = messages.Count + 1;
                entry["relation_to_draft"] = draft.Relation(unit);
            }
            else entry["message_ref"] = unit.Key;
            if (packet.OfferPointed && members.Count == 1 && ManuscriptReference.RecordedOn(members[0]))
                entry["pointed_manuscript"] = PointedLocator(unit, packet.SlimSchema);
            if (prior != null && unit.SessionId != prior.SessionId)
                entry["different_session"] = true;
            else if (prior != null && (prior.LastSequence <= 0 || unit.FirstSequence != prior.LastSequence + 1))
                entry["gap_before"] = true;
            if (unit.Role == "assistant")
            {
                if (packet.IncludeOpportunities && UtteranceAttribution.ProgramOpportunity(unit) is {} opportunity)
                    entry["program_opportunity"] = opportunity;
                if (packet.PreviousReply is {} receipt && unit.Key == receipt.Message)
                {
                    entry["display"] = receipt.Status;
                    entry["received_ref"] = "#received";
                    entry["available"] = "当时生成的公开原文仍在，含后段。这一页只列已展示的文字。可用 received_ref 单独读原文。";
                }
                if (!unit.HeadKnown) entry["start_uncertain"] = true;
                if (unit.HasGaps) entry["has_gaps"] = true;
                if (labels.TryGetValue(unit.SourceEventId, out var user))
                {
                    if (packet.DraftRead == null && packet.PendingRead == null && packet.EditionRead == null) entry["reply_to"] = user.Unit.Key;
                    else entry["reply_to_position"] = user.Position;
                }
                else entry["player_link"] = unit.SourceEventId.Length == 0 ? "not_recorded" : "outside_page";
            }
            if (members.Any(m => packet.SourceContexts.TryGetValue(m.EventId, out var ctx) && ctx.Length > 0))
                entry["revision"] = "有后续更正，旧说法仅为当时记录";
            var report = members.Select(m => UtteranceAttribution.Reported(m.Role, m.Text)).FirstOrDefault(r => r != null);
            if (report != null) entry["reported_speech"] = report;
            messages.Add(entry);
            prior = unit;
        }
        if (packet.PendingRead is { } pending)
            return ReviewContext.Serialize(new {
                status = packet.Status, reason = packet.Reason, mode = "message",
                read_domain = "qualified_archive_logical_messages_read_only",
                written = pending.Paper.CreatedAt.ToLocalTime().ToString("O"),
                original = pending.IncludeOriginal ? new { status = "你当时写下的纸条原稿，尚未投递", text = pending.Paper.Text } : null,
                messages,
                completeness_note = messages.Count == 0 ? "只有纸条原稿，没有可核对的当时交谈。"
                    : "按时间摘录，可能缺段。当时的材料未必是写纸条的理由，后来的话也可能已经换题。"
            });
        if (packet.EditionRead != null)
            return ReviewContext.Serialize(new {
                status = packet.Status, reason = packet.Reason, mode = "message",
                read_domain = "qualified_archive_logical_messages_read_only",
                messages, omitted_by_limit = packet.DraftMaterialOmitted, next = packet.NextEditionRead,
                completeness_note = "只列有记录的存稿同轮输入、同请求已展示的回答，以及对方后来明确指向这一版的交谈。可能有缺段，不能据此确定创作原因。"
            });
        if (packet.DraftRead != null)
            return ReviewContext.Serialize(new {
                status = packet.Status, reason = packet.Reason, mode = "message",
                read_domain = "qualified_archive_logical_messages_read_only",
                at = packet.DraftRead.Line.WrittenAt.ToLocalTime().ToString("O"),
                messages, page = packet.DraftRead.Page + 1, omitted_by_limit = packet.DraftMaterialOmitted,
                more_ref = packet.OfferMoreDraft ? "#draft_more" : null,
                next = !packet.OfferMoreDraft ? null : packet.SlimSchema
                    ? "scope=continue_last 可翻到本次略去的片段。" : "mode=read、source_refs=[\"#draft_more\"] 可翻到本次略去的片段。",
                completeness_note = "页内按时间列出。旧稿关联的材料包括当时读到的片段。其后只列近期交谈，可能缺段，未必与旧稿有关。"
            });
        return ReviewContext.Serialize(new {
            status = packet.Status, reason = packet.Reason, mode = "message",
            read_domain = "qualified_archive_logical_messages_read_only",
            position = packet.Before != null ? "这一页在上一页之前，页内从早到晚"
                : packet.Window == null ? "上次交谈末尾"
                : packet.WindowPhrase.Length == 0 ? "本次交谈在当前窗口之前的一页" : "本次交谈在窗口之前，含所查原词的一段",
            messages, has_earlier_in_session = packet.OlderInConversation, earlier_ref = packet.Earlier?.Reference,
            completeness_note = "按先后列出这段交谈中可读的玩家原话和已展示回复，可能有缺段。相邻不代表应答，未记录关联也不能推断原因。"
        });
    }

    internal static string PacketJson(LogicalMessageReadPacket packet, string mode = "message") => ReviewContext.Serialize(new {
        status = packet.Status, reason = packet.Reason, mode,
        read_domain = packet.CrossSessionRead ? "qualified_archive_logical_messages_read_only" : "current_session_logical_messages",
        messages = packet.Pages.Select(page => Message(page.Unit, page.Offset, page.Text, page.BodyIncluded,
            page.NextOffset, page.NextCursor, page.SourceViews, packet.WritableCurrentSession,
            packet.SourceContexts.Where(p => p.Value.Length > 0).Select(p => p.Key).ToArray(), packet.IncludeOpportunities, packet.Pointed)).ToArray(),
        omitted_messages = OmissionLocators(packet),
        completeness_note = "Complete means the supplied qualified view/range only; gaps and unknown generation tail remain explicit. Member index and a whole-view hash do not grant citation to unseen text. message_ref/cursor locate data, not permission."
    });

    internal static object[] OmissionLocators(LogicalMessageReadPacket packet) => packet.Pages.Where(p => !p.BodyIncluded)
        .Select(p => (object)new { message_ref = p.Unit.Key,
            version_fingerprint = p.Unit.VersionFingerprint, reason = packet.Reason,
            next_read = new { mode = "message", message_ref = p.Unit.Key, message_cursor = p.NextCursor,
                message_offset = p.Offset, message_body_chars = 0 } }).ToArray();

    internal static string OmissionJson(LogicalMessageReadPacket packet, string mode = "message", string reason = "existing_request_budget")
        => PacketJson(packet.ProjectOmitted(reason), mode);
}

internal sealed partial class MemoryStore
{
    internal static ExperienceBodyView RenderExperienceBodyView(IReadOnlyList<MemoryTurn> turns, string blockId = "experience_recall", IEnumerable<string>? directEventIds = null, IEnumerable<string>? anchorEventIds = null, IEnumerable<string>? sparkEventIds = null, bool includeHeader = true, IEnumerable<string>? probeEventIds = null,
        bool includeOpportunities = false)
        => RenderDialogueExperienceView(turns, null, blockId, directEventIds, anchorEventIds, sparkEventIds, includeHeader, probeEventIds, includeOpportunities);

    internal static ExperienceBodyView RenderDialogueExperienceView(IReadOnlyList<MemoryTurn> turns,
        IReadOnlyDictionary<string, string>? viaInput, string blockId, IEnumerable<string>? directEventIds = null, IEnumerable<string>? anchorEventIds = null, IEnumerable<string>? sparkEventIds = null, bool includeHeader = true, IEnumerable<string>? probeEventIds = null,
        bool includeOpportunities = false, RecallPassage? passage = null)
    {
        if (turns.Count == 0) return new("", "", Array.Empty<RequestSourceBody>());
        var units = passage?.Units(blockId) ?? RecallPassage.UnitsOf(turns);
        var revisions = turns.Where(t => t.NaturalMemoryReadContext.Length > 0).Select(t => t.EventId).ToHashSet(StringComparer.Ordinal);
        var sparkSet = (sparkEventIds ?? Array.Empty<string>()).ToHashSet(StringComparer.Ordinal);
        var probeSet = (probeEventIds ?? (turns as LogicalDialogueSelection)?.ProbeEventIds ?? Array.Empty<string>())
            .ToHashSet(StringComparer.Ordinal);
        var textBuilder = new StringBuilder();
        if (includeHeader) textBuilder.AppendLine("[找回的过往原话（历史片段，非当前事实）]");
        var bodies = new List<RequestSourceBody>();
        for (int at = 0; at < units.Count; at++)
        {
            var unit = units[at]; var byId = unit.Members.ToDictionary(t => t.EventId, StringComparer.Ordinal);
            string who = UtteranceAttribution.SingleInputSource(unit.Members)
                ?? DialogueMaterialEnvelope.FormatSpeakerLabel(unit.Role, DialogueMaterialEnvelope.IsNativeTurnRecords(unit.Members));
            string time = unit.Timestamp == default ? "" : unit.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            string head = time.Length > 0 ? time + " | " + who : who;
            string attribution = "";
            bool isSpark = unit.Members.Any(m => sparkSet.Contains(m.EventId));
            bool isProbe = unit.Members.Any(m => probeSet.Contains(m.EventId));
            string tag = isSpark ? "[联想碎片]" : isProbe ? "[跨时段对照 · 仅供参考]" : "";
            var notes = new List<string>();
            // Selection can skip whole turns even when each selected message
            // is intact. Do not imply a reply or describe any omitted content.
            var previous = passage != null ? passage.Previous(unit) : at > 0 ? units[at - 1] : null;
            if (previous != null && unit.SessionId.Length > 0 && previous.SessionId.Length > 0)
            {
                if (previous.SessionId != unit.SessionId) notes.Add("另一次会话");
                else if (previous.LastSequence > 0 && unit.FirstSequence > 0
                    && unit.FirstSequence - previous.LastSequence != 1) notes.Add("记录不连续");
            }
            if (!unit.HeadKnown || !unit.TailKnown || unit.HasGaps) notes.Add("片段可能不完整");
            if (unit.Members.Any(m => revisions.Contains(m.EventId))) notes.Add("有关联更正");
            if (unit.IsMessage && viaInput != null && viaInput.TryGetValue(unit.VersionFingerprint, out var terms))
                notes.Add("用本轮的" + terms + "从当时的输入找到这句答话");
            var firstReport = unit.Members.Select(m => UtteranceAttribution.Reported(m.Role, m.Text)).FirstOrDefault(r => r != null);
            if (firstReport != null) notes.Add("含转述前缀“" + firstReport.source_label + "”未核实");
            if (includeOpportunities && UtteranceAttribution.ProgramOpportunity(unit) is {} opportunity)
                notes.Add(opportunity);
            string noteSuffix = notes.Count > 0 ? "（" + string.Join("；", notes) + "）" : "";
            string unitText = unit.Text.Replace("\n[logical_source_gap: non-contiguous recorded fragments; no missing text supplied]\n", " …… ", StringComparison.Ordinal);
            string label = blockId switch
            {
                "lexical" => "关联原话", "semantic" => "语义原话", "revision" => "修订引文", _ => ""
            };
            if (label.Length > 0)
            {
                label += (at + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                // These lines share a single carrier in the model request.
                // Keep the voice attached to the original words, even after
                // a gap note. Preserve special labels for clicks and scenes.
                bool ordinary = who is "玩家" or "莉莉丝" && !DialogueMaterialEnvelope.IsLocalFallbackTurnRecords(unit.Members);
                if (ordinary)
                {
                    head = time.Length == 0 ? label : label + " | " + time;
                    attribution = unit.Role == "user" ? "玩家当时说  " : "你（莉莉丝）当时说  ";
                }
                else head = label + " | " + head;
            }
            string line = $"- {tag}[{head}]{noteSuffix} {attribution}{unitText}";
            passage?.Record(unit, line);
            textBuilder.AppendLine(line);
            foreach (var span in unit.SourceSpans)
                if (byId.TryGetValue(span.EventId, out var raw) && span.SourceOffset == 0 && span.Chars == raw.Text.Length
                    && unit.Text.Substring(span.OffsetInUnit, span.Chars) == raw.Text)
                {
                    var body = new RequestSourceBody("utterance", raw.EventId, raw.Text,
                        "runtime_context.experience_blocks[" + blockId + "].messages[" + at + "].text",
                        raw.Role, raw.Origin, raw.DeliveryState, span.OffsetInUnit, span.Chars)
                    { ExperienceLabel = label, ExperienceLine = line, InputEvidence = UtteranceAttribution.InputEvidence(raw) };
                    if (body.Qualified) bodies.Add(body);
                }
        }
        return new(textBuilder.ToString(), "", bodies) {
            ProgramBlockId = blockId,
            Units = units,
            AnchorEventIds=(anchorEventIds??Array.Empty<string>()).Where(id=>turns.Any(t=>t.EventId==id)).Distinct(StringComparer.Ordinal).ToArray(),
            DirectEventIds=(directEventIds ?? (turns as LogicalDialogueSelection)?.DirectHitEventIds ?? Array.Empty<string>())
                .Where(id=>turns.Any(t=>t.EventId==id)).Distinct(StringComparer.Ordinal).ToArray(),
            SparkEventIds=sparkSet.Where(id=>turns.Any(t=>t.EventId==id)).ToArray(),
            ProbeEventIds=probeSet.Where(id=>turns.Any(t=>t.EventId==id)).ToArray()
        };
    }

    private bool LogicalMessageReadAllowed(string query, BridgeConfig config, bool crossSession) =>
        !MemorySemantics.DeclinesArchiveRecall(query)
        && string.Equals(System.IO.Path.GetFullPath(config.DataDirectory), _root, StringComparison.OrdinalIgnoreCase)
        && (!crossSession || _longTermEnabled && _experienceArchiveEnabled && config.LongTermMemoryEnabled && config.ExperienceArchiveEnabled);

    private LogicalDialogueCatalog CurrentLogicalMessageCatalog() => GetExperienceLogicalCatalog(dialogueOnly: true);

    private LogicalMessageReadPacket LogicalMessagePacket(IReadOnlyList<LogicalDialogueUnit> units, bool crossSession, bool writable)
    {
        var raw = units.SelectMany(u => u.Members).DistinctBy(t => t.EventId).ToArray();
        var packet = new LogicalMessageReadPacket("ok", "qualified_logical_message_view", units, Array.Empty<LogicalMessagePage>(),
            raw.ToDictionary(t => t.EventId, t => SourceVersion("utterance", t).Fingerprint, StringComparer.Ordinal),
            raw.ToDictionary(t => t.EventId, NaturalMemoryContext, StringComparer.Ordinal), crossSession, writable);
        return packet with { Pages = units.Select(unit => new LogicalMessagePage(unit, 0, unit.Text, true, null, "",
            LogicalMessageProjection.PageViews(unit, 0, unit.Text.Length))).ToArray() };
    }

    internal LogicalMessageReadPacket? CaptureLogicalMessageSupply(IReadOnlyList<MemoryTurn> records, string query, BridgeConfig config)
    {
        lock (_experienceLock)
        {
            if (!LogicalMessageReadAllowed(query, config, crossSession: false)) return null;
            using var mention = BeginMentionRequest(query, true);
            using var native = BeginNativeDialogueRequest(query, true, config);
            var catalog = CurrentLogicalMessageCatalog(); var ids = records.Select(t => t.EventId).ToHashSet(StringComparer.Ordinal);
            var units = records is LogicalDialogueSelection selected ? selected.Units
                : records.Select(t => catalog.FindByEvent(t.EventId)).Where(u => u != null).Cast<LogicalDialogueUnit>().DistinctBy(u => u.Key).ToArray();
            var current = new List<LogicalDialogueUnit>();
            foreach (var old in units)
            {
                var unit = catalog.FindByKey(old.Key);
                if (unit == null || unit.VersionFingerprint != old.VersionFingerprint || unit.SessionId != _sessionId
                    || unit.Members.Any(t => !ids.Contains(t.EventId))) return null;
                current.Add(unit);
            }
            if (current.SelectMany(u => u.Members).Select(t => t.EventId).Distinct().Count() != ids.Count) return null;
            return LogicalMessagePacket(current, crossSession: false, writable: true) with
                { IncludeOpportunities = config.InterventionInquiryEnabled };
        }
    }

    // Follow an explicit, read-only locator. Neither the model's question
    // nor an old turn ID grants a current-session writable reference.
    // The summary supplies an address, not evidence for each of its sentences.
    // Re-check its version here and again at the outbound boundary.
    private MemoryTurn? CurrentDaySummary(DaySourceDependency source, BridgeConfig config)
    {
        if (!config.CanExpandThoughtSources || !config.MemoryDreamsEnabled || !_dreamsEnabled) return null;
        return GetDayArtifacts(int.MaxValue).FirstOrDefault(t => t.Kind == DayConsolidationKind
            && t.DayProvenanceVersion >= 2 && t.EventId == source.EventId && SourceVersion("day", t) == source
            && IsMentionAllowed(t) && IsNativeSupplyAllowed(t));
    }

    internal LogicalMessageReadPacket? ReadContinuityMessages(string query, BridgeConfig config,
        DaySourceDependency? thought)
    {
        if (thought == null) return ReadPreviousConversation(query, config, false, null);
        lock (_experienceLock)
        {
            if (!LogicalMessageReadAllowed(query, config, crossSession: true)) return null;
            using var mention = BeginMentionRequest(query, true);
            using var native = BeginNativeDialogueRequest(query, true, config);
            IEnumerable<string> events;
            if (thought.Kind == "day")
            {
                var day = CurrentDaySummary(thought, config);
                if (day == null) return null;
                events = day.SourceEventIds;
            }
            else
            {
                if (!config.CanExpandThoughtSources || CaptureExplicitRevisitTarget(thought.EventId) != thought) return null;
                events = ExpandThoughtSourceRecordsForHandle(thought.EventId).Select(t => t.EventId);
            }
            int cap = Math.Clamp(config.ReviewMaxRecords, 1, ReviewContext.MaxRecordsLimit);
            var catalog = CurrentLogicalMessageCatalog();
            var units = events.Select(id => catalog.FindByEvent(id)).OfType<LogicalDialogueUnit>()
                .Where(u => u.Members.All(t => IsMentionAllowed(t) && IsNativeSupplyAllowed(t)))
                .Where(u => u.Origin != LocalFallbackOrigin).DistinctBy(u => u.Key)
                .OrderBy(u => u.Timestamp).ThenBy(u => u.FirstSequence).Take(cap).ToArray();
            return units.Length == 0 ? null : LogicalMessagePacket(units, true, false) with
            {
                IncludeOpportunities = config.InterventionInquiryEnabled,
                ThoughtSource = thought, Reason = thought.Kind == "day" ? "qualified_day_dialogue_sources_within_read_limit"
                    : "qualified_note_dialogue_sources_within_read_limit"
            };
        }
    }

    private bool ConversationReadAllowed(string query, BridgeConfig config, bool programRead) =>
        config.PreviousSessionOnDemandEnabled && LogicalMessageReadAllowed(query, config, true)
        && (!programRead || query.Length == 0 && config.ProactiveScopedReadEnabled
            && ReviewContextModes.Normalize(config.ReviewContextMode) == ReviewContextModes.OnDemand);

    private bool ExchangeReadAllowed(string query, BridgeConfig config, bool programRead) =>
        ConversationReadAllowed(query, config, programRead)
        && (!programRead || config.EmbodiedVerbsEnabled && config.EmbodiedIdleLifeEnabled);

    internal LogicalMessageReadPacket? ReadPreviousConversation(string query, BridgeConfig config,
        bool programRead, ConversationPageAnchor? before)
        => ReadConversationPage(query, config, programRead, before, null, "");

    internal LogicalMessageReadPacket? ReadConversationPage(string query, BridgeConfig config,
        bool programRead, ConversationPageAnchor? before, ConversationWindowEdge? window, string phrase)
    {
        if (before != null && (before.Window != window || phrase.Length > 0)) return null;
        lock (_experienceLock)
        {
            if (!ConversationReadAllowed(query, config, programRead)) return null;
            using var mention = BeginMentionRequest(query, !programRead);
            using var native = BeginNativeDialogueRequest(query, !programRead, config);
            string? session = window == null ? PreviousConversationId() : _sessionId;
            if (session == null) return null;
            var catalog = CurrentLogicalMessageCatalog();
            long cutoff = long.MaxValue;
            if (window != null)
            {
                // The first visible bubble may be in the middle of a reply.
                // Exclude that entire logical message, even across a stride boundary.
                var edge = catalog.FindByEvent(window.EventId);
                if (window.Session != session || edge == null || edge.SessionId != session
                    || !edge.Members.Any(m => m.EventId == window.EventId && m.Sequence == window.Sequence))
                    return null;
                cutoff = edge.FirstSequence;
            }
            var denied = SuppressedExperienceIds();
            var available = catalog.Units.Where(u => u.SessionId == session
                && (window == null || u.FirstSequence > 0 && u.LastSequence < cutoff && u.HeadKnown && !u.HasGaps)
                && u.Members.All(t => IsConversationRecord(t) && IsRequestHistoryRecordAllowed(t, denied)))
                .OrderBy(u => u.FirstSequence).ThenBy(u => u.Timestamp).ToArray();
            int end = before == null ? available.Length : Array.FindIndex(available,
                u => u.Key == before.Key && u.VersionFingerprint == before.Version);
            if (end <= 0) return null;
            int limit = Math.Clamp(config.ReviewMaxRecords, 1, ReviewContext.MaxRecordsLimit);
            if (phrase.Length > 0)
            {
                int match = Array.FindLastIndex(available, u => u.ContainsExact(phrase));
                if (match < 0) return null;
                // Leave room for the player's lead-in or the displayed answer.
                int left = available[match].Role == "assistant" ? limit / 2 : (limit - 1) / 2;
                end = Math.Min(end, Math.Max(0, match - left) + limit);
            }
            int start = Math.Max(0, end - limit);
            var page = available.Skip(start).Take(end - start).ToArray();
            return LogicalMessagePacket(page, true, false) with
            {
                IncludeOpportunities = config.InterventionInquiryEnabled,
                PreviousSession = window == null, Window = window, WindowPhrase = phrase,
                ProgramRead = programRead, Before = before, OlderInConversation = start > 0,
                Earlier = start > 0 && before == null ? new(page[0].Key, page[0].VersionFingerprint, window) : null,
                Reason = window != null ? "current_session_before_window"
                    : before == null ? "previous_session_permitted_tail" : "earlier_in_same_conversation"
            };
        }
    }

    // Join only on an explicit look back. The generated store can contain
    // retries, draft segments and alternate expressions for the same request.
    // Never choose by time or similar wording, or infer a cause from a missing receipt.
    internal PreviousReplyReceipt? CapturePreviousReply(LogicalMessageReadPacket packet, string query, BridgeConfig config)
    {
        if (!packet.PreviousSession || packet.Before != null || !ConversationReadAllowed(query, config, packet.ProgramRead)
            || packet.Pages.LastOrDefault() is not { BodyIncluded: true, Unit: { IsMessage: true, Role: "assistant",
                Origin: "model", HeadKnown: true, HasGaps: false } unit }) return null;
        using var mention = BeginMentionRequest(query, !packet.ProgramRead);
        using var native = BeginNativeDialogueRequest(query, !packet.ProgramRead, config);
        var source = MatchedDisplay(unit, query, config);
        if (source == null || GeneratedReplyProjection.PartialDisplay(source) is not {} display) return null;
        string status = display.Cancelled
            ? "展示中断，后续气泡已取消。玩家读到哪里未知。"
            : "原回复还有后段，缺少展示确认。后段是否显示、玩家是否读过都未知。";
        return new(source.Key, source.VersionFingerprint, unit.Key, status);
    }

    private GeneratedReplySnapshot? MatchedDisplay(LogicalDialogueUnit unit, string query, BridgeConfig config)
    {
        var candidates = GetQualifiedGeneratedReplies(query, config);
        if (RecordedAppend(unit) is not { } append) return MatchReplyUnit(unit, candidates);
        if (VerifiedMain(unit, append) is not { } main) return null;
        var original = MatchReplyUnit(main, candidates);
        return original?.AttemptId == append.Attempt
            && original.ReadMetadata.ShownRanges.All(r => r.MappingState == "exact_display_plan") ? original : null;
    }

    private static GeneratedReplySnapshot? MatchReplyUnit(LogicalDialogueUnit unit, IReadOnlyList<GeneratedReplySnapshot> candidates)
    {
        var matches = candidates
            .Where(s => s.LogicalOwnerKey == unit.Key && s.SessionId == unit.SessionId
                && s.RequestId == unit.RequestId && s.SourceUserId == unit.SourceEventId && s.Origin == unit.Origin)
            .Take(2).ToArray();
        if (matches.Length != 1) return null;
        var source = matches[0];
        var m = source.ReadMetadata;
        if (m.ShownRanges.Length != unit.Members.Count) return null;
        for (int i = 0; i < unit.Members.Count; i++)
        {
            var raw = unit.Members[i];
            var range = m.ShownRanges[i];
            if (range.EventId != raw.EventId || range.RawFingerprint != LogicalDialogueCatalog.RawFingerprint(raw)
                || !string.Equals(range.ActualTextHash, RequestSourceBody.Hash(raw.Text), StringComparison.OrdinalIgnoreCase))
                return null;
        }
        return source;
    }

    internal LogicalMessageReadPacket ReadLogicalMessage(string query, BridgeConfig config, LogicalMessageReadOptions options)
    {
        LogicalMessageReadPacket Failure(string reason) => new("unavailable", reason, Array.Empty<LogicalDialogueUnit>(),
            Array.Empty<LogicalMessagePage>(), new Dictionary<string, string>(), new Dictionary<string, string>());
        lock (_experienceLock)
        {
            if (!LogicalMessageReadAllowed(query, config, crossSession: true)) return Failure("logical_message_read_not_allowed");
            if (options.Reference.Length == 0 || options.Reference.Length > 256 || options.Offset < 0 || options.BodyChars < 0)
                return Failure("invalid_message_read_arguments");
            using var mention = BeginMentionRequest(query, true);
            using var native = BeginNativeDialogueRequest(query, true, config);
            var unit = CurrentLogicalMessageCatalog().FindByKey(options.Reference);
            if (unit == null) return Failure("message_source_unavailable");
            var packet = LogicalMessagePacket(new[] { unit }, crossSession: true, writable: false);
            if (!LogicalMessageProjection.ValidCursor(unit, packet, options.Cursor, options.Offset)) return Failure("message_cursor_stale_or_invalid");
            if (options.Offset > unit.Text.Length || options.Offset > 0 && options.Offset < unit.Text.Length && char.IsLowSurrogate(unit.Text[options.Offset]))
                return Failure("invalid_message_offset");
            int chars = options.BodyChars == 0 ? unit.Text.Length - options.Offset : Math.Min(options.BodyChars, unit.Text.Length - options.Offset);
            if (chars > 0 && options.Offset + chars < unit.Text.Length && char.IsHighSurrogate(unit.Text[options.Offset + chars - 1])) chars--;
            if (chars == 0 && options.Offset < unit.Text.Length && options.BodyChars > 0)
                return Failure("message_page_too_small_for_codepoint");
            int? next = options.Offset + chars < unit.Text.Length ? options.Offset + chars : null;
            var page = new LogicalMessagePage(unit, options.Offset, unit.Text.Substring(options.Offset, chars), true,
                next, next.HasValue ? LogicalMessageProjection.Cursor(unit, packet, next.Value) : "",
                LogicalMessageProjection.PageViews(unit, options.Offset, chars));
            packet = packet with { IncludeOpportunities = config.InterventionInquiryEnabled,
                Pages = new[] { page }, Reason = next.HasValue || options.Offset > 0 ? "qualified_logical_message_page" : "qualified_logical_message_view" };
            return options.ReadPointedManuscript && options.Offset == 0 && chars > 0
                ? WithPointedManuscript(packet, query, config) : packet;
        }
    }

    internal LogicalMessageReadPacket WithPointedManuscript(LogicalMessageReadPacket packet, string query, BridgeConfig config)
    {
        if (!config.SealedEncounterEnabled || packet.Pages.Count != 1
            || packet.Pages[0] is not { BodyIncluded: true, Offset: 0, Text.Length: > 0, Unit.Members.Count: 1 } page
            || !ManuscriptReference.RecordedOn(page.Unit.Members[0])) return packet;
        lock (_experienceLock)
        {
            if (!LogicalMessageReadAllowed(query, config, true)) return packet;
            using var mention = BeginMentionRequest(query, true);
            var turn = page.Unit.Members[0];
            if (!IsRequestHistoryRecordAllowed(turn, SuppressedExperienceIds())) return packet;
            return packet with { Pointed = PointedManuscript.Read(turn, new SealedEncounterWorkspace(_root), this) };
        }
    }

    internal bool TryUseLogicalMessageRead(LogicalMessageReadPacket packet, string query, BridgeConfig config, Func<bool> use)
        => TryUseLogicalMessageReadWithCatalog(packet,query,config,use,null);

    private bool TryUseLogicalMessageReadWithCatalog(LogicalMessageReadPacket packet,string query,BridgeConfig config,
        Func<bool> use,LogicalDialogueCatalog? catalog)
    {
        lock (_experienceLock)
        {
            if (!LogicalMessageReadAllowed(query, config, packet.CrossSessionRead)) return false;
            using var mention = BeginMentionRequest(query, !packet.ProgramRead);
            using var native = BeginNativeDialogueRequest(query, !packet.ProgramRead, config);
            if (packet.IncludeOpportunities && !config.InterventionInquiryEnabled
                && packet.Pages.Any(p => p.BodyIncluded && UtteranceAttribution.ProgramOpportunity(p.Unit) != null))
                return false;
            if (packet.PendingRead is { } note)
            {
                var again = ReadPendingConversation(query, config, note);
                if (again == null || !again.Units.Select(u => u.VersionFingerprint)
                    .SequenceEqual(packet.Units.Select(u => u.VersionFingerprint))) return false;
            }
            if (packet.PreviousSession || packet.Window != null || packet.DraftRead != null || packet.EditionRead != null)
            {
                var fresh = packet.EditionRead is {} edition
                    ? ReadEditionConversation(query, config, packet.ProgramRead, edition)
                    : packet.DraftRead is {} draft
                    ? ReadDraftConversation(query, config, packet.ProgramRead, draft)
                    : ReadConversationPage(query, config, packet.ProgramRead, packet.Before, packet.Window, packet.WindowPhrase);
                if (fresh == null || fresh.DraftMaterialOmitted != packet.DraftMaterialOmitted || fresh.Earlier != packet.Earlier || fresh.OlderInConversation != packet.OlderInConversation
                    || !fresh.Units.Select(u => u.VersionFingerprint).SequenceEqual(packet.Units.Select(u => u.VersionFingerprint)))
                    return false;
            }
            if (packet.ReplySettings is {} settings && (!config.InterventionInquiryEnabled
                || !ExchangeReadAllowed(query, config, packet.ProgramRead) || packet.Pages.Count > config.ReviewMaxRecords
                || !AnswerThoughtsCurrent(settings,packet.Pages.Count,query,config,packet.ProgramRead)
                || !AnswerSourcesCurrent(settings,packet,query,config)
                || settings.Any(s => s.Sequence != null)
                    && !ReplySequenceCurrent(packet, settings, catalog ??= CurrentLogicalMessageCatalog())
                || settings.Any(row => row.Before is {} line && (row.EarlierIndex is not int pos
                    || pos < 0 || pos >= packet.Pages.Count || !OldWordsCurrent(line,packet.Pages[pos].Unit)))
                || settings.Any(row => row.Key != null && GetExactGeneratedReply(row.Key,query,config)?.VersionFingerprint != row.Version)))
                return false;
            if (packet.Then is {} scene && (!ExchangeReadAllowed(query, config, packet.ProgramRead)
                || scene.Before is {} link && (!config.InterventionInquiryEnabled
                    || (catalog ??= CurrentLogicalMessageCatalog()).FindByEvent(link.Event) is not {} original
                    || !OldWordsCurrent(link,original))
                || packet.ProgramRead && scene.Tried
                || packet.Pages.Count > config.ReviewMaxRecords || scene.InputIndex >= packet.Pages.Count
                || scene.Receipts.Any(t => !StillUnspoken(t))
                || !scene.HasSpeech && (scene.Tried || scene.Handling == null || scene.SelfQuestion == null
                    && !scene.Receipts.Any(t => t.Input == packet.Pages[scene.InputIndex].Unit.AnchorEventId))
                || (scene.Handling != null || scene.Receipts.Length > 0) && !config.InterventionInquiryEnabled
                || (scene.WithoutPersona || scene.TrialModel != null || scene.Model != null || scene.RequestedNow != null || scene.Conditions != null || scene.SelfQuestion != null)
                    && !config.InterventionInquiryEnabled
                || scene.SelfQuestion is { } selfQuestion && (!ThreadsEnabled(config) || scene.QuestionPermitted?.Invoke(selfQuestion) != true)
                || scene.SourceKey.Length > 0 && GetExactGeneratedReply(scene.SourceKey,query,config)?.VersionFingerprint != scene.SourceVersion))
                return false;
            if (packet.PreviousReply is {} receipt &&
                GetExactGeneratedReply(receipt.Key, query, config)?.VersionFingerprint != receipt.Version) return false;
            if (packet.ThoughtSource is { } source && (source.Kind == "day"
                ? CurrentDaySummary(source, config) == null
                : !config.CanExpandThoughtSources || CaptureExplicitRevisitTarget(source.EventId) != source)) return false;
            catalog ??= CurrentLogicalMessageCatalog();
            foreach (var old in packet.Units)
            {
                var current = catalog.FindByKey(old.Key);
                if (current == null || current.VersionFingerprint != old.VersionFingerprint
                    || !packet.CrossSessionRead && current.SessionId != _sessionId) return false;
                foreach (var raw in current.Members)
                    if (!packet.MemberVersions.TryGetValue(raw.EventId, out string? version) || SourceVersion("utterance", raw).Fingerprint != version
                        || !packet.SourceContexts.TryGetValue(raw.EventId, out string? context) || NaturalMemoryContext(raw) != context) return false;
            }
            foreach (var page in packet.Pages)
            {
                if (!packet.Units.Any(u => u.Key == page.Unit.Key && u.VersionFingerprint == page.Unit.VersionFingerprint)
                    || page.Offset < 0 || page.Offset > page.Unit.Text.Length || page.Text.Length > page.Unit.Text.Length - page.Offset) return false;
                if (page.BodyIncluded && page.Unit.Text.Substring(page.Offset, page.Text.Length) != page.Text
                    || !page.BodyIncluded && page.Text.Length != 0) return false;
                if (page.BodyIncluded && !LogicalMessageProjection.PageViews(page.Unit, page.Offset, page.Text.Length).SequenceEqual(page.SourceViews)) return false;
            }
            if (packet.EditionRead is {} read)
                return new SealedEncounterWorkspace(_root).TryUseEdition(read, this, use);
            if (packet.Pointed is not {} pointed) return use();
            return config.SealedEncounterEnabled && LogicalMessageReadAllowed(query, config, true)
                && packet.Pages.Count == 1 && packet.Pages[0] is { BodyIncluded: true, Offset: 0, Text.Length: > 0 } supplied
                && catalog.FindByEvent(pointed.EventId) is { Members.Count: 1 } gesture
                && gesture.Key == supplied.Unit.Key && IsRequestHistoryRecordAllowed(gesture.Members[0], SuppressedExperienceIds())
                && new SealedEncounterWorkspace(_root).TryUsePointed(gesture.Members[0], this, pointed, use);
        }
    }
}
