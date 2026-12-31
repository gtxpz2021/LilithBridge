using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// A reading is bound to the actual queue snapshot supplied on one request.
// The proof records context, not authorship, motivation or a promise.
internal sealed record PendingConversation(string RequestId, string PlayerId, PendingPaperRecord Paper,
    DateTimeOffset ReadAt, long Watermark)
{
    internal bool IncludeOriginal { get; init; }

    internal bool Permitted(DialogueRequest? owner, BridgeConfig config) =>
        config.NoteSupplementEnabled && config.PreviousSessionOnDemandEnabled
        && owner is { IsCancelled: false, IsAutonomousImpulse: false, CanReadPreviousConversation: true,
            PendingNotes: { Presented: true } notes }
        && owner.Id == RequestId && owner.UserEventId == PlayerId
        && notes.Items.Any(r => ReferenceEquals(r, Paper)) && IncludeOriginal == notes.LongCarry(Paper)
        && notes.SourcesAllowed();

    internal bool Original(LogicalDialogueUnit u) => u.Members.All(t =>
        Paper.SourceProof!.Records.Any(r => r.Kind == "utterance" && r.EventId == t.EventId));
}

internal sealed partial class MemoryStore
{
    internal LogicalMessageReadPacket? OpenPendingConversation(DialogueRequest owner, BridgeConfig config,
        string handle)
    {
        if (!owner.CanReadPreviousConversation || owner.IsAutonomousImpulse
            || owner.PendingNotes is not { } notes || notes.ResolveReading(handle) is not { } row) return null;
        var read = new PendingConversation(owner.Id, owner.UserEventId, row, DateTimeOffset.UtcNow,
            System.Threading.Interlocked.Read(ref _utteranceSequence)) { IncludeOriginal = notes.LongCarry(row) };
        return read.Permitted(owner, config) ? ReadPendingConversation(owner.ReviewCurrentText, config, read) : null;
    }

    private LogicalMessageReadPacket? ReadPendingConversation(string query, BridgeConfig config, PendingConversation read)
    {
        lock (_experienceLock)
        {
            if (!config.NoteSupplementEnabled || !ConversationReadAllowed(query, config, false)
                || read.Paper.SourceProof is not { } proof || !BackgroundPaperTextAllowed(read.Paper.Text)
                || !PaperSourcesPermitted(PaperSourceSnapshot.FromPersisted(proof))) return null;
            // A draft alone never authorizes a timeline search. Preserve the same
            // request-bound snapshot and continuation checks even with no messages.
            LogicalMessageReadPacket? DraftOnly() => read.IncludeOriginal
                ? LogicalMessagePacket(Array.Empty<LogicalDialogueUnit>(), true, false) with
                    { PendingRead = read, Reason = "pending_note_original" }
                : null;
            if (proof.State != PersistedPaperSourceProof.StateTracked || proof.Records is not { } records
                || !records.Any(r => r.Kind == "utterance" && r.EventId.Length != 0)) return DraftOnly();
            using var mention = BeginMentionRequest(query, true);
            using var native = BeginNativeDialogueRequest(query, true, config);
            var catalog = CurrentLogicalMessageCatalog();
            var denied = SuppressedExperienceIds();
            bool Allowed(LogicalDialogueUnit u) => u.SessionId.Length > 0 && u.Origin != LocalFallbackOrigin
                && u.Members.All(t => t.EventId != read.PlayerId && IsConversationRecord(t)
                    && IsRequestHistoryRecordAllowed(t, denied));
            int cap = Math.Clamp(config.ReviewMaxRecords, 1, ReviewContext.MaxRecordsLimit);
            // Never widen a clipped source into its unobserved neighbouring bubbles.
            var prior = records.Where(r => r.Kind == "utterance").Select(r => catalog.FindByEvent(r.EventId))
                .OfType<LogicalDialogueUnit>().DistinctBy(u => u.Key)
                .Where(u => u.Timestamp <= read.Paper.CreatedAt && read.Original(u) && Allowed(u))
                .OrderByDescending(u => u.Timestamp).ThenByDescending(u => u.LastSequence).Take(cap).ToArray();
            if (prior.Length == 0) return DraftOnly();
            // Leave space for a later qualification. Only ordinary archive permissions
            // apply, with the new input already present separately on the wire.
            var later = catalog.Units.Where(u => u.Timestamp > read.Paper.CreatedAt && u.Timestamp <= read.ReadAt
                    && (u.SessionId != _sessionId || u.LastSequence <= read.Watermark))
                .OrderByDescending(u => u.Timestamp).ThenByDescending(u => u.LastSequence)
                .Where(Allowed).Take(Math.Min(4, Math.Min(cap - 1, Math.Max(cap - prior.Length, cap / 2)))).ToArray();
            var selection = prior.Take(cap - later.Length).Concat(later)
                .OrderBy(u => u.Timestamp).ThenBy(u => u.FirstSequence).ToArray();
            return LogicalMessagePacket(selection, true, false) with { PendingRead = read,
                IncludeOpportunities = config.InterventionInquiryEnabled, Reason = "pending_note_context" };
        }
    }
}
