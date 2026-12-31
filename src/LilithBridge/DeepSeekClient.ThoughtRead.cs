using System.Text;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class DeepSeekClient
{
    private const string ThoughtSourcesPrefix = "sources:";
    private const string ThoughtMessagePrefix = "message:";

    private static bool ParseThoughtReadOptions(JsonElement root, string mode, string scope, string reference,
        ReviewCandidateHandle? resolvedRefHandle, out string version, out string domain, out string error)
    {
        version = ""; domain = "reflection"; error = "";
        bool supplied = root.TryGetProperty("thought_version", out var v);
        bool hasDomain = root.TryGetProperty("thought_domain", out var d);
        if (mode != "thought")
        { if (supplied || hasDomain) { error = "thought fields require thought mode"; return false; } return true; }
        if (root.EnumerateObject().Any(p => p.Name is not ("mode" or "question" or "query" or "operation_id"
            or "thought_version" or "thought_domain" or "history_scope" or "history_ref" or "history_cursor" or "history_body_chars" or "offset"))
            || root.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1))
        { error = "thought mode uses its own typed locator and cannot mix other read domains"; return false; }
        if (root.TryGetProperty("query", out var q) && (q.ValueKind != JsonValueKind.String
            || (q.GetString() ?? "").Length > ReviewContext.MaxQueryChars || scope != "focus" && !string.IsNullOrWhiteSpace(q.GetString())))
        { error = "thought query is bounded locating text for focus directory only"; return false; }
        if (hasDomain && (d.ValueKind != JsonValueKind.String || (domain = d.GetString() ?? "") is not ("reflection" or "retained_b1")))
        { error = "thought_domain must select reflection or retained_b1"; return false; }
        if (domain == "retained_b1")
        {
            if (scope != "focus" || reference.Length > 0 || supplied)
            { error = "retained_b1 browses focus only; follow read_with for an exact version"; return false; }
            return true;
        }
        if (supplied)
        {
            if (v.ValueKind != JsonValueKind.String)
            { error = "thought_version must be the returned exact version"; return false; }
            string rawVersion = (v.GetString() ?? "").Trim();
            if (resolvedRefHandle != null && resolvedRefHandle.VersionFingerprint.Length == 64 && rawVersion.StartsWith('#'))
                version = resolvedRefHandle.VersionFingerprint;
            else if (rawVersion.Length == 64 && rawVersion.All(Uri.IsHexDigit))
                version = rawVersion;
            else
            { error = "thought_version must be the returned exact version"; return false; }
        }
        else if (resolvedRefHandle != null && resolvedRefHandle.VersionFingerprint.Length == 64)
        {
            version = resolvedRefHandle.VersionFingerprint;
            supplied = true;
        }
        if (scope == "focus" ? supplied || reference.Length > 0
            : scope is not ("record" or "sources") || !supplied || !(reference.StartsWith("note:", StringComparison.Ordinal)
                || reference.StartsWith("lesson:", StringComparison.Ordinal) || reference.StartsWith("reading:", StringComparison.Ordinal)))
        { error = "thought focus browses; record/sources require a returned thought ref (#N) or exact ref and version"; return false; }
        return true;
    }

    private ReviewToolOutcome ExecuteThoughtRead(BridgeConfig config, DialogueRequest request, ReviewToolArgs args,
        MemoryStore owner, CancellationToken token, MethodSource[] derived, MethodOffer? offer)
    {
        token.ThrowIfCancellationRequested();
        if (!request.ReviewToolEnabled || !ReferenceEquals(request.ReviewStore, owner)
            || request.ReviewSessionIdentity != owner.ReviewSessionIdentity || request.ReviewDataRoot != DataPaths.Root()
            || request.ReviewConfigRoot != config.DataDirectory) return ReviewProcess.Empty("unavailable", "thought_owner_mismatch");
        request.ChatHistoryBudgetActive = true;
        if (args.ThoughtDomain == "retained_b1") return ExecuteB1Directory(config, request, args, owner, derived, offer);
        var page = owner.ReadThoughts(args.Query, args.ThoughtVersion, args.HistoryOptions ?? new(), request.ReviewCurrentText, config);
        if (page.Status != "ok") return ThoughtReadUnavailable(page, request);
        var snapshot = new ReviewSourceSnapshot(config, request, owner, args.Question, Array.Empty<MemoryTurn>(), derived, offer, thoughtRead: page);
        if (!snapshot.IsPermitted()) return ReviewProcess.Empty("unavailable", "thought_source_changed");
        return new(ThoughtReadJson(page, request), 0, 0, 0, 0, 0, 0, false,
            SourceSnapshot: snapshot, ReadDataVersion: page.DataVersion, ThoughtRead: page);
    }

    // The existing control receipt carries failure before any body is supplied.
    // It neither retains an invalid source snapshot nor resets the read budget.
    private static ReviewToolOutcome ThoughtReadUnavailable(ThoughtReadPacket p, DialogueRequest request)
        => ReviewProcess.Empty(p.Status, p.Reason) with { Json = ThoughtReadJson(p, request), ReadDataVersion = p.DataVersion };

    internal static string ThoughtReadJson(ThoughtReadPacket p, DialogueRequest request)
    {
        bool slim = request.RequestConfig.ReviewContextSlimSchema;
        bool canRead = request.CanStartReviewRead;
        string RegisterItem(ThoughtReadItem i) => request.RegisterReviewHandle("thought", i.Material.Ref.Key,
            i.Material.Ref.Kind == "day" ? i.Turn.EventId : "", i.Material.VersionFingerprint);
        object? Locator(ThoughtReadItem i, string alias, bool sources)
        {
            if (i.Material.Ref.Kind is not ("note" or "lesson" or "reading")) return null;
            if (!slim) return new { mode = "thought", history_scope = sources ? "sources" : "record", history_ref = alias };
            // A located record can still have a one-time completion allowance.
            // A source lookup is always a separate, budgeted read.
            if (!canRead && (sources || p.Options.Scope != "focus" || request.IsAutonomousImpulse || !request.CanCompute))
                return null;
            return new { scope = "my_thoughts", @ref = sources ? ThoughtSourcesPrefix + alias : alias,
                question = sources ? "这条记录的直接来源有哪些？" : "这条记录的原文是什么？" };
        }
        string? sourceAlias = p.Options.Reference.Length > 0
            ? request.RegisterReviewHandle("thought", p.Options.Reference, versionFingerprint: p.RequestedVersion)
            : null;
        // After she asks for the directory, make its scope explicit even on a
        // full page. No lookup, ranking, existence claim or extra read grant.
        bool other = p.Status == "ok" && p.Options.Scope == "focus" && slim && canRead
            && request.IsAutonomousImpulse && request.PersonalTime && request.ScopedParticipationRead
            && request.CanReadTrail && request.RequestConfig.ReviewMaxRecords > 0;
        return ReviewContext.Serialize(new {
            mode = "thought", status = p.Status, reason = p.Reason, history_scope = p.Options.Scope,
            coverage = other ? "这里只查了反思目录。另存的想法（含重读后留下的想法）在另一处。摘句不代表全文或现在的看法。"
                : "仅本页当前合资格的思想、理解或声明来路，未列不等于不存在；生命周期不代表现在认同，目录摘句不等于全文已读。",
            other_directory = other ? new { scope = "my_thoughts", @ref = "b1", query = p.Query,
                question = p.Query.Length == 0 ? "另存的想法有哪些？" : "另存的想法里也有这个说法吗？" } : null,
            order = p.Options.Scope == "focus" ? p.Query.Length == 0 ? "written_time_descending" : "query_lexical_order_then_written_time;not_importance;all_qualified_rows_pageable" : "declared_record_or_sources",
            query = p.Query, available_count_at_read = p.Status == "ok" ? (int?)p.AvailableCount : null,
            next_action = p.Status != "ok" ? "可在权限与剩余阅读预算允许时重新定位；本次未供正文。"
                : p.Options.Scope == "focus" && p.AvailableCount == 0 && request.RequestConfig.ReviewContextSlimSchema
                    && !request.IsAutonomousImpulse && request.RequestConfig.ReviewMaxRecords > 0
                    && request.CanStartReviewRead && request.CanReadTrail
                    && request.RequestConfig.B1CapabilityOwner?.Permits(request.RequestConfig.B1CapabilityGeneration) == true
                ? "这页只查了反思目录。另存的想法可用 my_thoughts，ref 填 b1。有旧话短号时，填到 my_trail 的 ref 可查引用过它的笔记。"
                : null,
            source_anchor = p.Anchor == null ? null : new { history_ref = request.RegisterReviewHandle("thought",
                p.Anchor.Ref.Key, versionFingerprint: p.Anchor.VersionFingerprint) },
            records = p.Items.Select(i =>
            {
                string alias = RegisterItem(i);
                string? dayAlias = i.Material.Ref.Kind == "day" && Guid.TryParseExact(i.Turn.EventId, "N", out _)
                    ? request.RegisterReviewHandle("artifact", "day:" + i.Turn.EventId, rootVersion: i.Turn.EventId)
                    : null;
                return new {
                    history_ref = alias, kind = i.Turn.Kind,
                    at = i.Turn.Timestamp, origin = i.Turn.Origin, validity = i.Turn.Validity,
                    lifecycle = i.Turn.LifecycleState, state = i.Material.State, revision = i.Turn.Revision,
                    body_kind = p.Options.Scope == "focus" ? "directory_excerpt" : p.Options.Scope == "record" ? "record_text" : "source_locator",
                    text = i.Text, offset = i.Offset, total_chars = i.Turn.Text.Length,
                    record_complete = p.Options.Scope == "record" && i.Offset == 0 && i.Text.Length == i.Turn.Text.Length,
                    source_context = i.Material.Scope,
                    revisits = RevisitLocators(i.Revisits, request),
                    read_record_with = Locator(i, alias, false),
                    read_sources_with = Locator(i, alias, true),
                    original_message = i.MessageRef.Length == 0 ? null : !slim
                        ? (object)new { mode = "message", message_ref = i.MessageRef }
                        : canRead ? new { scope = "my_thoughts", @ref = ThoughtMessagePrefix + alias, question = "这条引文的原话是什么？" } : null,
                    day_artifact = dayAlias == null ? null : !slim
                        ? (object)new { mode = "artifact", root_version = dayAlias }
                        : canRead ? new { scope = "day_dreams", @ref = dayAlias, question = "这份原件写了什么？" } : null,
                    next_locator = p.Options.Scope == "record" && i.NextOffset.HasValue
                        ? new { mode = "thought", history_scope = "record", history_ref = alias,
                            offset = i.NextOffset, history_cursor = i.NextCursor } : null
                };
            }),
            next_locator = p.NextCursor.Length == 0 ? null : p.Options.Scope == "focus"
                ? (object)new { mode = "thought", history_scope = "focus", query = p.Query, history_cursor = p.NextCursor }
                : new { mode = "thought", history_scope = "sources", history_ref = sourceAlias, history_cursor = p.NextCursor },
            used_calls = request.ReviewCalls, remaining_calls = Math.Max(0, request.ReadLimit - request.ReviewCalls),
            write_references_added = false
        });
    }

    private static ReviewToolOutcome FitThoughtRead(BridgeConfig config, Dictionary<string, object> payload,
        List<object> messages, PendingNativeCall call, DialogueRequest request, MemoryStore owner,
        ReviewToolOutcome outcome, NativeReadReceipts receipts)
    {
        string Preview(ReviewToolOutcome r) => receipts.Project(ReviewContext.ToolName, JsonSerializer.Serialize(call.Review), r.ReadDataVersion, call.Id, r.Json, remember: false);
        bool Fits(ReviewToolOutcome r) => Encoding.UTF8.GetByteCount(r.Json) <= MemoryStore.ChatHistoryMaterialBytes
            && ChatHistoryFits(config, payload, messages, call.Id, Preview(r), request);
        if (Fits(outcome)) return outcome;
        if (outcome.ThoughtRead is {} original)
            foreach (int count in new[] { 12, 6, 3, 1 })
                foreach (int chars in new[] { 700, 350, 120, 0 })
                {
                    var page = MemoryStore.ProjectThoughtRead(original, count, chars);
                    var snapshot = new ReviewSourceSnapshot(config, request, owner, call.Review!.Question, Array.Empty<MemoryTurn>(),
                        outcome.DerivedMethodSources ?? Array.Empty<MethodSource>(), call.MethodSnapshot ?? request.MethodHttpOffer, thoughtRead: page);
                    if (!snapshot.IsPermitted()) return ReviewProcess.Empty("unavailable", "thought_source_changed");
                    var smaller = outcome with { Json = ThoughtReadJson(page, request), ThoughtRead = page,
                        SourceSnapshot = snapshot, ReadDataVersion = page.DataVersion };
                    if (Fits(smaller)) return smaller;
                }
        return ReviewProcess.Empty("unavailable", "thought_request_budget_omitted");
    }
}
