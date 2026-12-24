namespace LilithBridge;

internal enum EnterSource { Unowned, Up, Modified, OpeningTap, Intercepted, Win32, Unity }

// A single edge owns either opening or submission, even if UI ownership
// changes or a slow frame outlasts the guard. Only a sampled release rearms it.
internal sealed class SubmitEnterGate
{
    private bool _down;
    private bool _composing;
    internal float ReopenAfter { get; private set; } = float.NegativeInfinity;

    internal void Submitted(float now)
    {
        _down = true;
        ReopenAfter = now + .25f;
    }

    internal bool ReadSignal(EnterSource source, bool composing, bool listening, float now)
    {
        // An IME may clear its composition in the very frame that confirms it.
        bool confirmation = composing || _composing;
        _composing = composing;
        if (source == EnterSource.Unowned)
        {
            // An active draft must not consume a press begun in another app.
            // No polling outside the owned window is necessary.
            if (listening) _down = true;
            return false;
        }
        bool eligible = source != EnterSource.Modified && !confirmation
            && !(source == EnterSource.OpeningTap && listening);
        return Read(source != EnterSource.Up, eligible, listening, now);
    }

    internal bool Read(bool down, bool focused, bool listening, float now)
    {
        // Losing the keyboard (or holding a modifier) isn't evidence of key-up.
        if (!focused)
        {
            if (down) _down = true;
            return false;
        }
        bool edge = down && !_down;
        _down = down;
        return edge && (listening || now >= ReopenAfter);
    }
}
