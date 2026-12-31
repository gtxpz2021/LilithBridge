using System.Text.Json;

namespace LilithBridge;

internal sealed partial class DeepSeekClient
{
    private ReviewToolOutcome ExecuteRevisitRead(BridgeConfig config, DialogueRequest request, ReviewToolArgs args,
        MemoryStore owner, CancellationToken token, MethodSource[] derived, MethodOffer? offer)
    {
        token.ThrowIfCancellationRequested();
        if (!request.ReviewToolEnabled || !ReferenceEquals(request.ReviewStore, owner)
            || request.ReviewSessionIdentity != owner.ReviewSessionIdentity || request.ReviewDataRoot != DataPaths.Root()
            || request.ReviewConfigRoot != config.DataDirectory) return ReviewProcess.Empty("unavailable", "revisit_owner_mismatch");
        request.ChatHistoryBudgetActive = true;
        var page = owner.ReadRevisit(args.RevisitId, args.HistoryOptions ?? new(), request.ReviewCurrentText, config);
        if (page.Completion == null) return new(RevisitReadJson(page, request), 0, 0, 0, 0, 0, 0, false, ReadDataVersion: page.DataVersion);
        var snapshot = new ReviewSourceSnapshot(config, request, owner, args.Question, Array.Empty<MemoryTurn>(), derived, offer, revisit: page);
        if (!snapshot.IsPermitted()) return ReviewProcess.Empty("unavailable", "source_changed");
        return new(RevisitReadJson(page, request), 0, 0, 0, 0, 0, 0, false,
            SourceSnapshot: snapshot, ReadDataVersion: page.DataVersion, RevisitRead: page);
    }

    private static object? RevisitLocators(RevisitLink[] links, DialogueRequest request)
    {
        if (links.Length == 0 || !request.CanStartReviewRead) return null;
        return links.Select(link => new {
            at = link.At, this_record = link.Role,
            read_with = request.RequestConfig.ReviewContextSlimSchema
                ? (object)new { scope = "my_thoughts", @ref = "revisit:" + request.RegisterReviewHandle("revisit", link.Operation),
                    question = "翻看这次重读的缘由和前后记录" }
                : new { mode = "revisit", revisit_id = link.Operation, question = "翻看这次重读的缘由和前后记录" }
        });
    }

    private static string RevisitReadJson(RevisitReadPacket p, DialogueRequest request)
    {
        var c = p.Completion;
        bool slim = request.RequestConfig.ReviewContextSlimSchema && p.Options.Scope == "focus";
        bool canRead = request.CanStartReviewRead;
        var purpose = p.Purpose;
        object? Open(RevisitReadItem item)
        {
            if (!canRead || item.Material.Ref.Kind is not ("note" or "lesson" or "reading")) return null;
            string alias = request.RegisterReviewHandle("thought", item.Material.Ref.Key, versionFingerprint: item.Material.VersionFingerprint);
            return new { scope = "my_thoughts", @ref = alias, question = "看这版原文" };
        }
        return ReviewContext.Serialize(new {
            mode = "revisit", status = p.Status, reason = p.Reason, history_scope = p.Options.Scope,
            coverage = "这一次重读。发起时写的缘由、后台后来留下的记录分开看。生命周期按现在列出。没留下新记录也可能有过重读。",
            result_binding = c is { ResultIds.Length: > 0, ResultVersions: null } ? "旧回执只记了结果编号，展示的是现存文字。" : null,
            initiation = c?.Invocation.Main is {} main && p.Options.Scope == "focus" ? new {
                when = main.OwnTime ? "独处时" : "交谈时",
                submitted_reason = purpose?.Text,
                reason_basis = purpose == null ? "unavailable" : purpose.Basis.Complete ? "tracked" : "partially_tracked",
                target_state_then = p.CapturedState.Length != 0 ? p.CapturedState : null,
                selected_alongside = purpose == null ? null
                    : main.IncludeCurrentMessage ? "当轮来话" : main.ExchangeIds != null ? "已翻开的对话" : "未另附对话",
                open_exchange_with = !canRead ? null : purpose?.Messages.Select(key => slim
                    ? (object)new { scope = "archive_search", @ref = key, question = "回看当时带去重读的交谈" }
                    : new { mode = "message", message_ref = key, question = "回看当时带去重读的交谈" })
            } : null,
            revisit = c == null ? null : slim ? (object)new { requested_at = c.Invocation.RequestedAt,
                completed_at = c.CompletedAt, outcome = c.Outcome } : new { revisit_id = c.OperationId, requested_at = c.Invocation.RequestedAt,
                completed_at = c.CompletedAt, entry_point = c.Invocation.EntryPoint, cause_ref = c.Invocation.CauseId,
                outcome = c.Outcome, reason = c.Reason, completed = c.Outcome is "completed_no_output" or "completed_with_output",
                target = p.Roots.Any(r => r.Ref.Key == "note:" + c.Invocation.Target.EventId)
                    ? new { history_ref = "note:" + c.Invocation.Target.EventId, captured_version = c.Invocation.Target.Fingerprint } : null,
                readable_result_refs = p.Roots.Where(r => c.ResultIds.Contains(r.Ref.Version)).Select(r => r.Ref.Key),
                result_coverage = p.Omissions.Contains("result_record_unavailable") ? "some_result_records_unavailable" : "retained_ids_examined" },
            roots = slim ? null : p.Roots.Select(r => new { history_ref = r.Ref.Key, current_version = r.VersionFingerprint, state = r.State,
                read_record_with = !canRead ? null : new { mode = "revisit", revisit_id = c?.OperationId, history_scope = "record", history_ref = r.Ref.Key },
                read_sources_with = !canRead ? null : new { mode = "revisit", revisit_id = c?.OperationId, history_scope = "sources", history_ref = r.Ref.Key } }),
            records = p.Items.Select(i => slim ? (object)new {
                role_in_view = i.Role == "target_current_record" ? "当时重读的那版" : i.RevisedTarget ? "这次改写" : "同次另留",
                kind = i.Turn.Kind, at = i.Turn.Timestamp, revision = i.Turn.Revision,
                lifecycle = i.Turn.LifecycleState, revised_this_target = i.RevisedTarget,
                settled_by_this_operation = c != null && i.Turn.ReflectionSettlementOperationId == c.OperationId,
                settle_reason = c != null && i.Turn.ReflectionSettlementOperationId == c.OperationId ? i.Turn.SettleReason : null,
                text = i.Text, record_complete = i.NextOffset == null,
                read_record_with = Open(i), other_revisits = RevisitLocators(i.Revisits, request)
            } : new { history_ref = i.Material.Ref.Key, role_in_view = i.Role,
                kind = i.Turn.Kind, speaker = i.Turn.Role, origin = i.Turn.Origin, at = i.Turn.Timestamp,
                delivery = i.Turn.DeliveryState, validity = i.Turn.Validity, source_context = i.Material.Scope,
                lifecycle = i.Turn.LifecycleState, current_version = i.Material.VersionFingerprint,
                revises = i.Turn.SourceEventId, revision = i.Turn.Revision, revised_this_target = i.RevisedTarget,
                other_revisits = RevisitLocators(i.Revisits, request),
                created_by_this_operation = c != null && i.Turn.OperationId == c.OperationId,
                settled_by_this_operation = c != null && i.Turn.ReflectionSettlementOperationId == c.OperationId,
                settled_at = i.Turn.SettledAt, settle_reason = i.Turn.SettleReason,
                text = i.Text, offset = i.Offset, total_chars = i.Turn.Text.Length, unread_prefix = i.Offset > 0,
                next_locator = i.NextOffset.HasValue ? new { mode = "revisit", revisit_id = c?.OperationId,
                    history_scope = "record", history_ref = i.Material.Ref.Key, offset = i.NextOffset, history_cursor = i.NextCursor } : null,
                original_message = canRead && i.MessageRef.Length > 0 ? new { mode = "message", message_ref = i.MessageRef } : null }),
            omissions = p.Omissions, next_locator = p.NextCursor.Length > 0 ? new { mode = "revisit", revisit_id = c?.OperationId,
                history_scope = "sources", history_ref = p.Options.Reference, history_cursor = p.NextCursor } : null,
            used_calls = request.ReviewCalls, remaining_calls = Math.Max(0, request.ReadLimit - request.ReviewCalls),
            write_references_added = false
        });
    }

    private static ReviewToolOutcome FitRevisitRead(BridgeConfig config, Dictionary<string, object> payload,
        List<object> messages, PendingNativeCall call, DialogueRequest request, MemoryStore owner,
        ReviewToolOutcome outcome, NativeReadReceipts receipts)
    {
        string Preview(ReviewToolOutcome r) => receipts.Project(ReviewContext.ToolName, JsonSerializer.Serialize(call.Review), r.ReadDataVersion, call.Id, r.Json, remember: false);
        bool Fits(ReviewToolOutcome r) => System.Text.Encoding.UTF8.GetByteCount(r.Json) <= MemoryStore.ChatHistoryMaterialBytes
            && ChatHistoryFits(config, payload, messages, call.Id, Preview(r), request);
        if (Fits(outcome)) return outcome;
        if (outcome.RevisitRead is {} original)
            foreach (int chars in new[] { 700, 350, 120 })
            {
                var page = MemoryStore.ProjectRevisitRead(original, chars);
                var snapshot = new ReviewSourceSnapshot(config, request, owner, call.Review!.Question, Array.Empty<MemoryTurn>(),
                    outcome.DerivedMethodSources ?? Array.Empty<MethodSource>(), call.MethodSnapshot ?? request.MethodHttpOffer, revisit: page);
                if (!snapshot.IsPermitted()) return ReviewProcess.Empty("unavailable", "source_changed");
                var smaller = outcome with { Json = RevisitReadJson(page, request), RevisitRead = page,
                    SourceSnapshot = snapshot, ReadDataVersion = page.DataVersion };
                if (Fits(smaller)) return smaller;
            }
        return ReviewProcess.Empty("unavailable", "revisit_request_budget_omitted");
    }
}
