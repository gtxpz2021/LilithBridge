using System;
using System.IO;
using System.Linq;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

internal sealed partial class BridgeController
{
    // Ordinary dialogue, a reflection, and an interval of her own can all
    // become a beginning. A private thread doesn't reserve a timed
    // draft slot, add a wake-up or require that anyone be interrupted.
    [HideFromIl2Cpp]
    private bool FutureEnabled(DialogueRequest owner) => MemoryStore.ThreadsEnabled(owner.RequestConfig)
            && MemoryStore.ThreadsEnabled(_config) && owner.ReviewStore == _memory
            && !MemorySemantics.DeclinesArchiveRecall(owner.ReviewCurrentText)
            && (!owner.IsAutonomousImpulse || owner.ScopedParticipationRead);

    [HideFromIl2Cpp]
    private string PrepareFuture(DialogueRequest owner, string room)
    {
        owner.FutureAvailable = FutureEnabled(owner);
        if (!owner.FutureAvailable) return "";
        var store = _memory;
        try
        {
            if (!store.HasFutureLeaves()) return "";
            // A match is an invitation, not an opened page. Keep its identity
            // for a blank lookup. A named search may select another page.
            owner.SeekFuture = (query, question) =>
            {
                if (query.Length == 0 && owner.SuggestedPage is { } suggestion)
                    return owner.CanSeekFuture && owner.ViewPermitted?.Invoke(suggestion) == true ? suggestion : null;
                return store.SeekFutureLeaf(owner, query, question, room);
            };
            owner.ViewPermitted = page =>
            {
                using var reading = store.BeginMentionRequest(owner.ReviewCurrentText, !owner.IsAutonomousImpulse);
                return ReferenceEquals(_memory, store) && store.FutureCurrent(page, _config, room);
            };
            var view = owner.Future ?? store.PickFuture(owner,
                owner.IsAutonomousImpulse ? _sensoryClient?.RecentMusicChange(_config) ?? "" : "", room);
            if (view == null)
            {
                if (owner.AfterThisTurn?.Head.OffersPage != true) return "";
                if (!owner.CanSeekFuture || !owner.CanStartReviewRead)
                {
                    // An unavailable tool must not spend the one-time cue.
                    owner.AfterThisTurn = null;
                    return "";
                }
                if (owner.AfterThisTurn.Head.FirstLook)
                {
                    // A refresh can have replaced an ordinary suggestion.
                    // The sender's blank lookup must resolve to this page.
                    owner.SuggestedPage = null;
                    return "";
                }
                return "\n[私下] 这句话可能碰上你想等的场合。想翻那一页，可用 review_context 的 "
                    + (owner.RequestConfig.ReviewContextSlimSchema ? "my_pages" : "mode=read、source_refs=[\"my_pages\"]") + "，不填 query。";
            }
            if (!owner.ViewPermitted(view)) return "";
            // Once taken, the first look travels with this request. An
            // ordinary context refresh must not append the same page again.
            if (view is { Via: "unfold_now", Thread.Head.FirstLook: true }) return "";
            // Only fold ordinary topic matches where the reader is available.
            // A deliberate one-time experiment or a later look back is unchanged.
            if (view.Via == "current" && owner.NativeTools && owner.CanSeekFuture && owner.CanStartReviewRead)
            {
                owner.SuggestedPage = view;
                return "\n[私下] 可能有一页沾边。review_context 的 "
                    + (owner.RequestConfig.ReviewContextSlimSchema ? "my_pages" : "mode=read、source_refs=[\"my_pages\"]")
                    + " 不填 query 翻这一页，填了可另找。";
            }
            owner.TakeFuture(view);
            static string Written(FutureEntry leaf) => leaf.Line.WrittenAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                + "　" + ReviewContext.Serialize(leaf.Line.Text);
            var thread = view.Thread;
            string note = view.Via switch
            {
                "after" => "你在 " + view.Meeting!.At.ToLocalTime().ToString("MM-dd HH:mm")
                    + " 那轮见过这页，后来对方还有话。你当时究竟怎么答的、后来怎么样，可以自己回去看。",
                "try_once" => "你想过有机会就这样试一次。碰巧今天合适吗？",
                "try_back" => "上次你见到了这页。那一回自己到底怎么接的、对方下一句说了什么，三句话都在 draft_context。",
                "touches" => "刚才又有一串动作。这页提到你试过的听法，眼前的间隔在 #moments 里。",
                "music" => "刚才的播放变化让程序找到了这一页。",
                _ => "你曾给自己留了一页，眼下也许沾边。"
            };
            string prior = "";
            if (view.IncludePrevious)
            {
                var earlier = thread.Leaves[thread.Leaves.Length - 2];
                prior = "\n先前　" + Written(earlier)
                    + (earlier.Occasion == thread.Head.Occasion ? "" : "　那时想试在 " + ReviewContext.Serialize(earlier.Occasion));
            }
            var method = view.Via == "try_once" ? owner.ReadingAtHand?.Offer(owner) : null;
            return "\n[私下] " + note + " 当时想再看它的场合是 " + ReviewContext.Serialize(thread.Head.Occasion)
                + "。" + prior + "\n" + Written(thread.Head) + "\n现在怎么想、还想不想试，都随你。"
                + (method == null ? "" : "\n当时留的读法　" + ReviewContext.Serialize(method))
                + (view.Via != "try_back" && owner.CanReadDraftConversation ? "可从 review_context 的 draft_context 回到那次交谈。" : "");
        }
        catch (Exception e)
        {
            NativeEventLog.Trace("continuity.thread", "mod", "system", "unavailable", e.GetType().Name);
            return "";
        }
    }

    [HideFromIl2Cpp]
    private bool SettleFuture(DialogueRequest owner, ApiResult result)
    {
        var staged = owner.StagedLine;
        bool toBook = staged != null && staged.When != DialogueRequest.AfterReply && MemoryStore.IsNewThread(staged);
        _memory.AcknowledgeFutureFailure(owner);
        if (owner.FutureSettled || !toBook && owner.Future == null && owner.AfterThisTurn==null) return toBook;
        owner.FutureSettled = true;
        void Report(string status, string reason)
        {
            if (toBook && reason.Length != 0 && owner.ReviewStore == _memory) _memory.ReportFutureFailure(reason);
            NativeEventLog.Trace("continuity.thread", "mod", "system", status,
                "via=" + (owner.Future?.Via ?? "new") + ";private=" + owner.IsAutonomousImpulse
                + ";stage=settlement;request=" + result.RequestId + ";reason=" + (reason.Length == 0 ? "ok" : reason));
        }
        if (!owner.FutureAvailable || owner.ReviewStore != _memory)
        {
            Report("not_kept", "owner_unavailable");
            return toBook;
        }
        try
        {
            using var mention = _memory.BeginMentionRequest(owner.ReviewCurrentText, !owner.IsAutonomousImpulse);
            if (owner.FuturePermission?.Invoke() == false)
            {
                Report("not_kept", "page_permission_changed");
                return toBook;
            }
            if(owner.AfterThisTurn!=null)
                _memory.MarkAfterTurn(owner,result.RequestId,_config,_roomSandbox?.RootPath ?? Path.Combine(DataPaths.Root(),"LilithRoom"));
            if(!toBook && owner.Future==null)return false;
            var moving = toBook && owner.Future == null ? owner.LineAtStart : null;
            if (moving?.Value != null && (!ReferenceEquals(moving, _sessionState.CurrentLineSlot)
                || !moving.Dispatched || !owner.CanDeferQuiet || !FutureEnabled(owner)
                || owner.PrivateLinePermission?.Invoke() != true || !_config.ProactiveScopedReadEnabled
                || ReviewContextModes.Normalize(_config.ReviewContextMode) != ReviewContextModes.OnDemand))
            {
                Report("not_kept", "quiet_slot_changed");
                return true;
            }
            string status = _memory.RecordFuture(owner, staged, result.RequestId, _config,
                _roomSandbox?.RootPath ?? Path.Combine(DataPaths.Root(), "LilithRoom"));
            // The book is durable first. A failed write leaves the consumed
            // opportunity and the original slot intact.
            if (status == "opened" && moving?.Value != null && _sessionState.ReplaceLine(moving, null)
                && _config.PersistedSelfDraftEnabled)
                _memory.SaveSelfLines(_sessionState);
            Report(status, status == "not_kept" && owner.FutureFailureReason.Length == 0 ? "commit_failed" : owner.FutureFailureReason);
        }
        catch (Exception e)
        {
            Report("not_kept", e.GetType().Name);
        }
        return toBook;
    }
}
