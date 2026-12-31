using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// In-memory read footprint, shared by the generation and its delayed papers.
// No generated wording is used to infer which source was read.
internal sealed record PaperSourceSnapshot(MemoryTurn[] Records, string[] SceneIds, string Query, bool PlayerDirected)
{
    public PaperSourceB1Ref[] B1Refs { get; init; } = Array.Empty<PaperSourceB1Ref>();
    public PersistedPaperSourceProof? PersistedProof { get; init; }
    public bool Unverifiable { get; init; }

    // A delayed reply can draw on an old note whose sources did not occur
    // in this turn's history. Recheck those without a foreground exception.
    internal PersistedPaperSourceProof[] Reviewed { get; init; } = Array.Empty<PersistedPaperSourceProof>();

    internal static PaperSourceSnapshot UnverifiableSnapshot() =>
        new(Array.Empty<MemoryTurn>(), Array.Empty<string>(), "", false)
        {
            Unverifiable = true,
            PersistedProof = new PersistedPaperSourceProof(
                PersistedPaperSourceProof.StateUnverifiable,
                Array.Empty<PaperSourceRecordRef>(),
                Array.Empty<PaperSourceB1Ref>(),
                Array.Empty<string>())
        };

    internal static PaperSourceSnapshot FromPersisted(PersistedPaperSourceProof? proof)
    {
        if (proof == null || string.IsNullOrWhiteSpace(proof.State)
            || string.Equals(proof.State, PersistedPaperSourceProof.StateUnverifiable, StringComparison.Ordinal))
            return UnverifiableSnapshot();
        if (string.Equals(proof.State, PersistedPaperSourceProof.StateNoHistory, StringComparison.Ordinal))
            return new(Array.Empty<MemoryTurn>(), Array.Empty<string>(), "", false) { PersistedProof = proof };
        if (string.Equals(proof.State, PersistedPaperSourceProof.StateTracked, StringComparison.Ordinal))
            return new(Array.Empty<MemoryTurn>(), proof.SceneIds ?? Array.Empty<string>(), "", false)
            {
                B1Refs = proof.B1Refs ?? Array.Empty<PaperSourceB1Ref>(),
                PersistedProof = proof
            };
        return UnverifiableSnapshot();
    }

    internal static PaperSourceSnapshot? Combine(PaperSourceSnapshot? original, PaperSourceSnapshot? fresh) => original == null ? fresh
        : fresh == null ? original
        : (original.Unverifiable || fresh.Unverifiable) ? UnverifiableSnapshot()
        : new(original.Records.Concat(fresh.Records).ToArray(),
            original.SceneIds.Concat(fresh.SceneIds).Distinct().ToArray(), original.Query, original.PlayerDirected)
        {
            B1Refs = original.B1Refs.Concat(fresh.B1Refs).Distinct().ToArray(),
            PersistedProof = original.PersistedProof ?? fresh.PersistedProof,
            Reviewed = original.Reviewed.Concat(fresh.Reviewed).Distinct().ToArray()
        };
}

internal sealed partial class MemoryStore
{
    private const string PairedReadingCue = "paired_reading_cue";
    private string SubmissionVersion(MemoryTurn turn) =>
        B1Hash(SourceVersion("utterance", turn).Fingerprint + "|" + UtteranceAttribution.InputEvidence(turn));

    internal bool BackgroundPaperTextAllowed(string text)
    {
        // A nested player request may have granted a one-turn exception. It
        // never authorizes a background follow-up. Papers have no source IDs here.
        lock (_experienceLock)
            return !SuppressedTextMatches(text) && !_autonomous.Any(t => t.Kind == MentionBoundaryKind
                && IsActiveLifecycle(t) && t.MentionPolicy == "avoid_unsolicited" && MentionsTopic(text, t.Text));
    }

    internal PaperSourceSnapshot CapturePaperSources(IEnumerable<MemoryTurn> records,
        IEnumerable<LilithSceneEvent> scenes, string query = "", bool playerDirected = false) => new(records.Select(t => t.Copy()).ToArray(),
            scenes.Where(IsRequestSceneAllowed).Select(e => e.EventId).Distinct().ToArray(), query, playerDirected);

    // Captures ONLY the materials actually included in the B1 reconsideration
    // packet (bounded trigger/context utterances, prior_source_anchor,
    // latent_spark_candidate, and prior_b1_lineage), excluding unsupplied
    // window turns and unrelated foreground scene events.
    internal PaperSourceSnapshot CapturePaperSourcesForB1(B1ReconsiderationOwner owner)
    {
        lock (_experienceLock)
        {
            BeginB1Read();
            var records = new List<MemoryTurn>();
            var seenRecordIds = new HashSet<string>(StringComparer.Ordinal);
            var b1Refs = new List<PaperSourceB1Ref>();
            var seenB1 = new HashSet<string>(StringComparer.Ordinal);
            foreach (var material in owner.Packet.Materials)
            {
                if (material.Ref.Kind == "b1")
                {
                    if (seenB1.Add(material.Ref.Version))
                        b1Refs.Add(new PaperSourceB1Ref("b1", material.Ref.Version, material.VersionFingerprint));
                }
                else
                {
                    var turn = B1Turn(material.Ref.Kind, material.Ref.Version);
                    if (turn != null && seenRecordIds.Add(material.Ref.Kind + ":" + turn.EventId))
                        records.Add(turn.Copy());
                }
            }
            foreach (var fp in owner.Packet.Footprint)
            {
                if (fp.Kind == "b1")
                {
                    if (seenB1.Add(fp.Version))
                    {
                        // The prior interpretation selected the pair but its text
                        // was never supplied. Retain its original permission hash.
                        string kind = owner.ReadingCue?.Ref.Version == fp.Version ? PairedReadingCue : "b1";
                        b1Refs.Add(new PaperSourceB1Ref(kind, fp.Version, fp.Sha256));
                    }
                }
                else
                {
                    var turn = B1Turn(fp.Kind, fp.Version);
                    if (turn != null && seenRecordIds.Add(fp.Kind + ":" + turn.EventId))
                        records.Add(turn.Copy());
                }
            }
            return new PaperSourceSnapshot(records.ToArray(), Array.Empty<string>(), "", false)
            {
                B1Refs = b1Refs.ToArray()
            };
        }
    }

    internal PersistedPaperSourceProof ToPersistedPaperSourceProof(PaperSourceSnapshot? snapshot)
    {
        var own = OwnPaperProof(snapshot);
        if (snapshot == null || snapshot.Reviewed.Length == 0) return own;
        var proofs = snapshot.Reviewed.Append(own).ToArray();
        if (proofs.Any(p => p.State is not (PersistedPaperSourceProof.StateTracked or PersistedPaperSourceProof.StateNoHistory)))
            return PaperSourceSnapshot.UnverifiableSnapshot().PersistedProof!;
        if (proofs.All(p => p.State == PersistedPaperSourceProof.StateNoHistory)) return own;
        // Deduplicate full references (including dependencies), not just IDs.
        return new PersistedPaperSourceProof(PersistedPaperSourceProof.StateTracked,
            proofs.SelectMany(p => p.Records ?? Array.Empty<PaperSourceRecordRef>())
                .GroupBy(r => System.Text.Json.JsonSerializer.Serialize(r), StringComparer.Ordinal)
                .Select(group => group.First()).ToArray(),
            proofs.SelectMany(p => p.B1Refs ?? Array.Empty<PaperSourceB1Ref>()).Distinct().ToArray(),
            proofs.SelectMany(p => p.SceneIds ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToArray());
    }

    private PersistedPaperSourceProof OwnPaperProof(PaperSourceSnapshot? snapshot)
    {
        if (snapshot == null)
            return PersistedPaperSourceProof.NoHistory();
        if (snapshot.Unverifiable)
            return new PersistedPaperSourceProof(
                PersistedPaperSourceProof.StateUnverifiable,
                Array.Empty<PaperSourceRecordRef>(),
                Array.Empty<PaperSourceB1Ref>(),
                Array.Empty<string>());
        if (snapshot.PersistedProof != null && snapshot.Records.Length == 0)
            return snapshot.PersistedProof;

        var recRefs = new List<PaperSourceRecordRef>();
        bool paired = snapshot.B1Refs.Any(b => b.Kind == PairedReadingCue);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in snapshot.Records)
        {
            if (turn.EventId.Length == 0) continue;
            string kind = B1Kind(turn);
            if (!seen.Add(kind + ":" + turn.EventId)) continue;
            var deps = turn.ContextDependencies.Concat(turn.SourceDependencies).Distinct().ToArray();
            recRefs.Add(new PaperSourceRecordRef(
                kind,
                turn.EventId,
                turn.Revision,
                SemanticTextHash(turn.Text),
                deps.Length > 0 ? deps : null,
                turn.SourceEventIds.Length > 0 ? turn.SourceEventIds.ToArray() : null)
            {
                SubmissionVersion = paired && kind == "utterance" ? SubmissionVersion(turn) : null
            });
        }
        var b1Refs = snapshot.B1Refs.Distinct().ToArray();
        var sceneIds = snapshot.SceneIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (recRefs.Count == 0 && b1Refs.Length == 0 && sceneIds.Length == 0)
            return PersistedPaperSourceProof.NoHistory();
        return new PersistedPaperSourceProof(PersistedPaperSourceProof.StateTracked, recRefs.ToArray(), b1Refs, sceneIds);
    }

    internal bool IsDeliveredPaperPermitted(DeliveredPaperRecord paper)
    {
        if (paper == null || string.IsNullOrWhiteSpace(paper.Text)) return false;
        lock (_experienceLock)
        {
            if (SuppressedTextMatches(paper.Text, paper.CreatedAt) || !IsMentionTextAllowed(paper.Text))
                return false;
            if (paper.SourceProof is { State: PersistedPaperSourceProof.StateTracked } proof)
                return PaperSourcesPermitted(PaperSourceSnapshot.FromPersisted(proof), inheritAmbientPolicy: true);
            return true;
        }
    }

    internal bool PaperSourcesPermitted(PaperSourceSnapshot? snapshot)
        => PaperSourcesPermitted(snapshot, inheritAmbientPolicy: false);

    private bool PaperSourcesPermitted(PaperSourceSnapshot? snapshot, bool inheritAmbientPolicy)
    {
        if (snapshot == null) return true; // Replies without historical material.
        if (snapshot.Unverifiable) return false;
        foreach (var proof in snapshot.Reviewed)
            if (!PaperSourcesPermitted(PaperSourceSnapshot.FromPersisted(proof), inheritAmbientPolicy: false)) return false;
        lock (_experienceLock)
        {
            IDisposable? mention = null;
            IDisposable? native = null;
            var priorMention = _mentionReadPolicy.Value;
            var priorNative = _nativeDialoguePolicy.Value;
            if (!inheritAmbientPolicy)
            {
                _mentionReadPolicy.Value = null;
                _nativeDialoguePolicy.Value = null;
                mention = BeginMentionRequest(snapshot.Query, snapshot.PlayerDirected);
                native = BeginNativeDialogueRequest(snapshot.Query, snapshot.PlayerDirected);
            }
            try
            {
                BeginB1Read();
                var permitted = CreateMaterialPermissionEvaluator();
                var activeCorrections = ActiveCorrectionList();
                var doc = snapshot.B1Refs.Length > 0 || snapshot.PersistedProof?.B1Refs?.Length > 0
                    ? ReadB1Storage(true, initializeMissing: false)
                    : null;

                bool UtteranceCorrected(string eventId) =>
                    activeCorrections.Any(c => c.SourceEventId != eventId && c.SourceEventIds.Contains(eventId));

                bool B1RefPermitted(PaperSourceB1Ref b1Ref)
                {
                    if (doc == null || string.IsNullOrWhiteSpace(b1Ref.Version)) return false;
                    var entry = FindB1(doc, b1Ref.Version);
                    if (entry == null) return false;
                    if (B1ManagementState(doc, entry.Version) is "suppressed" or "withdrawn" or "deleting" or "deleted")
                        return false;
                    if (!IsMentionTextAllowed(entry.Text) || SuppressedTextMatches(entry.Text))
                        return false;
                    bool cue = b1Ref.Kind == PairedReadingCue;
                    if (cue && (b1Ref.Fingerprint?.Length != 64 || !ResolveB1(
                        new("b1", entry.Version, b1Ref.Fingerprint, "permission"), doc, new(), false).Found))
                        return false;
                    // Match the paired reading's own source boundary. Only
                    // uncited ambient native lines may drop out. Keep checking
                    // corrections/retractions even for these, across the chain.
                    IEnumerable<B1Ref> Footprint(B1Entry source)
                    {
                        if (!cue) return source.Packet.Footprint;
                        var required = B1EntryPermissionFootprint(source).ToHashSet();
                        return source.Packet.Footprint.Where(r => required.Contains(r)
                            || UtteranceCorrected(r.Version) || B1Turn(r.Kind, r.Version) is not { } t
                            || HasReviewRetractionFact(t));
                    }
                    var checkedIds = new HashSet<string>(StringComparer.Ordinal) { entry.Version };
                    var queue = new Queue<B1Ref>(entry.Sources.Concat(entry.ObjectAnchors)
                        .Concat(Footprint(entry)).Concat(B1DisplayFootprint(entry.Packet)));
                    while (queue.Count > 0)
                    {
                        var dep = queue.Dequeue();
                        if (dep.Kind == "b1")
                        {
                            if (!checkedIds.Add(dep.Version)) continue;
                            var sub = FindB1(doc, dep.Version);
                            if (sub == null || B1ManagementState(doc, sub.Version) is "suppressed" or "withdrawn" or "deleting" or "deleted")
                                return false;
                            if (!IsMentionTextAllowed(sub.Text) || SuppressedTextMatches(sub.Text))
                                return false;
                            foreach (var next in sub.Sources.Concat(sub.ObjectAnchors).Concat(Footprint(sub)))
                                queue.Enqueue(next);
                        }
                        else
                        {
                            var depTurn = B1Turn(dep.Kind, dep.Version);
                            if (depTurn == null || HasReviewRetractionFact(depTurn)
                                || !IsMentionAllowed(depTurn) || !IsNativeSupplyAllowed(depTurn))
                                return false;
                            if (dep.Kind == "utterance" && UtteranceCorrected(dep.Version))
                                return false;
                            if (dep.Kind is "note" or "lesson" or "reading" or "day"
                                && (!permitted(new(dep.Kind, dep.Version, "")) || HasUnincorporatedCorrectionFast(depTurn, activeCorrections)))
                                return false;
                        }
                    }
                    return true;
                }

                if (snapshot.PersistedProof is { } persisted && snapshot.Records.Length == 0)
                {
                    if (string.Equals(persisted.State, PersistedPaperSourceProof.StateNoHistory, StringComparison.Ordinal))
                        return true;
                    if (!string.Equals(persisted.State, PersistedPaperSourceProof.StateTracked, StringComparison.Ordinal))
                        return false;
                    if ((persisted.SceneIds ?? Array.Empty<string>()).Any(IsExperienceSuppressed))
                        return false;
                    foreach (var rec in persisted.Records ?? Array.Empty<PaperSourceRecordRef>())
                    {
                        if (rec.Dependencies != null && rec.Dependencies.Any(d => !permitted(d)))
                            return false;
                        if (rec.SourceEventIds != null && rec.SourceEventIds.Any(id =>
                                IsExperienceSuppressed(id) || activeCorrections.Any(c => !rec.SourceEventIds.Contains(c.SourceEventId) && c.SourceEventIds.Contains(id))))
                            return false;
                        if (string.IsNullOrWhiteSpace(rec.EventId)) continue;
                        var current = B1Turn(rec.Kind, rec.EventId);
                        if (current == null || HasReviewRetractionFact(current)
                            || !IsMentionAllowed(current) || !IsNativeSupplyAllowed(current))
                            return false;
                        if (rec.Revision > 0 && current.Revision != rec.Revision)
                            return false;
                        if (rec.SubmissionVersion != null && rec.SubmissionVersion != SubmissionVersion(current))
                            return false;
                        if (rec.TextHash.Length > 0 && !string.Equals(SemanticTextHash(current.Text), rec.TextHash, StringComparison.OrdinalIgnoreCase))
                            return false;
                        if (rec.Kind == "utterance" && UtteranceCorrected(rec.EventId))
                            return false;
                        if (rec.Kind is "note" or "lesson" or "reading" or "day"
                            && (!permitted(new(rec.Kind, rec.EventId, ""))
                                || HasUnincorporatedCorrectionFast(current, activeCorrections)
                                || current.LifecycleState is "superseded" or "forgotten" or "deleting" or "deleted"))
                            return false;
                    }
                    foreach (var b1Ref in persisted.B1Refs ?? Array.Empty<PaperSourceB1Ref>())
                    {
                        if (!B1RefPermitted(b1Ref)) return false;
                    }
                    return true;
                }

                if (snapshot.SceneIds.Any(IsExperienceSuppressed)) return false;
                foreach (var old in snapshot.Records)
                {
                    if (HasReviewRetractionFact(old) || !IsMentionAllowed(old) || !IsNativeSupplyAllowed(old)) return false;
                    if (old.ContextDependencies.Concat(old.SourceDependencies).Any(d => !permitted(d))) return false;
                    if (old.EventId.Length == 0) continue; // Legacy profile/recent slots have no archive identity.
                    string kind = B1Kind(old);
                    var current = B1Turn(kind, old.EventId);
                    if (current == null || HasReviewRetractionFact(current)
                        || !IsMentionAllowed(current) || !IsNativeSupplyAllowed(current)) return false;
                    if (old.Revision > 0 && current.Revision != old.Revision) return false;
                    if (!string.Equals(SemanticTextHash(current.Text), SemanticTextHash(old.Text), StringComparison.OrdinalIgnoreCase)) return false;
                    if (kind == "utterance" && UtteranceCorrected(old.EventId)) return false;
                    if (kind is "note" or "lesson" or "reading" or "day"
                        && (!permitted(new(kind, old.EventId, ""))
                            || HasUnincorporatedCorrectionFast(current, activeCorrections)
                            || current.LifecycleState is "superseded" or "forgotten" or "deleting" or "deleted"))
                        return false;
                }
                foreach (var b1Ref in snapshot.B1Refs)
                {
                    if (!B1RefPermitted(b1Ref)) return false;
                }
                return true;
            }
            finally
            {
                native?.Dispose();
                mention?.Dispose();
                if (!inheritAmbientPolicy)
                {
                    _mentionReadPolicy.Value = priorMention;
                    _nativeDialoguePolicy.Value = priorNative;
                }
            }
        }
    }
}
