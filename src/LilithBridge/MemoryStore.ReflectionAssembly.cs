using System;
using System.Diagnostics;
using System.Threading;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Receipt opens and generated locators are not, by themselves, new
    // reflection opportunities. Keep their read revision separate from cadence.
    private long _reflectionReceiptRevision;

    // Ordinary preparation only. Never used inside dispatch, recovery, a
    // transport retry or a result commit. A single worker owns this short-
    // lived read and the matching scope. No monitor survives an await.
    internal sealed class ReflectionAssembly
    {
        private readonly MemoryStore _store;
        private readonly ReflectionPreparation _owner;
        private readonly Stopwatch _clock = new();
        private bool _locked;
        private double _start, _wait, _held, _max;
        private int _slices;
        private (long Sources, long Receipts) _version;
        private (long, long) Version => (_store.ContextMutationStamp, Interlocked.Read(ref _store._reflectionReceiptRevision));
        internal bool Changed { get; private set; }
        private sealed class ChangedDuringRead : Exception { }

        internal ReflectionAssembly(MemoryStore store, ReflectionPreparation owner)
        {
            _store = store;
            _owner = owner;
        }

        private void Check()
        {
            _owner.Token.ThrowIfCancellationRequested();
            if (_version != Version) throw new ChangedDuringRead();
        }

        internal void Enter()
        {
            _owner.Token.ThrowIfCancellationRequested();
            double waiting = _clock.Elapsed.TotalMilliseconds;
            Monitor.Enter(_store._experienceLock, ref _locked);
            _start = _clock.Elapsed.TotalMilliseconds;
            _wait += _start - waiting;
            if (_slices++ == 0) _version = Version;
            Check();
        }
        internal void Leave()
        {
            double elapsed = _clock.Elapsed.TotalMilliseconds - _start;
            Monitor.Exit(_store._experienceLock);
            _locked = false;
            _held += elapsed;
            _max = Math.Max(_max, elapsed);
        }
        internal void Yield()
        {
            Check();
            // Give queued foreground readers a turn without sleeping under
            // the monitor. Cheap adjacent sections can stay together.
            if (_clock.Elapsed.TotalMilliseconds - _start < 2) return;
            Leave();
            Thread.Yield();
            Enter();
        }

        internal ReflectionRequestSnapshot? Read(ReflectionPendingIntent[]? intents, ReflectionRequestOrigin? origin,
            long serial, bool requested)
        {
            _clock.Start();
            try
            {
                Enter();
                var request = _store.CaptureReflectionRequestLocked(_owner.Window, _owner.SemanticResult, _owner, intents, this);
                Check();
                if (request == null) return null;
                if (intents is { Length: > 0 } || requested)
                {
                    Yield();
                    request = intents is { Length: > 0 } ? _store.BindReflectionPurposes(request, intents)
                        : _store.BindReflectionRequestOrigin(request, origin, serial, requested);
                    Check();
                }
                return request;
            }
            catch (ChangedDuringRead) { Changed = true; return null; }
            finally
            {
                if (_locked) Leave();
                _clock.Stop();
            }
        }

        internal string Timing() => FormattableString.Invariant(
            $";assembly_worker_ms={_clock.Elapsed.TotalMilliseconds:F3};lock_wait_ms={_wait:F3};lock_held_ms={_held:F3};lock_max_ms={_max:F3};lock_slices={_slices};unlocked_ms={Math.Max(0,_clock.Elapsed.TotalMilliseconds-_wait-_held):F3}");
    }
}
