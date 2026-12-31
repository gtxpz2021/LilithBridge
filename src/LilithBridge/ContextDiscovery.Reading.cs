using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// A chronological reading of ONE ranked search page. The full versions,
// offsets, callbacks and permissions live in the same host snapshot. Short
// handles only locate an exchange, they never make a source writable.
internal sealed partial record ContextDiscoverySnapshot
{
    internal bool Reading { get; init; }
    internal ArchiveClue? Clue { get; init; }
    internal bool FollowingClue => Clue != null;
    internal IReadOnlyDictionary<string, string>? ShortRefs { get; init; }

    // Room for all handles in one request, including during byte fitting.
    private string ShortRef(ContextDiscoveryItem item) =>
        ShortRefs?.GetValueOrDefault(item.Reference) ?? (FollowingClue ? "#v00000000" : "#999999");

    private static DateTimeOffset At(ContextDiscoveryItem i) =>
        i.Unit?.Timestamp ?? i.Generated!.ReadMetadata.CapturedAtUtc;

    private object ReadingRow(ContextDiscoveryItem item)
    {
        var u = item.Unit;
        var g = item.Generated;
        var row = new Dictionary<string, object>
        {
            ["ref"] = ShortRef(item), ["time"] = At(item).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            ["speaker"] = UtteranceAttribution.ArchiveSpeaker(u), ["text"] = item.Text
        };
        if (FollowingClue && (item.Offset != 0 || item.Text != item.Body)) row.Remove("ref");
        if (FollowingClue && u is { IsMessage: true, TailKnown: false })
            row["end"] = "只含已展示的部分，末尾可能有缺口";
        if (item.ProgramOpportunity != null) row["program_opportunity"] = item.ProgramOpportunity;
        if (u is { HasGaps: true })
        {
            row["has_gaps"] = true;
            row["program_gaps"] = u.Gaps.Where(p => p.OffsetInUnit < item.Offset + item.Text.Length
                && p.OffsetInUnit + p.Chars > item.Offset)
                .Select(p => new { offset = p.OffsetInUnit, chars = p.Chars, reason = p.Reason }).ToArray();
        }
        if (u is { IsMessage: true, HeadKnown: false }) row["start"] = "前面有缺口";
        if (item.Offset != 0 || item.Text != item.Body)
        {
            row["excerpt_complete"] = false;
            row["offset"] = item.Offset;
            row["total_chars"] = item.Body.Length;
        }
        if (item.SourceQuestion is { } q)
        {
            var prior = Items.FirstOrDefault(r => r.Unit?.Key == q.Key && r.Offset == 0 && r.Text == q.Text);
            if (!item.SourceQuestionBodyIncluded)
                row["reply_to"] = "当时的提问太长，这里没附全文";
            else if (g == null && prior != null) row["reply_to"] = ShortRef(prior);
            else row["original_user_question"] = new { time = q.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                speaker = UtteranceAttribution.ArchiveSpeaker(q), text = q.Text };
        }
        if (g != null)
        {
            // Keep both identities for a page containing two *views* of
            // one answer. A clip or ambiguous retry is never collapsed.
            row["source_kind"] = item.Kind;
            if (item.RecordedModel != null) row["生成模型"] = item.RecordedModel.Description("这份生成稿");
            row["original_message_ref"] = g.LogicalOwnerKey;
            row["message_ref"] = item.Reference;
            if (Items.Any(r => r.Unit?.Key == g.LogicalOwnerKey))
            {
                row["source_user_event_id"] = g.SourceUserId;
                row["version_fingerprint"] = item.Version;
                row["next_read"] = new { message_ref = item.Reference };
            }
            if (GeneratedReplyProjection.PartialDisplay(g) is { } display)
                row["display"] = new { confirmed_through_utf16_exclusive = display.End,
                    rest = display.Cancelled ? "后续展示已取消" : "后段是否展示未知" };
        }
        else if (u?.IsMessage == true)
        {
            row["source_kind"] = item.Kind;
            if (Items.Any(r => r.Generated?.LogicalOwnerKey == u.Key))
                row["message_ref"] = item.Reference;
        }
        return row;
    }

    private string ReaderPage(bool omitted)
    {
        string status = omitted ? "body_omitted" : Items.Count == 0 ? "no_candidates_in_available_snapshot"
            : NextCursor.Length > 0 ? "candidate_page" : "candidate_snapshot_exhausted";
        var ordered = Items.OrderBy(At).ThenBy(i => i.Unit?.FirstSequence ?? 0).ToArray();
        if (FollowingClue)
            return ReviewContext.Serialize(new
            {
                status = omitted ? "body_omitted" : Items.Count == 0 ? "no_matches" : "possible_connections",
                mode = "discover", query = SearchQuery,
                reading_order = omitted ? "这一页没有放进来。" : Items.Count == 0 ? "这次没找到，可以换词另查。"
                    : "顺着原词找到的几处旧话，按时间列出，可能说的是不同的事。可凭编号回到当时，或换词另找。",
                candidates = omitted ? Array.Empty<object>() : ordered.Select(ReadingRow).ToArray()
            });
        bool more = omitted ? Start < CandidateCount : NextCursor.Length > 0;
        string reading = omitted ? "这一页没有放进来。"
            : "从可翻的旧话里按相关性取了一页，页内按时间读。用 archive_search 的 ref 翻那一轮，编号前加 before: 或 after: 看前后。"
            + (ordered.Any(i => i.Generated != null) ? "生成稿和显示记录可能是同一回。写过的话不一定送到。" : "")
            + (more ? "想看下一页可用 continue_last。" : "");
        return ReviewContext.Serialize(new
        {
            status, mode = "discover", query = SearchQuery, reading_order = reading,
            candidates = omitted ? Array.Empty<object>() : ordered.Select(Candidate).ToArray(),
            more, next_cursor = omitted ? CursorAt(Start) : NextCursor
        });
    }
}
