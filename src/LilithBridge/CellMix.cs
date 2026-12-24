using System;
using System.Diagnostics;
using System.Threading;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

internal sealed partial class BridgeController
{
    private long _lastSoundOfOurOwn;

    [HideFromIl2Cpp]
    private void AttachMix(DialogueRequest owner)
    {
        var client = _sensoryClient;
        if (client == null || !owner.RequestConfig.SensoryEnabled || !owner.RequestConfig.MediaContextEnabled
            || _activePresentedStageVisible || _aiSpeechActive) return;
        // This is the same in-memory snapshot used to prepare the dialogue.
        // A late list/read must never sample a different part of the song.
        var snap = client.CaptureRequestSnapshot(owner.RequestConfig);
        var now = Stopwatch.GetTimestamp();
        if (snap.Mix is not { } curve || !curve.Ready(now, Interlocked.Read(ref _lastSoundOfOurOwn))) return;
        string app = snap.MusicSource;
        if (!client.SharesMix(_config, app)) return;
        owner.MixSheet = new(MixContour.Key, ReviewContext.Serialize(new
        {
            ms = curve.Ms, levels = curve.Levels, ago_ms = curve.Age(now)
        }));
        owner.LiveMix = () => client.SharesMix(_config, app);
    }
}

internal sealed partial class DialogueRequest
{
    internal CellInput? MixSheet { get; set; }
    internal Func<bool>? LiveMix { get; set; }
    internal CellInput? AvailableMix => MixSheet is { } sample && CanCompute && LiveMix?.Invoke() == true
        ? sample : null;
}

internal sealed partial class CellSession
{
    // Propagate only to derived results in this turn. A program may still be
    // used later with new inputs. No old audio is looked up for a rerun.
    private bool UsesMix(string key) => key == MixContour.Key
        || _runs.TryGetValue(key, out var earlier) && earlier.UsesMix;
}
