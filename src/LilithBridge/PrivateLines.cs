using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Source deletion and snapshot writes share the memory lock. No store
    // calls under the session list lock. An unrelated settlement must never
    // write back an entry removed by a successful delete command.
    private SessionState? _selfLines;
    private bool _readOnlySelfLines = true;

    internal void OpenSelfLines(SessionState state, bool persisted, string room)
    {
        lock (_experienceLock)
        {
            _selfLines = state;
            if (!persisted) return;
            var lines = PersistedSelfDraftStore.LoadLines(_root, this, room);
            _readOnlySelfLines = lines == null;
            if (lines != null)
                foreach (var line in lines) state.KeepLine(line);
        }
    }

    internal bool SaveSelfLines(SessionState state)
    {
        lock (_experienceLock)
            return ReferenceEquals(_selfLines, state) && !_readOnlySelfLines
                && PersistedSelfDraftStore.SaveAll(_root, state.LinesToSave());
    }

    internal string KeepReflectionLine(SessionState state, SessionState.PrivateLine idea, string room, bool persisted)
    {
        lock (_experienceLock)
        {
            if (PrivateLineSourceGuard.Evaluate(idea, this, room).Validity != PrivateLineValidity.Valid)
                return "source_not_available";
            state.KeepLine(idea);
            return persisted && !SaveSelfLines(state) ? "held_session_only" : "held";
        }
    }
}

internal sealed partial class SessionState
{
    // The list is in order of last handling. A slot is a one-turn capability,
    // even when empty. Background additions never revoke a turn in progress.
    internal sealed record LineSlot(PrivateLine? Value)
    {
        internal bool Dispatched { get; set; }
        internal bool Available => !Dispatched && Value is { WaitForPlayer: false };
    }

    private readonly List<LineSlot> _lines = new();
    private LineSlot _lineSlot = new(null);
    internal LineSlot CurrentLineSlot { get { lock (_lines) return _lineSlot; } }
    internal LineSlot[] PrivateLines { get { lock (_lines) return _lines.ToArray(); } }
    internal bool HasQuietLine { get { lock (_lines) return _lines.Any(x => x.Available && x.Value?.When == "quiet"); } }

    internal void KeepLine(PrivateLine line)
    {
        lock (_lines) _lines.Add(new(line));
    }

    internal LineSlot BindLine(LineSlot? selected)
    {
        lock (_lines)
        {
            int i = _lines.FindIndex(x => ReferenceEquals(x, selected));
            _lineSlot = new(i >= 0 && _lines[i].Available ? _lines[i].Value : null);
            if (_lineSlot.Value != null) _lines[i] = _lineSlot;
            return _lineSlot;
        }
    }

    internal bool ReplaceLine(LineSlot expected, PrivateLine? updated)
    {
        lock (_lines)
        {
            if (!ReferenceEquals(expected, _lineSlot)) return false;
            _lines.RemoveAll(x => ReferenceEquals(x, expected));
            _lineSlot = new(updated);
            if (updated != null) _lines.Add(_lineSlot);
            return true;
        }
    }

    internal bool DropLines(Predicate<LineSlot> matches)
    {
        lock (_lines)
        {
            if (_lineSlot.Value != null && matches(_lineSlot)) _lineSlot = new(null);
            return _lines.RemoveAll(matches) > 0;
        }
    }

    // Share the current opening, not every future opening. Already due items
    // coalesce. A later appointment or retry cannot have spent its chance yet.
    // Preserve the exact in-flight value for read_kept and transfer to a page.
    internal bool SpendQuietOpening(LineSlot offered, LineSlot? unread, DateTimeOffset now, int cooldown)
    {
        lock (_lines)
        {
            if (!ReferenceEquals(offered, _lineSlot)) return false;
            if (unread != null)
            {
                if (offered.Value != null || !unread.Available || unread.Value?.When != "quiet"
                    || !_lines.Any(x => ReferenceEquals(x, unread))) return false;
            }
            else
            {
                if (!offered.Available || offered.Value?.When != "quiet") return false;
                _lines.RemoveAll(x => ReferenceEquals(x, offered));
            }
            for (int i = 0; i < _lines.Count; i++)
                if (_lines[i].Value is { When: "quiet", WaitForPlayer: false } other && other.Due(now))
                    _lines[i] = new(other with { WaitForPlayer = true });
            if (cooldown > 0) KeepOpeningFloor(offered, now.AddSeconds(cooldown));
            if (unread == null)
            {
                offered.Dispatched = true;
                _lines.Add(offered);
            }
            return true;
        }
    }

    // A reply clears long renewal delays, but the live transport keeps
    // its ordinary cooldown. Persist that minimum even behind a longer
    // reservation. Do not change the chosen time or the retry deadline.
    internal bool KeepOpeningFloor(LineSlot offered, DateTimeOffset floor)
    {
        lock (_lines)
        {
            if (!ReferenceEquals(offered, _lineSlot)) return false;
            bool changed = false;
            for (int i = 0; i < _lines.Count; i++)
            {
                var slot = _lines[i];
                if (ReferenceEquals(slot, offered) || !slot.Available || slot.Value is not { When: "quiet" } line
                    || line.NotBeforeUtc == null && line.RetryAfterUtc == null
                    || line.NotBeforeUtc >= floor || line.RetryAfterUtc >= floor || line.OpeningAfterUtc >= floor) continue;
                _lines[i] = new(line with { OpeningAfterUtc = floor.ToUniversalTime() });
                changed = true;
            }
            return changed;
        }
    }

    // Continuations share one pace in silence. Existing reservations keep
    // their dates. Only a new continuation joins behind the latest transport
    // interval. A personal "tomorrow" never makes another wait until tomorrow.
    internal Renewal ReserveRenewal(DateTimeOffset now, int ordinaryCooldown)
    {
        int depth = 1;
        var start = now;
        lock (_lines)
        {
            foreach (var slot in _lines)
            {
                if (slot.Value is not { WaitForPlayer: false, Pace: { } prior }) continue;
                depth = Math.Max(depth, Math.Min(5, prior.Count + 1));
                if (prior.EarliestUtc > start) start = prior.EarliestUtc;
            }
        }
        // The per-kind clock is process-local. Preserve its normal floor too,
        // otherwise a restart just after the first renewal grants a fast visit.
        double spacing = Math.Max(Math.Max(30, ordinaryCooldown), BridgeController.RenewalDelaySeconds(depth));
        return new Renewal(depth, start.AddSeconds(spacing));
    }

    internal bool ResumeLines()
    {
        bool changed = false;
        lock (_lines)
        {
            for (int i = 0; i < _lines.Count; i++)
            {
                var old = _lines[i];
                if (old.Available && old.Value!.Pace == null) continue;
                _lines[i] = new(old.Value! with { WaitForPlayer = false, Pace = null });
                if (ReferenceEquals(old, _lineSlot)) _lineSlot = new(null);
                changed = true;
            }
        }
        return changed;
    }

    internal PrivateLine[] LinesToSave()
    {
        lock (_lines)
            return _lines.Select(x => x.Dispatched ? x.Value! with { WaitForPlayer = true } : x.Value!).ToArray();
    }

    private void ResetPrivateLines()
    {
        lock (_lines)
        {
            _lines.Clear();
            _lineSlot = new(null);
        }
    }
}
