using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// No extra dialogue rows. Keep only the disposition of otherwise invisible
// responses for this session, independently of any private experiment.
internal sealed record UnspokenTurn(string Input, string Version, ObservationEnd End, string Emotion)
{
    internal string Handling => AnswerQuestion.Describe(End, Emotion);
}

internal sealed partial class MemoryStore
{
    private readonly Queue<UnspokenTurn> _unspoken = new();

    internal void RememberUnspoken(ApiResult result, BridgeConfig live, ObservationEnd end)
    {
        if (result.DialogueRequest is not { IsAutonomousImpulse: false, CanHearAgain: true, CanInspectInterventions: true } owner
            || !live.InterventionInquiryEnabled || !live.PreviousSessionOnDemandEnabled || !ReferenceEquals(owner.ReviewStore, this)
            || owner.ReviewSessionIdentity != _sessionId || owner.UserEventId.Length == 0
            || result.SourceUserEventId != owner.UserEventId || owner.Id != result.RequestId || result.IsLocalFallback
            || result.IsAfterbeat || result.Error.Length != 0 || result.Response.Outcome != "accepted") return;
        if (end == ObservationEnd.NoDisplay && result.Delivery is not { IsTerminal: true, ShownChunks.Count: 0 }) return;
        try
        {
            lock (_experienceLock)
            {
                var input = CurrentLogicalMessageCatalog().FindByEvent(owner.UserEventId);
                if (input is not { Origin: "user", Role: "user" } || input.SessionId != _sessionId
                    || input.AnchorEventId != owner.UserEventId) return;
                // Repeated attempts on one input have no reliable position
                // among dialogue rows. Never silently select one of them.
                if (_unspoken.Count >= 16) _unspoken.Dequeue();
                _unspoken.Enqueue(new(input.AnchorEventId, input.VersionFingerprint, end, result.StandaloneEmotion));
            }
        }
        catch { /* losing an optional receipt must not affect delivery */ }
    }

    private UnspokenTurn? ReadUnspoken(LogicalDialogueUnit input, DialogueRequest owner, BridgeConfig cfg)
    {
        if (input.SessionId != _sessionId || !cfg.InterventionInquiryEnabled || !owner.RequestConfig.InterventionInquiryEnabled
            || owner.ReviewSessionIdentity != _sessionId || !ReferenceEquals(owner.ReviewStore, this)) return null;
        var hits = _unspoken.Where(t => t.Input == input.AnchorEventId).Take(2).ToArray();
        return hits.Length == 1 && hits[0].Version == input.VersionFingerprint ? hits[0] : null;
    }

    private bool StillUnspoken(UnspokenTurn turn) =>
        _unspoken.Count(t => t.Input == turn.Input) == 1 && _unspoken.Any(t => ReferenceEquals(t, turn));

    // Preserve the selected exchange as the focus. Only an actual player-side
    // search hit opens the preceding turn as well. No sentiment/intent detector.
    private LogicalMessageReadPacket SequenceAround(DialogueRequest owner, BridgeConfig cfg,
        IReadOnlyList<LogicalDialogueUnit> list, int input, int last, HeardThen focus,
        bool playerHit, Func<LogicalDialogueUnit,bool> visible, UnspokenTurn? silent = null)
    {
        var q = list[input];
        var pages = new List<LogicalDialogueUnit> { q };
        if (focus.HasSpeech) pages.Add(list[last]);
        var proofs = new List<UnspokenTurn>();
        if (silent != null) proofs.Add(silent);
        int room = cfg.ReviewMaxRecords - pages.Count;
        int before = 0;
        bool live = false;
        bool Adjacent(LogicalDialogueUnit left, LogicalDialogueUnit right) =>
            left.SessionId == q.SessionId && right.SessionId == q.SessionId && left.LastSequence + 1 == right.FirstSequence;
        bool Player(LogicalDialogueUnit u) => u is { Role: "user", Origin: "user" } && visible(u);
        bool Pair(LogicalDialogueUnit u, LogicalDialogueUnit a) => Adjacent(u,a)
            && a is { Role: "assistant", Origin: "model", IsMessage: true, HeadKnown: true, HasGaps: false }
            && a.SourceEventId == u.AnchorEventId && visible(a);

        // The earlier exchange is optional. Reserve a slot for the next input.
        if (playerHit && input > 0 && room > 1 && Adjacent(list[input-1], q))
        {
            var prior = list[input-1];
            if (Player(prior) && ReadUnspoken(prior, owner, cfg) is {} previous)
            {
                pages.Insert(0, prior);
                proofs.Add(previous);
                before = 1;
            }
            else if (room > 2 && input >= 2 && Player(list[input-2]) && Pair(list[input-2], prior))
            {
                pages.Insert(0, prior);
                pages.Insert(0, list[input-2]);
                before = 2;
            }
            room -= before;
        }

        // Keep up to two following player inputs, including the intervening
        // response. Don't jump a gap to reach a correction, or echo live text.
        for (int n = 0, at = last+1; n < 2 && at < list.Count; n++)
        {
            var next = list[at];
            if (!Adjacent(list[at-1],next) || !Player(next)) break;
            if (next.AnchorEventId == owner.UserEventId) { live = true; break; }
            if (room < 1) break;
            pages.Add(next);
            room--;
            if (n == 1) break;
            var response = ++at < list.Count ? list[at] : null;
            if (response != null && Pair(next, response))
            {
                if (room < 1) break;
                pages.Add(response);
                room--;
                at++;
            }
            else if ((response == null || response.Role == "user") && ReadUnspoken(next, owner, cfg) is {} gap) proofs.Add(gap);
            else break;
        }
        return LogicalMessagePacket(pages,true,false) with
        {
            Then = focus with { InputIndex = before, LiveFollows = live, Receipts = proofs.ToArray() },
            ProgramRead = owner.IsAutonomousImpulse, Reason = focus.HasSpeech ? "displayed_exchange" : "turn_without_bubble"
        };
    }
}
