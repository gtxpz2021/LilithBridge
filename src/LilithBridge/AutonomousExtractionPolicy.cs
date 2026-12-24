using System;

namespace LilithBridge;

/// <summary>
/// One decision of the delivery-time auxiliary extraction gate. Reason is a
/// short machine-readable string used by the aggregate diagnostic; it never
/// contains player text.
/// </summary>
internal sealed record AutonomousExtractionDecision(bool ShouldSchedule, string Reason)
{
    public string Decision => ShouldSchedule ? "schedule" : "skip";

    public string Describe() => "decision=" + Decision + ";reason=" + Reason;
}

// A disabled extraction switch must be effective even if the memory store
// was constructed before a settings change. Recall has its own controls.
internal static class AutonomousExtractionPolicy
{
    public static AutonomousExtractionDecision Evaluate(
        bool autonomousMemoryEnabled,
        bool memoryUserWriteEnabled,
        bool hasSourceUserEvent,
        int mainModelCandidateWrites,
        int removals,
        bool extractEveryTurn)
    {
        if (!autonomousMemoryEnabled)
            return new AutonomousExtractionDecision(false, "autonomous_memory_disabled");
        if (!memoryUserWriteEnabled)
            return new AutonomousExtractionDecision(false, "user_write_disabled");
        if (!extractEveryTurn)
            return new AutonomousExtractionDecision(false, "extraction_disabled");
        if (!hasSourceUserEvent)
            return new AutonomousExtractionDecision(false, "no_source_user_event");
        // A successful main-model write already handled this turn's candidate.
        // Removals are still the auxiliary pass's job (legacy boundary), so a
        // turn that also asked for a removal is not considered covered.
        if (mainModelCandidateWrites > 0 && removals == 0)
            return new AutonomousExtractionDecision(false, "main_model_writes_already_processed");
        if (removals > 0)
            return new AutonomousExtractionDecision(true, "removals_present_keep_auxiliary");
        return new AutonomousExtractionDecision(true, "eligible");
    }
}
