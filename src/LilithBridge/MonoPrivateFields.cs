// Reflection access to game-private instance fields that must NOT be publicized
// on the Mono runtime.
//
// Runtime finding (runtime-probe, bepinex5-pubB2): publicizing non-serialized
// instance fields on game MonoBehaviours corrupts Unity serialization before
// Awake (e.g. LilithStateManager._isDrag -> "level0 corrupted", 0x80000003),
// even when the patcher adds [NonSerialized]. Instance methods, static members
// and internal types publicize safely. Therefore the Mono publicizer only
// publicizes methods/properties/types, and the 11 private fields below are read
// through cached FieldInfo instead. The compiled assembly contains no member
// references to these fields (only string names).
//
// This helper is MONO-only; the IL2CPP build keeps the original direct access
// (interop exposes these fields as properties).
#if MONO
using System;
using System.Collections.Generic;
using System.Reflection;

namespace LilithBridge
{
    internal static class MonoPrivateFields
    {
        // CharacterInteractionHandler
        internal const string IsPressed = "_isPressed";
        internal const string IsDragging = "_isDragging";
        internal const string PressHit = "_pressHit";

        // DialogueBubbleUI
        internal const string DialogueText = "_dialogueText";
        internal const string IsShowing = "_isShowing";
        internal const string Typewriter = "_typewriter";

        // PlayerLineController
        internal const string Buttons = "_buttons";
        internal const string Texts = "_texts";

        // MusicPlayerController
        internal const string Shown = "_shown";
        internal const string TrackNameText = "_trackNameText";

        private const BindingFlags InstanceFlags =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly object Gate = new();
        private static readonly Dictionary<string, FieldInfo?> Cache = new(StringComparer.Ordinal);

        private static FieldInfo? Resolve(Type type, string name)
        {
            string key = type.FullName + "::" + name;
            lock (Gate)
            {
                if (Cache.TryGetValue(key, out FieldInfo? cached)) return cached;
                FieldInfo? found = null;
                for (Type? current = type; current != null; current = current.BaseType)
                {
                    found = current.GetField(name, InstanceFlags);
                    if (found != null) break;
                }
                Cache[key] = found;
                return found;
            }
        }

        // Resolves the field on the runtime type of the instance, so the same
        // field name on different game types (e.g. _isShowing on DialogueBubbleUI
        // and PlayerLineController) resolves independently.
        internal static T Get<T>(object? instance, string name)
        {
            if (instance == null) return default!;
            FieldInfo? field = Resolve(instance.GetType(), name);
            if (field == null) return default!;
            try
            {
                object? value = field.GetValue(instance);
                if (value is T typed) return typed;
                return default!;
            }
            catch
            {
                return default!;
            }
        }

        internal static bool TryGet<T>(object? instance, string name, out T value)
        {
            if (instance != null)
            {
                FieldInfo? field = Resolve(instance.GetType(), name);
                if (field != null)
                {
                    try
                    {
                        object? raw = field.GetValue(instance);
                        if (raw is T typed) { value = typed; return true; }
                    }
                    catch { }
                }
            }
            value = default!;
            return false;
        }

        internal static void Set<T>(object? instance, string name, T value)
        {
            if (instance == null) return;
            FieldInfo? field = Resolve(instance.GetType(), name);
            if (field == null || field.IsInitOnly || field.IsLiteral) return;
            try { field.SetValue(instance, value); } catch { }
        }
    }
}
#endif
