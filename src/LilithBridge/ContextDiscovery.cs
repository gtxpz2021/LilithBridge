using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LilithBridge;

internal sealed record ArchiveClue(string Reference, string Version, string[] Ancestors);

internal sealed record ContextDiscoveryOptions(string Cursor = "", int PageBytes = 24576, ContextDiscoveryScope? Scope = null)
{
    internal ArchiveClue? Clue { get; init; }
    // Assigned by the owner of an ordinary archive search, never by tool arguments.
    internal string CurrentInputId { get; init; } = "";
    internal bool Reading { get; init; }
    internal string? ExchangeRef { get; init; }
    internal bool WithoutPersona { get; init; }
    internal string ReadingQuestion { get; init; } = "";
    internal SemanticRecallCandidate[] Initial { get; init; } = Array.Empty<SemanticRecallCandidate>();

    // A proposed name can be wrong. Keep the reader's original question
    // for meaning, and the suggested spelling for literal matches. If they
    // have no common clue the words may be the only specific search.
    internal string Meaning(string words)
    {
        if (!Reading || ExchangeRef != null || ReadingQuestion.Length == 0 || ReadingQuestion == words)
            return words;
        var details = MemorySemantics.MatchingTokens(words);
        return MemorySemantics.MatchingTokens(ReadingQuestion).Any(w => w.Length > 1 && details.Contains(w))
            ? ReadingQuestion : words;
    }
}

// Discovery is an inspection page, not a relevance verdict or writable source.
// Both owners retain their original identities: generated public text never
// becomes a delivered utterance merely because MAIN found it in this page.
internal sealed record ContextDiscoveryItem(string Reference, LogicalDialogueUnit? Unit,
    GeneratedReplySnapshot? Generated, int Offset, string Text,
    LogicalDialogueUnit? SourceQuestion = null, bool SourceQuestionBodyIncluded = true, ContextDiscoveryMatch? ScopeMatch = null)
{
    internal string? ProgramOpportunity { get; init; }
    internal ModelReceipt? RecordedModel { get; init; }
    internal string Body => Unit?.Text ?? Generated!.BodyText;
    internal string Version => Unit?.VersionFingerprint ?? Generated!.VersionFingerprint;
    internal string Kind => Unit == null ? "generated_public_answer" : Unit.IsMessage ? "logical_message" : "independent_utterance";
    internal object Wire()
    {
        var payload = new {
        message_ref = Reference, source_kind = Kind, version_fingerprint = Version,
        original_message_ref=Generated?.LogicalOwnerKey,
        body_sha256 = MemoryStore.SemanticTextHash(Body), role = Unit?.Role ?? "assistant",
        origin = Unit?.Origin ?? "generated_public_answer",
        session_id = Unit?.SessionId ?? Generated!.ReadMetadata.SessionId,
        time = ScopeMatch == null ? (Unit?.Timestamp ?? Generated!.ReadMetadata.CapturedAtUtc).ToString("O") : ScopeMatch.ViewAt?.ToString("O"),
        source_user_event_id = Unit?.SourceEventId ?? Generated!.SourceUserId,
        original_user_question_status = SourceQuestion == null ? "not_available_or_not_applicable;not_proof_of_absence"
            : SourceQuestionBodyIncluded ? "exact_qualified_original;historical_context_not_new_input" : "body_omitted_page_capacity;not_proof_of_absence",
        original_user_question = SourceQuestion == null ? null : new {
            event_id = SourceQuestion.AnchorEventId, message_ref = SourceQuestion.Key,
            role = SourceQuestion.Role, origin = SourceQuestion.Origin, session_id = SourceQuestion.SessionId,
            time = ScopeMatch == null ? SourceQuestion.Timestamp.ToString("O") : ScopeMatch.QuestionAt?.ToString("O"), version_fingerprint = SourceQuestion.VersionFingerprint,
            body_sha256 = SourceQuestion.TextHash, total_chars = SourceQuestion.Text.Length,
            body_included = SourceQuestionBodyIncluded, speaker = UtteranceAttribution.ArchiveSpeaker(SourceQuestion),
            text = SourceQuestionBodyIncluded ? SourceQuestion.Text : null,
            qualification = "exact_source_user_id_context_dependency;not_a_new_recall_seed_or_writable_source_alias",
            next_read = new { mode = "message", message_ref = SourceQuestion.Key, message_body_chars = 0 }
        },
        coverage = Unit?.Coverage ?? "received_public_text;not_all_confirmed_said;player_reading_unknown",
        head_known = Unit?.HeadKnown, tail_known = Unit?.TailKnown, has_gaps = Unit?.HasGaps,
        text_basis = Unit == null ? "exact_received_public_text_utf16" : "qualified_available_logical_view_utf16",
        program_gaps = Unit?.Gaps.Where(g => g.OffsetInUnit < Offset + Text.Length && g.OffsetInUnit + g.Chars > Offset)
            .Select(g => new { offset = g.OffsetInUnit, chars = g.Chars, reason = g.Reason,
                qualification = "program_marker_not_source_text" }).ToArray(),
        offset = Offset, chars = Text.Length, total_chars = Body.Length,
        speaker = UtteranceAttribution.ArchiveSpeaker(Unit), text = Text,
        excerpt_complete = Offset == 0 && Text.Length == Body.Length,
        citation_eligibility = "only_supplied_excerpt;locator_not_read_permission;no_writable_source_alias",
        next_read = new { mode = "message", message_ref = Reference, message_body_chars = 0 }
    };
        object item = ProgramOpportunity == null ? payload
            : ContextDiscoveryScope.Attach(payload, "program_opportunity", ProgramOpportunity);
        if (Generated != null && GeneratedReplyProjection.PartialDisplay(Generated) is {} display)
            item = ContextDiscoveryScope.Attach(item, "display", new {
                confirmed_through_utf16_exclusive = display.End,
                rest = display.Cancelled ? "后续展示已取消" : "后段是否展示未知",
                player_read = "unknown"
            });
        return ScopeMatch == null ? item : ContextDiscoveryScope.Attach(item, "recorded_match", ScopeMatch.Wire());
    }
}

internal sealed partial record ContextDiscoverySnapshot(string Root, string Session, string PermissionQuery,
    string SearchQuery, string Fingerprint, string SemanticStatus, int CandidateCount, int Start,
    IReadOnlyList<ContextDiscoveryItem> Items, LogicalMessageReadPacket LogicalMessages,
    string NextCursor, int MaxUtf8Bytes, int UnreadableRecords, ContextDiscoveryScope? Scope = null)
{
    internal const int MinPageBytes = 4096, MaxPageBytes = 65536;
    // Repeated on every small inspection page, so keep this bounded. Exact maps
    // stay host-side; existing view/original refs carry request-owner identity,
    // never a claim that all displayed text is covered by one received answer.
    internal const string OwnerViewContract="Generated original_message_ref names its logical request owner; message_ref names this view. Same owner is not another occurrence or an HTTP attempt, nor proof of full displayed-view coverage: exact host event/fingerprint mapping is required. Shared text/user/time never joins owners. Generated tails are not speech/read receipts.";
    internal string CursorAt(int offset) => Fingerprint + ":" + offset;
    internal string Json => Render();
    // Page-local only. Keep both references, order, source guards and the two
    // timestamps. Never collapse partial delivery, another attempt, or merely
    // similar words. A page without the complete original is self-contained.
    private object Candidate(ContextDiscoveryItem item)
    {
        if (Scope != null || item.Unit is not {IsMessage:true, HasGaps:false, HeadKnown:true} unit
            || item.Offset != 0 || item.Text != unit.Text || unit.Text.Length == 0) return Reading ? ReadingRow(item) : item.Wire();
        var originals = Items.Where(i => i.Generated?.LogicalOwnerKey == unit.Key
            && i.Offset == 0 && i.Text == i.Body).Take(2).ToArray();
        if (originals.Length != 1) return Reading ? ReadingRow(item) : item.Wire();
        var original = originals[0];
        var answer = original.Generated!;
        var meta = answer.ReadMetadata;
        if (!meta.DeliveryTerminal || meta.DeliveryOutcome != "completed" || meta.DisplayMappingState != "exact_display_plan"
            || meta.UnknownChunks != 0 || meta.AbandonedChunks != 0 || meta.UnknownChars != 0 || meta.AbandonedChars != 0
            || meta.PublicExpression != null || meta.ShownRanges.Length != meta.PlanChunks.Length
            || item.SourceQuestion?.VersionFingerprint != original.SourceQuestion?.VersionFingerprint
            || (item.SourceQuestionBodyIncluded && !original.SourceQuestionBodyIncluded)) return Reading ? ReadingRow(item) : item.Wire();
        var members = unit.Members;
        if (members.Count == 0 || members.Count != meta.ShownRanges.Length) return Reading ? ReadingRow(item) : item.Wire();
        var slices = new List<int[]>();
        int next = 0;
        for (int i = 0; i < members.Count; i++)
        {
            var range = meta.ShownRanges[i];
            var turn = members[i];
            if (range.ChunkIndex != i || range.EventId != turn.EventId || range.PlanVersion != meta.DisplayPlanVersion
                || range.RawFingerprint != LogicalDialogueCatalog.RawFingerprint(turn)
                || !GeneratedReplyProjection.TryConfirmedRanges(answer, meta, range, out var spans)
                || string.Concat(spans.Select(s => answer.Body.Substring(s.Start, s.Chars))) != turn.Text)
                return Reading ? ReadingRow(item) : item.Wire();
            foreach (var span in spans)
            {
                if (span.Start < next || !string.IsNullOrWhiteSpace(answer.Body.Substring(next, span.Start - next)))
                    return Reading ? ReadingRow(item) : item.Wire();
                if (slices.Count > 0 && span.Start == next) slices[^1][1] += span.Chars;
                else slices.Add(new[] {span.Start, span.Chars});
                next = span.Start + span.Chars;
            }
        }
        if (!string.IsNullOrWhiteSpace(answer.Body.Substring(next))) return Reading ? ReadingRow(item) : item.Wire();
        var exact = new {
            message_ref=item.Reference, source_kind=item.Kind, version_fingerprint=item.Version,
            body_sha256=unit.TextHash, role=unit.Role, origin=unit.Origin, session_id=unit.SessionId,
            time=unit.Timestamp.ToString("O"), speaker=UtteranceAttribution.ArchiveSpeaker(unit),
            program_opportunity=item.ProgramOpportunity, source_user_event_id=unit.SourceEventId,
            display_view_of=original.Reference, displayed_slices_utf16_start_length=slices, total_chars=unit.Text.Length,
            qualification="同一份回复的显示记录。原始提问见对应生成稿，显示正文按上列范围拼接。只确认显示，玩家是否读过未知。",
            next_read=new {mode="message",message_ref=item.Reference,message_body_chars=0}
        };
        return Reading ? ContextDiscoveryScope.Attach(exact, "ref", ShortRef(item)) : exact;
    }

    internal string Render(bool omitted = false)
    {
        if (Reading) return ReaderPage(omitted);
        var payload = new {
        status = omitted ? "body_omitted" : Items.Count == 0 ? Scope == null ? "no_candidates_in_available_snapshot" : "no_candidates_in_requested_scope" : NextCursor.Length > 0 ? "candidate_page" : "candidate_snapshot_exhausted",
        mode = "discover", reason = omitted ? "existing_history_request_budget" : "main_requested_independent_archive_discovery",
        query = SearchQuery, snapshot_id = Fingerprint,
        read_domain = "qualified_available_archive_dialogue_and_generated_public_answers_read_only",
        owner_view_schema=ContextRelevanceViewIdentity.Schema,owner_view_contract=OwnerViewContract,
        relevance_status = "candidates_only;MAIN_decides;automatic_judge_not_consulted",
        ordering = "semantic_and_lexical_rank_fusion_only;no_relevance_threshold;no_per_kind_quota",
        reading_order = "搜索按匹配排列。前后顺序看记录时间，所附玩家原话可能在多条结果中重复出现。",
        semantic_status = SemanticStatus, archive_coverage = "unknown;available_qualified_snapshot_only;not_proof_of_absence",
        unreadable_or_malformed_experience_records = UnreadableRecords,
        candidate_count_at_capture = CandidateCount, page_start = Start,
        supplied_candidates = omitted ? 0 : Items.Count,
        utf8_byte_limit = MaxUtf8Bytes,
        candidates = omitted ? Array.Empty<object>() : Items.Select(Candidate).ToArray(),
        more = omitted ? Start < CandidateCount : NextCursor.Length > 0,
        next_cursor = omitted ? CursorAt(Start) : NextCursor,
        continuation = Scope == null ? "Use discovery_cursor unchanged with the same query. Changed source scope/order expires the cursor. Calls still share the existing per-turn budget."
            : "Copy discovery_cursor with the same query and all scope fields. Changed scope/source/order expires it. Existing per-turn budget applies.",
        completeness_note = "No fixed rank or relevance floor removes candidates. This measured page is an inspection capacity, not all history. Missing, restricted, corrupt, generated-but-not-received, and not-yet-expanded text remains unknown. Read a located message to inspect its full available original; hashes and locators do not mean unseen text was supplied. Generated text is not a told/read receipt. No B1 writing authority is created."
    };
        return ReviewContext.Serialize(Scope == null ? payload : ContextDiscoveryScope.Attach(payload, "requested_scope", Scope.Wire()));
    }
}
