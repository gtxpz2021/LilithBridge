using System;
using UnityEngine;

namespace LilithBridge;

internal static class MicroReactionDirector
{
    private static float _nextAllowedAt;
    private static bool _initialized;
    private static readonly System.Random Rng = new();

    public static void Tick(SessionState state, float now, BridgeConfig config)
    {
        try
        {
            if (!_initialized)
            {
                _initialized = true;
                _nextAllowedAt = now + Math.Max(6f, config.MicroGestureCooldownSeconds * 0.45f);
            }
            if (!config.MicroGesturesEnabled)
                return;
            if (BridgeController.Instance?.IsNativeBusyForActions() == true
                || BridgeController.Instance?.HasRecentSensoryAction(38.0) == true
                || ActionExecutor.HasRecentAction(now, 32.0f))
                return;
            if (state.MomentListening
                || state.MomentAboutToSpeak
                || state.NativeDialogueActive
                || state.PlayerOptionsShowing
                || state.BusyOrAwaitingResponse
                || state.Native.IsInteracting
                || state.Native.IsDragging)
                return;
            if (now < _nextAllowedAt)
                return;
            if (NativePoseGate.IsPoseBlocked)
                return;
            if (NativeStateInspector.IsNativeQuietForMod())
                return;
            if (NativeWindowPeekDirector.IsSuppressed)
                return;
            if (HasRecentEvent(state, SceneEventKind.DialogueEnd, TimeSpan.FromSeconds(20)))
                return;
            if (Rng.NextDouble() > config.MicroReactionRandomChance)
            {
                // Advance _nextAllowedAt on a missed roll so 60fps Update() does not turn
                // a small per-window probability into a guaranteed 1-second trigger.
                _nextAllowedAt = now + Math.Max(14f, config.MicroGestureCooldownSeconds * 0.50f);
                return;
            }

            if (!TryPickAction(state, out LilithActionType? action, out string reason))
            {
                _nextAllowedAt = now + Math.Max(6f, config.MicroGestureCooldownSeconds * 0.55f);
                return;
            }

            CharacterController? controller = UnityEngine.Object.FindObjectOfType<CharacterController>(true);
            if (controller == null || !action.HasValue)
                return;
            if (!ActionCapability.IsPoseSafe(action.Value, state)
                || (action.Value != LilithActionType.ScreenPeek && !ActionExecutor.HasNativeAnimation(action.Value)))
            {
                NativeEventLog.Trace("micro.capability_skip", "mod", "lilith",
                    action.Value.ToString(), "not usable for current pose/clothing");
                _nextAllowedAt = now + Math.Max(6f, config.MicroGestureCooldownSeconds * 0.55f);
                return;
            }
            if (action.Value == LilithActionType.ScreenPeek)
            {
                if (!NativeWindowPeekDirector.TryPeek(controller, reason))
                {
                    if (!ActionExecutor.HasNativeAnimation(LilithActionType.ScreenPeek))
                    {
                        _nextAllowedAt = now + Math.Max(6f, config.MicroGestureCooldownSeconds * 0.55f);
                        return;
                    }
                    controller.PlayLilithAction(LilithActionType.ScreenPeek, true);
                    ActionExecutor.RecordNativeAction(LilithActionType.ScreenPeek);
                }
                else
                {
                    ActionExecutor.RecordNativeAction(LilithActionType.ScreenPeek);
                }
            }
            else
            {
                controller.PlayLilithAction(action.Value, true);
                ActionExecutor.RecordNativeAction(action.Value);
            }
            NativeEventLog.Trace("micro.reaction", "mod", "lilith",
                action.Value.ToString(), reason);
            float cooldown = NextCooldown(config);
            if (string.Equals(reason, "idle_attention", StringComparison.Ordinal))
                cooldown = Math.Max(48f, cooldown * 1.35f);
            _nextAllowedAt = now + cooldown;
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("micro.reaction_error", "mod", "lilith", error.Message);
        }
    }

    private static bool TryPickAction(
        SessionState state,
        out LilithActionType? action,
        out string reason)
    {
        action = null;
        reason = "";

        if (HasRecentEvent(state, SceneEventKind.AppForeground, TimeSpan.FromSeconds(8)))
        {
            action = Rng.NextDouble() < 0.6
                ? LilithActionType.ScreenPeek
                : (state.Native.IsSit ? LilithActionType.Turnhead : LilithActionType.LookAround);
            reason = "app_changed";
            return true;
        }
        if (state.PlayerRecentlyReturned)
        {
            action = Rng.NextDouble() < 0.65
                ? LilithActionType.LazyWave
                : LilithActionType.Greet;
            reason = "player_returned";
            state.PlayerRecentlyReturned = false;
            return true;
        }
        if (state.TimePhase == TimePhase.LateNight)
        {
            action = LilithActionType.Blink;
            reason = "late_night";
            return true;
        }
        if (state.TimePhase == TimePhase.Morning)
        {
            action = LilithActionType.Stretch;
            reason = "morning";
            return true;
        }
        if (state.Mood == MoodKind.Shy)
        {
            action = LilithActionType.Blink;
            reason = "shy";
            return true;
        }

        if (state.Native.IsSit)
        {
            action = Rng.Next(3) switch
            {
                0 => LilithActionType.Turnhead,
                1 => LilithActionType.ShakeLeg,
                _ => LilithActionType.Blink
            };
        }
        else
        {
            action = Rng.Next(4) switch
            {
                0 => LilithActionType.UpLeft,
                1 => LilithActionType.LookAround,
                2 => LilithActionType.Confuse,
                _ => LilithActionType.Blink
            };
        }
        reason = "idle_attention";
        return true;
    }

    private static float NextCooldown(BridgeConfig config)
    {
        float baseSeconds = Math.Max(8f, config.MicroGestureCooldownSeconds);
        return baseSeconds * (0.75f + (float)Rng.NextDouble() * 0.75f);
    }

    private static bool HasRecentEvent(
        SessionState state,
        SceneEventKind kind,
        TimeSpan window)
    {
        for (int i = state.RecentEvents.Count - 1; i >= 0; i--)
        {
            LilithSceneEvent sceneEvent = state.RecentEvents[i];
            if (sceneEvent.Kind == kind)
                return DateTimeOffset.UtcNow - sceneEvent.Timestamp <= window;
        }
        return false;
    }
}
