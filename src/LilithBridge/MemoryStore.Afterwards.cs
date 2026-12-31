using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    // A match alone supplies no private text. The sender or her own lookup
    // must still open the specific page and check its live source.
    internal FutureThread? AfterThisTurn { get; set; }
    internal bool SupportsFirstLook => !RequestConfig.IsLocal && !RequestConfig.IsOpenAI;
    internal bool OpeningFirstLook { get; private set; }
    // This one synchronous lookup precedes all ordinary model/tool activity.
    // A skipped preview leaves no permission for a later my_pages call.
    internal FutureView? OpenFirstLook()
    {
        if (!SupportsFirstLook || !CanSeekFuture || IsAutonomousImpulse || OpeningFirstLook
            || AfterThisTurn is not { Head.FirstLook: true } waiting) return null;
        OpeningFirstLook = true;
        try
        {
            var view = SeekFuture?.Invoke("", "");
            return view is { Via: "unfold_now", IncludePrevious: false, Witness: not null }
                && ReferenceEquals(view.Thread, waiting) && ViewPermitted?.Invoke(view) == true ? view : null;
        }
        finally { OpeningFirstLook = false; }
    }
}

internal sealed partial class MemoryStore
{
    internal void MarkAfterTurn(DialogueRequest owner, string request, BridgeConfig cfg, string room)
    {
        if (ReferenceEquals(owner.Future?.Thread, owner.AfterThisTurn)) return;
        if (owner.IsAutonomousImpulse || !owner.CanReadPreviousConversation || owner.IsCancelled
            // A first look is spent by RecordFuture only after the page was
            // actually taken. A skipped opportunity must remain available.
            || owner.AfterThisTurn is not { } t || t.Head.After != "talk" || t.Head.FirstLook
            || request.Length == 0 || owner.UserEventId is not { Length: > 0 } id
            || !ThreadsEnabled(cfg) || !cfg.PreviousSessionOnDemandEnabled
            || OpenFutureBook() is not { } book || !book.Threads.Any(p => ReferenceEquals(p, t))
            || !EntryReadable(t.Head, cfg, room)) return;

        if (MeetingNow(t, request, id) is { } hit)
            CommitFuture(book, t, t with { Meetings = t.Meetings.Append(hit).TakeLast(40).ToArray() });
    }

    private FutureMeeting? MeetingNow(FutureThread t, string request, string id)
    {
        if (!SawPlayerSince(id, t.Head.WrittenAt) || IsExperienceSuppressed(id)) return null;
        string fp = ComputePrivateLineEntityFingerprint("utterance", id);
        if (fp.Length != 64) return null;
        return new FutureMeeting(t.Head.Key, _sessionId, request, id, DateTimeOffset.UtcNow)
        {
            Witness = new PrivateLineDependency("utterance", id, fp)
        };
    }

    private static bool AfterReady(FutureThread t, DialogueRequest owner) => t.Head.After switch
    {
        "talk" => !t.Head.FirstLook && ReferenceEquals(owner.AfterThisTurn, t)
            || t.Meetings.Any(m => m.Witness != null && m.AtEntry == t.Head.Key),
        "card" => owner.DeliberateCards.Count > 0,
        _ => false
    };

    private static string CardTitle(SharedGameCard card) => card.game switch
    {
        "train" => "差不多到了 · 夜车票根",
        "sports" => "星期八运动会 · 影子跳远",
        "tug" => "云上拔河 · 招式",
        "wind" => "风的邮局 · 邮戳",
        "harbor" => "雾港失物局 · 港簿",
        "ferry" => "末班船 · 失物招领处",
        "hunt" => "画中捉迷藏",
        _ => Path.GetFileNameWithoutExtension(card.work)
    };

    // Only a title identifies the occasion. Generated prose and in-game choices
    // are never upgraded to testimony about what the player likes.
    private static bool LaterCard(SharedGameCard card, FutureEntry head)
    {
        if (head.After != "card" || DateTimeOffset.Parse(card.at, CultureInfo.InvariantCulture) <= head.WrittenAt)
            return false;
        string game = CardTitle(card);
        return OccasionMatch(head.Occasion, game, 0) > 0 || OccasionMatch(game, head.Occasion, 0) > 0
            || game.Split('·').Select(s => s.Trim()).Any(s => s.Length >= 2
                && head.Occasion.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private bool WitnessCurrent(PrivateLineDependency dep, FutureEntry head, BridgeConfig cfg)
    {
        if (!cfg.PreviousSessionOnDemandEnabled || dep.Fingerprint?.Length != 64) return false;
        if (dep.Kind == "game_card")
            return cfg.EmbodiedRoomEnabled && cfg.EmbodiedRoomTrialEnabled
                && CheckCard(dep).Validity == PrivateLineValidity.Valid
                && new GameCardBook(_root).Read(dep.Id) is { } card && LaterCard(card, head);
        return head.After == "talk" && dep.Kind == "utterance" && SawPlayerSince(dep.Id, head.WrittenAt)
            && !IsExperienceSuppressed(dep.Id)
            && ComputePrivateLineEntityFingerprint("utterance", dep.Id) == dep.Fingerprint;
    }

    private FutureView? AfterView(FutureThread t, DialogueRequest owner, SessionState.PrivateLine line, bool prev)
    {
        var cfg = owner.RequestConfig;
        SessionState.PrivateLine WithSource(PrivateLineDependency d) => line with
        {
            Dependencies = t.Head.Dependencies.Append(d).Distinct().ToArray()
        };
        if (t.Head.After == "card")
        {
            foreach (var dep in owner.PrivateLineToolDependencies.Where(d => d.Kind == "game_card" && owner.DeliberateCards.Contains(d.Id)))
            {
                if (!WitnessCurrent(dep, t.Head, cfg) || new GameCardBook(_root).Read(dep.Id) is not { } card
                    || CardSource(card) != dep) continue;
                return new FutureView(t, WithSource(dep), "after_card", null, prev)
                {
                    Witness = dep,
                    Later = new { 刚才翻到 = CardTitle(card), 收藏时间 = DateTimeOffset.Parse(card.at, CultureInfo.InvariantCulture).ToLocalTime() }
                };
            }
            return null;
        }

        // The player's message has already been received. An explicit read
        // can follow it without an extra compulsory round-trip. Keep the
        // original anchor for draft_context and do not duplicate the input.
        if (ReferenceEquals(owner.AfterThisTurn, t) && !owner.IsAutonomousImpulse
            && MeetingNow(t, owner.Id, owner.UserEventId) is { Witness: { } live } pending
            && WitnessCurrent(live, t.Head, cfg))
            return new FutureView(t, WithSource(live), "unfold_now", pending, prev)
            {
                Witness = live,
                Later = new { 对方的输入 = "就在眼前这轮。是同一件事吗，你看呢？" }
            };

        var met = t.Meetings.FirstOrDefault(m => m.AtEntry == t.Head.Key && m.Witness != null);
        if (met?.Witness is not { } source || source.Id != met.Input || met.Input == owner.UserEventId) return null;
        lock (_experienceLock)
        {
            string q = owner.ReviewCurrentText;
            if (!ConversationReadAllowed(q, cfg, owner.IsAutonomousImpulse)) return null;
            using var mention = ForWorkIn(owner);
            using var native = BeginNativeDialogueRequest(q, !owner.IsAutonomousImpulse, cfg);
            if (!WitnessCurrent(source, t.Head, cfg)) return null;
            var unit = CurrentLogicalMessageCatalog().FindByEvent(met.Input);
            var denied = SuppressedExperienceIds();
            if (unit == null || unit.SessionId != met.Session || !unit.Members.All(m =>
                IsConversationRecord(m) && IsRequestHistoryRecordAllowed(m, denied))) return null;
            var dated = WithSource(source) with
            {
                Origin = met.Input, OriginRequest = met.Request, OriginSession = met.Session, WrittenAt = met.At
            };
            string words = unit.Text;
            int end = Math.Min(600, words.Length);
            if (end > 0 && char.IsHighSurrogate(words[end - 1])) end--;
            return new FutureView(t, dated, "after_talk", met, prev)
            {
                Witness = source,
                Later = new { 收到时间 = unit.Timestamp.ToLocalTime(), 来源 = UtteranceAttribution.ArchiveSpeaker(unit),
                    内容 = words.Substring(0, end), 后面还有 = end < words.Length }
            };
        }
    }
}
