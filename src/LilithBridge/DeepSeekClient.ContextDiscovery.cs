using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DeepSeekClient
{
    private static bool ParseContextDiscoveryOptions(JsonElement root, string mode,
        out ContextDiscoveryOptions? options, out string error)
    {
        options = null; error = "";
        bool hasFields = root.TryGetProperty("discovery_cursor", out var cursorValue)
            | root.TryGetProperty("discovery_page_bytes", out var bytesValue);
        hasFields |= ContextDiscoveryScope.FieldNames.Any(name => root.TryGetProperty(name, out _));
        if (mode != "discover")
        { if (hasFields) { error = "discovery fields require discover mode"; return false; } return true; }
        if (root.EnumerateObject().Any(p => p.Name is not ("mode" or "question" or "query" or "operation_id" or "discovery_cursor" or "discovery_page_bytes" or "discovery_contains" or "discovery_recorded_after" or "discovery_recorded_before")))
        { error = "discover mode uses its own query/cursor and cannot mix raw/message/history/archive/prior-thought fields"; return false; }
        if (root.TryGetProperty("query", out var query) && query.ValueKind != JsonValueKind.String)
        { error = "discover query must be a string"; return false; }
        string cursor = ""; int bytes = 24576;
        if (cursorValue.ValueKind != JsonValueKind.Undefined && (cursorValue.ValueKind != JsonValueKind.String
            || (cursor = cursorValue.GetString() ?? "").Length > 96))
        { error = "discovery_cursor must be a bounded string"; return false; }
        if (bytesValue.ValueKind != JsonValueKind.Undefined && (bytesValue.ValueKind != JsonValueKind.Number
            || !bytesValue.TryGetInt32(out bytes) || bytes < ContextDiscoverySnapshot.MinPageBytes || bytes > ContextDiscoverySnapshot.MaxPageBytes))
        { error = "discovery_page_bytes must be within 4096..65536"; return false; }
        if (!ContextDiscoveryScope.TryParse(root, out var scope, out error)) return false;
        options = new(cursor, bytes, scope); return true;
    }

    private async Task<ReviewToolOutcome> ExecuteContextDiscoveryAsync(BridgeConfig config, DialogueRequest request,
        ReviewToolArgs args, MemoryStore owner, CancellationToken token, MethodSource[] derived, MethodOffer? offer)
    {
        token.ThrowIfCancellationRequested();
        if (!request.ReviewToolEnabled || !ReferenceEquals(request.ReviewStore, owner)
            || request.ReviewSessionIdentity != owner.ReviewSessionIdentity || request.ReviewDataRoot != DataPaths.Root()
            || request.ReviewConfigRoot != config.DataDirectory || args.Discovery == null)
            return ReviewProcess.Empty("unavailable", "discovery_owner_mismatch");
        if (MemorySemantics.DeclinesArchiveRecall(request.ReviewCurrentText))
            return ReviewProcess.Empty("unavailable", "archive_discovery_not_allowed");
        var exchange = args.Discovery.ExchangeRef;
        ReviewToolOutcome Scene(ContextDiscoverySnapshot? hits)
        {
            ReviewCandidateHandle? handle = null;
            if (exchange?.Length > 0 && (!request.TryResolveReviewHandle(exchange, out handle)
                || handle is not {Mode: "discover"}))
                return ReviewProcess.Empty("unavailable", "no_exchange_on_this_page");
            var packet = owner.HearAgain(request,config,hits,handle,token, args.Mode == "discover");
            if (packet == null) return ReviewProcess.Empty("unavailable", "no_such_exchange");
            var sources = new ReviewSourceSnapshot(config,request,owner,args.Question,
                Array.Empty<MemoryTurn>(),derived,offer,logicalMessage:packet);
            if (!sources.IsPermitted()) return ReviewProcess.Empty("unavailable","source_changed");
            string result = packet.Json;
            return new(result,0,0,0,0,0,0,false,SourceSnapshot:sources,
                ReadDataVersion:MemoryStore.SemanticTextHash(result),LogicalMessage:packet,MethodSourcesTracked:false);
        }
        if (exchange != null && (exchange.Length > 0 || args.Query.Length == 0)) return Scene(null);
        string query = args.Query.Length > 0 ? args.Query : args.Question;
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(config.SemanticQueryTimeoutMs);
        if (request.ReviewBudget is {} operation && operation.Deadline < deadline) deadline = operation.Deadline;
        var (page, reason) = await owner.OpenArchiveAsync(request.ReviewBudget?.Id ?? request.Id,
            request.ReviewCurrentText, query, config,
            args.Discovery with { Initial = request.UnseenAtFirst }, deadline, token).ConfigureAwait(false);
        if (page == null) return ReviewProcess.Empty("unavailable", reason);
        if (exchange != null) return Scene(page);
        var snapshot = new ReviewSourceSnapshot(config, request, owner, args.Question,
            Array.Empty<MemoryTurn>(), derived, offer, contextDiscovery: page);
        if (!snapshot.IsPermitted()) return ReviewProcess.Empty("unavailable", "discovery_source_changed");
        if (page.Reading)
            page = page with { ShortRefs = page.Items.ToDictionary(i => i.Reference,
                i => request.RegisterReviewHandle("discover", i.Reference, versionFingerprint: i.Version), StringComparer.Ordinal) };
        string body = page.Json;
        return new(body, 0, 0, 0, 0, 0, 0, false, SourceSnapshot: snapshot,
            ReadDataVersion: MemoryStore.SemanticTextHash(body), MethodSourcesTracked: false, ContextDiscovery: page);
    }

    private static ReviewToolOutcome FitContextDiscoveryOutcome(BridgeConfig config,
        Dictionary<string, object> payload, List<object> messages, PendingNativeCall call,
        DialogueRequest request, ReviewToolOutcome outcome, NativeReadReceipts receipts)
    {
        if (!request.ChatHistoryBudgetActive || outcome.ContextDiscovery == null) return outcome;
        string preview = outcome.ReadDataVersion.Length == 0 ? outcome.Json : receipts.Project(ReviewContext.ToolName,
            JsonSerializer.Serialize(call.Review), outcome.ReadDataVersion, call.Id, outcome.Json, remember: false);
        if (ChatHistoryFits(config, payload, messages, call.Id, preview, request)) return outcome;
        // Preserve the exact starting cursor. An omission is not a completed
        // search or evidence of absence; MAIN can ask for a smaller page later.
        string json = outcome.ContextDiscovery.Render(omitted: true);
        return outcome with { Json = json, InspectionBodiesOmitted = true, ReadDataVersion = MemoryStore.SemanticTextHash(json) };
    }
}
