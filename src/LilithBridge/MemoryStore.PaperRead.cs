using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

internal sealed record PaperReadItem(
    DeliveredPaperRecord Paper,
    string Text,
    int Offset,
    int? NextOffset,
    string NextCursor,
    string ParentStatus,
    string ParentPaperId,
    string[] FollowupIds);

internal sealed record PaperReadPacket(
    string Status,
    string Reason,
    string Root,
    string Session,
    string PermissionQuery,
    string Query,
    ChatHistoryReadOptions Options,
    IReadOnlyList<PaperReadItem> Items,
    string ListSignature,
    int Start,
    int AvailableCount,
    string NextCursor,
    string DataVersion);

internal sealed partial class MemoryStore
{
    private const string PaperCatalogCursorScope = "paper_catalog";

    private static string PaperRecordHash(DeliveredPaperRecord paper) => B1Hash(JsonSerializer.Serialize(new
    {
        paper.Id,
        paper.Text,
        paper.Origin,
        paper.CreatedAt,
        paper.DeliveredAt,
        paper.ReadAt,
        paper.RevisesPaperId,
        proof = paper.SourceProof?.State ?? ""
    }, DialogueMaterialEnvelope.DataJson));

    private static string PaperReadDigest(PaperReadPacket p) => B1Hash(JsonSerializer.Serialize(new
    {
        p.Status,
        p.Reason,
        p.Root,
        p.Session,
        p.PermissionQuery,
        p.Query,
        p.Options,
        p.ListSignature,
        p.Start,
        p.AvailableCount,
        p.NextCursor,
        items = p.Items.Select(i => new
        {
            record = PaperRecordHash(i.Paper),
            i.Text,
            i.Offset,
            i.NextOffset,
            i.NextCursor,
            i.ParentStatus,
            i.ParentPaperId,
            i.FollowupIds
        })
    }, DialogueMaterialEnvelope.DataJson));

    private static PaperReadPacket SealPaperRead(PaperReadPacket p) => p with { DataVersion = PaperReadDigest(p) };

    private PaperTraceStore? ResolvePaperStoreForRead(PaperTraceStore? supplied)
    {
        if (supplied != null) return supplied;
        string path = Path.Combine(_root, "v4-ai-papers.json");
        return File.Exists(path) ? new PaperTraceStore(_root) : null;
    }

    internal PaperReadPacket ReadDeliveredPapers(
        PaperTraceStore? suppliedStore,
        string query,
        ChatHistoryReadOptions options,
        string permissionQuery,
        BridgeConfig config)
    {
        PaperReadPacket Empty(string status, string reason) => SealPaperRead(new(
            status, reason, _root, _sessionId, permissionQuery, query, options,
            Array.Empty<PaperReadItem>(), "", 0, 0, "", ""));

        if (options.Scope is not ("focus" or "record") || options.BeforeRevision != 0
            || options.Find.Length > 0 || options.BodyChars is < 1 or > 12000 || options.Offset < 0
            || query.Length > ReviewContext.MaxQueryChars
            || (options.Scope == "focus" && (options.Reference.Length > 0 || options.Offset != 0))
            || (options.Scope == "record" && (!options.Reference.StartsWith("paper:", StringComparison.Ordinal)
                || options.Reference.Length <= 6)))
            return Empty("unavailable", "invalid_paper_options");

        lock (_experienceLock)
        {
            var priorMention = _mentionReadPolicy.Value;
            var priorNative = _nativeDialoguePolicy.Value;
            _mentionReadPolicy.Value = null;
            _nativeDialoguePolicy.Value = null;
            try
            {
                if (!ChatHistoryReadAllowed(permissionQuery, config, out string blocked))
                    return Empty("unavailable", blocked);
                PaperTraceStore? paperStore = ResolvePaperStoreForRead(suppliedStore);
                if (paperStore == null)
                    return Empty("not_found", "no_delivered_papers");

                using var mention = BeginMentionRequest(permissionQuery, true);
                using var native = BeginNativeDialogueRequest(permissionQuery, true, config);
                BeginB1Read();

                var allDelivered = paperStore.GetDeliveredSnapshot();
                if (allDelivered.Count == 0)
                    return Empty("not_found", "no_delivered_papers");

                var byId = allDelivered
                    .Where(d => !string.IsNullOrWhiteSpace(d.Id))
                    .GroupBy(d => d.Id, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

                bool PaperAllowed(DeliveredPaperRecord d) => IsDeliveredPaperPermitted(d);

                var qualified = allDelivered.Where(PaperAllowed).ToArray();
                var qualifiedIds = qualified.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);

                (string ParentStatus, string ParentId) ResolveParent(DeliveredPaperRecord d)
                {
                    if (string.IsNullOrWhiteSpace(d.RevisesPaperId))
                        return ("none", "");
                    if (!byId.TryGetValue(d.RevisesPaperId, out var parent))
                        return ("missing_or_pruned", "");
                    if (!qualifiedIds.Contains(parent.Id))
                        return ("permission_unavailable", "");
                    return ("available", parent.Id);
                }

                string[] ResolveFollowups(DeliveredPaperRecord d) =>
                    qualified.Where(c => string.Equals(c.RevisesPaperId, d.Id, StringComparison.Ordinal))
                        .OrderBy(c => c.DeliveredAt)
                        .Select(c => c.Id)
                        .ToArray();

                if (options.Scope == "record")
                {
                    string targetId = options.Reference[6..];
                    if (!byId.TryGetValue(targetId, out var target))
                        return Empty("not_found", "paper_not_found");
                    if (!qualifiedIds.Contains(target.Id))
                        return Empty("unavailable", "paper_permission_unavailable");

                    string recordSig = B1Hash("paper:" + target.Id + "|" + PaperRecordHash(target));
                    int offset = options.Offset;
                    if (offset > target.Text.Length
                        || (offset > 0 && target.Text.Length > 0 && offset == target.Text.Length)
                        || (offset > 0 && options.Cursor.Length == 0)
                        || (options.Cursor.Length > 0 && options.Cursor != ChatHistoryCursor("paper_record", recordSig, offset))
                        || (offset > 0 && offset < target.Text.Length && char.IsLowSurrogate(target.Text[offset])))
                        return Empty("unavailable", "paper_record_cursor_stale_or_invalid");

                    string slice = ChatHistoryPrefix(target.Text[offset..], options.BodyChars);
                    int? nextOffset = offset + slice.Length < target.Text.Length ? offset + slice.Length : null;
                    string nextCursor = nextOffset.HasValue ? ChatHistoryCursor("paper_record", recordSig, nextOffset.Value) : "";
                    var (parentStatus, parentId) = ResolveParent(target);
                    var item = new PaperReadItem(target, slice, offset, nextOffset, nextCursor,
                        parentStatus, parentId, ResolveFollowups(target));
                    return SealPaperRead(new("ok", "delivered_paper_exact", _root, _sessionId,
                        permissionQuery, query, options, new[] { item }, recordSig, 0, 1, "", ""));
                }

                // focus: directory browse over all qualified delivered papers
                if (qualified.Length == 0)
                    return Empty("not_found", "no_qualified_papers");

                string cleanQuery = ReviewContext.Clean(query);
                DeliveredPaperRecord[] ordered;
                if (cleanQuery.Length == 0)
                {
                    ordered = qualified
                        .OrderByDescending(d => d.DeliveredAt)
                        .ThenBy(d => d.Id, StringComparer.Ordinal)
                        .ToArray();
                }
                else
                {
                    // Retain ALL matching candidates (never collapsing ambiguous matches);
                    // when lexical score is zero for all, still list chronologically with explicit query_matched=false semantics via order.
                    ordered = qualified
                        .OrderByDescending(d => d.Text.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase) ? 2.0 : 0.0)
                        .ThenByDescending(d => MemorySemantics.Similarity(cleanQuery, d.Text))
                        .ThenByDescending(d => d.DeliveredAt)
                        .ThenBy(d => d.Id, StringComparer.Ordinal)
                        .ToArray();
                }

                string signature = B1Hash(JsonSerializer.Serialize(new
                {
                    _root,
                    _sessionId,
                    permissionQuery,
                    query = cleanQuery,
                    rows = ordered.Select(PaperRecordHash)
                }, DialogueMaterialEnvelope.DataJson));

                if (!ChatHistoryReadCursor(options.Cursor, PaperCatalogCursorScope, signature, ordered.Length, out int start))
                    return Empty("unavailable", "paper_cursor_stale_or_invalid");

                var items = new List<PaperReadItem>();
                foreach (var d in ordered.Skip(start).Take(ChatHistoryMaxItems))
                {
                    int excerptStart = cleanQuery.Length > 0
                        ? Math.Clamp(DiscoveryHitOffset(d.Text, cleanQuery, null) - 40, 0, Math.Max(0, d.Text.Length - 140))
                        : 0;
                    if (excerptStart > 0 && excerptStart < d.Text.Length && char.IsLowSurrogate(d.Text[excerptStart]))
                        excerptStart--;
                    string excerpt = ChatHistoryPrefix(d.Text[excerptStart..], 140);
                    var (parentStatus, parentId) = ResolveParent(d);
                    items.Add(new PaperReadItem(d, excerpt, excerptStart, null, "", parentStatus, parentId, ResolveFollowups(d)));
                }

                string nextPage = start + items.Count < ordered.Length
                    ? ChatHistoryCursor(PaperCatalogCursorScope, signature, start + items.Count)
                    : "";

                return SealPaperRead(new("ok", "qualified_delivered_papers_only", _root, _sessionId,
                    permissionQuery, cleanQuery, options, items.ToArray(), signature, start, ordered.Length, nextPage, ""));
            }
            finally
            {
                _mentionReadPolicy.Value = priorMention;
                _nativeDialoguePolicy.Value = priorNative;
            }
        }
    }

    internal bool TryUsePaperRead(PaperTraceStore? suppliedStore, PaperReadPacket p, string permissionQuery,
        BridgeConfig config, Func<bool> use)
    {
        lock (_experienceLock)
        {
            if (p.Status != "ok" || p.Root != _root || p.Session != _sessionId
                || p.PermissionQuery != permissionQuery || p.DataVersion != PaperReadDigest(p))
                return false;
            var priorMention = _mentionReadPolicy.Value;
            var priorNative = _nativeDialoguePolicy.Value;
            _mentionReadPolicy.Value = null;
            _nativeDialoguePolicy.Value = null;
            try
            {
                if (!ChatHistoryReadAllowed(permissionQuery, config, out _)) return false;
                PaperTraceStore? paperStore = ResolvePaperStoreForRead(suppliedStore);
                if (paperStore == null) return false;
                using var mention = BeginMentionRequest(permissionQuery, true);
                using var native = BeginNativeDialogueRequest(permissionQuery, true, config);
                BeginB1Read();

                var liveById = paperStore.GetDeliveredSnapshot()
                    .Where(d => !string.IsNullOrWhiteSpace(d.Id))
                    .GroupBy(d => d.Id, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

                foreach (var item in p.Items)
                {
                    if (!liveById.TryGetValue(item.Paper.Id, out var current)) return false;
                    if (!IsDeliveredPaperPermitted(current)) return false;
                    if (!string.Equals(current.Text, item.Paper.Text, StringComparison.Ordinal)) return false;
                    if (item.Offset < 0 || item.Offset > current.Text.Length
                        || item.Text.Length > current.Text.Length - item.Offset
                        || current.Text.Substring(item.Offset, item.Text.Length) != item.Text)
                        return false;
                }
                return use();
            }
            finally
            {
                _mentionReadPolicy.Value = priorMention;
                _nativeDialoguePolicy.Value = priorNative;
            }
        }
    }

    internal static PaperReadPacket ProjectPaperRead(PaperReadPacket p, int maxItems, int chars)
    {
        var items = p.Items.Take(Math.Clamp(maxItems, 0, ChatHistoryMaxItems)).Select(i =>
        {
            string text = ChatHistoryPrefix(i.Text, Math.Max(0, chars));
            if (p.Options.Scope != "record") return i with { Text = text };
            int? next = i.Offset + text.Length < i.Paper.Text.Length ? i.Offset + text.Length : null;
            string recordSig = B1Hash("paper:" + i.Paper.Id + "|" + PaperRecordHash(i.Paper));
            return i with
            {
                Text = text,
                NextOffset = next,
                NextCursor = next.HasValue ? ChatHistoryCursor("paper_record", recordSig, next.Value) : ""
            };
        }).ToArray();
        string cursor = p.Options.Scope != "record" && p.Start + items.Length < p.AvailableCount
            ? ChatHistoryCursor(PaperCatalogCursorScope, p.ListSignature, p.Start + items.Length)
            : "";
        return SealPaperRead(p with { Items = items, NextCursor = cursor });
    }
}
