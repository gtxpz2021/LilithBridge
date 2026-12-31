namespace LilithBridge;

// The recovery journal can contain a returned choice before validation. A
// receipt for "unchanged" or "no_retention" is not an added entry.
internal static class VisitReflectionTrace
{
    internal static void Applied(string id, B1ReflectionAccepted? accepted, B1Commit result)
    {
        string code = result.Outcome switch {
            "invalid_response_shape" => "b1_bad_shape",
            "save_failed_or_uncertain" or "store_busy_or_io" => "b1_save_uncertain",
            "target_version_conflict" or "source_permission_or_version_changed" or
                "opportunity_or_mode_invalidated" => "b1_stale",
            _ when !result.Saved => "b1_not_committed",
            "retained" => accepted?.Choice?.Relation switch {
                "qualify" => "b1_qualify_saved", "revises" => "b1_revision_saved",
                "coexists" => "b1_coexists_saved", _ => "b1_entry_saved"
            },
            "settled" => "b1_settled", "unchanged" => "b1_unchanged",
            "no_retention" => "b1_no_entry", _ => "b1_prior_receipt"
        };
        VisitDiagnostics.Emit("reflection",code,id);
    }

    internal static void Applied(ReflectionRequestSnapshot request, ReflectionResult result, ReflectionChainOutcome chains,
        ReflectionChainOutcome? progress = null)
    {
        if (result == null) return;
        string id = request.RequestId;
        void Outcome(string type, string reason)
        {
            string? prior = type switch {
                "note" or "note_revision" => progress?.NoteReason,
                "lesson" or "lesson_revision" => progress?.LessonReason,
                _ => progress?.ReadingReason
            };
            VisitDiagnostics.Emit("reflection", type + (!ReflectionWindow.RetainsForRetry(prior) ? "_prior_receipt" : reason switch {
                "saved" or "lesson_saved" or "reading_saved" => "_saved",
                "settled" => "_settled",
                "already_applied" or "already_settled" => "_unchanged",
                "persistence_failed" => "_save_failed",
                "unavailable_source" or "unavailable_day_artifact" or "note_not_in_request" or "unavailable_note" => "_source_unavailable",
                "source_version_changed" or "target_withdrawn" or "stale_revision" or "stale_lesson" or "stale_reading" or "stale_settle" => "_stale",
                "note_change_pending" => "_basis_pending",
                "proposal_shape_rejected" => "_shape_rejected",
                "invalid_revision" or "invalid_note" or "invalid_lesson" or "invalid_reading" or "lesson_without_note" or "reading_without_note" => "_invalid",
                _ => "_not_saved"
            }),id);
        }
        if (result.Failed(RejectedReflectionPart.Note)) Outcome("note", chains.NoteReason);
        if (result.Failed(RejectedReflectionPart.Lesson)) Outcome("lesson", chains.LessonReason);
        if (result.Failed(RejectedReflectionPart.Reading)) Outcome("reading", chains.ReadingReason);
        if (result.Note is {} note) Outcome(!string.IsNullOrEmpty(note.Revises) ? "note_revision" : "note",chains.NoteReason);
        if (result.Lesson is {} lesson) Outcome(!string.IsNullOrEmpty(lesson.Revises) ? "lesson_revision" : "lesson",chains.LessonReason);
        if (result.Relationship is {} link) Outcome(!string.IsNullOrEmpty(link.Revises) ? "reading_revision" : "reading",chains.ReadingReason);
        if (result.Note == null && result.Lesson == null && result.Relationship == null)
            VisitDiagnostics.Emit("reflection","no_proposal",id);
    }
}