using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LilithBridge;

// A capability for one delivery of a private line. Only the host may bind it.
// The actual line, IDs and proof are never serialized in a tool response.
internal sealed record DraftConversationRead(string RequestId, string CurrentPlayerId, SessionState.PrivateLine Line,
    DateTimeOffset ReadAt, long SessionWatermark)
{
    // Advance only through a receipt from the same request and timestamp.
    internal int Page { get; init; }
    internal bool AtTry { get; init; }

    internal bool SameTurn(LogicalDialogueUnit unit) => unit.IsMessage
        && Line.OriginRequest.Length > 0 && unit.RequestId == Line.OriginRequest
        && unit.SessionId == Line.OriginSession && unit.SourceEventId == Line.Origin;

    internal string Relation(LogicalDialogueUnit unit)
    {
        if (AtTry) return unit.AnchorEventId == Line.Origin ? "那一轮对方的原话"
            : SameTurn(unit) ? "你当时实际发出的回复" : "紧接着对方说的话，可能已经换了话题";
        if (Line.Origin.Length > 0 && unit.AnchorEventId == Line.Origin) return "留稿那一轮的玩家原话";
        if (SameTurn(unit)) return "留稿同轮实际展示的回复";
        if (unit.Timestamp > Line.WrittenAt) return "留稿之后的交谈";
        return "旧稿关联的历史材料";
    }
}

internal sealed partial class MemoryStore
{
    internal DraftConversationRead CaptureDraftRead(DialogueRequest request, SessionState.PrivateLine line)
        => new(request.Id, request.UserEventId, line, DateTimeOffset.UtcNow,
            System.Threading.Interlocked.Read(ref _utteranceSequence))
        { AtTry = request.Future?.Via == "try_back" };

    // Re-enter the exchange behind a line, even after other sessions intervened.
    // Preserve room for later developments. No theme or relevance inference,
    // no old draft body and no automatic execution or writable history aliases.
    internal LogicalMessageReadPacket? ReadDraftConversation(string query, BridgeConfig config,
        bool programRead, DraftConversationRead read)
    {
        lock (_experienceLock)
        {
            if (!ConversationReadAllowed(query, config, programRead) || !config.EmbodiedVerbsEnabled
                || programRead && !config.EmbodiedIdleLifeEnabled) return null;
            var line = read.Line;
            if (line.WaitForPlayer || line.When != (programRead ? "quiet" : "next_exchange")) return null;
            using var mention = BeginMentionRequest(query, !programRead);
            using var native = BeginNativeDialogueRequest(query, !programRead, config);
            if (PrivateLineSourceGuard.Evaluate(line, this, Path.Combine(_root, "LilithRoom")).Validity
                != PrivateLineValidity.Valid) return null;
            if (read.AtTry) return ReadNearTry(read, config, programRead);
            var catalog = CurrentLogicalMessageCatalog();
            var denied = SuppressedExperienceIds();
            bool Available(LogicalDialogueUnit unit) => unit.SessionId.Length != 0
                && unit.Members.All(t => t.EventId != read.CurrentPlayerId && IsConversationRecord(t)
                    && IsRequestHistoryRecordAllowed(t, denied));
            var atWriting = new List<LogicalDialogueUnit>();
            if (line.Origin.Length > 0)
            {
                var source = catalog.FindByEvent(line.Origin);
                if (source is not { Role: "user" } || !Available(source)
                    || line.OriginSession.Length > 0 && source.SessionId != line.OriginSession) return null;
                atWriting.Add(source);
            }
            if (line.OriginRequest.Length > 0)
                atWriting.AddRange(catalog.Units.Where(read.SameTurn).Where(Available));

            int limit = Math.Clamp(config.ReviewMaxRecords, 1, ReviewContext.MaxRecordsLimit);
            var known = atWriting.Select(u => u.Key).ToHashSet(StringComparer.Ordinal);
            var older = (line.Dependencies ?? Array.Empty<PrivateLineDependency>())
                .Where(d => d.Kind == "utterance" && d.Fingerprint.Length == 64)
                .Select(d => d.Id)
                .Concat((line.ReflectionBasis?.Records ?? Array.Empty<PaperSourceRecordRef>())
                    .Where(r => r.Kind == "utterance").Select(r => r.EventId))
                .Select(catalog.FindByEvent).OfType<LogicalDialogueUnit>()
                .Where(u => !known.Contains(u.Key) && u.Timestamp <= line.WrittenAt && Available(u))
                .DistinctBy(u => u.Key).OrderByDescending(u => u.Timestamp).ThenByDescending(u => u.LastSequence).ToArray();
            // A silent request has no public reply to look up. Its own timestamp
            // can still delimit later exchanges. Never fill an empty opening
            // with unrelated *earlier* turns or promote an anonymous legacy note.
            bool silentReturn = programRead && line.FromPrivateOpportunity;
            if (atWriting.Count == 0 && older.Length == 0 && !silentReturn) return null;
            var recent = catalog.Units.Where(u => u.Timestamp > line.WrittenAt && u.Timestamp <= read.ReadAt
                    && (u.SessionId != _sessionId || u.LastSequence <= read.SessionWatermark) && !known.Contains(u.Key))
                .OrderByDescending(u => u.Timestamp).ThenByDescending(u => u.LastSequence)
                .Where(Available).Take(limit * (read.Page + 1) + 1).ToArray();
            var selected = atWriting.Take(limit).ToList();
            int free = limit - selected.Count;
            int late = Math.Min(recent.Length, Math.Max(free - older.Length, (free + 1) / 2));
            if (atWriting.Count == 0 && older.Length > 0) late = Math.Min(late, free - 1);
            if (atWriting.Count == 0 && older.Length == 0 && late == 0) return null;
            selected.AddRange(older.Take(free - late));
            selected.AddRange(recent.Take(late));
            // The first page still gives both the original occasion and later
            // developments room. Subsequent pages open the omissions themselves.
            // No semantic ranking and no query for a guessed word in the source.
            var window = selected.Concat(atWriting).Concat(older).Concat(recent)
                .DistinctBy(u => u.Key).Skip(read.Page * limit).Take(limit + 1).ToArray();
            if (window.Length == 0) return null;
            var page = window.Take(limit).OrderBy(u => u.Timestamp).ThenBy(u => u.FirstSequence).ToArray();
            return LogicalMessagePacket(page, crossSession: true, writable: false) with
            {
                DraftRead = read, ProgramRead = programRead, IncludeOpportunities = config.InterventionInquiryEnabled,
                DraftMaterialOmitted = window.Length > limit,
                Reason = "draft_conversation_and_later_exchanges"
            };
        }
    }
}
