using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace LilithBridge;

// A locator only. The input and the displayed reply remain in the archive.
// A turn identifies an occasion, not a cause, promise or player endorsement.
internal sealed record EditionWritingTurn(string Session, string Input, string Request, string Version);

internal sealed record EditionConversationRead(string Owner, string Exclude, PrivateLineDependency Edition,
    EditionWritingTurn? Writing, DateTimeOffset At, long Watermark, int Offset = 0)
{
    internal string Relation(LogicalDialogueUnit unit)
    {
        if (unit.Role == "assistant") return unit.RequestId == Writing?.Request
            ? "存下这一版时同一请求实际展示的回复" : "对这次指页实际展示的回复";
        if (unit.AnchorEventId == Writing?.Input) return "存下这一版那一轮收到的输入";
        return unit.Members[0].RequestKind == "page:point" ? "对方指了这一版，没有另说话" : "对方指着这一版的输入";
    }
}

internal sealed partial class DialogueRequest
{
    private readonly Dictionary<string, EditionConversationRead> _editionReads = new(StringComparer.Ordinal);
    internal bool CanReviewEdition => CanUseEncounterText && CanReadPreviousConversation && SharedTurn == null
        && ReviewStore != null && ReviewSessionIdentity == ReviewStore.ReviewSessionIdentity
        && ReviewDataRoot == DataPaths.Root() && ReviewConfigRoot == RequestConfig.DataDirectory;

    // Bind only after a successful body read. A title, directory entry or
    // write receipt is insufficient. No dialogue lookup occurs at this step.
    internal object? OfferEditionConversation(SealedEncounterWorkspace workspace, EncounterDraftVersionMeta meta)
    {
        if (!CanReviewEdition || !CanStartReviewRead || !ReferenceEquals(workspace, EncounterWorkspace)
            || !workspace.InRoot(ReviewDataRoot) || meta.WritingTurn == null && meta.SharedAtUtc == null) return null;
        return RegisterEditionRead(ReviewStore!.CaptureEditionRead(this, meta));
    }

    internal object RegisterEditionRead(EditionConversationRead read)
    {
        string key = "#edition-" + Guid.NewGuid().ToString("N")[..16];
        _editionReads[key] = read;
        const string question = "存下这一版的那一轮说过什么，后来对方指着这一版说过什么？";
        return new { tool = ReviewContext.ToolName,
            arguments = RequestConfig.ReviewContextSlimSchema
                ? (object)new { scope = "archive_search", @ref = key, question }
                : new { mode = "read", source_refs = new[] { key }, question },
            meaning = read.Offset == 0 ? "想翻当时的交谈可用这个入口。只查有记录的关联，可能没有可读的原话。"
                : "继续翻这一版尚未列出的记录。" };
    }

    internal EditionConversationRead? ResolveEditionRead(string reference) =>
        CanReviewEdition && _editionReads.TryGetValue(reference, out var read) && read.Owner == Id ? read : null;
}

internal sealed partial class SealedEncounterWorkspace
{
    internal bool InRoot(string root) => _dataRoot == root;
    internal bool TryUseEdition(EditionConversationRead read, MemoryStore memory, Func<bool> use)
    {
        lock (_gate)
            return ResolveDraftSource(read.Edition) is { } page && page.Meta.WritingTurn == read.Writing
                && memory.AllowsOwnDraft(page.Meta.Name, page.Text, page.Meta.SavedAtUtc) && use();
    }
}

internal sealed partial class MemoryStore
{
    internal EditionWritingTurn? CaptureEditionWritingTurn(DialogueRequest request)
    {
        if (request.IsAutonomousImpulse || !request.CanReviewEdition || request.UserEventId.Length == 0
            || request.EncounterWorkspace?.InRoot(_root) != true || !ReferenceEquals(request.ReviewStore, this))
            return null;
        lock (_experienceLock)
        {
            using var mention = BeginMentionRequest(request.ReviewCurrentText, true);
            using var native = BeginNativeDialogueRequest(request.ReviewCurrentText, true, request.RequestConfig);
            var input = CurrentLogicalMessageCatalog().FindByEvent(request.UserEventId);
            if (input is not { Role: "user", Members.Count: 1 } || input.SessionId != _sessionId
                || input.Text != request.ReviewCurrentText || !IsConversationRecord(input.Members[0])
                || !IsRequestHistoryRecordAllowed(input.Members[0], SuppressedExperienceIds())) return null;
            return new(_sessionId, request.UserEventId, request.Id, input.VersionFingerprint);
        }
    }

    internal EditionConversationRead CaptureEditionRead(DialogueRequest request, EncounterDraftVersionMeta page)
        => new(request.Id, request.UserEventId, new("encounter_draft", page.SourceKey, page.Sha256),
            page.WritingTurn, DateTimeOffset.UtcNow, Interlocked.Read(ref _utteranceSequence));

    internal LogicalMessageReadPacket? ReadEditionConversation(string query, BridgeConfig config,
        bool programRead, EditionConversationRead read)
    {
        lock (_experienceLock)
        {
            if (!config.SealedEncounterEnabled || !ExchangeReadAllowed(query, config, programRead)) return null;
            using var mention = BeginMentionRequest(query, !programRead);
            using var native = BeginNativeDialogueRequest(query, !programRead, config);
            var workspace = new SealedEncounterWorkspace(_root);
            if (workspace.ResolveDraftSource(read.Edition) is not { } edition || edition.Meta.WritingTurn != read.Writing
                || !AllowsOwnDraft(edition.Meta.Name, edition.Text, edition.Meta.SavedAtUtc)) return null;
            var catalog = CurrentLogicalMessageCatalog();
            var denied = SuppressedExperienceIds();
            bool Available(LogicalDialogueUnit unit) => unit.SessionId.Length != 0
                && (unit.SessionId != _sessionId || unit.LastSequence <= read.Watermark)
                && unit.Members.All(t => t.EventId != read.Exclude && t.Timestamp <= read.At
                    && IsConversationRecord(t) && IsRequestHistoryRecordAllowed(t, denied));
            int limit = Math.Clamp(config.ReviewMaxRecords, 1, ReviewContext.MaxRecordsLimit);
            int end = read.Offset + limit;
            var selected = new List<LogicalDialogueUnit>();
            var pointed = edition.Meta.SharedAtUtc == null ? Array.Empty<LogicalDialogueUnit>()
                : catalog.Units.Where(u => u.PageReference is { } p && p.Edition == read.Edition.Id
                    && p.Digest == read.Edition.Fingerprint && u.AnchorEventId != read.Writing?.Input)
                    .OrderByDescending(u => u.Timestamp).ThenByDescending(u => u.LastSequence).ToArray();
            var origins = pointed.Select(u => u.AnchorEventId).ToHashSet(StringComparer.Ordinal);
            if (read.Writing != null) origins.Add(read.Writing.Input);
            var replies = catalog.Units.Where(u => u.IsMessage && origins.Contains(u.SourceEventId))
                .ToLookup(u => u.SourceEventId, StringComparer.Ordinal);
            void Include(LogicalDialogueUnit input, string? request)
            {
                selected.Add(input);
                foreach (var answer in replies[input.AnchorEventId])
                {
                    if (selected.Count > end) break;
                    if (answer.SessionId == input.SessionId && answer.FirstSequence > input.LastSequence
                        && (request == null || answer.RequestId == request) && Available(answer))
                        selected.Add(answer);
                }
            }
            if (read.Writing is { } written && Guid.TryParseExact(written.Request, "N", out _)
                && catalog.FindByEvent(written.Input) is { Role: "user", Members.Count: 1 } input
                && input.SessionId == written.Session && input.VersionFingerprint == written.Version
                && input.Timestamp <= edition.Meta.SavedAtUtc && Available(input))
                Include(input, written.Request);

            // Only a recorded gesture on this exact published edition can
            // link a later exchange. Never infer it from the title or time.
            foreach (var item in pointed)
            {
                if (selected.Count > end) break;
                if (Available(item) && PointedManuscript.Read(item.Members[0], workspace, this) != null)
                    Include(item, null);
            }
            if (selected.Count <= read.Offset) return null;
            var page = selected.Skip(read.Offset).Take(limit).OrderBy(u => u.Timestamp).ThenBy(u => u.FirstSequence).ToArray();
            return LogicalMessagePacket(page, true, false) with
            {
                Reason = "edition_conversation", EditionRead = read, ProgramRead = programRead,
                DraftMaterialOmitted = selected.Count > end
            };
        }
    }
}
