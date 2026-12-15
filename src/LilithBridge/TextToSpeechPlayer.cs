using System;
#if !MONO
using Il2CppInterop.Runtime.InteropTypes.Arrays;
#endif
using UnityEngine;

namespace LilithBridge;

/// <summary>
/// Main-thread Unity IL2CPP audio player using a dedicated AudioSource isolated from game BGM/SFX/story VA.
/// Properly destroys transient AudioClips on completion, interruption, or teardown to avoid native leaks.
/// </summary>
internal sealed class TextToSpeechPlayer : IDisposable
{
    private const float InterClauseGapSeconds = 0.12f;

    private GameObject? _audioGo;
    private AudioSource? _source;
    private AudioClip? _activeClip;
    private string _playingUtteranceId = "";
    private int _playingBubbleIndex = -1;
    private float _expectedEndAt;
    private float _nextPlayAllowedAt;
    private bool _disposed;

    internal bool IsPlaying
    {
        get
        {
            if (_source == null || _activeClip == null)
                return false;
            try
            {
                return _source.isPlaying;
            }
            catch
            {
                return false;
            }
        }
    }

    internal string PlayingUtteranceId => _playingUtteranceId;
    internal int PlayingBubbleIndex => _playingBubbleIndex;
    internal bool HasActiveClip => _activeClip != null;

    internal void EnsureCreated(Transform owner)
    {
        if (_disposed || _source != null)
            return;
        try
        {
            var go = new GameObject("LilithBridgeTtsAudio");
            go.transform.SetParent(owner, false);
            var src = go.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.loop = false;
#if !MONO
            src.spatialBlend = 0f;
#endif
            src.volume = 0.9f;
            _audioGo = go;
            _source = src;
        }
        catch (Exception ex)
        {
            Plugin.PluginLog.LogWarning("TTS AudioSource creation failed: " + ex.GetType().Name);
        }
    }

    internal void Tick(Transform owner, TextToSpeechCoordinator coordinator, float volume, bool syncGameVoiceVolume = true)
    {
        if (_disposed)
            return;

        float effectiveVol = ResolveEffectiveVolume(volume, syncGameVoiceVolume, out bool muted);
        if (_source != null)
        {
            try
            {
#if !MONO
                // The Mono game's AudioModule was stripped of outputAudioMixerGroup;
                // a freshly added AudioSource already has no mixer group.
                if (_source.outputAudioMixerGroup != null)
                    _source.outputAudioMixerGroup = null;
#endif
                _source.mute = muted;
                _source.volume = effectiveVol;
            }
            catch { }
        }

        // Release completed AudioClip cleanly before checking next queued clause
        if (_activeClip != null)
        {
            bool stillPlaying = IsPlaying && Time.unscaledTime < _expectedEndAt;
            bool stillValid = string.Equals(_playingUtteranceId, coordinator.ActiveUtteranceId, StringComparison.Ordinal);
            if (!stillValid)
            {
                StopImmediate();
                return;
            }
            if (stillPlaying)
                return;

            ReleaseActiveClip();
            _nextPlayAllowedAt = Time.unscaledTime + InterClauseGapSeconds;
        }

        if (Time.unscaledTime < _nextPlayAllowedAt)
            return;

        // Check volume/mute BEFORE dequeuing so transient mute frames never discard synthesized audio chunks.
        if (muted || effectiveVol <= 0.001f)
            return;

        if (!coordinator.TryDequeuePlayable(out TtsAudioChunk? next) || next == null)
        {
            coordinator.NotifyPlaybackIdle();
            return;
        }

        PlayChunk(owner, next, effectiveVol, muted);
    }

    internal static float ResolveEffectiveVolume(
        float configMultiplier,
        bool syncGameVoiceVolume,
        out bool muted)
    {
        float mult = Math.Clamp(configMultiplier, 0f, 1.5f);
        if (mult <= 0.001f)
        {
            muted = true;
            return 0f;
        }

        muted = false;
        if (!syncGameVoiceVolume)
            return Math.Clamp(mult, 0f, 1f);

        try
        {
            AudioSource? gameVoice = AudioManager.instance?.source_Voice;
            if (gameVoice != null)
            {
                // Keep LilithBridge TTS isolated from gameVoice.outputAudioMixerGroup (prevents mixer
                // double-attenuation and muted-bus blackholes), and if the player muted native short
                // click-barks in game settings while explicitly enabling TTS, fall back to mult * 0.85f.
                if (!gameVoice.mute && gameVoice.volume > 0.05f)
                    return Math.Clamp(gameVoice.volume * mult, 0.15f, 1f);
                return Math.Clamp(mult * 0.85f, 0.15f, 1f);
            }
        }
        catch
        {
        }
        return Math.Clamp(mult * 0.85f, 0f, 1f);
    }

    private void PlayChunk(Transform owner, TtsAudioChunk chunk, float volume, bool muted)
    {
        EnsureCreated(owner);
        if (_source == null || chunk.Samples.Length == 0 || chunk.SampleRate <= 0)
            return;

        ReleaseActiveClip();
        try
        {
            int channels = Math.Max(1, chunk.Channels);
            int lengthSamples = chunk.Samples.Length / channels;
            if (lengthSamples <= 0)
                return;

            AudioClip? clip = AudioClip.Create("LilithBridgeTtsClip", lengthSamples, channels, chunk.SampleRate, false);
            if (clip == null)
                return;

#if MONO
            float[] samples = chunk.Samples;
#else
            var il2cppSamples = new Il2CppStructArray<float>(chunk.Samples.Length);
            for (int i = 0; i < chunk.Samples.Length; i++)
                il2cppSamples[i] = chunk.Samples[i];
            var samples = il2cppSamples;
#endif

            if (!clip.SetData(samples, 0))
            {
                UnityEngine.Object.Destroy(clip);
                return;
            }

            _activeClip = clip;
            _playingUtteranceId = chunk.UtteranceId;
            _playingBubbleIndex = chunk.BubbleIndex;
#if !MONO
            if (_source.outputAudioMixerGroup != null)
                _source.outputAudioMixerGroup = null;
#endif
            _source.mute = muted;
            _source.volume = volume;
            _source.clip = clip;
            _source.Play();
            float durSec = lengthSamples / (float)chunk.SampleRate;
            _expectedEndAt = Time.unscaledTime + durSec + 0.35f;
            NativeEventLog.Trace("tts.play", "mod", "lilith", "local tts audio playing",
                $"utt={chunk.UtteranceId};bubble={chunk.BubbleIndex};clause={chunk.ClauseIndex + 1}/{chunk.ClauseCount};dur_ms={chunk.DurationMs};vol={volume:F2}");
        }
        catch (Exception ex)
        {
            ReleaseActiveClip();
            Plugin.PluginLog.LogWarning("TTS AudioClip playback failed: " + ex.GetType().Name);
        }
    }

    internal void StopImmediate()
    {
        if (!ReferenceEquals(_source, null))
        {
            try { _source.Stop(); } catch { }
        }
        ReleaseActiveClip();
        _nextPlayAllowedAt = 0f;
    }

    private void ReleaseActiveClip()
    {
        if (!ReferenceEquals(_source, null))
        {
            try { _source.clip = null; } catch { }
        }
        if (!ReferenceEquals(_activeClip, null))
        {
            try { UnityEngine.Object.Destroy(_activeClip); } catch { }
            _activeClip = null;
        }
        _playingUtteranceId = "";
        _playingBubbleIndex = -1;
        _expectedEndAt = 0f;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        StopImmediate();
        if (_audioGo != null)
        {
            try { UnityEngine.Object.Destroy(_audioGo); } catch { }
            _audioGo = null;
        }
        _source = null;
    }
}
