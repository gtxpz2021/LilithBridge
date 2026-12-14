using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace LilithBridge;

internal sealed partial class DeepSeekClient
{
    private ReviewToolOutcome ExecutePaperRead(
        BridgeConfig config,
        DialogueRequest request,
        ReviewToolArgs args,
        MemoryStore owner,
        CancellationToken token,
        MethodSource[] derived,
        MethodOffer? offer)
    {
        token.ThrowIfCancellationRequested();
        if (!request.ReviewToolEnabled || !ReferenceEquals(request.ReviewStore, owner)
            || request.ReviewSessionIdentity != owner.ReviewSessionIdentity
            || request.ReviewDataRoot != DataPaths.Root()
            || request.ReviewConfigRoot != config.DataDirectory)
            return ReviewProcess.Empty("unavailable", "paper_owner_mismatch");

        request.ChatHistoryBudgetActive = true;
        var opts = args.HistoryOptions ?? new ChatHistoryReadOptions("focus", "", 0, 0, "", 1600, "");
        var page = owner.ReadDeliveredPapers(request.PaperTraces, args.Query, opts, request.ReviewCurrentText, config);
        if (page.Status != "ok")
            return PaperReadUnavailable(page, request);

        var snapshot = new ReviewSourceSnapshot(
            config, request, owner, args.Question, Array.Empty<MemoryTurn>(),
            derived, offer, paperRead: page);
        if (!snapshot.IsPermitted())
            return ReviewProcess.Empty("unavailable", "paper_source_changed");

        return new ReviewToolOutcome(
            PaperReadJson(page, request), 0, 0, 0, 0, 0, 0, false,
            SourceSnapshot: snapshot,
            ReadDataVersion: page.DataVersion,
            PaperRead: page);
    }

    private static ReviewToolOutcome PaperReadUnavailable(PaperReadPacket p, DialogueRequest request)
        => ReviewProcess.Empty(p.Status, p.Reason) with
        {
            Json = PaperReadJson(p, request),
            ReadDataVersion = p.DataVersion
        };

    private static string PaperReadJson(PaperReadPacket p, DialogueRequest request)
    {
        string RegisterPaper(string paperId) =>
            request.RegisterReviewHandle("paper", "paper:" + paperId);

        return ReviewContext.Serialize(new
        {
            mode = "paper",
            record_domain = "ai_paper_note",
            status = p.Status,
            reason = p.Reason,
            history_scope = p.Options.Scope,
            coverage = "仅含当前合资格的已投递 AI 小纸条原件（区别于互动摘要、原生纸条、反思笔记与对话原话）；未列不等于从未发生，读取纸条不代表对方已读、同意或愿意继续该话题，也不能修改原件。",
            query = p.Query,
            available_count_at_read = p.Status == "ok" ? (int?)p.AvailableCount : 0,
            ambiguous_candidates = p.Options.Scope == "focus" && p.Items.Count > 1,
            records = p.Items.Select(i =>
            {
                string alias = RegisterPaper(i.Paper.Id);
                string? parentAlias = i.ParentStatus == "available" && i.ParentPaperId.Length > 0
                    ? RegisterPaper(i.ParentPaperId)
                    : null;
                var followups = i.FollowupIds.Select(fid => new
                {
                    paper_id = "paper:" + fid,
                    history_ref = RegisterPaper(fid)
                }).ToArray();
                string provenance = i.Paper.SourceProof?.State switch
                {
                    PersistedPaperSourceProof.StateTracked => "tracked_sources_verified",
                    PersistedPaperSourceProof.StateNoHistory => "no_historical_sources",
                    _ => "unspecified_do_not_fabricate"
                };
                return new
                {
                    record_kind = "ai_paper_note",
                    author = "lilith",
                    paper_id = "paper:" + i.Paper.Id,
                    history_ref = alias,
                    origin = string.IsNullOrWhiteSpace(i.Paper.Origin) ? "unknown" : i.Paper.Origin,
                    source_provenance = provenance,
                    created_at = i.Paper.CreatedAt.ToString("O"),
                    delivered_at = i.Paper.DeliveredAt.ToString("O"),
                    read_status = i.Paper.ReadAt == null ? "unopened" : "inbox_opened_observed",
                    read_observed_at = i.Paper.ReadAt?.ToString("O"),
                    parent_status = i.ParentStatus,
                    parent_paper_id = i.ParentStatus == "available" && i.ParentPaperId.Length > 0 ? "paper:" + i.ParentPaperId : null,
                    read_parent_with = parentAlias != null
                        ? new { mode = "paper", history_scope = "record", history_ref = parentAlias }
                        : null,
                    followups,
                    body_kind = p.Options.Scope == "focus" ? "directory_excerpt" : "exact_paper_text",
                    text = i.Text,
                    offset = i.Offset,
                    total_chars = i.Paper.Text.Length,
                    record_complete = p.Options.Scope == "record" && i.Offset == 0 && i.Text.Length == i.Paper.Text.Length,
                    read_record_with = new { mode = "paper", history_scope = "record", history_ref = alias },
                    next_locator = p.Options.Scope == "record" && i.NextOffset.HasValue
                        ? new { mode = "paper", history_scope = "record", history_ref = alias, offset = i.NextOffset, history_cursor = i.NextCursor }
                        : null
                };
            }).ToArray(),
            next_locator = p.NextCursor.Length == 0 ? null
                : new { mode = "paper", history_scope = "focus", query = p.Query, history_cursor = p.NextCursor },
            used_calls = request.ReviewCalls,
            remaining_calls = Math.Max(0, ReviewContext.MaxCallsPerTurn - request.ReviewCalls),
            write_references_added = false
        });
    }

    private static ReviewToolOutcome FitPaperRead(
        BridgeConfig config,
        Dictionary<string, object> payload,
        List<object> messages,
        PendingNativeCall call,
        DialogueRequest request,
        MemoryStore owner,
        ReviewToolOutcome outcome,
        NativeReadReceipts receipts)
    {
        string Preview(ReviewToolOutcome r) => receipts.Project(
            ReviewContext.ToolName,
            JsonSerializer.Serialize(call.Review),
            r.ReadDataVersion,
            call.Id,
            r.Json,
            remember: false);

        bool Fits(ReviewToolOutcome r) => Encoding.UTF8.GetByteCount(r.Json) <= MemoryStore.ChatHistoryMaterialBytes
            && ChatHistoryFits(config, payload, messages, call.Id, Preview(r), request);

        if (Fits(outcome)) return outcome;
        if (outcome.PaperRead is { } original)
        {
            foreach (int count in new[] { 12, 6, 3, 1 })
            {
                foreach (int chars in new[] { 700, 350, 120, 0 })
                {
                    var page = MemoryStore.ProjectPaperRead(original, count, chars);
                    var snapshot = new ReviewSourceSnapshot(
                        config, request, owner, call.Review!.Question, Array.Empty<MemoryTurn>(),
                        outcome.DerivedMethodSources ?? Array.Empty<MethodSource>(),
                        call.MethodSnapshot ?? request.MethodHttpOffer,
                        paperRead: page);
                    if (!snapshot.IsPermitted())
                        return ReviewProcess.Empty("unavailable", "paper_source_changed");
                    var smaller = outcome with
                    {
                        Json = PaperReadJson(page, request),
                        PaperRead = page,
                        SourceSnapshot = snapshot,
                        ReadDataVersion = page.DataVersion
                    };
                    if (Fits(smaller)) return smaller;
                }
            }
        }
        return ReviewProcess.Empty("unavailable", "paper_request_budget_omitted");
    }
}
