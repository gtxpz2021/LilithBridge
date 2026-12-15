using UnityEngine;

namespace LilithBridge;

internal static partial class ActionExecutor
{
    private sealed class WaitingAnimationLease
    {
#if MONO
        // Managed reference identity replaces the IL2CPP native pointer identity.
        internal readonly object State;
#else
        internal readonly IntPtr State;
#endif
        internal readonly Spine.TrackEntry Entry;
        internal readonly LilithActionType Action;
        internal bool Expired;
        private Spine.AnimationState.TrackEntryDelegate? _ended;
#if MONO
        internal WaitingAnimationLease(object state, Spine.TrackEntry entry, LilithActionType action)
#else
        internal WaitingAnimationLease(IntPtr state, Spine.TrackEntry entry, LilithActionType action)
#endif
        {
            State = state; Entry = entry; Action = action;
            try
            {
#if MONO
                // Mono game delegates are ordinary managed delegates.
                _ended = new Spine.AnimationState.TrackEntryDelegate(_ => Expired = true);
                entry.Interrupt += _ended; entry.End += _ended; entry.Dispose += _ended;
#else
                _ended = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Spine.AnimationState.TrackEntryDelegate>(
                    (Action<Spine.TrackEntry>)(_ => Expired = true));
                entry.add_Interrupt(_ended); entry.add_End(_ended); entry.add_Dispose(_ended);
#endif
            }
            catch { Expired = true; Detach(); }
        }
        internal void Detach()
        {
            var ended = _ended; _ended = null;
            if (ended == null) return;
#if MONO
            try { Entry.Interrupt -= ended; } catch { }
            try { Entry.End -= ended; } catch { }
            try { Entry.Dispose -= ended; } catch { }
#else
            try { Entry.remove_Interrupt(ended); } catch { }
            try { Entry.remove_End(ended); } catch { }
            try { Entry.remove_Dispose(ended); } catch { }
#endif
        }
    }
    private static WaitingAnimationLease? _waitingLease;

    // PlayAction reserves an action-state request. Another PlayAction(Idle)
    // may be rejected while IsActionAnimationPlaying remains true. Program
    // waiting gestures belong to the native ambient-animation path instead.
    private static bool TryBeginAmbientWaiting(CharacterController controller, LilithActionType action)
    {
        _waitingLease?.Detach(); _waitingLease = null;
        if (!HasAmbientWaitingAnimation(action) || controller.IsActionAnimationPlaying) return false;
        var state = UnityEngine.Object.FindObjectOfType<LilithStateManager>(true);
        var animation = state?.SkeletonAnimation?.AnimationState;
        if (state == null || animation == null) return false;
        if (state.IsSleep || state.IsLieDown || state.IsSofaSit || state.IsSit) return false;
        if (!CanPlayStandingIdleAnimation(state, action)) return false;
        var before = animation.GetCurrent(0);
        var priorAction = controller.ActionType;
        if (!NativeIdleAnimation.TryPlay(controller, action)) return false;
        var after = animation.GetCurrent(0);
        if (after == null || controller.ActionType != action || controller.IsActionAnimationPlaying
#if MONO
            || (before != null && ReferenceEquals(before, after) && priorAction == action)) return false;
        _waitingLease = new(state, after, action);
#else
            || before?.Pointer == after.Pointer && priorAction == action) return false;
        _waitingLease = new(state.Pointer, after, action);
#endif
        return true;
    }

    internal static bool CanPlayStandingIdleAnimation(LilithStateManager state, LilithActionType action)
    {
        try
        {
            if (!LilithAnimName.TryGetAnimationName(LilithPoseState.Stand, state.ClothingState, action, out string animName)
                || string.IsNullOrWhiteSpace(animName))
                return false;
            return state.HasAnimation(animName);
        }
        catch
        {
            return false;
        }
    }

    private static void EndAmbientWaiting(CharacterController controller)
    {
        var lease = _waitingLease; _waitingLease = null;
        if (lease == null) return;
        bool expired = lease.Expired;
        lease.Detach();
        if (expired) return;
        var state = UnityEngine.Object.FindObjectOfType<LilithStateManager>(true);
        var current = state?.SkeletonAnimation?.AnimationState?.GetCurrent(0);
        // Lifecycle invalidation also prevents a pooled/reused TrackEntry from
        // making an older wait appear to own a later native animation.
#if MONO
        if (state == null || !ReferenceEquals(state, lease.State) || !ReferenceEquals(current, lease.Entry)
#else
        if (state == null || state.Pointer != lease.State || current?.Pointer != lease.Entry.Pointer
#endif
            || controller.ActionType != lease.Action || controller.IsActionAnimationPlaying
            || NativePoseGate.IsPoseBlocked) return;
        NativeIdleAnimation.TryPlay(controller, LilithActionType.Idle);
    }
}
