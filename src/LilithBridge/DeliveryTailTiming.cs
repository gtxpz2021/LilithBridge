using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace LilithBridge;

// Opt-in, per attempt. The response worker hands ownership to one controller
// callback through the FIFO. No wall-clock subtraction, text or authorization
// reuse. Weak identity checks cannot extend the life of either object.
internal sealed class DeliveryTailTiming
{
    private readonly long _start;
    private readonly WeakReference _owner;
    private readonly int _baseChecks;
    private readonly long _baseTicks;
    private readonly Dictionary<string, object> _points = new();
    private WeakReference? _posted;
    private long _gateTicks;
    private int _gates;
    private bool _closed;

    private DeliveryTailTiming(DialogueRequest owner, long start)
    {
        _start = start;
        _owner = new WeakReference(owner);
        (_baseChecks, _baseTicks) = owner.TraversalCounters();
    }

    internal static void Begin(ApiResult result)
    {
        try
        {
            long start = Stopwatch.GetTimestamp();
            if (result.DialogueRequest is { RequestConfig.TraceEnabled: true } owner
                && Environment.GetEnvironmentVariable("LILITHBRIDGE_DELIVERY_TIMING") == "1")
                result.Response.Tail = new DeliveryTailTiming(owner, start);
        }
        catch { /* Never affect response acceptance. */ }
    }

    private static long Micros(long ticks) => (long)(ticks * (1000000.0 / Stopwatch.Frequency));

    internal void Post(ApiResult result)
    {
        try
        {
            if (_posted != null || result.IsAfterbeat || result.IsLocalFallback
                || result.FinalPublicDraft?.Selected == true || result.Error.Length != 0)
            { _closed = true; return; }
            _posted = new WeakReference(result);
            Mark(result, "posted");
        }
        catch { _closed = true; }
    }

    internal void Mark(ApiResult result, string name)
    {
        if (_closed) return;
        try
        {
            long now = Stopwatch.GetTimestamp();
            if ((_posted != null && !ReferenceEquals(result, _posted.Target))
                || result.DialogueRequest is not { } owner || !ReferenceEquals(owner, _owner.Target)
                || _points.ContainsKey(name)) { _closed = true; return; }
            var (n, ticks) = owner.TraversalCounters();
            _points.Add(name, new {
                us = Micros(now - _start), gates = _gates, gate_us = Micros(_gateTicks),
                traversals = n - _baseChecks, traversal_us = Micros(ticks - _baseTicks)
            });
        }
        catch { _closed = true; }
    }

    internal readonly struct Gate : IDisposable
    {
        private readonly DeliveryTailTiming? _timer;
        private readonly long _begin;
        internal Gate(DeliveryTailTiming timer)
        { _timer = timer; _begin = Stopwatch.GetTimestamp(); }
        public void Dispose()
        {
            if (_timer == null) return;
            try
            {
                _timer._gateTicks += Stopwatch.GetTimestamp() - _begin;
                ++_timer._gates;
            }
            catch { _timer._closed = true; }
        }
    }

    internal Gate MeasureGate(ApiResult result)
    {
        try { if (!_closed && ReferenceEquals(result, _posted?.Target)) return new Gate(this); }
        catch { _closed = true; }
        return default;
    }

    internal void Finish(ApiResult result)
    {
        if (_closed) return;
        try
        {
            Mark(result, "chunk");
            if (_closed || result.DialogueRequest?.RequestConfig.TraceEnabled != true
                || !_points.ContainsKey("accepted") || !_points.ContainsKey("shown")
                || !_points.ContainsKey("started") || !_points.ContainsKey("received")
                || !_points.ContainsKey("queued") || !_points.ContainsKey("handoff")
                || !_points.ContainsKey("presenter") || !_points.ContainsKey("response")
                || !Guid.TryParseExact(result.RequestId,"N",out _)
                || !Guid.TryParseExact(result.Response.AttemptId,"N",out _)) return;
            var record = new { request_id = result.RequestId, attempt_id = result.Response.AttemptId, delivery_tail = _points };
            string root = DataPaths.Root();
            _ = Task.Run(() => Write(root, record));
        }
        catch { /* A missing sample is preferable to disturbing a receipt. */ }
        finally { _closed = true; }
    }

    // Separate, size-limited file. The main trace is a source for later
    // inquiries; do not evict its older records to make room for diagnostics.
    private static readonly object FileLock = new();
    private static void Write(string root, object record)
    {
        try
        {
            if (DataPaths.Root() != root || !ConfigStore.Load().TraceEnabled) return;
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record) + "\n");
            lock (FileLock)
            {
                var dir = new DirectoryInfo(Path.Combine(root, "telemetry"));
                // The ordinary log can still be buffered on the first turn.
                if (!dir.Exists) dir.Create();
                dir.Refresh();
                if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return;
                var file = new FileInfo(Path.Combine(dir.FullName, "delivery-tail-v1.jsonl"));
                if (file.Exists && ((file.Attributes & FileAttributes.ReparsePoint) != 0
                    || file.Length + bytes.Length > 1024 * 1024)) return;
                using var stream = file.Open(FileMode.Append, FileAccess.Write, FileShare.Read);
                if (stream.Length + bytes.Length <= 1024 * 1024) stream.Write(bytes, 0, bytes.Length);
            }
        }
        catch { /* No fallback to the main trace. */ }
    }
}

internal sealed partial class DialogueRequest
{
    internal (int, long) TraversalCounters()
    {
        lock (_traversalTimingLock) return (_traversalChecks, _traversalTicks);
    }
}
