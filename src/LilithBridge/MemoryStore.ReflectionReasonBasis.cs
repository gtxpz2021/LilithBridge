using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// Reuse the existing slot-aware, three-state source continuity contract.
internal sealed record ReflectionReasonBasis(MethodSource[] Dependencies, bool Complete,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PublicExpressionGeneratedSource[]? GeneratedSources=null);

internal sealed partial class MemoryStore
{
    private ReflectionReasonBasis CaptureReflectionReasonSources(IEnumerable<MemoryTurn> records,
        IEnumerable<MethodSource> derived, B1Packet? packet, bool complete)
    {
        BeginB1Read(); B1Document? document = null;
        // Keep one resolver document for pre-B1 inputs. A fresh placeholder
        // per utterance would reset the session memo at every step.
        var beforeB1 = new B1Document();
        MethodSource? ReadSource(B1Ref r)
        {
            var view = document ?? beforeB1;
            if (r.Kind != "utterance" || r.Purpose != "permission" || _nativeDialoguePolicy.Value?.Authorization != null)
                return ResolveMethodSource(r, view);
            // Recursively checked by the owning judgment in this same read.
            // Ask the existing permission resolver (including the exact digest)
            // and record the same version and state without formatting a body.
            if (!ResolveB1(r, view, new(), needMaterial: false).Found
                || B1Turn(r.Kind, r.Version) is not { } t) return null;
            return new(r.Kind, r.Version, B1SourceTextHash(t.Text), B1SourceFingerprint(r.Kind, t),
                r.Purpose, B1TurnIsCurrent(t) ? "current" : "historical");
        }
        var sources = derived.Distinct().ToList(); var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(B1Ref reference, string expected = "")
        {
            if (!seen.Add(reference.Key + "/" + reference.Purpose)) return;
            if (reference.Kind == "b1") document ??= LoadB1();
            var source = ReadSource(reference);
            if (source == null || expected.Length > 0 && source.Fingerprint != expected)
            {
                complete = false;
                // Retain known identity/version facts for later explicit withdrawal
                // checks even when this read's full provenance could not be resolved.
                sources.Add(new(reference.Kind, reference.Version, reference.Sha256, expected, reference.Purpose, "capture_unknown"));
                return;
            }
            sources.Add(source);
            if (reference.Kind == "b1" && document != null && FindB1(document, reference.Version) is {} entry)
                foreach (var prior in entry.Sources.Concat(entry.ObjectAnchors).Concat(B1EntryPermissionFootprint(entry)).Concat(B1DisplayFootprint(entry.Packet)))
                    Add(prior with { Purpose = "permission" });
        }
        foreach (var turn in records.DistinctBy(t => (t.Kind, t.EventId, t.Role)))
        {
            string kind = turn.Kind == "profile" ? "profile_slot" : IsMethodRecentSlot(turn) ? "recent_slot" : B1Kind(turn);
            string id = kind == "profile_slot" ? turn.Role : kind == "recent_slot" ? MethodRecentSlotId(turn) : turn.EventId;
            Add(new(kind, id, B1SourceTextHash(turn.Text), "permission"), B1SourceFingerprint(kind, turn));
            // Dependency identities are permission checks, not additional model bodies.
            foreach (string raw in turn.SourceEventIds) Add(new("utterance", raw, "", "permission"));
        }
        if (packet != null)
        {
            foreach (var material in packet.Materials) Add(material.Ref, material.VersionFingerprint);
            foreach (var reference in packet.Footprint.Concat(B1DisplayFootprint(packet))) Add(reference with { Purpose = "permission" });
        }
        return new(sources.Distinct().ToArray(), complete);
    }

    internal void CaptureReflectionReasonBasis(DialogueRequest request, IEnumerable<MemoryTurn> history,
        IReadOnlyList<RequestSourceBody> bodies, string actualContext, B1Packet? actualPacket, bool boundedInput)
    {
        lock (_experienceLock)
        {
            request.StagedReflectionTargetIds = bodies.Where(b => b.Qualified && b.Kind == "utterance")
                .Select(b => b.EventId).Distinct(StringComparer.Ordinal).ToArray();
            bool complete = boundedInput && (string.IsNullOrWhiteSpace(actualContext) || request.MethodRuntimeTracked)
                && request.StorySupplyChecks.Count == 0 && !request.ReviewDerivationUntracked;
            var captured = CaptureReflectionReasonSources(history.Concat(request.MethodRuntimeSources).Concat(request.B1HostFootprint),
                Array.Empty<MethodSource>(), actualPacket, complete);
            // Preparation can be replaced before any HTTP. Only the dispatch
            // boundary commits this exact latest base as actually supplied.
            request.StagedReflectionReasonBasis = captured;
            CaptureRevisitBaseTargets(request, actualContext);
        }
    }

    // Called only inside successful RegisterReviewOutcome's actual transcript
    // append. If no continuation is sent there is no accepted reflect to persist.
    internal void AppendReflectionToolBasis(DialogueRequest request, ReviewToolOutcome outcome)
    {
        if (outcome.IsControlReceipt) return;
        lock (_experienceLock)
        {
            var records = outcome.SourceRecords ?? Array.Empty<MemoryTurn>();
            var views = outcome.SourceViews ?? Array.Empty<ReviewMaterialView>();
            var offered = views.Where(v => records.Any(t => ReviewContext.ShortId(t) == v.Id))
                .Select(v => records.Single(t => ReviewContext.ShortId(t) == v.Id).EventId);
            request.ReflectionToolTargetIds = request.ReflectionToolTargetIds.Concat(offered).Distinct(StringComparer.Ordinal).ToArray();
            foreach (var view in views)
            {
                var matches = records.Where(t => ReviewContext.ShortId(t) == view.Id).ToArray();
                if (matches.Length == 1 && (!request.ReflectionTargetOfferedAliases.TryGetValue(view.Id, out var oldId) || oldId == matches[0].EventId))
                    request.ReflectionTargetOfferedAliases[view.Id] = matches[0].EventId;
            }
            var supplied = outcome.RevisitRead is {} page
                ? records.Concat(page.Items.Where(i => i.Text.Length > 0).Select(i => i.Turn)) : records;
            var captured = CaptureReflectionReasonSources(supplied, outcome.DerivedMethodSources ?? Array.Empty<MethodSource>(), null,
                outcome.MethodSourcesTracked && !outcome.SuppliesPriorThought);
            request.ReflectionToolReasonBasis = DialogueRequest.MergeReflectionBases(request.ReflectionToolReasonBasis,
                captured, outcome.RevisitRead?.Purpose?.Basis);
        }
    }

    private bool ReflectionReasonBasisCurrent(ReflectionReasonBasis? basis, ReflectionRequestSnapshot? request = null)
    {
        if (basis == null) return true;
        if (basis.Dependencies == null) return false;
        if (!ReflectionExpressionSourcesCurrent(basis.GeneratedSources)) return false;
        var dependencies = basis.Dependencies.Where(source => !OwnReflectionReasonLifecycleOnly(source, request)).ToArray();
        if (dependencies.Length == 0) return true;
        lock (_experienceLock)
        {
            using var validation = BeginSourceValidation();
            var same = new List<MethodSource>(dependencies.Length);
            if (InspectMethodSourceContinuity(dependencies, same) == SourceContinuity.KnownInvalid) return false;
            // Unknown lifetime is not a denial. For every proven original,
            // recheck live visibility once in this caller's scope. Keep this
            // separate from neutral state, and end before dispatch or apply.
            if (same.Count == 0) return true;
            using var isolated = BeginBorrowedB1BooleanRead();
            BeginB1Read();
            B1Document? doc = null;
            foreach (var source in same)
            {
                if (source.Kind == "b1") doc ??= LoadB1();
                if (ResolveMethodSource(new(source.Kind, source.Id, source.Hash, source.Purpose), doc) == null) return false;
            }
        }
        return true;
    }
    private bool OwnReflectionReasonLifecycleOnly(MethodSource source, ReflectionRequestSnapshot? request)
    {
        if (request == null || source.Kind is not ("note" or "lesson" or "reading")) return false;
        var original = request.Notes.Concat(request.Settled).Concat(request.Lessons).Concat(request.Readings)
            .Concat(request.RevisionTargets).FirstOrDefault(t => t.EventId == source.Id);
        if (original == null) return false;
        IEnumerable<MemoryTurn> pool = source.Kind == "note" ? _reflectionNotes : source.Kind == "lesson" ? _reflectionLessons : _relationshipReadings;
        bool own = pool.Any(t => t.OperationId == request.RequestId && t.SourceEventId == source.Id)
            || source.Kind is "note" or "lesson" && pool.Any(t => t.EventId == source.Id && t.ReflectionSettlementOperationId == request.RequestId);
        var current = pool.FirstOrDefault(t => t.EventId == source.Id);
        if (!own || current == null || current.LifecycleState is not ("superseded" or "settled")
            || !IsMentionAllowed(current) || !IsNativeSupplyAllowed(current) || SuppressedTextMatches(current.Text)) return false;
        var normalized = current.Copy(); normalized.LifecycleState = original.LifecycleState;
        return B1Hash(normalized.Text) == source.Hash && SourceVersion(source.Kind, normalized).Fingerprint == source.Fingerprint;
    }
    private bool ReflectionReasonBasisFullyTracked(ReflectionReasonBasis? basis) => basis is { Complete: true }
        && CheckMethodSourceContinuity(basis.Dependencies) == SourceContinuity.Same
        && ReflectionExpressionSourcesCurrent(basis.GeneratedSources);

    internal static bool ReflectionIntentReferences(ReflectionPendingIntent intent, HashSet<string> ids) =>
        ids.Contains(intent.Origin.UserEventId) || intent.TargetEventIds.Any(ids.Contains)
        || intent.ReasonBasis?.Dependencies.Any(d => ids.Contains(d.Id)) == true
        || intent.ReasonBasis?.GeneratedSources?.Any(d=>ids.Contains(d.Key))==true;
}
