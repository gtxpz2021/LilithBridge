using System;
using System.Threading;

namespace LilithBridge;

// A single client may transfer one idle transport to the next foreground
// request. No registration, timer or receive continuation captures an async
// request context. No payload, history, permission decision or reply is kept.
internal sealed class ChatGPTIdleSlot : IDisposable
{
    // Retire a parked connection by total age, not by conversational pauses.
    // No background model requests. Recheck the next direct request's timeout
    // before taking a loan. An in-progress turn retains its original deadline.
    private const int ServiceLimitMs = 60 * 60 * 1000;
    internal const int LifetimeMs = ServiceLimitMs - 60 * 1000;
    internal static int BorrowLimit(int timeoutSeconds) =>
        timeoutSeconds >= 3600 ? 0 : ServiceLimitMs - Math.Max(60, timeoutSeconds) * 1000;
    internal static bool Enabled => Environment.GetEnvironmentVariable("LILITHBRIDGE_CHATGPT_TURN_WS") == "1"
        && Environment.GetEnvironmentVariable("LILITHBRIDGE_CHATGPT_IDLE_WS") == "1";

    private readonly object _gate = new();
    private WeakReference? _current;
    private string? _submission;
    private Entry? _idle;
    private ChatGPTTurnSocket? _loan;
    private bool _closed, _reserved;
    // A single coarse diagnostic survives dropping the slot. Never consulted
    // for authorization, retry, connectedness, or actual route selection.
    private string _nextReason = "first";

    private sealed class Entry
    {
        internal readonly ChatGPTTurnSocket Socket;
        internal readonly WeakReference Store, Diagnostic;
        internal readonly string Session, Data, Root, Config, Request, Event, Attempt, Effort;
        internal readonly RequestSendPermission Grant;
        internal bool Delivered;
        internal Timer? Expiry;
        internal CancellationTokenRegistration Interrupted, Revoked;

        internal Entry(DialogueRequest owner, ApiResult accepted, ChatGPTTurnSocket socket)
        {
            Socket = socket;
            Store = new WeakReference(owner.ReviewStore!);
            Diagnostic = new WeakReference(accepted.Response);
            Session = owner.ReviewStore!.ReviewSessionIdentity;
            Data = owner.RequestConfig.DataDirectory;
            Root = owner.ReviewDataRoot;
            Config = owner.ReviewConfigRoot;
            Effort = owner.RequestConfig.OpenAIReasoningEffort;
            Grant = owner.RequestConfig.SendPermission!;
            Request = owner.Id;
            Event = owner.UserEventId;
            Attempt = accepted.Response.AttemptId;
        }

        internal bool SameScope(DialogueRequest owner) =>
            ReferenceEquals(owner.ReviewStore, Store.Target) && owner.ReviewStore?.ReviewSessionIdentity == Session
            && (owner.ReviewSessionIdentity.Length == 0 || owner.ReviewSessionIdentity == Session)
            && owner.RequestConfig.OpenAIReasoningEffort == Effort
            && Data.Length != 0 && owner.RequestConfig.DataDirectory == Data
            && owner.ReviewDataRoot == Root && owner.ReviewConfigRoot == Config
            && ReferenceEquals(owner.RequestConfig.SendPermission, Grant) && Grant.Allowed && !owner.IsCancelled;

        internal void Detach()
        {
            Expiry?.Dispose();
            Interrupted.Dispose();
            Revoked.Dispose();
        }
    }

    // Called under _gate. Neither token callback takes this lock. In particular,
    // a late timer cannot close a connection which has already changed hands.
    private void Drop()
    {
        var retiring = _idle;
        _idle = null;
        _reserved = false;
        retiring?.Detach();
        retiring?.Socket.Dispose();
    }

    private void Clear()
    {
        Drop();
        _current = null;
        _submission = null;
        _loan?.Dispose();
        _loan = null;
    }

    internal void Reset()
    {
        lock (_gate)
        {
            if (_idle != null || _current != null || _submission != null) _nextReason = "interrupted";
            Clear();
        }
    }
    public void Dispose() { lock (_gate) { _closed = true; Clear(); } }

    // Covers commands and interrupted preparations that never reach SendAsync.
    internal void Submitted(string? userEvent)
    {
        lock (_gate)
        {
            if (_idle?.Delivered != true || _submission != null || _reserved || string.IsNullOrEmpty(userEvent))
            {
                if (_idle != null) _nextReason = _idle.Delivered ? "interrupted" : "not_delivered";
                Clear();
                return;
            }
            _submission = userEvent;
        }
    }

    internal void Advance(DialogueRequest? owner)
    {
        lock (_gate)
        {
            if (_closed || owner == null || !Enabled || owner.IsCancelled) { Clear(); return; }
            var last = _idle;
            bool adjacent = last != null && last.Delivered && !_reserved
                && last.Request != owner.Id && last.Event != owner.UserEventId
                && (_submission == null || owner.UserEventId == _submission)
                && last.SameScope(owner);
            if (!adjacent)
            {
                if (last != null) _nextReason = last.Delivered ? "scope_changed" : "not_delivered";
                Clear();
            }
            _submission = null;
            _current = new WeakReference(owner);
            _reserved = adjacent;
        }
    }

    internal bool Current(DialogueRequest owner)
    {
        lock (_gate) return ReferenceEquals(_current?.Target, owner);
    }

    internal void Offer(DialogueRequest owner, ApiResult accepted, ChatGPTTurnSocket socket)
    {
        // Any failure in this optional handoff only forfeits the connection.
        lock (_gate)
        {
            if (ReferenceEquals(_loan, socket)) _loan = null;
            if (_closed || !Current(owner) || !Enabled || _idle != null || owner.IsCancelled
                || owner.RequestConfig.SendPermission?.Allowed != true) { socket.Dispose(); return; }
            try
            {
                using var suppression = ExecutionContext.SuppressFlow();
                if (!socket.WatchIdle())
                {
                    _nextReason = socket.AgeMs >= LifetimeMs ? "expired" : socket.IdLimit ? "id_limit" : !socket.ClockReady ? "clock_unavailable" : "not_offered";
                    socket.Dispose();
                    return;
                }
                var entry = _idle = new Entry(owner, accepted, socket);
                entry.Interrupted = owner.Token.Register(socket.Dispose);
                entry.Revoked = entry.Grant.Token.Register(socket.Dispose);
                entry.Expiry = new Timer(Expire, entry, Math.Max(1, LifetimeMs - socket.AgeMs), Timeout.Infinite);
            }
            catch { Drop(); socket.Dispose(); }
        }
    }

    private void Expire(object state)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_idle, state)) return;
            int remaining = LifetimeMs - _idle!.Socket.AgeMs;
            if (remaining <= 0) { _nextReason = "expired"; Drop(); }
            else _idle.Expiry!.Change(remaining, Timeout.Infinite);
        }
    }

    internal void Delivered(ApiResult reply, string outcome)
    {
        lock (_gate)
        {
            if (_idle is not { Delivered: false } e || reply.DialogueRequest is not { } owner
                || !Current(owner)) return;
            if (outcome != "completed" || !owner.DeliveryCompleted || !Enabled || !e.SameScope(owner)
                || reply.IsAfterbeat || reply.IsProactiveTurn || reply.IsLocalFallback || reply.Error.Length != 0
                || reply.RequestId != e.Request || reply.SourceUserEventId != e.Event
                || !ReferenceEquals(reply.Response, e.Diagnostic.Target)
                || reply.Response.AttemptId != e.Attempt || reply.Response.Outcome != "accepted"
                || reply.Delivery is not { IsFullyDelivered: true, UnknownChunks: 0 } d
                || d.RequestId != e.Request || d.AttemptId != e.Attempt || d.UserEventId != e.Event
                || d.DeliveredText.Length == 0 || d.DeliveredText != reply.DeliveredText
                || owner.HttpAttempts != 1 || e.Socket.AgeMs >= LifetimeMs)
            { _nextReason = e.Socket.AgeMs >= LifetimeMs ? "expired" : "not_delivered"; Drop(); return; }
            // The normal next player submit cancels and disposes even a fully
            // delivered owner. Explicit interruptions call Reset separately.
            e.Interrupted.Dispose();
            e.Interrupted = default;
            if (owner.IsCancelled) { _nextReason = "interrupted"; Drop(); return; }
            e.Delivered = true;
        }
    }

    internal ChatGPTTurnSocket? Take(DialogueRequest owner, string accessToken, SocketPacket frame)
    {
        lock (_gate)
        {
            frame.IdleRoute = "new";
            if (!Current(owner)) { frame.IdleReason = "interrupted"; return null; }
            frame.IdleReason = _nextReason;
            _nextReason = "not_offered";
            if (!_reserved || _idle is not { Delivered: true } e) return null;
            // Safe to choose a fresh connection here only. No request has been
            // marked or sent and the existing final source gates still follow.
            frame.IdleMs = e.Socket.IdleMs;
            bool inScope = Enabled && e.SameScope(owner);
            e.Socket.BorrowBeforeMs = BorrowLimit(owner.RequestConfig.OpenAIRequestTimeoutSeconds);
            if (!inScope || !e.Socket.CanBorrow(accessToken, owner.RequestConfig.ChatGPTBinding))
            {
                frame.IdleRoute = "discarded_new";
                frame.IdleReason = !inScope ? "scope_changed" : e.Socket.AgeMs >= LifetimeMs ? "expired"
                    : e.Socket.AgeMs >= e.Socket.BorrowBeforeMs ? "budget" : "unavailable";
                Drop();
                return null;
            }
            e.Detach();
            _idle = null;
            _reserved = false;
            frame.IdleRoute = "borrowed";
            frame.IdleReason = "borrowed";
            return _loan = e.Socket;
        }
    }

    internal void Release(ChatGPTTurnSocket? socket)
    {
        lock (_gate) if (ReferenceEquals(_loan, socket)) _loan = null;
    }
}
