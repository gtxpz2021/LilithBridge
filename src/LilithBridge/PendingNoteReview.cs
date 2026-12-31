using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    internal PendingNoteReview? PendingNotes { get; set; }

    // A lookup can return later exchanges absent from both the old note
    // and the current history. Only persist proof of bodies actually read.
    private readonly List<PersistedPaperSourceProof> _paperReads = new();
    private void RememberPaperRead(ReviewToolOutcome outcome)
    {
        if (outcome.IsControlReceipt || outcome.InspectionBodiesOmitted || ReviewStore == null
            || outcome.LogicalMessage is not { } packet
            || packet.PendingRead == null && packet.EditionRead == null && packet.DraftRead == null) return;
        var records = packet.ActualSourceRecords;
        if (records.Count == 0) return;
        var read = new PaperSourceSnapshot(records.ToArray(), Array.Empty<string>(), "", false);
        _paperReads.Add(ReviewStore.ToPersistedPaperSourceProof(read));
    }

    internal PaperSourceSnapshot BindPaperReads(PaperSourceSnapshot sources)
    {
        lock (_b1Ownership)
            return _paperReads.Count == 0 ? sources
                : sources with { Reviewed = sources.Reviewed.Concat(_paperReads).Distinct().ToArray() };
    }
}

internal sealed record NoteDecision(string[] Withdraw, string[] Resume);

// A turn may act only on the exact notes it received. Nothing here is a
// scheduled appointment, a right to modify a work, or a topic preference.
internal sealed class PendingNoteReview
{
    internal const string Tool = "decide_pending_notes";
    internal static bool IsHandle(string value) => value.Length is 10 or 11
        && value.StartsWith("#n", StringComparison.Ordinal) && value[8] == '-'
        && value.Substring(2, 6).All(Uri.IsHexDigit) && value[9..].All(char.IsDigit);
    internal readonly PendingPaperRecord[] Items;
    private readonly string[] _handles;
    private readonly Func<bool> _allowed;
    private readonly Func<NoteDecision, Func<bool>, Task<bool>> _apply;
    private volatile bool _settled;
    internal bool Settled => _settled;
    internal bool SourcesAllowed() => _allowed();

    internal PendingNoteReview(PendingPaperRecord[] items, Func<bool> allowed,
        Func<NoteDecision, Func<bool>, Task<bool>> apply)
    {
        Items = items;
        _allowed = allowed;
        _apply = apply;
        string prefix = "#n" + Guid.NewGuid().ToString("N")[..6] + "-";
        _handles = items.Select((_, i) => prefix + (i + 1)).ToArray();
    }

    internal bool Presented { get; private set; }

    internal PaperSourceSnapshot BindSources(PaperSourceSnapshot sources)
    {
        if (Items.Any(p => p.SourceProof == null)) return PaperSourceSnapshot.UnverifiableSnapshot();
        return sources with { Reviewed = sources.Reviewed.Concat(Items.Select(p => p.SourceProof!)).Distinct().ToArray() };
    }

    internal HashSet<string> Carried { get; init; } = new(StringComparer.Ordinal);
    private bool _offerRead;
    private const int PreviewLength = 120;
    internal bool LongCarry(PendingPaperRecord row) =>
        Carried.Contains(row.Id) && row.Text.Length > PreviewLength;
    private static bool HasExchange(PendingPaperRecord row) =>
        row.SourceProof is { State: PersistedPaperSourceProof.StateTracked, Records: { } records }
        && records.Any(r => r.Kind == "utterance" && r.EventId.Length > 0);

    private static string Excerpt(string text, int side)
    {
        int end = side, start = text.Length - side;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        if (char.IsLowSurrogate(text[start])) start++;
        return text[..end] + "…〔中段省略〕…" + text[start..];
    }

    internal PendingPaperRecord? ResolveReading(string handle)
    {
        int index = Array.IndexOf(_handles, handle);
        return Presented && _offerRead && !_settled && index >= 0 && (LongCarry(Items[index]) || HasExchange(Items[index]))
            && SourcesAllowed() ? Items[index] : null;
    }

    internal string Material(DialogueRequest owner)
    {
        Presented = true;
        _offerRead = owner.CanReadPreviousConversation && owner.CanStartReviewRead;
        bool folded = _offerRead && Items.Any(LongCarry);
        string lookup = folded ? (owner.RequestConfig.ReviewContextSlimSchema
            ? "用 review_context 翻原稿或交谈，scope 填 archive_search，ref 填可查的纸条编号。"
            : "用 review_context 翻原稿或交谈，mode=read，source_refs 单填可查的纸条编号。")
            : !_offerRead || !Items.Any(HasExchange) ? "" : owner.RequestConfig.ReviewContextSlimSchema
            ? "想核对写纸条时见过的交谈，可用 review_context，scope 填 archive_search，ref 填可查的纸条编号。"
            : "可用 review_context 的 mode=read，source_refs 单填可查的纸条编号，翻当时见过的交谈。";
        return "\n[你写给对方、还没递出的纸条。正文仅作原稿。" + lookup + "]\n"
            + ReviewContext.Serialize(Items.Select((p, i) =>
            {
                bool shorten = _offerRead && LongCarry(p);
                return new
                {
                    note = _handles[i], written = p.CreatedAt.ToLocalTime(),
                    state = Carried.Contains(p.Id) ? "此前暂存，尚未投递" : "刚从队列暂停",
                    lookup = shorten ? (HasExchange(p) ? "可查原稿及交谈" : "仅可查原稿")
                        : _offerRead && HasExchange(p) ? "可查" : null,
                    excerpt = shorten || p.Text.Length > 1024,
                    text = shorten ? Excerpt(p.Text, 56) : p.Text.Length <= 1024 ? p.Text : Excerpt(p.Text, 512)
                };
            }));
    }

    internal static object Definition() => new
    {
        type = "function",
        function = new
        {
            name = Tool,
            description = "若想处理待发纸条，请单独调用。withdraw 放要撤回的编号，resume 放恢复排队的编号（至多五张）。没选的继续暂存。不改作品或约定。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    withdraw = new { type = "array", items = new { type = "string" } },
                    resume = new { type = "array", items = new { type = "string" } }
                },
                additionalProperties = false
            }
        }
    };

    internal NoteDecision? Parse(string json)
    {
        if (json.Length > 1024 || _settled) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var fields = new HashSet<string>(StringComparer.Ordinal);
            var withdraw = new List<string>();
            var resume = new List<string>();
            foreach (var field in doc.RootElement.EnumerateObject())
            {
                if (field.Name is not ("withdraw" or "resume") || !fields.Add(field.Name)
                    || field.Value.ValueKind != JsonValueKind.Array) return null;
                foreach (var value in field.Value.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.String) return null;
                    int index = Array.IndexOf(_handles, value.GetString());
                    if (index < 0 || !seen.Add(Items[index].Id)) return null;
                    (field.Name == "withdraw" ? withdraw : resume).Add(Items[index].Id);
                }
            }
            return seen.Count == 0 ? null : new(withdraw.ToArray(), resume.ToArray());
        }
        catch (JsonException) { return null; }
    }

    private string[] Handles(string[] ids) => _handles.Where((_, i) => ids.Contains(Items[i].Id)).ToArray();

    // A secondary call was proposed, never admitted. Return only the scoped
    // handles. No continuation, queued action or standing authority is created.
    internal string? DeferredReceipt(string arguments, bool canChoose)
    {
        if (!Presented || Parse(arguments) is not { } choice || !SourcesAllowed()) return null;
        return ReviewContext.Serialize(new
        {
            status = "not_executed", reason = "separate_note_decision",
            proposed = new { withdraw = Handles(choice.Withdraw), resume = Handles(choice.Resume) },
            withdrawn = Array.Empty<string>(), queued = Array.Empty<string>(),
            meaning = "这次一并提出的纸条操作没有执行，纸条仍暂存。"
                + (canChoose ? "若仍想处理，可单独调用 decide_pending_notes。" : "")
        });
    }

    internal async Task<string> Execute(NoteDecision? choice, Func<bool> permission)
    {
        if (choice == null || _settled)
            return ReviewContext.Serialize(new { status = "not_applied", reason = "invalid_or_stale_selection" });
        if (choice.Resume.Length > PaperTraceStore.MaxReadyPending)
            return ReviewContext.Serialize(new { status = "not_applied", reason = "queue_capacity",
                meaning = "这次选择未生效，最多同时恢复五张。" });
        if (!await _apply(choice, permission).ConfigureAwait(false))
            return ReviewContext.Serialize(new { status = "not_applied", reason = "state_changed_or_save_failed" });
        _settled = true;
        return ReviewContext.Serialize(new { status = "applied", withdrawn = Handles(choice.Withdraw),
            queued = Handles(choice.Resume), meaning = $"撤回 {choice.Withdraw.Length} 张，恢复排队 {choice.Resume.Length} 张，尚未投递。其余暂存。" });
    }
}

internal sealed partial class BridgeController
{
    private static bool SameNote(PendingPaper p, PendingPaperRecord row) =>
        p.PersistedId == row.Id && p.Text == row.Text && p.CreatedAt == row.CreatedAt
        && p.Origin == row.Origin && p.RevisesPaperId == row.RevisesPaperId && p.RevisionTarget == row.RevisionTarget;

    // Triggered by a submitted contribution, never by opening the editor or by
    // a lexical guess about the player's intent. No pending item, no work.
    internal void PreparePendingNotes(DialogueRequest owner)
    {
        if (_pendingPaperTexts == null || _pendingPaperTexts.Count == 0
            || owner.IsAutonomousImpulse || owner.UserEventId.Length == 0 || !IsCurrentDialogue(owner)
            || string.IsNullOrWhiteSpace(owner.ReviewCurrentText)) return;
        var store = _paperTraces;
        var memory = _memory;
        try
        {
            foreach (var p in _pendingPaperTexts) p.AwaitingReview = true;
            if (store == null) return;
            RemoveInvalidPendingPapers();
            if (_pendingPaperTexts.Count == 0) return;
            var rows = store.GetPendingSnapshot().Where(r => _pendingPaperTexts.Count(p => SameNote(p, r)) == 1).ToArray();
            var carried = rows.Where(r => r.AwaitingReview).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            if (rows.Any(r => !r.AwaitingReview))
            {
                if (!store.TryDecidePending(rows, Array.Empty<string>(), Array.Empty<string>()))
                {
                    store.RecordFailedHold();
                    NativeEventLog.Trace("note.hold_failed", "mod", "system", "pending decision deferred");
                    return;
                }
                rows = store.GetPendingSnapshot().Where(r => r.AwaitingReview
                    && _pendingPaperTexts.Count(p => SameNote(p, r)) == 1).ToArray();
            }
            if (!store.ClearRecoveryHold() || !owner.ReviewToolEnabled
                || !_config.NoteSupplementEnabled || !owner.RequestConfig.NoteSupplementEnabled) return;
            bool Readable(PendingPaperRecord row) =>
                memory.BackgroundPaperTextAllowed(row.Text)
                && memory.PaperSourcesPermitted(PaperSourceSnapshot.FromPersisted(row.SourceProof))
                && (row.RevisionTarget is not { } parent || parent.Id == row.RevisesPaperId
                    && store.FindRevisionPaper(memory, parent, alreadyQueued: true) != null);
            var offered = rows.Where(r => store.PendingMatches(r) && Readable(r))
                .Take(PaperTraceStore.MaxStoredPending).ToArray();
            if (offered.Length == 0) return;
            bool Allowed() => owner.ReviewToolEnabled && !owner.IsAutonomousImpulse
                && _config.NoteSupplementEnabled && ReferenceEquals(owner.PaperTraces, store)
                && ReferenceEquals(_paperTraces, store) && ReferenceEquals(_memory, memory)
                && ReferenceEquals(owner.ReviewStore, memory) && owner.ReviewDataRoot == DataPaths.Root()
                && owner.ReviewConfigRoot == _config.DataDirectory && owner.ReviewSessionIdentity == memory.ReviewSessionIdentity
                && offered.All(Readable)
                && (owner.PendingNotes?.Settled == true || offered.All(store.PendingMatches));
            owner.PendingNotes = new PendingNoteReview(offered, Allowed,
                (decision, permission) => DecidePendingNotes(owner, offered, decision, permission)) { Carried = carried };
        }
        catch (Exception error)
        {
            foreach (var p in _pendingPaperTexts) p.AwaitingReview = true;
            store?.RecordFailedHold();
            NativeEventLog.Trace("note.hold_error", "mod", "system", error.GetType().Name);
        }
    }

    private async Task<bool> DecidePendingNotes(DialogueRequest owner, PendingPaperRecord[] offered,
        NoteDecision decision, Func<bool> permission)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = owner.Token.Register(() => done.TrySetResult(false));
        _mainThread.Enqueue(() => owner.WithRevisitAdmission(() =>
        {
            try
            {
                if (done.Task.IsCompleted || !IsCurrentDialogue(owner) || !owner.CanExecuteNativeTool
                    || owner.PendingNotes is not { Settled: false } pending || !ReferenceEquals(pending.Items, offered)
                    || !pending.SourcesAllowed() || !permission() || _paperDeliverInProgress
                    || offered.Any(row => _pendingPaperTexts.Count(p => p.AwaitingReview && SameNote(p, row)) != 1)
                    || _paperTraces?.TryDecidePending(offered, decision.Withdraw, decision.Resume) != true)
                { done.TrySetResult(false); return; }
                for (int i = _pendingPaperTexts.Count - 1; i >= 0; --i)
                {
                    var paper = _pendingPaperTexts[i];
                    if (decision.Withdraw.Contains(paper.PersistedId))
                    {
                        _pendingPaperTexts.RemoveAt(i);
                        if (paper.IntentEventId.Length != 0) RemovePaperIntent(paper.IntentEventId);
                    }
                    else if (decision.Resume.Contains(paper.PersistedId)) paper.AwaitingReview = false;
                }
                if (_pendingPaperTexts.Count == 0) _nextPaperSaveRetryAt = float.NegativeInfinity;
                done.TrySetResult(true);
            }
            catch (Exception error)
            {
                NativeEventLog.Trace("note.decision_error", "mod", "system", error.GetType().Name);
                done.TrySetResult(false);
            }
        }));
        return await done.Task.ConfigureAwait(false);
    }
}
