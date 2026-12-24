using System;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Logging;
#if !MONO
using BepInEx.Unity.IL2CPP;
#endif
using HarmonyLib;

namespace LilithBridge;

#if MONO
// BepInEx 5 parses BepInPlugin.Version as System.Version; prerelease suffixes are
// rejected ("Skipping type ... because its version is invalid"). Use the plain
// numeric version on Mono while keeping the IL2CPP/BepInEx 6 semver string.
[BepInPlugin("local.lilith.native", "Lilith Native Bridge", "0.5.3")]
#else
[BepInPlugin("local.lilith.native", "Lilith Native Bridge", "0.5.3-beta")]
#endif
[BepInProcess("Lilith.exe")]
#if MONO
public sealed class Plugin : BaseUnityPlugin
#else
public sealed class Plugin : BasePlugin
#endif
{
    internal static ManualLogSource PluginLog { get; private set; } = null!;
#if MONO
    // BepInEx Mono BaseUnityPlugin exposes Logger; keep the old Log call sites unchanged.
    private ManualLogSource Log => Logger;
#endif
    private Harmony? _harmony;
    private object? _ownedHost;
    private bool _loaded;
    private bool _nativeRegistrationTouched;

#if MONO
    // BepInEx 5/Mono loads plugins as components on its manager GameObject;
    // Unity's Awake is the plugin entry point (there is no Load/Unload pair).
    private void Awake()
#else
    public override void Load()
#endif
    {
        PluginLog = Log;
#if MONO
        // BepInEx 5 attaches this bootstrap component to a manager object that is
        // destroyed on the game's startup scene transition even with
        // DontDestroyOnLoad. ActivateNative owns a separate DontDestroyOnLoad
        // host GameObject, which is the long-lived owner; this component is only
        // the bootstrap and OnDestroy must not tear the host or Harmony down.
#endif
        if (_loaded) return;
        if (_harmony != null || _ownedHost != null)
            throw new InvalidOperationException("Previous LilithBridge cleanup is incomplete");
            Log.LogInfo("Lilith Native Bridge 0.5.3-beta loading (embodied dual-loop craft workshop & airlocked micro-stage, cloud web_forage, two-subspace geometric semantic recall, local STT/TTS voice workers, B1 lifecycle & afterbeat rhythm)");
        _harmony = new Harmony("local.lilith.native");
        try
        {
            ActivateNative(_harmony);
            _loaded = true;
            Log.LogInfo("Lilith Native Bridge loaded; original native interactions are preserved");
        }
        catch (Exception error)
        {
            bool cleaned = CleanupOwnedState();
            Log.LogError("LilithBridge initialization failed: " + error.GetType().Name
                + "; own cleanup complete=" + cleaned);
            throw;
        }
    }

    // Keep game/interop types behind this non-inlined boundary so Load catches
    // missing types or methods even when compiling the activation body fails.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ActivateNative(Harmony harmony)
    {
        var steam = SteamOfflineGuard.Prepare();
        var native = NativeHooks.Prepare(harmony);
#if MONO
        // Mono scripting backend: plugin MonoBehaviours are ordinary managed
        // types and need no IL2CPP ClassInjector registration.
        _nativeRegistrationTouched = true;
#else
        if (!Il2CppInterop.Runtime.Injection.ClassInjector.IsTypeRegisteredInIl2Cpp<BridgeController>())
            Il2CppInterop.Runtime.Injection.ClassInjector.RegisterTypeInIl2Cpp<BridgeController>();
#endif

        SteamOfflineGuard.Apply(harmony, steam);
#if !MONO
        _nativeRegistrationTouched = true;
#endif
        NativeHooks.Apply(harmony, native);

        var host = new UnityEngine.GameObject("LilithBridge");
        _ownedHost = host; // Retain ownership before any later native call can fail.
        host.hideFlags = UnityEngine.HideFlags.HideAndDontSave;
        host.SetActive(false);
        UnityEngine.Object.DontDestroyOnLoad(host);
        if (host.AddComponent<BridgeController>() == null)
            throw new InvalidOperationException("BridgeController could not be created");
        host.SetActive(true);
    }

    private bool CleanupOwnedState()
    {
        _loaded = false;
        bool complete = true;
        if (_harmony != null)
        {
            try { _harmony.UnpatchSelf(); }
            catch (Exception error) { complete = false; Log.LogError("LilithBridge own unpatch failed: " + error.GetType().Name); }
            if (_nativeRegistrationTouched)
            {
                try { ForgetNativeRegistration(_harmony.Id); _nativeRegistrationTouched = false; }
                catch (Exception error) { complete = false; Log.LogError("LilithBridge registration cleanup failed: " + error.GetType().Name); }
            }
        }
        if (_ownedHost != null)
        {
            try { DestroyOwnedHost(); }
            catch (Exception error) { complete = false; Log.LogError("LilithBridge object cleanup failed: " + error.GetType().Name); }
        }
        if (complete) _harmony = null;
        return complete;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ForgetNativeRegistration(string owner) => NativeHooks.ForgetRegistration(owner);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DestroyOwnedHost()
    {
        var host = (UnityEngine.GameObject)_ownedHost!;
        if (host != null)
        {
            host.SetActive(false);
            UnityEngine.Object.Destroy(host);
        }
        _ownedHost = null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FlushNativeEvents() => NativeEventLog.Flush();

#if MONO
    // The BepInEx 5 bootstrap component is destroyed on the startup scene
    // transition while the separate LilithBridge host survives. Intentionally
    // do not clean up here: process exit reclaims the host, Harmony patches and
    // native registrations. PluginLog stays static so the host keeps logging.
    private void OnDestroy()
    {
        // Deliberately empty (see comment above).
    }
#else
    public override bool Unload()
    {
        try { if (_loaded) FlushNativeEvents(); }
        catch (Exception error) { Log.LogWarning("LilithBridge event flush failed: " + error.GetType().Name); }
        return CleanupOwnedState();
    }
#endif
}
