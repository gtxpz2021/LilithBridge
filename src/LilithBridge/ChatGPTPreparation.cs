using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading.Tasks;

namespace LilithBridge;

// One attempt, one existing stopwatch. Consecutive deltas are exclusive, even
// on a catalog miss that consults the account twice. No credentials or payload.
internal sealed class ChatGPTPreparation
{
    internal enum Part { Initial, Account, Refresh, CatalogFetch, Request, Queue, Reflection, Dispatch, RequestLog, Handshake, Sent }
    internal enum Lane { Ordinary, B1, Explicit }

    private readonly Stopwatch _clock;
    private readonly long?[] _ms = new long?[(int)Part.Sent];
    private Part _part;
    private long _at;
    private Lane? _lane;
    private bool _closed;
    private string? _catalog;
    internal void Lookup(bool present, bool hit) => _catalog = hit ? "hit" : present ? "expired" : "cold";
    internal ChatGPTPreparation(Stopwatch clock) => _clock = clock;

    internal void Next(Part part, long? marker = null, Lane? lane = null)
    {
        // Cancellation can return while the owner callback is still queued.
        lock (_ms)
        {
            if (_closed || _part == Part.Sent) return;
            long now = marker ?? _clock.ElapsedMilliseconds;
            int i = (int)_part;
            _ms[i] = (_ms[i] ?? 0) + (now - _at);
            _at = now;
            _part = part;
            if (lane.HasValue) _lane = lane;
        }
    }

    // Keep ReflectionDispatch's existing two-argument contract. The callback
    // carries its own clock across the main-thread queue, never a global slot.
    private sealed class Handoff
    {
        internal readonly ChatGPTPreparation Timing;
        private readonly Func<Task<HttpResponseMessage>> _send;
        internal Handoff(ChatGPTPreparation timing, Func<Task<HttpResponseMessage>> send)
        { Timing = timing; _send = send; }
        internal Task<HttpResponseMessage> Invoke() => _send();
    }

    internal Func<Task<HttpResponseMessage>> Queue(Func<Task<HttpResponseMessage>> send)
    {
        Next(Part.Queue);
        return new Handoff(this, send).Invoke;
    }

    internal static void Ready(Func<Task<HttpResponseMessage>> send, Lane lane)
    {
        if (send.Target is Handoff h) h.Timing.Next(Part.Reflection, lane: lane);
    }

    internal object Snapshot()
    {
        lock (_ms)
        {
            _closed = true;
            // No synthetic zero for a missing boundary or an unfinished span.
            return new
            {
                catalog = _catalog, lane = _lane?.ToString(),
                unfinished = _part == Part.Sent ? null : _part.ToString(),
                initial_check_ms = _ms[(int)Part.Initial], account_ms = _ms[(int)Part.Account],
                refresh_ms = _ms[(int)Part.Refresh], catalog_fetch_ms = _ms[(int)Part.CatalogFetch],
                request_check_ms = _ms[(int)Part.Request],
                reflection_wait_ms = _lane.HasValue ? _ms[(int)Part.Queue] : null,
                reflection_check_ms = _ms[(int)Part.Reflection], dispatch_check_ms = _ms[(int)Part.Dispatch],
                request_log_ms = _ms[(int)Part.RequestLog]
            };
        }
    }
}
