using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace LilithBridge;

// These are the production paper methods, compiled by the offline harness with
// only the native image-save boundary doubled. Restore the queue before delivery.
internal sealed partial class BridgeController
{
    private sealed record PendingPaper(string Text, string IntentEventId, PaperSourceSnapshot? Sources,
        string PersistedId = "", string Origin = "reply", DateTimeOffset CreatedAt = default, string RevisesPaperId = "",
        PaperRevisionTarget? RevisionTarget = null)
    {
        internal bool AwaitingReview { get; set; }
    }
    private readonly List<PendingPaper> _pendingPaperTexts = new();
    private PaperTraceStore? _paperTraces;
    private float _lastAiNoteAt = float.NegativeInfinity;
    private const float PaperSaveRetrySeconds = 10f;
    private float _nextPaperSaveRetryAt = float.NegativeInfinity;
    private bool _paperDeliverInProgress;
    // Narrow test seams for offline verification of native note save & retry timing.
    internal Func<string, bool, string?>? PaperNativeSaveForTests { get; set; }
    internal Func<float>? PaperClockForTests { get; set; }
    private float PaperClock() => PaperClockForTests?.Invoke() ?? SafeUnscaledTime();

    private void InitializePaperTraces()
    {
        try
        {
            _paperTraces = new PaperTraceStore(DataPaths.Root());
            _sessionState.PaperTraces = _paperTraces;
            _paperTraces.SyncReadFromNativeTicks(NativeNoteSupplement.TryReadNativeLastReadTicks());
            RestorePendingPapers();
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("note.store_init_error", "mod", "system", error.Message);
        }
    }

    private void RestorePendingPapers()
    {
        if (_paperTraces == null || _pendingPaperTexts.Count > 0) return;
        var restored = _paperTraces.GetPendingSnapshot();
        bool recoveryHold = _paperTraces.RecoveryHoldRequired;
        int quarantined = 0;
        foreach (PendingPaperRecord item in restored)
        {
            if (string.IsNullOrWhiteSpace(item.Text)) continue;
            // Idempotent recovery: if already recorded as delivered, clean up pending entry without resending.
            if (_paperTraces.IsDelivered(item.Id))
            {
                _paperTraces.RemovePending(item.Id);
                continue;
            }
            PaperSourceSnapshot restoredSources = PaperSourceSnapshot.FromPersisted(item.SourceProof);
            if (restoredSources.Unverifiable)
            {
                _paperTraces.QuarantineUnverifiablePending(item.Id, "missing_source_proof_on_restart");
                quarantined++;
                continue;
            }
            _pendingPaperTexts.Add(new PendingPaper(
                item.Text, "", restoredSources, item.Id, item.Origin, item.CreatedAt, item.RevisesPaperId, item.RevisionTarget)
                { AwaitingReview = item.AwaitingReview || recoveryHold });
        }
        if (restored.Count > 0)
        {
            NativeEventLog.Trace("note.pending_restored", "mod", "system",
                "restored persisted pending AI papers",
                "count=" + _pendingPaperTexts.Count + ";quarantined=" + quarantined);
        }
    }

    internal void OnNativePaperInboxOpened(string source)
    {
        try
        {
            if (_paperTraces == null) return;
            int marked = _paperTraces.MarkAllUnreadAsRead(DateTimeOffset.UtcNow);
            if (marked > 0)
            {
                NativeEventLog.Trace("note.read_observed", "game", "player",
                    "native note inbox opened; unread AI papers marked read",
                    "source=" + source + ";marked=" + marked);
            }
        }
        catch
        {
            // Read-receipt sync is observational; never disrupt native UI.
        }
    }

    private int ReadyPaperCount() => _pendingPaperTexts.Count(p => !p.AwaitingReview);

    private bool HasPendingPaperCapacity() =>
        PaperTraceStore.CanEnqueue(_pendingPaperTexts.Count, ReadyPaperCount());

    private bool UnreadPaperCapAllows(bool isRevisionOfUnread = false)
    {
        if (_config.NoteSupplementMaxUnread <= 0 || _paperTraces == null) return true;
        int unread = _paperTraces.UnreadDeliveredCount + ReadyPaperCount();
        int effectiveCap = isRevisionOfUnread ? _config.NoteSupplementMaxUnread + 1 : _config.NoteSupplementMaxUnread;
        return unread < effectiveCap;
    }

    // At dispatch, only delivered notes occupy the inbox. Counting the queue
    // again would block even its first item after several notes were resumed.
    private int NextPendingPaperIndex()
    {
        int cap = _config.NoteSupplementMaxUnread;
        if (cap > 0 && _paperTraces is { } store)
        {
            int unread = store.UnreadDeliveredCount;
            if (unread > cap) return -1;
            if (unread == cap)
                return _pendingPaperTexts.FindIndex(p => !p.AwaitingReview && p.RevisionTarget is { } parent
                    && p.RevisesPaperId == parent.Id && store.IsUnread(parent.Id));
        }
        return _pendingPaperTexts.FindIndex(p => !p.AwaitingReview);
    }

    // Compose and transport share one read-only snapshot. A background paper
    // cannot inherit the last player's question as permission to reopen a topic
    // or replay native speech. The existing MemoryStore scopes own eligibility.
    private (string Context, IReadOnlyList<MemoryTurn> History, PaperSourceSnapshot Sources) BuildNoteSupplementRequest(
        BridgeConfig requestConfig, Action<IReadOnlyList<MemoryTurn>>? onRecall = null)
    {
        using var mentionScope = _memory.BeginMentionRequest("", false);
        using var nativeScope = _memory.BeginNativeDialogueRequest("", false);
        IReadOnlyList<MemoryTurn> history = _memory.GetRequestHistory(requestConfig);
        using var material = MethodRuntimeEvidence.Begin(true);
        string context = ContextBuilder.Build(_memory, _sessionState, requestConfig, onRecall,
            playerDirected: false, requestHistory: history);
        return (NativeNoteSupplement.BuildContext(context), history,
            _memory.CapturePaperSources(material.Sources.Concat(_memory.GetRequestHistorySelection(requestConfig, history)), _sessionState.RecentEvents));
    }

    private void HandleReplyPaper(ApiResult result)
    {
        if (result.NoteSupplement.Count > 0)
            TryDeliverReplyPaper(result);
    }

    private bool TryDeliverReplyPaper(ApiResult result, string origin = "reply")
    {
        if (!_memory.PaperSourcesPermitted(result.PaperSources)) return false;
        bool saved = false;
        foreach (string text in result.NoteSupplement)
        {
            string value = MemoryStore.Clean(text);
            if (value.Length == 0 || !_memory.BackgroundPaperTextAllowed(value))
                continue;
            if (!UnreadPaperCapAllows())
            {
                NativeEventLog.Trace("note.unread_cap_skipped", "mod", "system",
                    TruncatePaper(value, 80), "max_unread=" + _config.NoteSupplementMaxUnread);
                continue;
            }
            if (!_config.NoteSupplementEnabled || _listening || _requestPending || saved || ReadyPaperCount() > 0
                || PaperClock() - _lastAiNoteAt < _config.NoteSupplementCooldownSeconds
                || PaperClock() < _nextPaperSaveRetryAt)
            {
                QueuePaperText(value, result.PaperSources, origin);
                continue;
            }
            // TrySave's existing result contract saves at most one note. Use it
            // for one text at a time so the rest cannot disappear behind true.
            if (TrySaveNativePaper(value, _config.NoteSupplementNotifyNativeInbox, out string savedPath, out string savedText))
            {
                // Saving is the commit boundary, before optional bookkeeping.
                _lastAiNoteAt = PaperClock();
                _nextPaperSaveRetryAt = float.NegativeInfinity;
                saved = true;
                PersistedPaperSourceProof? proof = _memory.ToPersistedPaperSourceProof(result.PaperSources);
                RecordPaperDelivery("", savedText.Length > 0 ? savedText : value, savedPath, origin,
                    DateTimeOffset.UtcNow, sourceProof: proof);
            }
            else
            {
                QueuePaperText(value, result.PaperSources, origin);
                _nextPaperSaveRetryAt = PaperClock() + PaperSaveRetrySeconds;
            }
        }
        return saved;
    }

    private void RemoveInvalidPendingPapers()
    {
        for (int i = _pendingPaperTexts.Count - 1; i >= 0; i--)
        {
            PendingPaper paper = _pendingPaperTexts[i];
            if (paper.PersistedId.Length > 0 && _paperTraces?.IsDelivered(paper.PersistedId) == true)
            {
                _pendingPaperTexts.RemoveAt(i);
                _paperTraces.RemovePending(paper.PersistedId);
                RemovePaperIntent(paper.IntentEventId);
                continue;
            }
            if (paper.Sources?.Unverifiable == true)
            {
                _pendingPaperTexts.RemoveAt(i);
                if (paper.PersistedId.Length > 0)
                    _paperTraces?.QuarantineUnverifiablePending(paper.PersistedId, "unverifiable_source_proof");
                RemovePaperIntent(paper.IntentEventId);
                NativeEventLog.Trace("note.pending_unverifiable_quarantined", "mod", "system",
                    TruncatePaper(paper.Text, 80), "id=" + paper.PersistedId);
                continue;
            }
            // Opening the inbox after a valid queue decision does not withdraw
            // the follow-up. Loss of its parent or permission does, even on reload.
            bool parentAllowed = paper.RevisionTarget is not { } target
                || (target.Id == paper.RevisesPaperId && _paperTraces?.FindRevisionPaper(_memory, target, alreadyQueued: true) != null);
            if (parentAllowed && _memory.PaperSourcesPermitted(paper.Sources)
                && _memory.BackgroundPaperTextAllowed(paper.Text)) continue;
            _pendingPaperTexts.RemoveAt(i);
            if (paper.PersistedId.Length > 0) _paperTraces?.RemovePending(paper.PersistedId);
            RemovePaperIntent(paper.IntentEventId);
        }
        if (_pendingPaperTexts.Count == 0)
            _nextPaperSaveRetryAt = float.NegativeInfinity;
    }

    private void QueuePaperIntent(ApiResult reply)
    {
        if (reply == null)
            return;
        foreach (string text in reply.NoteSupplement)
        {
            string value = MemoryStore.Clean(text);
            QueuePaperText(value, reply.PaperSources);
        }
    }

    private void OfferReflectionPaper(MemoryStore.B1ReconsiderationOwner owner)
    {
        if (!owner.ExperienceAnchored || !_config.NoteSupplementEnabled || _paperTraces == null
            || !HasPendingPaperCapacity() || !UnreadPaperCapAllows(true)) return;
        if (_paperTraces.FindRevisionPaper(_memory) is { } paper)
            owner.OfferPaperForRevision(paper);
    }

    private bool PaperStillAvailable(PaperRevisionTarget target)
        => _config.NoteSupplementEnabled && _paperTraces?.FindRevisionPaper(_memory, target) != null;

    private bool QueueIdleReflectionPaper(string text, PaperSourceSnapshot? sources, bool revisesUnread = false,
        PaperRevisionTarget? offeredPaper = null)
    {
        string value = MemoryStore.Clean(text);
        if (value.Length == 0 || !_config.NoteSupplementEnabled || !_memory.BackgroundPaperTextAllowed(value)) return false;
        // Old accepted responses may have a revision flag but no supplied paper.
        // Resolve only the captured ID, including after recovery, never "latest".
        if (revisesUnread && (offeredPaper == null || !PaperStillAvailable(offeredPaper))) return false;
        if (!UnreadPaperCapAllows(revisesUnread)) return false;
        return QueuePaperText(value, sources, "idle_reflection", revisesUnread ? offeredPaper : null);
    }

    private bool QueuePaperText(string value, PaperSourceSnapshot? sources, string origin = "reply",
        PaperRevisionTarget? revisionTarget = null)
    {
        string revisesPaperId = revisionTarget?.Id ?? "";
        if (value.Length == 0 || !_memory.PaperSourcesPermitted(sources)
            || !_memory.IsMentionTextAllowed(value) || !_memory.BackgroundPaperTextAllowed(value))
            return false;
        if (!HasPendingPaperCapacity())
        {
            NativeEventLog.Trace("note.pending_overflow", "mod", "system",
                value, "paper intent skipped; queue holds " + _pendingPaperTexts.Count);
            return false;
        }
        var sceneEvent = new LilithSceneEvent
        {
            Kind = SceneEventKind.PaperIntent,
            Actor = "lilith",
            Details = "莉莉丝写了一段话，还未递成纸条。"
        };
        PersistedPaperSourceProof proof = _memory.ToPersistedPaperSourceProof(sources);
        PendingPaperRecord? persisted = _paperTraces?.EnqueuePending(value, origin, revisesPaperId, revisionTarget, proof);
        if (_paperTraces != null && persisted == null) return false;
        _pendingPaperTexts.Add(new PendingPaper(
            value, sceneEvent.EventId, sources,
            persisted?.Id ?? "", origin, persisted?.CreatedAt ?? DateTimeOffset.UtcNow, revisesPaperId, revisionTarget));
        NativeEventLog.Trace("note.pending_queue", "mod", "system",
            value, "queue_count=" + _pendingPaperTexts.Count + ";origin=" + origin);
        _sessionState.AddSceneEvent(sceneEvent);
        return true;
    }

    private bool TrySaveNativePaper(string value, bool notifyNativeInbox, out string savedPath, out string savedText)
    {
        savedPath = "";
        savedText = value;
        if (PaperNativeSaveForTests != null)
        {
            string? testPath = PaperNativeSaveForTests(value, notifyNativeInbox);
            if (string.IsNullOrWhiteSpace(testPath)) return false;
            savedPath = testPath;
            return true;
        }
        var paper = new ApiResult();
        paper.NoteSupplement.Add(value);
        bool ok = NativeNoteSupplement.TrySaveWithPath(paper, notifyNativeInbox, out savedPath, out string actualText);
        if (actualText.Length > 0) savedText = actualText;
        return ok && !string.IsNullOrWhiteSpace(savedPath);
    }

    private void TryDeliverPendingPaper()
    {
        if (!_config.NoteSupplementEnabled || _pendingPaperTexts.Count == 0 || _paperDeliverInProgress
            || _listening || _requestPending || _storyRecallInProgress || _memoryRecallInProgress
            || _queuedReply != null || _aiSpeechActive || NativeBubblePresenter.HasPendingReply || _endingSession)
            return;
        if (!_pendingPaperTexts.Exists(p => !p.AwaitingReview)) return;
        float now = PaperClock();
        if (now - _lastAiNoteAt < _config.NoteSupplementCooldownSeconds
            || now < _nextPaperSaveRetryAt)
            return;
        if (NextPendingPaperIndex() < 0) return;

        _paperDeliverInProgress = true;
        try
        {
            RemoveInvalidPendingPapers();
            int index = NextPendingPaperIndex();
            if (index < 0) return;
            PendingPaper paper = _pendingPaperTexts[index];
            if (paper.PersistedId.Length > 0 && _paperTraces?.IsDelivered(paper.PersistedId) == true)
            {
                _pendingPaperTexts.RemoveAt(index);
                _paperTraces.RemovePending(paper.PersistedId);
                RemovePaperIntent(paper.IntentEventId);
                return;
            }
            string path;
            try
            {
                if (PaperNativeSaveForTests != null)
                {
                    path = PaperNativeSaveForTests(paper.Text, _config.NoteSupplementNotifyNativeInbox) ?? "";
                }
                else
                {
                    path = NoteImageSaver.SaveNote(paper.Text, false) ?? "";
                    if (!string.IsNullOrWhiteSpace(path) && _config.NoteSupplementNotifyNativeInbox)
                        NativeNoteSupplement.NotifyNativeNoteInboxSafe();
                }
                if (string.IsNullOrWhiteSpace(path))
                {
                    _nextPaperSaveRetryAt = PaperClock() + PaperSaveRetrySeconds;
                    NativeEventLog.Trace("note.pending_deliver_error", "mod", "system", "native_save_returned_empty_path");
                    return;
                }
            }
            catch (Exception error)
            {
                _nextPaperSaveRetryAt = PaperClock() + PaperSaveRetrySeconds;
                NativeEventLog.Trace("note.pending_deliver_error", "mod", "system", error.Message);
                return;
            }
            _pendingPaperTexts.RemoveAt(index);
            _lastAiNoteAt = PaperClock();
            _nextPaperSaveRetryAt = float.NegativeInfinity;
            PersistedPaperSourceProof proof = _memory.ToPersistedPaperSourceProof(paper.Sources);
            RecordPaperDelivery(paper.IntentEventId, paper.Text, path, paper.Origin,
                paper.CreatedAt == default ? DateTimeOffset.UtcNow : paper.CreatedAt, paper.RevisesPaperId, paper.PersistedId, proof);
            NativeEventLog.Trace("note.pending_delivered", "mod", "system",
                path + ";text=" + TruncatePaper(paper.Text, 120));
        }
        finally
        {
            _paperDeliverInProgress = false;
        }
    }

    private void RecordPaperDelivery(string intentEventId, string paperText = "", string imagePath = "",
        string origin = "reply", DateTimeOffset? createdAt = null, string revisesPaperId = "", string persistedId = "",
        PersistedPaperSourceProof? sourceProof = null)
    {
        try
        {
            if (intentEventId.Length > 0)
                RemovePaperIntent(intentEventId);
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("note.delivery_receipt_error", "mod", "system", error.Message,
                "boundary=pending_intent");
        }
        string cleanText = MemoryStore.Clean(paperText);
        try
        {
            if (cleanText.Length > 0)
                _paperTraces?.RecordDelivered(cleanText, imagePath, origin, createdAt, revisesPaperId, persistedId, sourceProof);
            else if (persistedId.Length > 0)
                _paperTraces?.RemovePending(persistedId);
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("note.delivery_receipt_error", "mod", "system", error.Message,
                "boundary=paper_trace_store");
        }
        string summary = cleanText.Length > 0
            ? "莉莉丝在桌角留了一张小纸条：「" + TruncatePaper(cleanText, 120) + "」（搁在纸条箱里，暂未确认玩家是否看过）"
            : "莉莉丝写了一张小纸条，留给玩家，没有当面说。";
        try
        {
            _memory.AddInteractionMemory(summary, "", "note_supplement");
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("note.delivery_receipt_error", "mod", "system", error.Message,
                "boundary=interaction_memory");
        }
        try
        {
            _sessionState.AddSceneEvent(new LilithSceneEvent
            {
                Kind = SceneEventKind.NoteWritten,
                Actor = "lilith",
                Details = summary
            });
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("note.delivery_receipt_error", "mod", "system", error.Message,
                "boundary=written_scene");
        }
    }

    private void RemovePaperIntent(string eventId)
    {
        _sessionState.RecentEvents.RemoveAll(e => e.Kind == SceneEventKind.PaperIntent
            && string.Equals(e.EventId, eventId, StringComparison.Ordinal));
    }

    private static string TruncatePaper(string value, int max)
    {
        value = value?.Trim() ?? "";
        return value.Length <= max ? value : value[..max] + "...";
    }

}
