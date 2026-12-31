using System;
using System.Collections.Generic;

namespace LilithBridge;

// Only the system's display text is retained here. Never hold an operation
// object, its target, its removed texts or the player's original command.
internal sealed class MemoryReceiptPresentation
{
    private readonly Queue<(string Text, double Seconds)> _pending = new();
    private double? _lastVisible;
    private double _shown;
    private string? _saveStatus;
    private string _combined = "";

    internal bool HasPending => _pending.Count > 0;

    internal void Enqueue(UserMemoryOperationResult outcome)
    {
        _pending.Enqueue(("LilithBridge 记忆管理 · " + outcome.Notice, outcome.Succeeded ? 5d : 9d));
    }

    internal string Update(string saveStatus, bool visible, double now)
    {
        if (!HasPending) return saveStatus;
        if (!visible)
        {
            _lastVisible = null;
            return saveStatus;
        }
        if (_lastVisible.HasValue)
            _shown += Math.Max(0d, now - _lastVisible.Value);
        _lastVisible = now;
        if (_shown >= _pending.Peek().Seconds)
        {
            _pending.Dequeue();
            _shown = 0;
            _saveStatus = null;
            _combined = "";
            if (!HasPending)
            {
                _lastVisible = null;
                return saveStatus;
            }
        }
        if (_saveStatus != saveStatus)
        {
            _saveStatus = saveStatus;
            string receipt = _pending.Peek().Text;
            _combined = saveStatus.Length == 0 ? receipt : saveStatus + "\n" + receipt;
        }
        return _combined;
    }
}
