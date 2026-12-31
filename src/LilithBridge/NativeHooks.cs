using System;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
using HarmonyLib;

namespace LilithBridge;

#if MONO
// Mono game signatures use managed collections/delegates; IL2CPP interop used
// the generated Il2CppSystem equivalents.
using StringOptions = System.Collections.Generic.IReadOnlyList<string>;
using EntryOptions = System.Collections.Generic.IReadOnlyList<PlayerLineEntry>;
using ButtonTextFunc = System.Func<int, string>;
#else
using StringOptions = Il2CppSystem.Collections.Generic.IReadOnlyList<string>;
using EntryOptions = Il2CppSystem.Collections.Generic.IReadOnlyList<PlayerLineEntry>;
using ButtonTextFunc = Il2CppSystem.Func<int, string>;
#endif

/// <summary>
/// Observes the original player-line UI and shields native mouse polling only
/// while our input hit area or modal UI owns it. Normal native interactions,
/// dialogue bubbles, animations and voice keep their original path.
/// </summary>
internal static class NativeHooks
{
    private sealed record InstalledHook(MethodBase Target, MethodInfo Hook, string Phase);
    private static readonly object RegistrationLock=new();
    private static readonly Dictionary<string,InstalledHook[]> Registrations=new(StringComparer.Ordinal);
    internal static IReadOnlyList<Type> PatchClasses => typeof(NativeHooks).GetNestedTypes(BindingFlags.Public|BindingFlags.NonPublic)
        .Where(t=>t.GetCustomAttributes(typeof(HarmonyPatch),false).Length>0).OrderBy(t=>t.FullName,StringComparer.Ordinal).ToArray();
    private static InstalledHook[] Installed(string owner)=>Harmony.GetAllPatchedMethods().SelectMany(target=>
    {
        var info=Harmony.GetPatchInfo(target);if(info==null)return Array.Empty<InstalledHook>();
        return info.Prefixes.Select(x=>(Patch:x,Phase:"prefix")).Concat(info.Postfixes.Select(x=>(Patch:x,Phase:"postfix")))
            .Concat(info.Finalizers.Select(x=>(Patch:x,Phase:"finalizer")))
            .Where(x=>x.Patch.owner==owner&&x.Patch.PatchMethod.DeclaringType?.DeclaringType==typeof(NativeHooks))
            .Select(x=>new InstalledHook(target,x.Patch.PatchMethod,x.Phase));
    }).ToArray();
    internal sealed record RegistrationPlan(string OwnerId, IReadOnlyList<PatchClassProcessor> Processors);

    internal static RegistrationPlan Prepare(Harmony harmony)
    {
        var types = PatchClasses;
        foreach (var type in types)
        {
            MethodInfo? targetProvider = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .SingleOrDefault(m => m.GetCustomAttributes(typeof(HarmonyTargetMethods), false).Length > 0);
            if (targetProvider != null)
            {
                var targets = ((IEnumerable<MethodBase>?)targetProvider.Invoke(null, null))?.ToArray();
                if (targets == null || targets.Length == 0 || targets.Any(t => t == null))
                    throw new MissingMethodException("Native hook target set is empty: " + type.Name);
            }
            else
            {
                var attributes = type.GetCustomAttributes(typeof(HarmonyPatch), false).Cast<HarmonyPatch>();
                var info = HarmonyMethod.Merge(attributes.Select(a => a.info).ToList());
                if (info.declaringType == null || info.methodName == null
                    || AccessTools.Method(info.declaringType, info.methodName, info.argumentTypes) == null)
                    throw new MissingMethodException("Native hook target unavailable: " + type.Name);
            }
            // Resolve callback signature types before any owner patches are active.
            foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                _ = method.ReturnType;
                foreach (var parameter in method.GetParameters()) _ = parameter.ParameterType;
            }
        }
        return new RegistrationPlan(harmony.Id, types.Select(harmony.CreateClassProcessor).ToArray());
    }

    internal static void ForgetRegistration(string owner)
    {
        lock (RegistrationLock) Registrations.Remove(owner);
    }

    // Plugin.Load and the isolated registration test use this exact entry, not PatchAll on the shell type.
    internal static IReadOnlyList<MethodBase> Apply(Harmony harmony) => Apply(harmony, Prepare(harmony));

    internal static IReadOnlyList<MethodBase> Apply(Harmony harmony, RegistrationPlan plan)
    {
        if (plan.OwnerId != harmony.Id) throw new InvalidOperationException("Native hook plan owner mismatch");
        lock(RegistrationLock)
        {
            var installed=Installed(harmony.Id);
            if(Registrations.TryGetValue(harmony.Id,out var previous)&&installed.Length==previous.Length
                &&new HashSet<InstalledHook>(previous).SetEquals(installed))return installed.Select(x=>x.Target).Distinct().ToArray();
            if(installed.Length>0)throw new InvalidOperationException("Native hook registration is partial or externally changed; refusing duplicate installation");
            foreach(var processor in plan.Processors) processor.Patch();
            installed=Installed(harmony.Id);Registrations[harmony.Id]=installed;
            return installed.Select(x=>x.Target).Distinct().ToArray();
        }
    }

#if !MONO
    private static readonly object OptionLock = new();
    private static StringOptions? _textOptions;
    private static EntryOptions? _entryOptions;
    private static readonly List<string> ButtonTexts = new();
#endif
    private static float _snackMenuPoseHoldUntil = -1f;

    internal static bool IsSnackMenuPoseHoldActive =>
        UnityEngine.Time.unscaledTime < _snackMenuPoseHoldUntil;

    internal static void ClearSnackMenuPoseHold()
    {
        _snackMenuPoseHoldUntil = -1f;
    }

    [HarmonyPatch(typeof(CharacterInteractionHandler), "HandleHookChatRequest")]
    private static class DoubleClickPoseWakePatch
    {
        private static bool Prefix()
        {
            if (BridgeController.Instance?.BlocksNativePointerInput == true) return false;
            if (NativePoseGate.IsPoseBlocked)
                NativePoseGate.WakeForInput();
            return true;
        }
    }

    // The native interaction handler polls mouse state instead of UI raycasts.
    // Scope this gate to our input hit area/menu and the modal history window.
    [HarmonyPatch(typeof(CharacterInteractionHandler), "Update")]
    private static class NativeUiPointerShieldPatch
    {
        private static bool Prefix(CharacterInteractionHandler __instance)
        {
            if (BridgeController.Instance?.BlocksNativePointerInput != true) return true;
#if MONO
            // Private game fields stay private at runtime (publicizing fields on
            // MonoBehaviours corrupts Unity serialization); read them via cached
            // FieldInfo so the compiled assembly has no field member refs.
            bool pressed = MonoPrivateFields.Get<bool>(__instance, MonoPrivateFields.IsPressed);
            bool dragging = MonoPrivateFields.Get<bool>(__instance, MonoPrivateFields.IsDragging);
            if (pressed || dragging) __instance.CancelCurrentInteraction();
#else
            if (__instance._isPressed || __instance._isDragging) __instance.CancelCurrentInteraction();
#endif
            return false;
        }
    }

    [HarmonyPatch(typeof(CharacterInteractionHandler), "HandleMouseDown")]
    private static class CharacterClickFocusPatch
    {
        private static void Postfix(CharacterInteractionHandler __instance)
        {
            try
            {
#if MONO
                bool pressed = MonoPrivateFields.Get<bool>(__instance, MonoPrivateFields.IsPressed);
                bool pressHit = MonoPrivateFields.Get<UnityEngine.RaycastHit2D>(__instance, MonoPrivateFields.PressHit);
                if (__instance != null && (pressed || pressHit))
#else
                if (__instance != null && (__instance._isPressed || __instance._pressHit))
#endif
                    BridgeController.Instance?.NotifyCharacterPress();
            }
            catch
            {
                // Optional focus lease tracking must never affect native clicks.
            }
        }
    }

    [HarmonyPatch(typeof(FileStashRunner), "OnDropped")]
    private static class FileDropToChatPatch
    {
        private static bool Prefix(FileDropReceiver.DropEvent __0)
        {
            try
            {
                var bridge = BridgeController.Instance;
#if MONO
                // FileDropReceiver.DropEvent is a struct in the Mono game build.
                if (bridge == null)
#else
                if (bridge == null || __0 == null)
#endif
                    return true;
                if (!bridge.IsInputListening && StashWindow.IsOpen)
                    return true;

                var extracted = new List<string>();
                var rawPaths = __0.Paths;
                if (rawPaths != null)
                {
                    int count = TryGetCount(rawPaths);
                    if (count > 0)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            string? item = TryGetListItem(rawPaths, i) as string
                                ?? TryGetListItem(rawPaths, i)?.ToString();
                            if (!string.IsNullOrWhiteSpace(item))
                                extracted.Add(item.Trim());
                        }
                    }
                    else if (rawPaths is System.Collections.IEnumerable enumerable)
                    {
                        foreach (object? obj in enumerable)
                        {
                            string? item = obj as string ?? obj?.ToString();
                            if (!string.IsNullOrWhiteSpace(item))
                                extracted.Add(item.Trim());
                        }
                    }
                }

                if (extracted.Count > 0 && bridge.TryHandleWindowFileDrop(extracted))
                    return false;
            }
            catch (Exception error)
            {
                NativeEventLog.Trace("chat.attachment.drop_hook_error", "mod", "system", error.Message);
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerLineController), nameof(PlayerLineController.Show))]
    private static class RootMenuPatch
    {
        private static void Prefix()
        {
            ClearSnackMenuPoseHold();
        }

#if !MONO
        private static void Postfix()
        {
            LogRootMenuShown();
        }
#endif
    }

    [HarmonyPatch(typeof(PlayerLineController), nameof(PlayerLineController.ShowMemoPanelMenu))]
    private static class MemoMenuPatch
    {
        private static void Prefix()
        {
            ClearSnackMenuPoseHold();
            BridgeController.Instance?.OnNativeMenuAction(
                "memo",
                "original memo panel opened",
                "native=true");
        }
    }

    [HarmonyPatch(typeof(PlayerLineController), nameof(PlayerLineController.ShowSnackTimeMenu))]
    private static class SnackMenuPatch
    {
        private static void Prefix()
        {
            _snackMenuPoseHoldUntil = UnityEngine.Time.unscaledTime + 600f;
            BridgeController.Instance?.OnNativeMenuAction(
                "snacktime",
                "original snack-time menu opened",
                "native=true");
        }

        private static void Postfix()
        {
            try
            {
                bool served = DialogueManager.instance?.HasServedSnackTimeToday() ?? false;
                NativeEventLog.Trace("native.snacktime.open", "game", "player",
                    "original snack-time menu opened",
                    "served_today=" + served);
            }
            catch
            {
                // The snack-time diagnostic is optional.
            }
        }
    }

    [HarmonyPatch(typeof(PlayerLineController), "IsSnackTimeAvailable")]
    private static class SnackAvailabilityPatch
    {
        private static void Postfix(ref bool __result)
        {
            NativeEventLog.Trace("native.snacktime.available", "game", "system",
                __result ? "snack-time entry is available" : "snack-time entry is hidden",
                "native_condition=true");
        }
    }

    [HarmonyPatch(typeof(DialogueManager), nameof(DialogueManager.MarkSnackTimeServedToday))]
    private static class SnackServedPatch
    {
        private static void Postfix()
        {
            NativeEventLog.Trace("native.snacktime.served", "game", "system",
                "original snack-time was marked as served today",
                "native_condition=true");
        }
    }

    [HarmonyPatch(typeof(PlayerLineController), nameof(PlayerLineController.ShowMemoriesMenu))]
    private static class MemoriesMenuPatch
    {
        private static void Prefix()
        {
            ClearSnackMenuPoseHold();
            BridgeController.Instance?.OnNativeMenuAction(
                "memories",
                "original memories panel opened",
                "native=true");
        }
    }

    [HarmonyPatch(typeof(NoteInbox), nameof(NoteInbox.MarkAllRead))]
    private static class NoteInboxMarkAllReadPatch
    {
        private static void Postfix()
        {
            BridgeController.Instance?.OnNativePaperInboxOpened("note_inbox.mark_all_read");
        }
    }

    [HarmonyPatch(typeof(NoteViewerWindow), nameof(NoteViewerWindow.TryShowUnread))]
    private static class NoteViewerShowUnreadPatch
    {
        private static void Postfix(bool __result)
        {
            if (__result)
                BridgeController.Instance?.OnNativePaperInboxOpened("note_viewer.unread");
        }
    }

    [HarmonyPatch(typeof(NoteViewerWindow), nameof(NoteViewerWindow.TryShowAll))]
    private static class NoteViewerShowAllPatch
    {
        private static void Postfix(bool __result)
        {
            if (__result)
                BridgeController.Instance?.OnNativePaperInboxOpened("note_viewer.all");
        }
    }

    [HarmonyPatch(typeof(DialogueManager), nameof(DialogueManager.StartDialogueByTrigger))]
    private static class NotePoolFailurePatch
    {
        // One Harmony boundary owns both rejection and its fallback receipt;
        // correctness must not depend on ordering two independent prefixes.
        private static bool Prefix(DialogueTriggerType triggerType, out bool __state)
        {
            bool allowed = AISpeechNativeGate.Prefix(triggerType);
            __state = !allowed;
            return allowed;
        }
        private static void Postfix(ref bool __result, DialogueTriggerType triggerType, bool __state)
        {
            if (__state) return; // A protection rejection is not a failed note pool.
            if (__result || (int)triggerType != 35)
                return;
            try
            {
                MethodInfo? find = typeof(DialogueManager).GetMethod(
                    "FindMatchingNodeByWeight",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                object? node = find?.Invoke(DialogueManager.instance, new object[] { triggerType });
                if (node != null)
                    return;
            }
            catch
            {
                // If the exact pool check cannot be read, fall back to the hook.
            }
            BridgeController.Instance?.OnNativeWriteNoteFailure();
        }
    }

    private static class AISpeechNativeGate
    {
        internal static bool Prefix(DialogueTriggerType triggerType)
        {
            if (!RejectNewNativeTrigger(triggerType))
                return true;

            try
            {
                NativeEventLog.Trace(
                    "native.dialogue.suppressed",
                    "mod",
                    "system",
                    triggerType.ToString(),
                    "AI conversation or tail owns the start boundary; trigger discarded");
            }
            catch
            {
                // Diagnostics must never break the conversation.
            }
            return false;
        }
    }

#if MONO
    private static bool IsAiOption(PlayerLineController controller) =>
        LilithChoiceDirector.IsAiSelection(controller,
            MonoPrivateFields.Get<Action<int>?>(controller, "_customSelectCallback"));

    // Read the mounted slots, preserving blank positions for click indices. A request
    // can be deferred or cancelled, and the controller can reorder or trim its entries.
    private static string[] MountedLabels(PlayerLineController controller)
    {
        if (!MonoPrivateFields.Get<bool>(controller, MonoPrivateFields.IsShowing) || IsAiOption(controller))
            return Array.Empty<string>();
        var buttons = MonoPrivateFields.Get<List<UnityEngine.UI.Button>?>(controller, MonoPrivateFields.Buttons);
        var texts = MonoPrivateFields.Get<List<TMPro.TextMeshProUGUI>?>(controller, MonoPrivateFields.Texts);
        if (buttons == null || texts == null) return Array.Empty<string>();
        var labels = new string[Math.Min(buttons.Count, texts.Count)];
        for (int i = 0; i < labels.Length; i++)
            if (buttons[i] != null && buttons[i].gameObject.activeInHierarchy && texts[i] != null)
                labels[i] = texts[i].text?.Trim() ?? "";
        return labels;
    }

    [HarmonyPatch(typeof(PlayerLineController), "ShowCanvas")]
    private static class MountedOptionsPatch
    {
        private static void Postfix(PlayerLineController __instance)
        {
            try
            {
                var labels = MountedLabels(__instance).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
                if (labels.Length == 0
                    || !MonoPrivateFields.TryGet<bool>(__instance, "_isCustomMode", out bool custom)
                    || !MonoPrivateFields.TryGet<bool>(__instance, "_isEntrySelectMode", out bool entry)) return;
                if (custom || entry) LogShownOptions("text", labels);
                else LogRootMenuShown(labels);
            }
            catch { /* Observation must not affect the native menu. */ }
        }
    }

    // Direct children replace the current page in place, without ShowCanvas.
    [HarmonyPatch(typeof(PlayerLineController), "TryShowDirectChildren")]
    private static class DirectChildrenPatch
    {
        private static void Postfix(PlayerLineController __instance, bool __result)
        {
            if (!__result) return;
            try { LogShownOptions("text", MountedLabels(__instance)); }
            catch { /* The native click must still complete. */ }
        }
    }
#else
    [HarmonyPatch(typeof(PlayerLineController), nameof(PlayerLineController.ShowOptions))]
    private static class StringOptionsPatch
    {
        private static void Prefix(StringOptions options) => SetTextOptions(options);
    }

    [HarmonyPatch(typeof(PlayerLineController), nameof(PlayerLineController.ShowEntryOptions))]
    private static class EntryOptionsPatch
    {
        private static void Prefix(EntryOptions entries)
        {
            SetEntryOptions(entries);
        }
    }

    [HarmonyPatch(typeof(PlayerLineController), "SetEntryContents")]
    private static class EntryContentsPatch
    {
        private static void Prefix(EntryOptions entries)
        {
            SetEntryOptions(entries);
        }
    }

    [HarmonyPatch(typeof(PlayerLineController), "SetButtonContents")]
    private static class ButtonContentsPatch
    {
        private static void Prefix(PlayerLineController __instance, int showCount, ButtonTextFunc getText)
        {
            SetButtonTexts(showCount, getText);
        }
    }
#endif

    [HarmonyPatch(typeof(PlayerLineController), nameof(PlayerLineController.OnButtonClicked))]
    private static class ButtonClickedPatch
    {
        private static void Prefix(PlayerLineController __instance, int index)
        {
            _choiceEntryId = 0;
            _choiceIndex = -1;
            _choiceText="";
            _choiceActive = false;
#if MONO
            try
            {
                var labels = MountedLabels(__instance);
                if (index < 0 || index >= labels.Length || string.IsNullOrWhiteSpace(labels[index])) return;
                if (!MonoPrivateFields.TryGet<bool>(__instance, "_isCustomMode", out bool custom)) return;
                if (custom) _choiceIndex = index;
                else
                {
                    var entries = MonoPrivateFields.Get<EntryOptions?>(__instance, "_currentEntries");
                    if (entries == null || index >= entries.Count || entries[index] == null) return;
                    _choiceEntryId = entries[index].id;
                    if (_choiceEntryId <= 0) return;
                }
                _choiceText = labels[index];
                _choiceActive = true;
            }
            catch { /* An unreadable slot cannot authorize a handoff. */ }
#else
            if (LilithChoiceDirector.IsAiChoiceActiveStatic) return;
            _choiceActive = true;
            try
            {
                lock (OptionLock)
                {
                    if (index < 0) return;
                    if (_entryOptions != null && index < TryGetCount(_entryOptions))
                        _choiceEntryId = (TryGetListItem(_entryOptions, index) as PlayerLineEntry)?.id ?? 0;
                    else if (_textOptions != null && index < TryGetCount(_textOptions))
                        _choiceIndex = index;
                    else
                    {
                        var roots = PlayerLineController.GetMenuEligibleRootEntries();
                        if (index < TryGetCount(roots) && ButtonTexts.Count == TryGetCount(roots)
                            && ResolveSelectedText(index) == TryGetEntryText(roots, index)?.Trim())
                            _choiceEntryId = (TryGetListItem(roots, index) as PlayerLineEntry)?.id ?? 0;
                        else if (ButtonTexts.Count > 0 && index < ButtonTexts.Count
                            && !string.IsNullOrWhiteSpace(ResolveSelectedText(index)))
                            _choiceIndex = index;
                    }
                }
            }
            catch { _choiceEntryId = 0; _choiceIndex = -1; }
            if(_choiceEntryId>0||_choiceIndex>=0)_choiceText=ResolveSelectedText(index);
#endif
        }
        private static Exception? Finalizer(Exception? __exception)
        { _choiceEntryId = 0; _choiceIndex = -1; _choiceText=""; _choiceActive = false; return __exception; }
        private static void Postfix(int index)
        {
            // OnButtonClicked hides the native canvas and clears the callback.
            // Keep the ownership established before Hide, even if another menu opened.
#if MONO
            if (!_choiceActive) return;
#else
            if (LilithChoiceDirector.IsAiChoiceActiveStatic) return;
#endif
            if(_choiceText.Length>0)BridgeController.Instance?.OnNativeOptionClick(_choiceText,index);
        }
    }

    [HarmonyPatch(typeof(OptionButtonAnim), nameof(OptionButtonAnim.OnPointerEnter), new[] { typeof(UnityEngine.EventSystems.PointerEventData) })]
    private static class OptionButtonHoverPatch
    {
        private static void Postfix(OptionButtonAnim __instance)
        {
            if (LilithChoiceDirector.IsAiChoiceActiveStatic)
                LilithChoiceDirector.NotifyNativeOptionPointerEnter(__instance);
        }
    }

    // Private synchronous source scope, created from an actual clicked native
    // entry/option. Menu opening itself grants no handoff and no future bypass.
    [ThreadStatic] private static string _choiceText="";
    [ThreadStatic] private static bool _choiceActive;
    [ThreadStatic] private static int _choiceEntryId;
    [ThreadStatic] private static int _choiceIndex;
    [ThreadStatic] private static int _continuationDepth;
    private static bool RejectNewNativeTrigger(DialogueTriggerType trigger)
    {
        var bridge = BridgeController.Instance;
        if (bridge?.ProtectsNativeStarts != true) return false;
        // A trigger name (including Event) never grants an exception. Only a
        // synchronous, verified continuation call of an existing real owner does.
        if (_continuationDepth > 0) return false;
        return true;
    }

    [HarmonyPatch]
    private static class NativeContinuationScope
    {
        [HarmonyTargetMethods]
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var target in new (string Name, Type[] Parameters)[]
            {
                ("AdvanceDialogue", Type.EmptyTypes),
                ("SelectOption", new[] { typeof(int) }),
                ("CompleteCurrentNode", Type.EmptyTypes),
                ("CompleteCurrentNodeAfterState", Type.EmptyTypes),
                ("RunPostStateThenComplete", new[] { typeof(DialogueNode) }),
                ("EndDialogue", new[] { typeof(bool) })
            })
                yield return typeof(DialogueManager).GetMethod(target.Name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, target.Parameters, null)
                    ?? throw new MissingMethodException(typeof(DialogueManager).FullName, target.Name);
        }
        private static void Prefix(out bool __state)
        {
            __state = false;
            try
            {
                var manager = DialogueManager.instance;
                __state = BridgeController.Instance?.IsAiBubbleActive != true
                    && manager?.IsDialogueActive == true && manager.CurrentNode is { id: > 0 };
                if (__state) _continuationDepth++;
            }
            catch { __state = false; }
        }
        private static Exception? Finalizer(Exception? __exception, bool __state)
        { if (__state) _continuationDepth = Math.Max(0, _continuationDepth - 1); return __exception; }
    }

    [HarmonyPatch(typeof(PlayerLineController), "StartMatchingDialogue")]
    private static class ExplicitMatchingChoice
    {
        internal static bool Prefix(PlayerLineEntry entry)
        {
            if (_choiceActive && entry != null && entry.id > 0 && entry.id == _choiceEntryId)
            {
                BridgeController.Instance?.BeforeExplicitNativeChoice();
                _choiceEntryId = 0;
                return true;
            }
            return BridgeController.Instance?.ProtectsNativeStarts != true;
        }
    }
    [HarmonyPatch(typeof(PlayerLineController), "StartMemoryDialogue")]
    private static class ExplicitMemoryChoice
    {
        private static bool Prefix(PlayerLineEntry entry) => ExplicitMatchingChoice.Prefix(entry);
    }
    [HarmonyPatch(typeof(DialogueManager), "SelectOption")]
    private static class ExplicitDialogueOption
    {
        private static void Prefix(int optionIndex)
        {
            try
            {
                var node = DialogueManager.instance?.CurrentNode;
                if (_choiceActive && _choiceIndex == optionIndex && optionIndex >= 0 && node is { id: > 0 }
                    && node.options != null && optionIndex < node.options.Count)
                {
                    BridgeController.Instance?.BeforeExplicitNativeChoice();
                    _choiceIndex = -1;
                }
            }
            catch { /* An unverified click never cancels the AI owner. */ }
        }
    }

    [HarmonyPatch(typeof(DialogueManager), "UpdateAutoDismiss", new Type[0])]
    private static class TtsSyncAutoDismissGate
    {
        private static bool Prefix()
        {
            try
            {
                return BridgeController.Instance?.ShouldSuppressNativeAutoDismissForTts() != true;
            }
            catch
            {
                return true;
            }
        }
    }

#if !MONO
    private static void SetTextOptions(StringOptions options)
    {
        lock (OptionLock)
        {
            _textOptions = options;
            _entryOptions = null;
            ButtonTexts.Clear();
        }
        LogShownOptions("text", options);
    }

    private static void SetEntryOptions(EntryOptions entries)
    {
        lock (OptionLock)
        {
            _entryOptions = entries;
            _textOptions = null;
            ButtonTexts.Clear();
        }
        LogShownOptions("entry", entries);
    }

#endif
    private static void LogShownOptions(string kind, object? options)
    {
        try
        {
            int count = TryGetCount(options);
            var labels = new List<string>();
            for (int i = 0; i < count; i++)
            {
                string? label = kind == "text"
                    ? TryGetString(options as StringOptions ?? null, i)
                    : TryGetEntryText(options, i);
                if (!string.IsNullOrWhiteSpace(label))
                    labels.Add(label);
            }
            if (labels.Count > 0)
            {
                NativeEventLog.Trace("player.options", "game", "player",
                    "native options shown", string.Join(" | ", labels));
                BridgeController.Instance?.OnNativeOptionsShown(string.Join(" | ", labels));
            }
        }
        catch
        {
            // Option logging is best effort.
        }
    }

#if !MONO
    private static void SetButtonTexts(int showCount, ButtonTextFunc getText)
    {
        var labels = new List<string>();
        try
        {
            int count = Math.Max(0, showCount);
            for (int i = 0; i < count; i++)
            {
                string? text = InvokeFunc(getText, i);
                if (!string.IsNullOrWhiteSpace(text))
                    labels.Add(text.Trim());
            }
        }
        catch
        {
            // Label capture is best effort; the native list fallback remains.
        }

        lock (OptionLock)
        {
            ButtonTexts.Clear();
            ButtonTexts.AddRange(labels);
        }
    }

#endif
    private static void LogRootMenuShown(IReadOnlyList<string>? mounted = null)
    {
        try
        {
            var roots = mounted == null ? PlayerLineController.GetMenuEligibleRootEntries() : null;
            int count = mounted?.Count ?? TryGetCount(roots);
            var labels = new List<string>();
            for (int i = 0; i < count; i++)
            {
                string? label = mounted != null ? mounted[i] : TryGetEntryText(roots, i);
                if (!string.IsNullOrWhiteSpace(label))
                    labels.Add(label.Trim());
            }
            string detail = string.Join(" | ", labels);
            NativeEventLog.Trace("native.menu.show", "game", "player",
                "original player-line menu shown",
                "count=" + count + (detail.Length > 0 ? ";entries=" + detail : ""));
            BridgeController.Instance?.OnNativeMenuAction(
                "menu",
                "original player-line menu shown",
                "count=" + count + (detail.Length > 0 ? ";entries=" + detail : ""));
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("native.menu.show_error", "mod", "system", error.Message);
        }
    }

#if !MONO
    private static string ResolveSelectedText(int index)
    {
        try
        {
            string? label = null;
            lock (OptionLock)
            {
                if (ButtonTexts.Count > 0 && index >= 0 && index < ButtonTexts.Count)
                    label = ButtonTexts[index];
                else if (_entryOptions != null)
                    label = TryGetEntryText(_entryOptions, index);
                else if (_textOptions != null)
                    label = TryGetString(_textOptions, index);
            }
            if (!string.IsNullOrWhiteSpace(label))
                return label.Trim();

            // Some native menus build button labels after ShowOptions returns;
            // the static root list is the original game menu, not a mod menu.
            try
            {
                var roots = PlayerLineController.GetMenuEligibleRootEntries();
                int rootCount = TryGetCount(roots);
                if (rootCount > 0 && index >= 0 && index < rootCount)
                    return TryGetEntryText(roots, index)?.Trim() ?? "";
            }
            catch
            {
                // Ignore.
            }
        }
        catch
        {
            // Never let option capture affect the native click.
        }
        return "";
    }

#endif
    private static string? TryGetEntryText(
        object? entries,
        int index)
    {
        int count = TryGetCount(entries);
        if (count <= 0 || index < 0 || index >= count)
            return null;
        try
        {
            object? entry = TryGetListItem(entries, index);
            if (entry is PlayerLineEntry line)
            {
                try
                {
                    string text = PlayerLineController.GetPlayerLineText(line);
                    if (!string.IsNullOrWhiteSpace(text))
                        return text;
                }
                catch
                {
                    // Fall through to the serialized text property.
                }
                return line.text;
            }
        }
        catch
        {
            // Best effort.
        }
        return null;
    }

    private static object? TryGetListItem(object? list, int index)
    {
        if (list == null)
            return null;
#if MONO
        if (list is StringOptions textListMono
            && index >= 0 && index < textListMono.Count)
            return textListMono[index];
        if (list is EntryOptions entryListMono
            && index >= 0 && index < entryListMono.Count)
            return entryListMono[index];
#else
        if (list is Il2CppSystem.Collections.Generic.List<string> textList
            && index >= 0 && index < textList.Count)
            return textList[index];
        if (list is StringOptions textList2
            && index >= 0 && index < TryGetCount(textList2))
            return textList2[index];
        if (list is Il2CppSystem.Collections.Generic.List<PlayerLineEntry> entryList
            && index >= 0 && index < entryList.Count)
            return entryList[index];
        if (list is EntryOptions entryList2
            && index >= 0 && index < TryGetCount(entryList2))
            return entryList2[index];
#endif
        try
        {
            var method = list.GetType().GetMethod("get_Item")
                ?? list.GetType().GetMethod("get_Item", new[] { typeof(int) });
            return method?.Invoke(list, new object[] { index });
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetString(
        StringOptions? options,
        int index)
    {
        int count = TryGetCount(options);
        if (options == null || count <= 0 || index < 0 || index >= count)
            return null;
        try
        {
            return options[index];
        }
        catch
        {
            return null;
        }
    }

    private static int TryGetCount(object? list)
    {
        if (list == null)
            return -1;
#if MONO
        if (list is StringOptions textListMono)
            return textListMono.Count;
        if (list is EntryOptions entryListMono)
            return entryListMono.Count;
#else
        if (list is Il2CppSystem.Collections.Generic.List<string> textList)
            return textList.Count;
        if (list is Il2CppSystem.Collections.Generic.List<PlayerLineEntry> entryList)
            return entryList.Count;
#endif
        try
        {
            int count = Convert.ToInt32(list.GetType().GetProperty("Count")?.GetValue(list));
            return count;
        }
        catch
        {
            try
            {
                return Convert.ToInt32(list.GetType().GetMethod("get_Count")?.Invoke(list, null));
            }
            catch
            {
                return -1;
            }
        }
    }

    private static string? InvokeFunc(ButtonTextFunc callback, int index)
    {
        try
        {
            return callback.Invoke(index);
        }
        catch
        {
            return null;
        }
    }
}
