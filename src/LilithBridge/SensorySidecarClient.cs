using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed record SensoryRoutingHint(string RecommendedEffort, string Reason);

internal sealed record SensoryPendingAction(string Action, string Reason);

internal sealed record SensoryPendingProactive(string Kind, string Reason, int Seq);

internal sealed record SensoryPendingFocusNote(string Kind, double FocusMinutes, int Seq);

// A few relative medians of the existing system mix. There is no
// microphone, track or device identity in the material the cell receives.
internal sealed record MixContour(int[] Ms, int[] Levels, long LastTick)
{
    internal const string Key = "#mix";
    internal const string Tip = "几秒系统混音的起伏。JSON.parse(files[0].text) 里 ms 从零起，levels 是同一时间点相对强弱 0 到 15，ago_ms 是末点距本轮多久。别的声音也会混进来。";
    internal int Age(long now) => (int)Math.Round((now - LastTick) * 1000d / Stopwatch.Frequency);
    internal bool Ready(long now, long lastOwnSound)
        => Age(now) is >= 0 and <= 2750 && (lastOwnSound == 0
            || (LastTick - lastOwnSound) * 1000d / Stopwatch.Frequency >= Ms[Ms.Length-1] + 600);

    internal static MixContour? Parse(JsonElement media)
    {
        if (!media.TryGetProperty("mix",out var mix) || mix.ValueKind != JsonValueKind.Object
            || !mix.TryGetProperty("ms",out var times) || times.ValueKind != JsonValueKind.Array
            || !mix.TryGetProperty("levels",out var heights) || heights.ValueKind != JsonValueKind.Array
            || !mix.TryGetProperty("age_ms",out var age) || age.ValueKind != JsonValueKind.Number
            || !age.TryGetInt32(out int delay) || delay is < 0 or > 750) return null;
        int count=times.GetArrayLength();
        if (count is < 12 or > 16 || heights.GetArrayLength()!=count) return null;
        int[] ms = new int[count], levels = new int[count];
        for (int i=0; i<count; ++i)
            if (times[i].ValueKind != JsonValueKind.Number || !times[i].TryGetInt32(out ms[i])
                || ms[i] is < 0 or > 5000 || (i==0 ? ms[i]!=0 : ms[i]<=ms[i-1])
                || heights[i].ValueKind != JsonValueKind.Number || !heights[i].TryGetInt32(out levels[i])
                || levels[i] is < 0 or > 15) return null;
        return new(ms, levels, Stopwatch.GetTimestamp() - delay * Stopwatch.Frequency / 1000);
    }
}

internal sealed record SensorySnapshot(
    int Seq,
    bool Available,
    bool HostConnected,
    string InterruptCost,
    string InterruptReason,
    string RecommendedEffort,
    string RecommendedEffortReason,
    bool FishingActive,
    string TailText,
    int MaxBufferSeq,
    SensoryPendingAction? PendingAction,
    SensoryPendingProactive? PendingProactive,
    SensoryPendingFocusNote? PendingFocusNote = null,
    double BeatBpm = 0.0,
    double BeatConfidence = 0.0,
    bool BeatSyncEnabled = true)
{
    internal SensorySnapshot? WithoutMusic { get; init; }
    internal string MusicSource { get; init; } = "";
    internal string MusicChange { get; init; } = "";
    internal long MusicChangeUntil { get; init; }
    internal MixContour? Mix { get; init; }
    internal bool MixAllowed { get; init; }

    internal static readonly SensorySnapshot Empty = new(
        0, false, false, "relaxed", "offline", "off", "offline", false, "", 0, null, null, null, 0.0, 0.0, true);
}

internal sealed record SensoryHostEvent(string Kind, string Detail, long TsMs);

internal sealed record SensoryHostReport(
    int HostPid,
    int[]? LilithRect,
    bool IsSleeping,
    bool IsNativeQuiet,
    bool IsBubbleActive,
    bool IsInputOpen,
    int InputLength,
    string? SilentAction,
    string? SilentReason,
    string[]? MediaAllowedSources,
    IReadOnlyList<SensoryHostEvent>? HostEvents = null);

/// <summary>
/// Non-blocking out-of-process loopback client for LilithBridge's modular Sensory Sidecar.
/// Uses monotonic Stopwatch clocks exclusively and degrades silently when disabled or offline.
/// </summary>
internal sealed class SensorySidecarClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly object _gate = new();
    private Process? _ownedProcess;
    private volatile SensorySnapshot _latest = SensorySnapshot.Empty;
    private volatile BridgeConfig? _activeConfig;
    private int _generation;
    private long _lastPollTicks;
    private long _lastSnapshotOkTicks;
    private long _backoffUntilTicks;
    private long _lastHostPushTicks;
    private int _pollInFlight;
    private bool _launchAttempted;
    private bool _disposed;
    private string _endpoint = "http://127.0.0.1:6188";

    internal SensorySidecarClient(HttpMessageHandler? handler = null)
    {
        _http = handler != null ? new HttpClient(handler) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(2);
    }

    internal SensorySnapshot Latest => Current(_activeConfig);

    // A frozen input can be used while the song moves on. A closed
    // channel or revoked application stops access, including late reads.
    internal bool SharesMix(BridgeConfig config, string app) => config.MediaContextEnabled
        && Current(config).MixAllowed && app.Length != 0 && config.MediaAllowedSources.Any(
            source => !string.IsNullOrWhiteSpace(source) && app.IndexOf(source.Trim(), StringComparison.OrdinalIgnoreCase)>=0);

    internal string RecentMusicChange(BridgeConfig config)
    {
        var snapshot = Current(config);
        return snapshot.MusicChange.Length > 0 && Stopwatch.GetTimestamp() < snapshot.MusicChangeUntil
            ? snapshot.MusicChange : "";
    }

    private SensorySnapshot Current(BridgeConfig? config)
    {
        if (_disposed || config == null || !config.SensoryEnabled || !IsFreshSnapshot(_lastSnapshotOkTicks))
            return SensorySnapshot.Empty;
        var snapshot = _latest;
        if (snapshot.WithoutMusic == null) return snapshot;
        if (!config.MediaContextEnabled || !IsFreshSnapshot(_lastSnapshotOkTicks, 3.5))
            return snapshot.WithoutMusic;
        if (snapshot.MusicSource.Length > 0)
        {
            // Check the live policy again at consumption, including the short
            // interval before the sidecar receives an updated host report.
            foreach (string source in config.MediaAllowedSources)
                if (!string.IsNullOrWhiteSpace(source)
                    && snapshot.MusicSource.IndexOf(source.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    return snapshot;
            return snapshot.WithoutMusic;
        }
        return snapshot;
    }

    internal void Pause()
    {
        if (_activeConfig == null) return;
        _activeConfig = null;
        _latest = SensorySnapshot.Empty;
        _lastPollTicks = _lastHostPushTicks = _lastSnapshotOkTicks = 0;
        Interlocked.Increment(ref _generation);
    }

    internal static bool IsFreshSnapshot(long lastOkTicks, double maxAgeSeconds = 8.0)
    {
        if (lastOkTicks <= 0) return false;
        double elapsed = (double)(Stopwatch.GetTimestamp() - lastOkTicks) / Stopwatch.Frequency;
        return elapsed <= maxAgeSeconds;
    }

    internal void Tick(BridgeConfig config, SensoryHostReport hostReport)
    {
        if (_disposed || config == null || !config.SensoryEnabled)
        {
            Pause();
            return;
        }
        _activeConfig = config;
        string targetEndpoint = NormalizeLoopbackEndpoint(config.SensoryEndpoint);
        lock (_gate)
        {
            if (!string.Equals(_endpoint, targetEndpoint, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _generation);
                _endpoint = targetEndpoint;
                _latest = SensorySnapshot.Empty;
                _lastSnapshotOkTicks = _lastHostPushTicks = _lastPollTicks = _backoffUntilTicks = 0;
            }
        }

        long nowTicks = Stopwatch.GetTimestamp();
        if (_backoffUntilTicks > 0 && nowTicks < _backoffUntilTicks)
            return;

        EnsureAutoStartedIfConfigured(config);

        double sincePoll = _lastPollTicks <= 0 ? 99.0 : (double)(nowTicks - _lastPollTicks) / Stopwatch.Frequency;
        if (sincePoll >= 1.2 && Interlocked.CompareExchange(ref _pollInFlight, 1, 0) == 0)
        {
            _lastPollTicks = nowTicks;
            string url = _endpoint + "/api/snapshot";
            int generation = _generation;
            int timeoutMs = Math.Clamp(config.SensoryTimeoutMs, 5, 250);
            _ = Task.Run(async () =>
            {
                try
                {
                    await RefreshSnapshotAsync(url, Math.Max(timeoutMs, 150), generation).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Exchange(ref _pollInFlight, 0);
                }
            });
        }

        double sincePush = _lastHostPushTicks <= 0 ? 99.0 : (double)(nowTicks - _lastHostPushTicks) / Stopwatch.Frequency;
        bool hasEvents = hostReport.HostEvents is { Count: > 0 };
        if (!string.IsNullOrEmpty(hostReport.SilentAction) || hasEvents || sincePush >= 1.5)
        {
            _lastHostPushTicks = nowTicks;
            string postUrl = _endpoint + "/api/host-state";
            var serializedEvents = hasEvents
                ? hostReport.HostEvents!.Select(e => new { kind = e.Kind, detail = e.Detail, ts_ms = e.TsMs }).ToArray()
                : null;
            _ = Task.Run(() => PostJsonAsync(postUrl, new
            {
                host_pid = hostReport.HostPid,
                lilith_rect = hostReport.LilithRect,
                is_sleeping = hostReport.IsSleeping,
                is_native_quiet = hostReport.IsNativeQuiet,
                is_bubble_active = hostReport.IsBubbleActive,
                is_input_open = hostReport.IsInputOpen,
                input_length = hostReport.InputLength,
                silent_action = hostReport.SilentAction ?? "",
                silent_reason = hostReport.SilentReason ?? "",
                media_allowed_sources = hostReport.MediaAllowedSources,
                host_events = serializedEvents
            }, 250));
        }
    }

    // Submission reads a completed sample only. No game-thread wait, no
    // duplicate HTTP request and no model call when the sidecar is absent.
    internal SensorySnapshot CaptureRequestSnapshot(BridgeConfig config) => Current(config);

    internal void AcknowledgeConsumed(BridgeConfig config, int consumedSeq, string? consumedAction = null, bool consumedProactive = false)
        => AcknowledgeConsumed(config, consumedSeq, consumedAction, consumedProactive, false);

    internal void AcknowledgeConsumed(BridgeConfig config, int consumedSeq, string? consumedAction, bool consumedProactive, bool consumedFocusNote)
    {
        if (_disposed || !config.SensoryEnabled) return;
        if (consumedSeq <= 0 && string.IsNullOrEmpty(consumedAction) && !consumedProactive && !consumedFocusNote) return;
        string url = NormalizeLoopbackEndpoint(config.SensoryEndpoint) + "/api/snapshot/ack";
        _ = Task.Run(() => PostJsonAsync(url, new
        {
            consumed_seq = consumedSeq,
            consumed_action = consumedAction ?? "",
            consumed_proactive = consumedProactive,
            consumed_focus_note = consumedFocusNote
        }, 250));
    }

    private async Task RefreshSnapshotAsync(string url, int timeoutMs, int generation)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var resp = await _http.GetAsync(url, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (generation == _generation) MarkBackoff();
                return;
            }
            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var parsed = ParseSnapshot(json);
            if (generation != _generation || _disposed || _activeConfig == null) return;
            _latest = parsed;
            _lastSnapshotOkTicks = Stopwatch.GetTimestamp();
            _backoffUntilTicks = 0;
        }
        catch
        {
            if (generation == _generation) MarkBackoff();
        }
    }

    internal static SensorySnapshot ParseSnapshot(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        int seq = root.TryGetProperty("seq", out var sEl) && sEl.TryGetInt32(out int sv) ? sv : 0;
        bool hostConnected = root.TryGetProperty("host_connected", out var hc) && hc.ValueKind == JsonValueKind.True;

        if (!root.TryGetProperty("arbiter", out var arb) || arb.ValueKind != JsonValueKind.Object)
            return SensorySnapshot.Empty;

        string icost = ReadStr(arb, "interrupt_cost", "relaxed");
        string ireason = ReadStr(arb, "interrupt_reason", "");
        string eff = ReadStr(arb, "recommended_effort", "off");
        string effReason = ReadStr(arb, "recommended_effort_reason", "");
        bool fishing = arb.TryGetProperty("fishing_active", out var fa) && fa.ValueKind == JsonValueKind.True;
        string tailText = ReadStr(arb, "tail_text", "").Trim();

        int maxBufSeq = 0;
        if (arb.TryGetProperty("buffer_items", out var bufEl) && bufEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in bufEl.EnumerateArray())
            {
                if (item.TryGetProperty("seq", out var bSeqEl) && bSeqEl.TryGetInt32(out int bSeq) && bSeq > maxBufSeq)
                    maxBufSeq = bSeq;
            }
        }

        SensoryPendingAction? pendingAction = null;
        if (arb.TryGetProperty("pending_silent_action", out var paEl) && paEl.ValueKind == JsonValueKind.Object)
        {
            string act = ReadStr(paEl, "action", "");
            if (act.Length > 0)
                pendingAction = new SensoryPendingAction(act, ReadStr(paEl, "reason", ""));
        }

        SensoryPendingProactive? pendingProactive = null;
        if (arb.TryGetProperty("pending_proactive", out var ppEl) && ppEl.ValueKind == JsonValueKind.Object)
        {
            string kind = ReadStr(ppEl, "kind", "");
            string reason = ReadStr(ppEl, "reason", "");
            int pSeq = ppEl.TryGetProperty("seq", out var pSeqEl) && pSeqEl.TryGetInt32(out int pv) ? pv : 0;
            if (kind.Length > 0 && reason.Length > 0)
                pendingProactive = new SensoryPendingProactive(kind, reason, pSeq);
        }

        SensoryPendingFocusNote? pendingFocusNote = null;
        if (arb.TryGetProperty("pending_focus_note", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
        {
            string fnKind = ReadStr(fnEl, "kind", "");
            double mins = fnEl.TryGetProperty("focus_minutes", out var mEl) && mEl.TryGetDouble(out double mv) ? mv : 0.0;
            int fSeq = fnEl.TryGetProperty("seq", out var fSeqEl) && fSeqEl.TryGetInt32(out int fv) ? fv : 0;
            if (fnKind.Length > 0)
                pendingFocusNote = new SensoryPendingFocusNote(fnKind, mins, fSeq);
        }

        double beatBpm = 0.0;
        double beatConf = 0.0;
        bool beatEnabled = true;
        if (arb.TryGetProperty("beat", out var beatEl) && beatEl.ValueKind == JsonValueKind.Object)
        {
            if (beatEl.TryGetProperty("bpm", out var bpmEl) && bpmEl.TryGetDouble(out double bv))
                beatBpm = bv;
            if (beatEl.TryGetProperty("confidence", out var bcEl) && bcEl.TryGetDouble(out double cv))
                beatConf = cv;
            if (beatEl.TryGetProperty("enabled", out var beEl) && beEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                beatEnabled = beEl.GetBoolean();
        }

        bool mayDraw = hostConnected && arb.TryGetProperty("mix_allowed", out var share)
            && share.ValueKind == JsonValueKind.True;
        var snapshot = new SensorySnapshot(
            seq, true, hostConnected, icost, ireason, eff, effReason, fishing, tailText,
            maxBufSeq, pendingAction, pendingProactive, pendingFocusNote, beatBpm, beatConf, beatEnabled)
            { MixAllowed = mayDraw };
        // Newer sidecars keep music separate from the general ambient text.
        // An older host may already have embedded titles in its tail.
        bool separated = arb.TryGetProperty("media_context", out var media);
        if (separated) tailText = ReadStr(arb, "ambient_tail", tailText);
        bool musicAction = pendingAction?.Reason.StartsWith("music_", StringComparison.Ordinal) == true;
        bool musicPrompt = pendingProactive?.Kind == "music_abrupt_stop"
            || pendingProactive?.Reason.Contains("播放器") == true;
        var general = snapshot with
        {
            TailText = separated ? tailText : "",
            PendingAction = musicAction ? null : pendingAction,
            PendingProactive = musicPrompt ? null : pendingProactive,
            BeatBpm = 0, BeatConfidence = 0
        };
        if (!separated)
            return snapshot with { WithoutMusic = general };
        if (!hostConnected || media.ValueKind != JsonValueKind.Object) return general;
        string source = ReadStr(media, "source_app", "").Trim();
        string line = MusicText(media, "line", 190);
        if (source.Length == 0 || line.Length == 0) return general;
        string change = MusicText(media, "change", 115);
        long until = 0;
        if (change.Length > 0 && media.TryGetProperty("change_age_s", out var age)
            && age.ValueKind == JsonValueKind.Number && age.TryGetDouble(out double seconds)
            && seconds >= 0 && seconds <= 90)
            until = Stopwatch.GetTimestamp() + (long)((90 - seconds) * Stopwatch.Frequency);
        return snapshot with
        {
            WithoutMusic = general, MusicSource = source, MusicChange = change, MusicChangeUntil = until,
            Mix = mayDraw ? MixContour.Parse(media) : null,
            TailText = (tailText.Length == 0 ? "" : tailText + Environment.NewLine) + "[身旁播放信息] " + line + "。"
        };
    }

    private static string MusicText(JsonElement media, string field, int limit)
    {
        string text = ReadStr(media, field, "").Trim();
        if (text.Length > limit || !text.StartsWith("播放器", StringComparison.Ordinal)
            || text.Contains("://") || text.IndexOfAny(new[] { '<', '>', '[', ']', '\\', '@', '{', '}', '\u2028', '\u2029' }) >= 0
            || text.Any(char.IsControl)) return "";
        return text;
    }

    private async Task PostJsonAsync(string url, object body, int timeoutMs)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            string json = JsonSerializer.Serialize(body);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(url, content, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) MarkBackoff();
        }
        catch
        {
            MarkBackoff();
        }
    }

    private void MarkBackoff()
    {
        _backoffUntilTicks = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
    }

    private void EnsureAutoStartedIfConfigured(BridgeConfig config)
    {
        if (!config.SensoryAutoStart || _launchAttempted) return;
        if (string.IsNullOrWhiteSpace(config.SensoryPythonPath) || string.IsNullOrWhiteSpace(config.SensoryScriptPath))
            return;
        _launchAttempted = true;
        try
        {
            string root = Path.GetFullPath(config.DataDirectory);
            string py = Path.GetFullPath(Path.IsPathRooted(config.SensoryPythonPath) ? config.SensoryPythonPath : Path.Combine(root, config.SensoryPythonPath));
            string script = Path.GetFullPath(Path.IsPathRooted(config.SensoryScriptPath) ? config.SensoryScriptPath : Path.Combine(root, config.SensoryScriptPath));
            if (!File.Exists(py) || !File.Exists(script)) return;

            var uri = new Uri(NormalizeLoopbackEndpoint(config.SensoryEndpoint));
            if (IsLoopbackListening(uri.Host, uri.Port))
                return;

            var info = new ProcessStartInfo(py)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(script)!
            };
            info.AddArgument("-u");
            info.AddArgument(script);
            info.AddArgument("--host");
            info.AddArgument(uri.Host);
            info.AddArgument("--port");
            info.AddArgument(uri.Port.ToString());
            _ownedProcess = Process.Start(info);
        }
        catch
        {
            // Optional launch; external manual run remains supported.
        }
    }

    private static bool IsLoopbackListening(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            IAsyncResult ar = client.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(40))
                return false;
            client.EndConnect(ar);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    internal static string NormalizeLoopbackEndpoint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "http://127.0.0.1:6188";
        if (Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? u)
            && (u.Host == "127.0.0.1" || string.Equals(u.Host, "localhost", StringComparison.OrdinalIgnoreCase)))
            return $"{u.Scheme}://{u.Host}:{u.Port}";
        return "http://127.0.0.1:6188";
    }

    private static string ReadStr(JsonElement el, string prop, string fallback) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            bool ownedAlive = _ownedProcess is { HasExited: false };
            if (_latest.Available || ownedAlive)
            {
                string url = NormalizeLoopbackEndpoint(_endpoint) + "/api/shutdown";
                using var cts = new CancellationTokenSource(220);
                string body = ownedAlive ? "{\"clean\":true,\"exit\":true}" : "{\"clean\":true,\"exit\":false}";
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                _http.PostAsync(url, content, cts.Token).Wait(250);
            }
            if (ownedAlive && _ownedProcess != null)
                _ownedProcess.WaitForExit(350);
        }
        catch { }
        try
        {
            if (_ownedProcess is { HasExited: false })
                PortCompat.KillProcessTree(_ownedProcess);
        }
        catch { }
        try { _http.Dispose(); } catch { }
    }
}
