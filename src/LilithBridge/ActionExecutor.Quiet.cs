using System;
using System.Reflection;

namespace LilithBridge;

internal static partial class ActionExecutor
{
    // Use the existing small body gestures. No pose changes, hide/vanish,
    // idle aliases, props, window interaction or fallback action.
    internal static bool IsQuietGesture(LilithActionType action) =>
        ActionCapability.IsExposed(action) && !ActionCapability.IsPoseTransition(action)
        && (LieSafeActions.Contains(action) || HasAmbientWaitingAnimation(action))
        && action is not (LilithActionType.Blink or LilithActionType.Snap);

    internal static bool HasQuietMapping(GestureMenu menu, LilithActionType action, string expected)
    {
        var pose = menu.Pose switch
        {
            "lying_down" => LilithPoseState.Lie,
            "sitting" => LilithPoseState.Sit,
            _ => LilithPoseState.Stand
        };
        return menu.Pose is "lying_down" or "sitting" or "idle_or_standing"
            && Enum.TryParse<LilithClothingState>(menu.Clothing, true, out var outfit)
            && LilithAnimName.TryGetAnimationName(pose, outfit, action, out string name) && name == expected
            && LilithAnimName.TryGetAnimationName(pose, outfit, LilithActionType.Idle, out string idle) && name != idle;
    }

    internal static string SubmitQuietGesture(GestureMenu menu, LilithActionType action, string animation, Action entering)
    {
#if MONO
        if (NativeBusyNow() || PendingSteps.Count != 0 || DeferredExecutions.Count != 0 || ShouldSkipReplay(action))
            return "busy_or_recent";
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var controller = UnityEngine.Object.FindObjectOfType<CharacterController>(true);
        if (controller == null) return "no_controller";
        // Both the actor and the track must be the ones owned by this controller.
        var state = typeof(CharacterController).GetField("_lilithStateManager", members)?.GetValue(controller) as LilithStateManager;
        if (state == null || !state.gameObject.activeInHierarchy
            || !controller.gameObject.activeInHierarchy) return "no_controller";
        if (state.IsSleep || controller.IsSleep || state.IsDrag || state.IsInteracting || state.IsStateMachineLocked
            || state.IsLyingWakeTransitionPlaying || state.IsAnyActionAnimPlaying || state.IsSofaSit) return "native_busy";
        var current = state.GetCurrentState();
        var pose = state.IsLieDown ? LilithPoseState.Lie : state.IsSit ? LilithPoseState.Sit : LilithPoseState.Stand;
        var clothing = state.ClothingState;
        if (!string.Equals(menu.Clothing, clothing.ToString(), StringComparison.OrdinalIgnoreCase)
            || !(pose == LilithPoseState.Lie && current is LilithLieState && menu.Pose == "lying_down"
                || pose == LilithPoseState.Sit && current is LilithSitState && menu.Pose == "sitting"
                || pose == LilithPoseState.Stand && current is LilithIdleState && menu.Pose == "idle_or_standing"))
            return "pose_changed";
        if (!state.TryResolveActionAnim(pose, action, out string live) || live != animation
            || !state.TryResolveActionAnim(pose, LilithActionType.Idle, out string idle) || animation == idle)
            return "live_mapping_unavailable";
        var tracks = state.SkeletonAnimation?.AnimationState;
        var rig = typeof(CharacterController).GetProperty("SkeletonAnimationInternal", members);
        if (tracks == null || rig == null || !ReferenceEquals(rig.GetValue(controller), state.SkeletonAnimation)) return "no_controller";
        bool SamePose() => state != null && controller != null && controller.gameObject.activeInHierarchy
            && state.gameObject.activeInHierarchy && ReferenceEquals(tracks, state.SkeletonAnimation?.AnimationState)
            && ReferenceEquals(rig.GetValue(controller), state.SkeletonAnimation)
            && ReferenceEquals(current, state.GetCurrentState()) && !state.IsSleep && !controller.IsSleep
            && !state.IsDrag && !state.IsInteracting && !state.IsLyingWakeTransitionPlaying && !state.IsSofaSit
            && state.ClothingState == clothing && state.IsLieDown == (pose == LilithPoseState.Lie)
            && state.IsSit == (pose == LilithPoseState.Sit);
        // PlayLilithAction ignores lying poses. The pose-specific helpers call
        // PlayActionSEOrVoice. PlayAnimation uses the native main track and
        // skin synchronization without those sound or transition paths.
        var result = PlayQuietTrack(tracks, idle, animation, (name, loop) => controller.PlayAnimation(name, loop, 0),
            SamePose, state.MarkOneShotActionAnimWindow, entering);
        if (result == "submitted") RecordNativeAction(action);
        return result;
#else
        return "unsupported_runtime";
#endif
    }

#if MONO
    // Only this track may return to its original loop. No timer, delayed
    // attempt, global listener, pose write or second action on interruption.
    internal static string PlayQuietTrack(Spine.AnimationState tracks, string idle, string animation,
        Func<string, bool, Spine.TrackEntry?> play, Func<bool> samePose, Action<float> mark, Action entering)
    {
        var before = tracks.GetCurrent(0);
        if (before == null || !before.Loop || before.Next != null || before.MixingFrom != null
            || before.Animation?.Name != idle || !samePose()) return "not_idle";
        entering();
        var entry = play(animation, false);
        if (entry == null) return "declined";
        if (!ReferenceEquals(entry, tracks.GetCurrent(0)) || entry.Animation?.Name != animation)
            return "unconfirmed";
        // Same completion ownership check as PlayLieAnim, plus pose, clothing
        // and pending successor. Spine clears this subscription on disposal.
        entry.Complete += completed =>
        {
            try
            {
                if (!ReferenceEquals(entry, completed) || !ReferenceEquals(entry, tracks.GetCurrent(0))
                    || entry.Next != null || !samePose()) return;
                var restored = play(idle, true);
                if (restored != null && ReferenceEquals(restored, tracks.GetCurrent(0)) && restored.Loop
                    && restored.Animation?.Name == idle) return;
            }
            catch { }
            NativeEventLog.Trace("action.quiet_restore_unconfirmed", "mod", "system", "idle restoration not confirmed");
        };
        // The game's own one-shot busy interval, measured from this animation,
        // not a scheduled callback to put the character back into a pose.
        mark(entry.Animation.Duration);
        return "submitted";
    }
#endif
}
