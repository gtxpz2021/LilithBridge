using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// An input view of the actual exchange. This cannot query the archive or
// turn instructions, an undelivered reply, a gesture or a note into speech.
internal sealed partial class DialogueRequest
{
    private ProjectedHistoryTurn[] _visibleWords = Array.Empty<ProjectedHistoryTurn>();
    private MemoryTurn? _currentWords;
    private int _windowNumber;
    internal string? ExchangeKey => _visibleWords.Length == 0 ? null : "#chat" + _windowNumber;
    internal bool HasCurrentWords => _currentWords != null && !IsAutonomousImpulse;
    internal bool IsWordInput(string key) => key == ExchangeKey || key == "#input" && HasCurrentWords;

    internal void CaptureExchange(IReadOnlyList<ProjectedHistoryTurn> sent, MemoryTurn? input,
        IReadOnlyList<RequestSourceBody> supplied)
    {
        var actual = new HashSet<string>(supplied.Where(b => b.Kind == "utterance"
            && (b.Location == "current_input" || b.Location.StartsWith("history[", StringComparison.Ordinal)))
            .Select(b => b.EventId), StringComparer.Ordinal);
        bool Spoken(MemoryTurn t) => t.Kind == "chat" && t.EventId.Length != 0 && actual.Contains(t.EventId)
            && (t is { Role: "user", Origin: "user", DeliveryState: "received" }
                || t is { Role: "assistant", Origin: "model", DeliveryState: "delivered" })
            && UtteranceAttribution.GestureKind(t) == null;
        _currentWords = !IsAutonomousImpulse && input != null && input.EventId == UserEventId && Spoken(input)
            ? input : null;
        var next = (!IsAutonomousImpulse || ScopedParticipationRead) && !MemorySemantics.DeclinesArchiveRecall(ReviewCurrentText)
            ? sent.Where(t => t.Records.Count > 0 && t.Records.All(Spoken)).ToArray()
            : Array.Empty<ProjectedHistoryTurn>();
        // Keep a handle only while it means the same words in the same order.
        if (!_visibleWords.SelectMany(t => t.Records).Select(t => (t.EventId, t.Text))
            .SequenceEqual(next.SelectMany(t => t.Records).Select(t => (t.EventId, t.Text)))) _windowNumber++;
        _visibleWords = next;
    }

    internal CellInput? WordsForWork(string key)
    {
        if (!CanCompute || !IsWordInput(key) || ReviewStore is not { } memory
            || memory.ReviewSessionIdentity != ReviewSessionIdentity || ReviewDataRoot != DataPaths.Root()) return null;
        if (key == "#input")
            return HasCurrentWords && memory.IsCurrentRequestUserSource(_currentWords!) ? new(key, _currentWords!.Text) : null;
        if (IsAutonomousImpulse && !ScopedParticipationRead || MemorySemantics.DeclinesArchiveRecall(ReviewCurrentText)) return null;
        if (!memory.CheckVisibleWords(this, _visibleWords)) return null;
        return new(key, ReviewContext.Serialize(new
        {
            basis = "这次已提供的交谈片段，按供给顺序。这里只含先前的原话和实际展示的回复，不含本轮新输入。发言可能是转述。",
            messages = _visibleWords.Select(t => new { role = t.Role, speaker = DialogueMaterialEnvelope.FormatTurnSpeakerLabel(t), text = t.Text })
        }));
    }
}

internal sealed partial class MemoryStore
{
    // Revalidate against the still-live chat, with exactly the version proof
    // used for a subsequent private line. Nothing from a wider lookup enters JS.
    internal bool CheckVisibleWords(DialogueRequest request, IReadOnlyList<ProjectedHistoryTurn> selected)
    {
        lock (_experienceLock)
        {
            var records = selected.SelectMany(t => t.Records).ToArray();
            if (records.Length == 0 || RevalidateRequestHistory(records).Count != records.Length) return false;
            var ids = new HashSet<string>(records.Select(t => t.EventId), StringComparer.Ordinal);
            var active = _history.Where(t => ids.Contains(t.EventId)).ToDictionary(t => t.EventId, StringComparer.Ordinal);
            var links = new List<PrivateLineDependency>();
            foreach (var t in records)
            {
                var fp = SourceVersion("utterance", t).Fingerprint;
                if (!active.TryGetValue(t.EventId, out var live) || SourceVersion("utterance", live).Fingerprint != fp)
                    return false;
                links.Add(new("utterance", t.EventId, fp));
            }
            if (request.CanLeaveLine)
                foreach (var link in links)
                    if (!request.PrivateLineToolDependencies.Contains(link)) request.PrivateLineToolDependencies.Add(link);
            return true;
        }
    }
}
