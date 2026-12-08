using System;
using System.Text.Json;

namespace LilithBridge;

internal enum AmbushPollStatus
{
    None,
    Deferred,
    DroppedByFocusOrBusy,
    Ready
}

internal sealed record PendingAmbush(float FireAt, string NoteToSelf, int OriginalDelaySeconds, bool DeferredOnce);

internal sealed record AmbushScheduleResult(bool Scheduled, string Status, string Reason, int ClampedDelaySeconds, bool OverwrotePrevious);

internal sealed record AmbushPollResult(AmbushPollStatus Status, string NoteToSelf = "", float NextFireAt = -1f);

/// <summary>
/// Single-slot short-delay temporal ambush ("伏笔") scheduler.
/// Guarantees:
/// 1. Global single slot (newer schedule overwrites older pending slot);
/// 2. Hard delay clamp to [90..600] seconds and note_to_self to [1..80] chars;
/// 3. Immediate burn-on-player-speech/typing/interaction;
/// 4. No chained self-ambush within the same idle period (until player interacts again);
/// 5. Respects high_focus / sleeping / native story with at most one +120s deferral, then silent drop.
/// </summary>
internal sealed class AmbushScheduler
{
    public const int MinDelaySeconds = 90;
    public const int MaxDelaySeconds = 600;
    public const int MaxNoteChars = 80;
    public const float FocusDeferralSeconds = 120f;

    private PendingAmbush? _pending;
    private bool _firedSinceLastPlayerActivity;

    public PendingAmbush? Pending => _pending;
    public bool HasPending => _pending != null;
    public bool FiredSinceLastPlayerActivity => _firedSinceLastPlayerActivity;

    public static bool TryParseArguments(string json, out int delaySeconds, out string noteToSelf, out string error)
    {
        delaySeconds = 0;
        noteToSelf = "";
        error = "";
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException)
        {
            error = "arguments were not valid JSON";
            return false;
        }
        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "arguments must be an object";
                return false;
            }
            if (!root.TryGetProperty("delay_seconds", out JsonElement delayEl)
                || delayEl.ValueKind != JsonValueKind.Number
                || !delayEl.TryGetInt32(out int rawDelay))
            {
                error = "delay_seconds integer is required";
                return false;
            }
            if (!root.TryGetProperty("note_to_self", out JsonElement noteEl)
                || noteEl.ValueKind != JsonValueKind.String)
            {
                error = "note_to_self string is required";
                return false;
            }
            string cleaned = MemoryStore.Clean(noteEl.GetString() ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (cleaned.Length == 0)
            {
                error = "note_to_self cannot be empty";
                return false;
            }
            if (cleaned.Length > MaxNoteChars)
                cleaned = cleaned[..MaxNoteChars].TrimEnd();

            delaySeconds = Math.Clamp(rawDelay, MinDelaySeconds, MaxDelaySeconds);
            noteToSelf = cleaned;
            return true;
        }
    }

    public AmbushScheduleResult TrySchedule(int delaySeconds, string noteToSelf, float now, bool isFromAutonomousImpulse = false)
    {
        string cleaned = MemoryStore.Clean(noteToSelf ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (cleaned.Length == 0)
            return new AmbushScheduleResult(false, "invalid_arguments", "note_to_self_empty", 0, false);
        if (cleaned.Length > MaxNoteChars)
            cleaned = cleaned[..MaxNoteChars].TrimEnd();

        // Anti-nesting / anti-chain guard: never allow an ambush or idle impulse to self-chain
        // a second ambush before the player interacts again.
        if (isFromAutonomousImpulse || _firedSinceLastPlayerActivity)
        {
            return new AmbushScheduleResult(
                false,
                "blocked",
                "ambush_chain_blocked_until_player_interacts",
                0,
                false);
        }

        int clamped = Math.Clamp(delaySeconds, MinDelaySeconds, MaxDelaySeconds);
        bool overwrote = _pending != null;
        _pending = new PendingAmbush(now + clamped, cleaned, clamped, DeferredOnce: false);
        return new AmbushScheduleResult(true, "scheduled", "", clamped, overwrote);
    }

    /// <summary>
    /// Called immediately when the player opens input, types/submits a message, clicks an option,
    /// or interacts directly with Lilith. Burns any pending stale ambush and re-arms the idle budget.
    /// </summary>
    public bool BurnForPlayerActivity(bool resetIdleChainGuard = true)
    {
        bool hadPending = _pending != null;
        _pending = null;
        if (resetIdleChainGuard)
            _firedSinceLastPlayerActivity = false;
        return hadPending;
    }

    public AmbushPollResult Poll(float now, bool isHighFocus, bool isSleeping, bool isNativeStoryActive, bool isBusy)
    {
        if (_pending is not { } current)
            return new AmbushPollResult(AmbushPollStatus.None);
        if (now < current.FireAt)
            return new AmbushPollResult(AmbushPollStatus.None);

        if (isHighFocus || isSleeping || isNativeStoryActive || isBusy)
        {
            if (!current.DeferredOnce)
            {
                float nextAt = now + FocusDeferralSeconds;
                _pending = current with { FireAt = nextAt, DeferredOnce = true };
                return new AmbushPollResult(AmbushPollStatus.Deferred, current.NoteToSelf, nextAt);
            }
            _pending = null;
            return new AmbushPollResult(AmbushPollStatus.DroppedByFocusOrBusy, current.NoteToSelf);
        }

        _pending = null;
        _firedSinceLastPlayerActivity = true;
        return new AmbushPollResult(AmbushPollStatus.Ready, current.NoteToSelf);
    }
}

internal static class AmbushPrompt
{
    public const string AntiNaggingContract =
        "【互动成本自负 · 严禁催账】这次起念完全由你自己决定是否发声：你可以直接返回 {\"text\":\"\"}（静默 pass，继续安静陪着他），"
        + "也可以留一句不打扰的纸条，或者顺着自己的怪念头自然说一句、丢一个轻量二选一选项（present_choices）。"
        + "严禁质问或催促玩家（例如绝不准说“你怎么不说话了”“刚才的话还没说完”“怎么不理我”）。";

    public static string BuildAmbushContext(string noteToSelf)
    {
        return "[你几分钟前悄悄留给自己的小伏笔到点了]\n"
            + "你当时记下的念头：「" + noteToSelf + "」\n"
            + "此刻对方在刚才这段时间里没有新发言。若现在回过味来觉得没必要打扰，或者气氛已经变了，直接静默返回 {\"text\":\"\"} 就好。\n"
            + AntiNaggingContract;
    }

    public static string BuildMidSessionLingerReason(double quietSeconds)
    {
        int mins = Math.Max(1, (int)Math.Round(quietSeconds / 60.0));
        return $"你们刚才聊过一阵，之后安静待在一起约 {mins} 分钟（玩家仍在电脑旁且未处于高专注拦截态）。"
            + "这只是安静共处的客观间隙，不代表他忘了你或有话没说完。\n"
            + AntiNaggingContract;
    }
}
