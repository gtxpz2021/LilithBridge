using System;
using System.IO;
using System.Linq;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    internal PrivateLineGuardOutcome CheckReflectionIdea(PersistedPaperSourceProof proof)
    {
        lock (_experienceLock)
        {
            if (proof.State != PersistedPaperSourceProof.StateTracked || proof.Records == null
                || proof.B1Refs == null || proof.SceneIds == null || proof.Records.Length + proof.B1Refs.Length == 0
                || proof.Records.Any(r => r == null || string.IsNullOrEmpty(r.EventId) || r.TextHash?.Length != 64)
                || proof.B1Refs.Any(b => b == null || string.IsNullOrEmpty(b.Version)))
                return new(PrivateLineValidity.PermanentlyInvalidated, "idea_source_invalid");
            var suppressed = SuppressedExperienceIds();
            if (proof.Records.Any(r => suppressed.Contains(r.EventId)
                    || r.SourceEventIds?.Any(suppressed.Contains) == true)
                || proof.SceneIds.Any(suppressed.Contains))
                return new(PrivateLineValidity.PermanentlyInvalidated, "idea_source_removed");
            if (PaperSourcesPermitted(PaperSourceSnapshot.FromPersisted(proof), inheritAmbientPolicy: true))
                return new(PrivateLineValidity.Valid, "ok");
            // Revoked or corrected history cannot indefinitely occupy the only
            // slot. A mention pause or temporarily unavailable storage can.
            var corrections = ActiveCorrectionList();
            if (proof.Records.Any(r => r.Kind == "utterance"
                    && corrections.Any(c => c.SourceEventId != r.EventId && c.SourceEventIds.Contains(r.EventId))))
                return new(PrivateLineValidity.PermanentlyInvalidated, "idea_source_corrected");
            return new(PrivateLineValidity.TemporarilyWithheld, "idea_not_available");
        }
    }
}

internal sealed partial class BridgeController
{
    private static bool CanSupplyIdea(BridgeConfig config, SessionState.PrivateLine line) =>
        (line.ChosenDraft == null || config.SealedEncounterEnabled && config.ProactiveScopedReadEnabled
            && ReviewContextModes.Normalize(config.ReviewContextMode) == ReviewContextModes.OnDemand)
        && (line.ReflectionBasis == null || B1CapabilityOwner.ReflectionEnabled(config))
        && (config.SealedEncounterEnabled || line.Dependencies?.Any(d => d.Kind is "encounter_draft" or "draft_clip") != true)
        && (config.EmbodiedWebForageEnabled || line.Dependencies?.Any(d => d.Kind == "draft_clip") != true);

    // Reflection proposes. Only a subsequent main request, after all active
    // gates and with current tools, can choose whether to do anything with it.
    [HideFromIl2Cpp]
    private void ConsiderReflectionIdea(MemoryStore.B1ReconsiderationOwner reflection, B1ReflectionAccepted accepted)
    {
        if (!ReferenceEquals(reflection.Store, _memory) || !reflection.ExperienceAnchored) return;
        try
        {
            var proof = _memory.ToPersistedPaperSourceProof(_memory.CapturePaperSourcesForB1(reflection));
            string result = accepted.ForLater is { Length: > 0 } text
                ? accepted.OnOccasion is { Length: > 0 } occasion
                    ? HoldReflectionThread(text, occasion, proof, reflection.PaperOffer?.Target)
                    : HoldReflectionLine(text, "", proof, reflection.PaperOffer?.Target, DateTimeOffset.UtcNow)
                : HoldReflectionIdea(accepted.OptionalIdleImpulse!, proof, reflection.PaperOffer?.Target, DateTimeOffset.UtcNow);
            NativeEventLog.Trace("idle_life.reflection_idea", "mod", "system", result,
                "kind=" + (accepted.OptionalIdleImpulse?.Act ?? "open"));
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("idle_life.reflection_idea", "mod", "system", "not_held", error.GetType().Name);
        }
    }

    [HideFromIl2Cpp]
    private string HoldReflectionThread(string text, string occasion, PersistedPaperSourceProof proof, PaperRevisionTarget? paper)
    {
        if (!_config.ProactiveEnabled || !_config.EmbodiedIdleLifeEnabled || !MemoryStore.ThreadsEnabled(_config)
            || !B1CapabilityOwner.ReflectionEnabled(_config)) return "disabled";
        using var mention = _memory.BeginMentionRequest("", false);
        var deps = Array.Empty<PrivateLineDependency>();
        if (paper != null)
        {
            if (!PaperStillAvailable(paper)) return "paper_changed";
            var fp = _memory.ComputePrivateLineEntityFingerprint("paper", paper.Id);
            if (fp.Length == 0) return "paper_changed";
            deps = new[] { new PrivateLineDependency("paper", paper.Id, fp) };
        }
        if (!proof.Records.Any(r => r.Kind == "utterance" && _memory.SawPlayerSince(r.EventId, null)))
            return "no_player_material";
        var line = new SessionState.PrivateLine(text, DateTimeOffset.UtcNow, "next_exchange", "")
            { ReflectionBasis = proof, Dependencies = deps };
        return _memory.NewFuture(occasion, line, _config, _roomSandbox?.RootPath ?? Path.Combine(DataPaths.Root(), "LilithRoom"))
            ? "opened" : "not_kept";
    }

    [HideFromIl2Cpp]
    internal string HoldReflectionIdea(IdleImpulsePlan proposal, PersistedPaperSourceProof proof,
        PaperRevisionTarget? paper, DateTimeOffset now)
    {
        string text = proposal.Act switch
        {
            "craft" => proposal.Idea,
            "forage" => proposal.Query + (proposal.Why.Length > 0 ? "\n" + proposal.Why : ""),
            _ => ""
        };
        return HoldReflectionLine(text, proposal.Act, proof, paper, now);
    }

    [HideFromIl2Cpp]
    internal string HoldReflectionLine(string text, string proposedAct, PersistedPaperSourceProof proof,
        PaperRevisionTarget? paper, DateTimeOffset now)
    {
        if (!_config.ProactiveEnabled || !_config.EmbodiedVerbsEnabled || !_config.EmbodiedIdleLifeEnabled
            || !B1CapabilityOwner.ReflectionEnabled(_config)) return "disabled";
        if (string.IsNullOrWhiteSpace(text) || proposedAct is not ("" or "craft" or "forage")
            || text.Length > (proposedAct.Length == 0 ? 240 : LilithRoomTool.MaxIdeaChars)) return "invalid";
        var roomRoot = _roomSandbox?.RootPath ?? Path.Combine(DataPaths.Root(), "LilithRoom");
        using var mention = _memory.BeginMentionRequest("", false);
        var slot = RestorePrivateLine(_config, roomRoot);
        if (slot.Value != null) return "slot_occupied";
        var deps = Array.Empty<PrivateLineDependency>();
        if (paper != null)
        {
            if (!PaperStillAvailable(paper)) return "paper_changed";
            var fp = _memory.ComputePrivateLineEntityFingerprint("paper", paper.Id);
            if (fp.Length == 0) return "paper_changed";
            deps = new[] { new PrivateLineDependency("paper", paper.Id, fp) };
        }
        var idea = new SessionState.PrivateLine(text, now, "quiet", "")
        {
            ReflectionBasis = proof, ProposedAct = proposedAct,
            Dependencies = deps, WaitForPlayer = _selfOpportunityUsed
        };
        if (PrivateLineSourceGuard.Evaluate(idea, _memory, roomRoot).Validity != PrivateLineValidity.Valid)
            return "source_not_available";
        if (!_sessionState.ReplaceLine(slot, idea)) return "slot_changed";
        if (_config.PersistedSelfDraftEnabled && !PersistedSelfDraftStore.Save(DataPaths.Root(), idea))
            return "held_session_only";
        return "held";
    }
}
