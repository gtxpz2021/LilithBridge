namespace LilithBridge;

// Shortcuts identify one real operation. They never copy the purpose or
// quote the note into the directory, and they convey no write permission.
internal sealed record RevisitLink(string Operation, string Role, DateTimeOffset At);
internal sealed record RevisitPurpose(string Text, ReflectionReasonBasis Basis, string[] Messages);

internal sealed partial class MemoryStore
{
    // Keep the existing recovery transaction and its deletion path. A footprint
    // can cover hundreds of sources, so bound the actual history, not just
    // the number of displayed rows. Never trim an individual proof.
    private const int EarlierRevisitLimit = 7;
    private const int EarlierRevisitSources = 4096;

    private static IEnumerable<ReflectionRevisitCompletion> RetainedRevisits(ReflectionWindowSnapshot saved)
    {
        if (saved.LastRevisitCompletion is {} last) yield return last;
        if (saved.EarlierRevisits != null)
            foreach (var item in saved.EarlierRevisits) yield return item;
    }

    private static IEnumerable<ReflectionRevisitCompletion> RevisitProofs(ReflectionWindowSnapshot saved) =>
        RetainedRevisits(saved).Concat(saved.ReferencedRevisits ?? Array.Empty<ReflectionRevisitCompletion>());

    // Read only references, never supply any text. Include the on-disk slots
    // before first restore and in case an in-session save has not committed.
    private HashSet<PrivateLineDependency> LiveRevisitReferences()
    {
        var refs = PersistedSelfDraftStore.RevisitReferences(_root).ToHashSet();
        void Collect(PrivateLineDependency[]? dependencies)
        {
            if (dependencies == null) return;
            foreach (var dep in dependencies)
                if (dep?.Kind == "revisit_purpose") refs.Add(dep);
        }
        if (_selfLines != null)
            foreach (var slot in _selfLines.PrivateLines) Collect(slot.Value?.Dependencies);
        Collect(_nextQuestion?.Dependencies);
        Collect(_finishedQuestion?.Note.Dependencies);
        if (OpenFutureBook() is {} book)
            foreach (var thread in book.Threads.Where(t => !t.Head.Closed))
            {
                Collect(thread.Head.Dependencies);
                if (thread.Leaves.Length > 1) Collect(thread.Leaves[thread.Leaves.Length - 2].Dependencies);
            }
        return refs;
    }

    private static bool ValidRevisitHistory(ReflectionWindowSnapshot saved)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return !(saved.EarlierRevisits is { Length: > EarlierRevisitLimit })
            && RevisitProofs(saved).All(item => ValidRevisitCompletion(item) && seen.Add(item.OperationId));
    }

    private ReflectionWindowSnapshot RememberRevisit(ReflectionWindowSnapshot saved, ReflectionRevisitCompletion next)
    {
        var earlier = new List<ReflectionRevisitCompletion>();
        int left = EarlierRevisitSources;
        foreach (var c in RetainedRevisits(saved))
        {
            if (c.OperationId == next.OperationId || c.Invocation.Main?.Basis is not {} basis
                || c.Outcome is not ("completed_with_output" or "completed_no_output")) continue;
            left -= basis.Dependencies.Length + (basis.GeneratedSources?.Length ?? 0);
            if (left < 0 || earlier.Count == EarlierRevisitLimit) break;
            earlier.Add(c);
        }
        // Rotate the ordinary history first. A proof never displaces a recent
        // receipt and does not become readable again. Recompute ownership on
        // each rotation so a released line cannot grow a second history.
        var showing = earlier.Select(c => c.OperationId).ToHashSet(StringComparer.Ordinal);
        showing.Add(next.OperationId);
        var old = RevisitProofs(saved).Where(c => !showing.Contains(c.OperationId) && c.Invocation.Main?.Basis != null).ToArray();
        ReflectionRevisitCompletion[]? referenced = null;
        if (old.Length != 0)
        {
            var live = LiveRevisitReferences();
            referenced = old.Where(c => live.Contains(new PrivateLineDependency("revisit_purpose",
                c.OperationId, RevisitPurposeFingerprint(c)))).ToArray();
        }
        return saved with { LastRevisitCompletion = next, EarlierRevisits = earlier.Count > 0 ? earlier.ToArray() : null,
            ReferencedRevisits = referenced is { Length: > 0 } ? referenced : null };
    }

    private ReflectionRevisitCompletion[] ReadableRevisits(ReflectionWindowSnapshot? existing = null)
    {
        if (_reflectionReceiptUnavailable || File.Exists(ReflectionTransferLockPath)
            || (existing ?? LoadReflectionWindow()) is not {} saved || !ValidRevisitHistory(saved))
            return Array.Empty<ReflectionRevisitCompletion>();
        var deleted = DeletedReflectionSources();
        return RetainedRevisits(saved).Where(c => c.Invocation.DataRoot == _root
            && c.Invocation.Main != null && !RevisitCompletionReferences(c, deleted)
            && c.Outcome is "completed_no_output" or "completed_with_output").ToArray();
    }

    internal static string RevisitPurposeFingerprint(ReflectionRevisitCompletion c) =>
        B1Hash(System.Text.Json.JsonSerializer.Serialize(c));

    // A later private line can depend on hundreds of leaves. Keep the
    // reference compact and re-open the same proof in the caller's scope.
    private PrivateLineGuardOutcome CheckRevisitPurpose(PrivateLineDependency dep)
    {
        if (_reflectionReceiptUnavailable || File.Exists(ReflectionTransferLockPath)
            || LoadReflectionWindow() is not {} saved || !ValidRevisitHistory(saved))
            return new(PrivateLineValidity.TemporarilyWithheld, "revisit_journal_unavailable");
        var c = RevisitProofs(saved).SingleOrDefault(r => r.OperationId == dep.Id);
        if (c == null || c.Invocation.Main == null || RevisitCompletionReferences(c, DeletedReflectionSources())
            || c.Outcome is not ("completed_no_output" or "completed_with_output") || RevisitPurposeFingerprint(c) != dep.Fingerprint)
            return new(PrivateLineValidity.PermanentlyInvalidated, "revisit_missing_or_changed");
        if (c.Invocation.DataRoot != _root)
            return new(PrivateLineValidity.TemporarilyWithheld, "revisit_from_another_root");
        using var mention = BeginMentionRequest(null, false);
        using var native = BeginNativeDialogueRequest(null, false, ConfigStore.PublishedForInitialExperience);
        var lookup = ChatHistoryLookup();
        ChatHistoryFreshB1Read();
        var doc = new B1Document();
        var cache = new Dictionary<string, ChatHistoryQualification>(StringComparer.Ordinal);
        ChatHistoryQualification Qualify(string key) => ChatHistoryQualify(key, lookup, doc, cache);
        return Qualify("note:" + c.Invocation.Target.EventId).Turn is {} target
            && CapturedNoteState(target, c.Invocation.Target).Length > 0 && ReadRevisitPurpose(c, Qualify) != null
            ? new(PrivateLineValidity.Valid, "ok")
            : new(PrivateLineValidity.TemporarilyWithheld, "revisit_unavailable");
    }

    // The write retires its predecessor. Reconstruct only the lifecycle field
    // and require its entire old source fingerprint to match. Nothing written
    // later (including a settlement reason) is projected back into that day.
    private string CapturedNoteState(MemoryTurn note, DaySourceDependency captured)
    {
        if (note.EventId != captured.EventId || note.Kind != "reflection.note") return "";
        if (SourceVersion("note", note) == captured) return note.LifecycleState;
        if (!(IsSupersededLifecycle(note) || IsSettledLifecycle(note))) return "";
        var prior = note.Copy();
        prior.LifecycleState = "active";
        if (SourceVersion("note", prior) == captured) return "active";
        prior.LifecycleState = "settled";
        return SourceVersion("note", prior) == captured ? "settled" : "";
    }

    private bool MatchesRevisitResult(ReflectionRevisitCompletion receipt, MemoryTurn turn) =>
        receipt.ResultIds.Contains(turn.EventId)
        && (turn.OperationId == receipt.OperationId || turn.ReflectionSettlementOperationId == receipt.OperationId)
        && (receipt.ResultVersions == null || receipt.ResultVersions.Contains(DayDependency(B1Kind(turn), turn)));

    private RevisitLink[] RevisitLinks(MemoryTurn turn, IEnumerable<ReflectionRevisitCompletion> receipts, string except = "")
    {
        var links = new List<RevisitLink>();
        foreach (var c in receipts)
        {
            if (c.OperationId == except) continue;
            string role = turn.OperationId == c.OperationId && MatchesRevisitResult(c, turn) ? "written"
                : CapturedNoteState(turn, c.Invocation.Target).Length == 0 ? ""
                : c.Outcome == "completed_no_output" ? "reread_without_output" : "reread";
            if (role.Length > 0) links.Add(new(c.OperationId, role, c.Invocation.RequestedAt));
        }
        return links.ToArray();
    }

    // Re-check every tracked input, including generated text. The submitted
    // reason belongs to the tool call, not to the player or the later writer.
    // A stale unrelated dependency withholds only the reason, not a separately
    // readable pair. The normalized footprint follows any fresh request.
    private RevisitPurpose? ReadRevisitPurpose(ReflectionRevisitCompletion c,
        Func<string, ChatHistoryQualification> qualify)
    {
        if (c.Invocation.Main is not { Basis: {} basis } main
            || c.Outcome is not ("completed_with_output" or "completed_no_output")
            || !IsMentionTextAllowed(main.Reason) || SuppressedTextMatches(main.Reason)
            || !ReflectionExpressionSourcesCurrent(basis.GeneratedSources)) return null;

        var sources = new List<MethodSource>();
        foreach (var source in basis.Dependencies)
        {
            if (source.Kind == "note" && qualify("note:" + source.Id) is { Turn: {} note, Material: {} material }
                && source.Fingerprint != material.VersionFingerprint
                && CapturedNoteState(note, new("note", source.Id, source.Fingerprint)).Length > 0
                && source.Hash == material.Ref.Sha256)
                sources.Add(new("note", source.Id, source.Hash, material.VersionFingerprint, "history", material.State));
            else sources.Add(source);
        }
        if (!MethodSourceVersionsMatch(sources)) return null;

        var selected = main.IncludeCurrentMessage ? new[] { main.UserEventId } : main.ExchangeIds ?? Array.Empty<string>();
        var messages = new List<string>();
        if (selected.Length > 0)
        {
            var catalog = CurrentLogicalMessageCatalog();
            foreach (string id in selected)
            {
                if (qualify("utterance:" + id) is not { Turn: {} t, Material: {} m } || !IsConversationRecord(t)
                    || !sources.Any(s => s.Kind == "utterance" && s.Id == id && s.Fingerprint == m.VersionFingerprint)
                    || main.IncludeCurrentMessage && !RevisitCurrentMatches(main, t, c.Invocation.SessionId)) return null;
                if (catalog.FindByEvent(id) is {} message) messages.Add(message.Key);
            }
        }
        return new(main.Reason, basis with { Dependencies = sources.ToArray() }, messages.Distinct().ToArray());
    }
}
