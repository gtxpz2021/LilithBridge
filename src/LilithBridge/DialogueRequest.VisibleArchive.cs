using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace LilithBridge;

// The material object is selected by the request composer, not by looking for
// text that resembles an archive label in player messages or tool results.
internal sealed record VisibleArchiveCarrier(object Message, string Material, IReadOnlyList<VisionImage>? Images)
{
    internal ThoughtHint? Thought { get; init; }
}
// Retain only an already issued, conditional key to the unchanged carrier.
// Old labels are inert. Never store proofs or restore a lookup handle here.
internal sealed record TurnIndex(VisibleArchiveCarrier Carrier, string? Exchange, string Query, long Stamp,
    int Packet, string Legend, bool HadThought, ReviewProcess? Budget);
internal sealed record ThoughtHint(object Message, string Original, int Offset, KeyValuePair<string, DaySourceDependency>[] Handles)
{
    internal const string Suffix = " 或 本轮标出的 #T 编号（该条理解的原话）";
    internal const string Note = "\n[review_context] 查 #T 原话请填 scope=recent_chat，ref=该编号。";
    internal const string ConditionalNote = "\n[review_context] 仅开放 recent_chat 时查原话，ref=#T编号。";
    internal string? WithoutHint => Offset >= 0 && Offset <= Original.Length - Suffix.Length
        && string.CompareOrdinal(Original, Offset, Suffix, 0, Suffix.Length) == 0
        ? Original.Remove(Offset, Suffix.Length) : null;
    internal bool Current(DialogueRequest request, object system) =>
        request.CanStartReviewRead && SameSources(request, system);
    internal bool SameSources(DialogueRequest request, object system) =>
        ReferenceEquals(Message, system) && request.RequestConfig.ReviewContextSlimSchema
        && request.RequestConfig.CanExpandThoughtSources
        && request.RequestConfig.LongTermMemoryEnabled && request.RequestConfig.ExperienceArchiveEnabled
        && request.ReviewToolEnabled
        && !MemorySemantics.DeclinesArchiveRecall(request.ReviewCurrentText)
        && Handles.Length == request.ThoughtSourceHandles.Count && request.ThoughtSourceHandles.ContainsKey("#day")
        && Handles.Any(p => p.Key.Length > 2 && p.Key.StartsWith("#T", StringComparison.Ordinal)
            && p.Key.Skip(2).All(c => c >= '0' && c <= '9'))
        && Handles.All(p => request.ThoughtSourceHandles.TryGetValue(p.Key,out var actual) && actual == p.Value);
}
internal sealed record VisibleArchivePointer(LogicalDialogueUnit Unit, LogicalMessageReadPacket Proof);
internal sealed record VisibleArchiveEntry(string Label, string Alias, VisibleArchivePointer Pointer)
{
    internal bool After { get; init; }
    internal string Legend => After ? Label + "之后（可能换题）=after:" + Alias : Label + "=" + Alias;
}

internal sealed partial class MemoryStore
{
    // Capture all pointers from one scoped catalog. A rendered prefix of a
    // longer known reply cannot become an alias for that reply.
    internal Dictionary<string, VisibleArchivePointer> VisibleArchivePointers(
        IEnumerable<LogicalDialogueUnit> candidates, string query, BridgeConfig config)
    {
        var result = new Dictionary<string, VisibleArchivePointer>(StringComparer.Ordinal);
        lock (_experienceLock)
        {
            if (!LogicalMessageReadAllowed(query, config, crossSession: true)) return result;
            using var mention = BeginMentionRequest(query, true);
            using var native = BeginNativeDialogueRequest(query, true, config);
            var catalog = CurrentLogicalMessageCatalog();
            foreach (var unit in candidates)
            {
                if (result.ContainsKey(unit.Key) || catalog.FindByKey(unit.Key) is not {} current
                    || current.VersionFingerprint != unit.VersionFingerprint || current.Text != unit.Text
                    || !DialogueRequest.CanLocateVisibleArchiveUnit(current)) continue;
                result.Add(unit.Key, new(current, LogicalMessagePacket(new[] { current }, true, false)));
            }
        }
        return result;
    }
}

internal sealed partial class DialogueRequest
{
    internal VisibleArchiveCarrier? VisibleArchiveCarrier { get; set; }
    private readonly Dictionary<string, VisibleArchivePointer> _visibleArchive = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reservedArchiveAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _autoArchiveAliases = new(StringComparer.Ordinal);

    // TailKnown describes the generation, not completeness of the displayed
    // view. An uninterrupted run from bubble zero is a valid shown locator.
    internal static bool CanLocateVisibleArchiveUnit(LogicalDialogueUnit unit) =>
        unit.HeadKnown && !unit.HasGaps && unit.Text.Length > 0 && unit.VersionFingerprint.Length > 0
        && unit.Role is "user" or "assistant" && unit.SessionId.Length > 0
        && unit.Members.All(t => t.Text.Length > 0 && new RequestSourceBody("utterance", t.EventId, t.Text,
            "shown", t.Role, t.Origin, t.DeliveryState).Qualified);

    private bool VisibleArchiveAllowed => !_disposed && !IsCancelled && ReviewToolEnabled
        && ReviewStore != null && ReviewSessionIdentity == ReviewStore.ReviewSessionIdentity
        && ReviewDataRoot == DataPaths.Root() && ReviewConfigRoot == RequestConfig.DataDirectory
        && RequestConfig.LongTermMemoryEnabled && RequestConfig.ExperienceArchiveEnabled
        && !MemorySemantics.DeclinesArchiveRecall(ReviewCurrentText);

    internal bool OrdinaryReadsUsed => (ReviewBudget?.Calls ?? ReviewCalls) >= ReadLimit && !CanStartReviewRead;
    internal bool SameIndexScope(TurnIndex prior, VisibleArchiveCarrier source, string? exchange) =>
        OrdinaryReadsUsed && VisibleArchiveAllowed && ReviewBudget?.AllowsNewSteps != false
        && RequestConfig.ReviewContextSlimSchema && ReferenceEquals(source, prior.Carrier)
        && ReferenceEquals(prior.Budget, ReviewBudget) && prior.Exchange == exchange && prior.Query == ReviewCurrentText
        && ReviewStore!.ContextMutationStamp == prior.Stamp;

    // Reserving a number does not create a handle. Directory pages can fit
    // or omit their bodies before committing just the aliases they conveyed.
    internal string ReserveVisibleArchiveAlias()
    {
        string alias;
        do alias = "#v" + Guid.NewGuid().ToString("N")[..8];
        while (alias == "#v00000000" || _reviewHandlesByAlias.ContainsKey(alias) || !_reservedArchiveAliases.Add(alias));
        return alias;
    }

    internal string RegisterVisibleArchiveUnit(LogicalDialogueUnit unit, string? alias = null)
    {
        alias ??= ReserveVisibleArchiveAlias();
        if (!_reservedArchiveAliases.Contains(alias)) return "";
        RegisterVisibleArchiveUnits(new[] { (unit, alias) });
        return _visibleArchive.ContainsKey(alias) ? alias : "";
    }

    internal void RegisterVisibleArchiveUnits(IEnumerable<(LogicalDialogueUnit Unit, string Alias)> rows)
    {
        if (!VisibleArchiveAllowed) return;
        var pending = rows.Where(row => _reservedArchiveAliases.Contains(row.Alias))
            .GroupBy(row => row.Alias, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.First()).ToArray();
        if (pending.Length == 0) return;
        var pointers = ReviewStore!.VisibleArchivePointers(pending.Select(row => row.Unit), ReviewCurrentText, RequestConfig);
        foreach (var row in pending)
            if (pointers.TryGetValue(row.Unit.Key, out var pointer)
                && pointer.Unit.VersionFingerprint == row.Unit.VersionFingerprint && pointer.Unit.Text == row.Unit.Text)
                ActivateVisiblePointer(row.Alias, pointer);
    }

    private string ActivateVisiblePointer(string alias, VisibleArchivePointer pointer)
    {
        if (_reviewHandlesByAlias.ContainsKey(alias) || !_reservedArchiveAliases.Remove(alias)) return "";
        _visibleArchive.Add(alias, pointer);
        _reviewHandlesByAlias.Add(alias, new("discover", pointer.Unit.Key, "", pointer.Unit.VersionFingerprint));
        return alias;
    }

    internal bool TryGetVisibleArchiveUnit(string alias, out LogicalDialogueUnit? unit)
    {
        unit = null;
        if (!VisibleArchiveAllowed || !_visibleArchive.TryGetValue(alias, out var pointer)
            || !ReviewStore!.TryUseLogicalMessageRead(pointer.Proof, ReviewCurrentText, RequestConfig, () => true))
            return false;
        unit = pointer.Unit;
        return true;
    }

    private void ResetVisibleArchiveHandles()
    {
        _clueOrigins.Clear();
        _reservedArchiveAliases.Clear();
        _autoArchiveAliases.Clear();
        _visibleArchive.Clear();
    }

    private static RequestSourceBody? VisibleArchiveSource(ExperienceBodyView view,
        LogicalDialogueUnit unit, IReadOnlyList<RequestSourceBody> verified)
    {
        if (!CanLocateVisibleArchiveUnit(unit)) return null;
        var bodies = view.Bodies.Where(b => verified.Contains(b)
            && unit.SourceSpans.Any(s => s.EventId == b.EventId)).ToArray();
        if (bodies.Length == 0 || bodies.Length != unit.SourceSpans.Count
            || bodies.Select(b => b.EventId).Distinct(StringComparer.Ordinal).Count() != bodies.Length
            || bodies.Any(b => b.ExperienceLabel != bodies[0].ExperienceLabel || b.ExperienceLine != bodies[0].ExperienceLine)
            || bodies[0].ExperienceLabel.Length == 0 || !bodies[0].ExperienceLine.EndsWith(unit.Text, StringComparison.Ordinal)
            || !view.Block.Contains(bodies[0].ExperienceLine, StringComparison.Ordinal)) return null;
        return bodies[0];
    }

    internal VisibleArchiveEntry[] PrepareVisibleArchive(string material)
    {
        if (!SourceEnvelope || !VisibleArchiveAllowed || !CanStartReviewRead || !RequestConfig.ReviewContextSlimSchema)
            return Array.Empty<VisibleArchiveEntry>();
        // The envelope trims its final separator. Restore just that separator
        // for block matching. Never reconstruct omitted source characters.
        if (!material.EndsWith(Environment.NewLine, StringComparison.Ordinal))
            material += Environment.NewLine;
        var rows = new List<(string Label, LogicalDialogueUnit Unit)>();
        var head = B1Packet?.Materials.FirstOrDefault(m =>
            m.DependencyRole == "returned_speech" && m.Origin == "model");
        IReadOnlyList<RequestSourceBody> verified;
        lock (_b1Ownership)
        {
            verified = ContextSourceBodiesFor(material);
            if (verified.Count == 0 && head == null) return Array.Empty<VisibleArchiveEntry>();
            foreach (var view in PresentViews(material).Where(v => v.ProgramBlockId is "lexical" or "semantic" or "revision"))
            foreach (var unit in view.Units)
            {
                if (VisibleArchiveSource(view, unit, verified) is { } body) rows.Add((body.ExperienceLabel, unit));
            }
        }
        // Last in the existing legend. Never evict a visible archive
        // address, or put the next speaker's words in this request.
        string? after = null;
        if (head != null && B1Packet is { } packet && ReadableB1 is { } viewB1
            && !rows.Any(r => r.Unit.AnchorEventId == head.Ref.Version)
            && material.Contains(viewB1.Text, StringComparison.Ordinal)
            && ReviewStore!.OpenAfterReply(packet, head, verified, ReviewCurrentText, RequestConfig) is { } answer
            && viewB1.ShownReplyLabel(packet, head) is { } label)
        {
            after = label;
            rows.Add((label, answer));
        }
        if (rows.Count == 0 || rows.GroupBy(r => r.Label).Any(g => g.Count() > 1))
            return Array.Empty<VisibleArchiveEntry>();
        var pointers = ReviewStore!.VisibleArchivePointers(rows.Select(r => r.Unit), ReviewCurrentText, RequestConfig);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var entries = new List<VisibleArchiveEntry>();
        foreach (var row in rows)
        {
            if (!pointers.TryGetValue(row.Unit.Key, out var pointer)
                || pointer.Unit.VersionFingerprint != row.Unit.VersionFingerprint) continue;
            if (!aliases.TryGetValue(row.Unit.Key, out var alias))
            {
                alias = _autoArchiveAliases.FirstOrDefault(a => _visibleArchive[a].Unit.Key == row.Unit.Key
                    && _visibleArchive[a].Unit.VersionFingerprint == row.Unit.VersionFingerprint) ?? ReserveVisibleArchiveAlias();
                aliases.Add(row.Unit.Key, alias);
            }
            entries.Add(new(row.Label, alias, pointer) { After = row.Label == after });
        }
        return entries.ToArray();
    }

    internal void UseVisibleArchiveEntries(VisibleArchiveEntry[] entries)
    {
        foreach (string old in _autoArchiveAliases.Where(a => !entries.Any(e => e.Alias == a)).ToArray())
        {
            _reviewHandlesByAlias.Remove(old);
            _visibleArchive.Remove(old);
            _autoArchiveAliases.Remove(old);
        }
        foreach (var entry in entries)
            if (!_autoArchiveAliases.Contains(entry.Alias) && ActivateVisiblePointer(entry.Alias, entry.Pointer).Length > 0)
                _autoArchiveAliases.Add(entry.Alias);
    }

    // Add a reverse path only to source entries whose entire authorized text
    // actually fit. Do not displace even one original line to fit an alias.
    internal ReviewToolOutcome? WithVisibleTraversalReferences(ReviewToolOutcome outcome)
    {
        if (outcome.ExperienceTraversal is not { Graph.ShownOnly: true } page
            || outcome.InspectionBodiesOmitted || outcome.IsControlReceipt
            || JsonNode.Parse(outcome.Json) is not JsonObject json || json["entries"] is not JsonArray entries)
            return null;
        var full = page.Returned.Where(r => r.Start == 0 && r.End == r.Node.Body.Length
            && r.Node.Unit is {} unit && CanLocateVisibleArchiveUnit(unit))
            .ToDictionary(r => r.Node.Reference, r => r.Node.Unit!, StringComparer.Ordinal);
        bool added = false;
        foreach (var row in entries.OfType<JsonObject>())
        {
            if (row["reference"]?.GetValue<string>() is not {} key || !full.TryGetValue(key, out var unit)
                || row["text"]?.GetValue<string>() != unit.Text || row["version_fingerprint"]?.GetValue<string>() != unit.VersionFingerprint)
                continue;
            row["ref"] = _visibleArchive.FirstOrDefault(pair => pair.Value.Unit.Key == key
                && pair.Value.Unit.VersionFingerprint == unit.VersionFingerprint).Key ?? ReserveVisibleArchiveAlias();
            added = true;
        }
        if (!added) return null;
        string body = RequestConfig.ReviewContextSlimSchema && outcome.Json == page.Json
            ? NearbySpeech(page, entries) ?? json.ToJsonString(ReviewContext.Json)
            : json.ToJsonString(ReviewContext.Json);
        if (Encoding.UTF8.GetByteCount(body) > page.PageBytes) return null;
        return outcome with { Json = body, ReadDataVersion = MemoryStore.SemanticTextHash(body) };
    }

    // A complete, ordinary displayed walk. Keep the actual read graph,
    // all visible words and their read-only locators. The detailed exchange
    // (a bare #v) still gives the original source ranges. Never replace a
    // partial page, a correction edge, or a more complex reading.
    private static string? NearbySpeech(ExperienceTraversalPage page, JsonArray entries)
    {
        var graph = page.Graph;
        if (graph.Scope is not ("before" or "after") || page.PersonalReading != null
            || page.EntryStart != 0 || page.OffsetStart != 0 || page.NextCursor.Length != 0
            || page.Returned.Length != graph.Nodes.Count
            || graph.Links.Any(l => l.Kind is not ("available_session_order" or "exact_source_question_response")))
            return null;
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in entries.OfType<JsonObject>())
            if (row["reference"]?.GetValue<string>() is {} key && row["ref"]?.GetValue<string>() is {} label)
                labels.Add(key, label);
        // Aliases were assigned above only after full text + version checks.
        // Keep those fields intact for binding after the final budget pass.
        if (graph.Nodes.Any(n => !labels.ContainsKey(n.Reference) || n.Unit is not { } u
            || u.SessionId != graph.Nodes[0].Session || u.Origin is not ("user" or "model")
            || u.Members.Any(t => graph.LogicalMessages.SourceContexts.GetValueOrDefault(t.EventId)?.Length > 0)))
            return null;
        string Place(string key) => labels.TryGetValue(key, out var name) ? name : key;
        return ReviewContext.Serialize(new {
            status = "selected_traversal_exhausted", mode = "message", message_scope = graph.Scope,
            message_ref = Place(graph.Anchor), more = false, unreadable_or_omitted_records = graph.UnreadableRecords,
            范围 = "同场可见记录，可能有缺漏或换题。reply_to 仅指作答所接的来话，先后不代表回应。只含提交和已显示部分，未必是完整生成或已读。ref 只用于查读，单用可看该回来源。",
            entries = graph.Nodes.Select(n => new {
                entry_kind = "source", @ref = Place(n.Reference), time = n.Unit!.Timestamp.ToString("O"),
                speaker = UtteranceAttribution.ArchiveSpeaker(n.Unit), role = n.Unit.Role, origin = n.Unit.Origin,
                reply_to = n.Exchange == n.Reference ? null : Place(n.Exchange),
                text = n.Body, coverage = n.Unit.Coverage, tail_known = n.Unit.TailKnown,
                reference = n.Reference, version_fingerprint = n.Version
            }).ToArray(),
            可见来话顺序 = graph.Links.Where(l => l.Kind == "available_session_order")
                .Select(l => new[] { Place(l.From), Place(l.To) }).ToArray()
        });
    }

    internal void BindVisibleTraversalReferences(ExperienceTraversalPage page, string supplied)
    {
        if (!page.Graph.ShownOnly || JsonNode.Parse(supplied) is not JsonObject json
            || json["entries"] is not JsonArray entries) return;
        var pending = new List<(LogicalDialogueUnit Unit, string Alias)>();
        foreach (var row in entries.OfType<JsonObject>())
        {
            if (row["ref"]?.GetValue<string>() is not {} alias || !_reservedArchiveAliases.Contains(alias)) continue;
            string? key = row["reference"]?.GetValue<string>();
            var match = page.Returned.FirstOrDefault(r => r.Node.Reference == key && r.Start == 0 && r.End == r.Node.Body.Length);
            if (match?.Node.Unit is {} unit && row["text"]?.GetValue<string>() == unit.Text
                && row["version_fingerprint"]?.GetValue<string>() == unit.VersionFingerprint)
                pending.Add((unit, alias));
        }
        RegisterVisibleArchiveUnits(pending);
    }
}

internal sealed partial class ApiResult
{
    // Per outgoing native packet. Not copied by CopyRequestFrom or pooled with a socket.
    internal Func<string, string>? ChooseExchangeHint;
    internal Func<bool>? CurrentLocators;
}

internal sealed partial class DialogueRequest
{
    internal bool DirectExchangeFor(ApiResult packet) =>
        !IsCancelled && !IsAutonomousImpulse && !IsOwnInquiry && !IsOrdinaryParticipation
        && !IsEmbodiedParticipation && !IsUnpromptedQuiet && !PersonalTime
        && SharedTurn == null && AtOldTurn == null && !packet.IsProactiveTurn
        && ReferenceEquals(packet.DialogueRequest, this) && Id == packet.RequestId
        && UserEventId.Length > 0 && packet.SourceUserEventId == UserEventId
        && packet.HistoryBoundary == RequestHistoryOwnership.Bound
        && _currentWords is { Kind: "chat", RequestKind: "input:direct" } input
        && input.EventId == UserEventId && input.SessionId == ReviewSessionIdentity
        && ReviewStore != null && ReviewStore.ReviewSessionIdentity == ReviewSessionIdentity
        && RequestConfig.IsOpenAI && RequestConfig.OpenAIDataConsent && RequestConfig.SendPermission is { Allowed: true }
        && (!RequestConfig.UsesChatGPT || RequestConfig.ChatGPTSharing && RequestConfig.ChatGPTBinding.Length > 0);
}

internal sealed partial class DeepSeekClient
{
    // Research only. Apply to a clone of the final chosen packet. The message
    // index is established by renderer object identity, never by a header or
    // text in a player's message, archive entry, tool receipt or model output.
    private static string StageExchangeHint(BridgeConfig config, DialogueRequest request,
        NativeToolOffer offer, VisibleArchiveCarrier source, VisibleArchiveEntry[] entries,
        object[] messages, string wire, string legend, ApiResult? packet)
    {
        bool expanded = Environment.GetEnvironmentVariable("LILITHBRIDGE_STABLE_LOCATORS") == "1";
        bool image = source.Images is { Count: > 0 };
        var file = request.SubmittedFile;
        bool SameAttachment() => source.Images is { Count: 1 } && ReferenceEquals(file, request.SubmittedFile)
            && file is { Selection: null, Mark: null, Picture: { DataUrl.Length: > 0 } photo }
            && ReferenceEquals(photo, source.Images[0]);
        if (packet != null && config.IsOpenAI && request.DirectExchangeFor(packet)
            && Environment.GetEnvironmentVariable("LILITHBRIDGE_STABLE_EXCHANGE_HINT") == "1"
            && offer.Code && offer.SelectionAllowed && request.CanCompute && request.HasCurrentWords
            && request.SelectionCaptureAttempted && request.SelectionSnapshot is { Notice.Length: 0 }
            && !request.IsCancelled && (!image || expanded && SameAttachment() && request.ExchangeKey != null)
            && !MemorySemantics.DeclinesArchiveRecall(request.ReviewCurrentText)
            && ReferenceEquals(request.VisibleArchiveCarrier, source)
            && source.Material.Length > 0 && messages.Length >= 3 && ReferenceEquals(messages[1], source.Message))
        {
            string? key = request.ExchangeKey;
            var plan = expanded && !image && config.UsesChatGPT ? packet.PlanTurn : null;
            // A narrowed follow-up menu can still open a previously named page.
            // It cannot perform general #T or #v lookups. Keep the original
            // instruction stripped even when no earlier index can be carried.
            bool closed = plan != null && legend.Length == 0 && request.OrdinaryReadsUsed;
            var previous = closed ? plan!.LastIndex : null;
            if (previous != null && (!request.SameIndexScope(previous, source, key)
                || previous.HadThought && source.Thought?.SameSources(request, messages[0]) != true))
                previous = null;
            var thought = closed ? source.Thought
                : expanded && offer.Review && source.Thought?.Current(request, messages[0]) == true ? source.Thought : null;
            if (key == null && thought == null && previous == null)
            {
                request.StageEarlierWords(source, entries, wire);
                return wire;
            }
            const string attachment = " #attachment 是刚递来的文件。";
            string hint = LilithCode.ExchangeHint(key) + (image ? attachment : "");
            string note = thought == null || closed && previous?.HadThought != true ? ""
                : plan != null ? ThoughtHint.ConditionalNote : ThoughtHint.Note;
            string prior = key == null ? "" : "\n[lilith_code.inputs] " + key
                + "=眼前前文(不含新输入) JSON.parse(files[0].text).messages: role,speaker,text";
            string material = source.Material + (image ? note + prior + attachment : prior + note);
            string? moved = MoveExchangeHint(wire, source, legend, material, hint, thought, closed ? previous?.Legend ?? "" : null);
            // Validate the projected chat copy BEFORE adaptation, then compare
            // against the independently adapted full original at actual send.
            if (moved != null && request.CurrentGeneratedReadable?.ValidatePayload(moved) != false
                && request.ReadableB1?.ValidatePayload(moved, request.B1Packet) != false)
            {
                var expected = AdaptHistoryBudgetPayload(config, wire, request:request);
                var projected = AdaptHistoryBudgetPayload(config, moved, request:request);
                packet.ChooseExchangeHint = actual =>
                {
                    if (actual != expected || !request.DirectExchangeFor(packet) || request.ExchangeKey != key
                        || image && !SameAttachment() || !closed && thought != null && !thought.Current(request, messages[0])
                        || previous != null && (packet.Response.WebSocket?.Number != previous.Packet + 1
                            || !ReferenceEquals(plan!.LastIndex, previous) || !request.SameIndexScope(previous, source, key)
                            || previous.HadThought && !thought!.SameSources(request, messages[0]))
                        || !request.CanCompute || !request.HasCurrentWords || request.IsCancelled
                        || !ReferenceEquals(request.VisibleArchiveCarrier, source)) return actual;
                    long before = Encoding.UTF8.GetByteCount(actual), after = Encoding.UTF8.GetByteCount(projected);
                    long charge = HistoryBudget.Charge(projected, after);
                    // Only the earlier conditional label map may grow a continuation.
                    // Charge its full wire size before choosing, and fall back to
                    // the unextended request if either hard limit is reached.
                    if (previous == null && (after > before || charge > HistoryBudget.Charge(actual, before))
                        || !request.ChatHistoryRequestFits(charge)
                        || config.FinalOutboundMaxUtf8Bytes > 0 && after > Math.Max(16384, config.FinalOutboundMaxUtf8Bytes))
                        return actual;
                    if (plan != null && packet.Response.WebSocket is {} frame && (!closed || previous != null))
                        plan.LastIndex = new(source, key, request.ReviewCurrentText, request.ReviewStore!.ContextMutationStamp,
                            frame.Number, previous?.Legend ?? legend, previous?.HadThought ?? (thought != null), request.ReviewBudget);
                    // The full source carrier now matches exactly one final input.
                    var active = source with { Material = material };
                    request.VisibleArchiveCarrier = active;
                    request.StageEarlierWords(active, entries, moved);
                    // Bind only the locators actually present on this wire.
                    // This owner can change its HTTP counter during admission
                    // without changing any thought, attachment or permission.
                    if (image || !closed && thought != null)
                    {
                        int beforeAttempt = request.HttpAttempts;
                        var budget = request.ReviewBudget;
                        packet.CurrentLocators = () => request.ExchangeKey == key && request.CanCompute
                            && !request.IsCancelled && !MemorySemantics.DeclinesArchiveRecall(request.ReviewCurrentText)
                            && ReferenceEquals(request.VisibleArchiveCarrier?.Message, source.Message)
                            && (!image || SameAttachment())
                            && (thought == null || request.ReviewHintStillUsable(beforeAttempt, budget)
                                && thought.SameSources(request, messages[0]));
                    }
                    return projected;
                };
            }
        }
        request.StageEarlierWords(source, entries, wire);
        return wire;
    }

    private static string? MoveExchangeHint(string wire, VisibleArchiveCarrier source, string legend, string material,
        string hint, ThoughtHint? thought, string? inactiveLegend)
    {
        if (JsonNode.Parse(wire) is not JsonObject root || root.ToJsonString() != wire
            || root["messages"] is not JsonArray { Count: >= 3 } messages
            || messages[1] is not JsonObject body || body["role"]?.ToString() != "user"
            || root["tools"] is not JsonArray tools) return null;
        if (thought != null && inactiveLegend == null)
        {
            // Check the actual tool offered on this packet. A closed or receipt-only
            // menu must never gain a generic lookup hint from a stale source handle.
            var review = tools.OfType<JsonObject>().Where(t => t["type"]?.ToString() == "function"
                && t["function"]?["name"]?.ToString() == ReviewContext.ToolName).Take(2).ToArray();
            if (review.Length != 1 || review[0]["function"]?["parameters"]?["properties"] is not JsonObject fields
                || fields["ref"]?["type"]?.ToString() != "string" || fields["question"]?["type"]?.ToString() != "string"
                || fields["scope"]?["enum"] is not JsonArray scopes
                || !scopes.Any(item => item?.ToString() == "recent_chat")) return null;
        }
        if (thought != null)
        {
            if (messages[0] is not JsonObject first || first["role"]?.ToString() != "system"
                || thought.WithoutHint is not {} stripped
                || first["content"]?.ToString() != (inactiveLegend == null ? thought.Original : stripped))
                return null;
            first["content"] = stripped;
        }
        if (source.Images is { Count: 1 } pictures)
        {
            if (body["content"] is not JsonArray { Count: 2 } blocks
                || blocks[0]?["type"]?.ToString() != "text" || blocks[0]?["text"]?.ToString() != source.Material + legend
                || blocks[1]?["type"]?.ToString() != "image_url"
                || blocks[1]?["image_url"]?["url"]?.ToString() != pictures[0].DataUrl
                || blocks[1]?["image_url"]?["detail"]?.ToString() != pictures[0].Detail) return null;
            blocks[0]!["text"] = material + legend;
        }
        else if (body["content"] is JsonValue content && content.ToString() == source.Material + legend)
            body["content"] = material + (inactiveLegend ?? legend);
        else return null;
        if (hint.Length == 0) return thought == null ? null : root.ToJsonString();
        var matches = tools.OfType<JsonObject>().Where(t => t["type"]?.ToString() == "function"
            && t["function"]?["name"]?.ToString() == LilithCode.Name).Take(2).ToArray();
        if (matches.Length != 1
            || matches[0]["function"]?["parameters"]?["properties"]?["inputs"] is not JsonObject inputs
            || inputs["description"] is not JsonValue value || !value.TryGetValue<string>(out var text)) return null;
        int at = text.IndexOf(hint, StringComparison.Ordinal);
        if (at < 0 || at != text.LastIndexOf(hint, StringComparison.Ordinal)) return null;
        inputs["description"] = text.Remove(at, hint.Length);
        return root.ToJsonString();
    }


    // Only replace the exact renderer-owned carrier in this outgoing array.
    // The unmodified transcript is retained for refresh and ordinary retries.
    // Leave each original line intact for independent B1 source validation.
    private static string SerializeVisibleArchivePayload(BridgeConfig config, Dictionary<string, object> payload,
        DialogueRequest request, NativeToolOffer offer, ApiResult? packet)
    {
        request.ClearEarlierWords();
        var entries = Array.Empty<VisibleArchiveEntry>();
        if (offer is { Review: true, SelectionAllowed: true } && request.VisibleArchiveCarrier is {} carrier
            && payload["messages"] is object[] messages && messages.Count(m => ReferenceEquals(m, carrier.Message)) == 1)
        {
            using (PreparationTiming.Measure("send.archive_labels"))
                entries = request.PrepareVisibleArchive(carrier.Material);
            if (entries.Length > 0)
            {
                // First try the entire legend. At a byte boundary retain the
                // largest prefix that fits. Never clip a source or register
                // a pointer that isn't on the final wire.
                int lo = 0, hi = entries.Length;
                string? best = null;
                string selectedLegend = "";
                while (lo < hi)
                {
                    int count = hi == entries.Length ? hi : (lo + hi + 1) / 2;
                    string legend = "\n[archive_search] " + string.Join(" ", entries.Take(count).Select(e => e.Legend))
                        + (count > 1 ? "（摘录未必相连）" : "")
                        + (packet?.PlanTurn != null && config.UsesChatGPT && carrier.Images is not { Count: > 0 }
                            && Environment.GetEnvironmentVariable("LILITHBRIDGE_STABLE_LOCATORS") == "1"
                            ? "（编号仅在本次菜单允许的范围内可用）" : "");
                    string body = carrier.Material + legend;
                    var sent = (object[])messages.Clone();
                    sent[Array.FindIndex(sent, m => ReferenceEquals(m, carrier.Message))] = new
                    {
                        role = "user", content = carrier.Images is { Count: > 0 } ? BuildImageContent(body, carrier.Images) : body
                    };
                    string wire = SerializeTimed(new Dictionary<string, object>(payload) { ["messages"] = sent });
                    string adapted = AdaptHistoryBudgetPayload(config, wire, request:request);
                    long bytes = Encoding.UTF8.GetByteCount(adapted);
                    if (request.ChatHistoryRequestFits(HistoryBudget.Charge(adapted, bytes))
                        && (config.FinalOutboundMaxUtf8Bytes <= 0 || bytes <= Math.Max(16384, config.FinalOutboundMaxUtf8Bytes)))
                    {
                        best = wire;
                        selectedLegend = legend;
                        lo = count;
                    }
                    else hi = count - 1;
                }
                if (best != null)
                {
                    request.UseVisibleArchiveEntries(lo == entries.Length ? entries : entries.Take(lo).ToArray());
                    return StageExchangeHint(config, request, offer, carrier, entries, messages, best, selectedLegend, packet);
                }
            }
        }
        request.UseVisibleArchiveEntries(Array.Empty<VisibleArchiveEntry>());
        // The safe fallback must not invite a closed lookup, even if the
        // projected label map is unaffordable or the offer has dropped code.
        // Only edit the exact original system object at its recorded offset.
        string plain;
        if (packet?.PlanTurn != null && config.UsesChatGPT && request.OrdinaryReadsUsed
            && Environment.GetEnvironmentVariable("LILITHBRIDGE_STABLE_LOCATORS") == "1"
            && request.VisibleArchiveCarrier is { Thought: {} retired, Images: not { Count: > 0 } } owner
            && payload["messages"] is object[] { Length: >= 3 } items
            && ReferenceEquals(items[0], retired.Message) && ReferenceEquals(items[1], owner.Message)
            && request.DirectExchangeFor(packet) && retired.WithoutHint is {} content)
        {
            var trimmed = (object[])items.Clone();
            trimmed[0] = new { role = "system", content };
            plain = SerializeTimed(new Dictionary<string,object>(payload) { ["messages"] = trimmed });
        }
        else plain = SerializeTimed(payload);
        if (request.VisibleArchiveCarrier is {} actual && payload["messages"] is object[] array
            && array.Count(m => ReferenceEquals(m, actual.Message)) == 1)
            return StageExchangeHint(config, request, offer, actual, entries, array, plain, "", packet);
        return plain;
    }
}
