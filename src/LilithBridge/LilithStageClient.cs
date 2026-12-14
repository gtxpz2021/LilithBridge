using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed record StageRenderResult(
    bool Ok,
    string Status,
    string Reason,
    string[] JsErrors,
    bool PreviewCaptured,
    VisionImage? PreviewImage)
{
    public string LoadedBytesSha256 { get; init; } = "";
}

internal sealed record StageTrialResult(
    bool Ok,
    string Status,
    string Reason,
    string TrialId,
    string Path,
    string LoadedBytesSha256,
    int LoadedBytesLen,
    int FrameSeq,
    int OpSeq,
    int Width,
    int Height,
    int ImageWidth,
    int ImageHeight,
    double DeviceScale,
    bool InputDispatched,
    bool InputUncertain,
    string InputMechanism,
    bool AnimatedWithoutInput,
    bool FrameChanged,
    bool DomTextChanged,
    bool Reloaded,
    bool ViewportChanged,
    string FrameSha256,
    int FramePngBytes,
    string[] JsErrors,
    string PageEmitsJson,
    string[] PrivacyBlocks,
    string A11ySnapshotJson,
    string HitTargetJson,
    long ElapsedMs,
    bool PreviewCaptured,
    VisionImage? PreviewImage)
{
    public bool StorageIsolated { get; init; }
    public bool AudioMuted { get; init; }
    public string PageResizeRequested { get; init; } = "";

    public static StageTrialResult Failure(string status, string reason, string trialId = "", string path = "", bool uncertain = false) =>
        new(false, status, reason, trialId, path, "", 0, 0, 0, 0, 0, 0, 0, 1.0,
            false, uncertain, "none", false, false, false, false, false, "", 0,
            Array.Empty<string>(), "[]", Array.Empty<string>(), "{}", "null", 0, false, null);
}

internal sealed record StageInteractionEvent(string Event, string Detail, DateTimeOffset AtUtc)
{
    internal string DocumentPath { get; init; } = "";
}

internal sealed record StagePollResult(
    IReadOnlyList<StageInteractionEvent> Events,
    bool StatusKnown,
    bool WindowVisible,
    string PresentedPath);

/// <summary>
/// Out-of-process manager for LilithStageHost.exe (zero WebView2Loader.dll in Lilith.exe!).
/// Binds LilithStageHost.exe to ChildProcessJobObject (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE),
/// speaks over loopback HTTP with ephemeral port + random Bearer token, returns CapturePreviewAsync
/// visual feedback + window.onerror diagnostics, supports isolated private trial_v1 when host
/// advertises capability, and degrades cleanly on older hosts or missing WebView2 Runtime.
/// </summary>
internal sealed class LilithStageClient : IDisposable
{
    private readonly object _procLock = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly string _dataRoot;
    private readonly string _roomRoot;
    private Process? _hostProcess;
    private ChildProcessJobObject? _jobObject;
    private int _port;
    private string _token = "";
    private int _hostProtocolVersion = 1;
    private bool _hostSupportsTrialV1;
    private bool _disposed;

    internal string? StageHostExePathOverrideForTests { get; set; }
    internal int TrialIdleSecondsOverrideForTests { get; set; }
    internal int HostProtocolVersion => _hostProtocolVersion;
    internal bool HostSupportsTrialV1 => _hostSupportsTrialV1;
    internal int? HostProcessId { get { lock (_procLock) return _hostProcess is { HasExited: false } p ? p.Id : null; } }

    public LilithStageClient(string dataRoot, string roomRoot)
    {
        _dataRoot = Path.GetFullPath(dataRoot);
        _roomRoot = Path.GetFullPath(roomRoot);
    }

    public static bool IsWebView2RuntimeInstalled()
    {
        try
        {
            string[] dirs =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "EdgeWebView", "Application"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "EdgeWebView", "Application"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "EdgeWebView", "Application")
            };
            foreach (string d in dirs)
            {
                if (Directory.Exists(d) && Directory.GetDirectories(d).Length > 0)
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private string? ResolveStageHostExePath()
    {
        if (!string.IsNullOrWhiteSpace(StageHostExePathOverrideForTests) && File.Exists(StageHostExePathOverrideForTests))
            return StageHostExePathOverrideForTests;
        string[] candidates =
        {
            Path.Combine(_dataRoot, "stage-runtime", "LilithStageHost.exe"),
            Path.Combine(AppContext.BaseDirectory, "stage-runtime", "LilithStageHost.exe"),
            Path.Combine(Path.GetDirectoryName(typeof(LilithStageClient).Assembly.Location) ?? "", "stage-runtime", "LilithStageHost.exe")
        };
        foreach (string c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
                return c;
        }
        return null;
    }

    private async Task<(bool Ready, string FailureStatus)> EnsureHostRunningAsync(CancellationToken token)
    {
        if (!IsWebView2RuntimeInstalled())
            return (false, "webview2_runtime_missing");

        string? exePath = ResolveStageHostExePath();
        if (exePath == null)
            return (false, "stage_host_binary_missing");

        lock (_procLock)
        {
            if (_hostProcess is { HasExited: false } && _port > 0 && _token.Length > 0)
                return (true, "");

            StopHostLocked();
            _port = AllocateEphemeralLoopbackPort();
            _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            _hostProtocolVersion = 1;
            _hostSupportsTrialV1 = false;
            string udfDir = Path.Combine(_dataRoot, "state", "webview-udf");
            Directory.CreateDirectory(udfDir);

            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? _dataRoot
            };
            psi.ArgumentList.Add("--room");
            psi.ArgumentList.Add(_roomRoot);
            psi.ArgumentList.Add("--udf");
            psi.ArgumentList.Add(udfDir);
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(_port.ToString());
            psi.ArgumentList.Add("--token");
            psi.ArgumentList.Add(_token);
            psi.ArgumentList.Add("--idle-timeout-sec");
            psi.ArgumentList.Add("300");
            if (TrialIdleSecondsOverrideForTests > 0)
            {
                psi.ArgumentList.Add("--trial-idle-sec");
                psi.ArgumentList.Add(TrialIdleSecondsOverrideForTests.ToString());
            }

            _hostProcess = Process.Start(psi);
            if (_hostProcess == null)
                return (false, "stage_host_start_failed");

            // Kernel-guaranteed cleanup on Lilith.exe exit (no zombie browser processes!).
            _jobObject = ChildProcessJobObject.TryAttach(_hostProcess);
        }

        // Wait up to 4 seconds for /health to come online and negotiate capabilities.
        for (int i = 0; i < 20; i++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var req = CreateAuthorizedRequest(HttpMethod.Get, "/health");
                using HttpResponseMessage resp = await _http.SendAsync(req, token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string hJson = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                    ParseHealthCapabilities(hJson);
                    return (true, "");
                }
            }
            catch { }
            await Task.Delay(200, token).ConfigureAwait(false);
        }

        return (false, "stage_host_health_timeout");
    }

    private void ParseHealthCapabilities(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            _hostProtocolVersion = root.TryGetProperty("protocol_version", out JsonElement pv) && pv.TryGetInt32(out int v) ? v : 1;
            bool supportsTrial = false;
            if (root.TryGetProperty("capabilities", out JsonElement caps) && caps.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in caps.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String
                        && string.Equals(item.GetString(), "trial_v1", StringComparison.Ordinal))
                    {
                        supportsTrial = true;
                        break;
                    }
                }
            }
            _hostSupportsTrialV1 = supportsTrial;
        }
        catch
        {
            _hostProtocolVersion = 1;
            _hostSupportsTrialV1 = false;
        }
    }

    public Task<StageRenderResult> PresentAsync(string relPath, string title, int width, int height, CancellationToken token)
        => SendRenderRequestAsync("/present", relPath, title, width, height, token);

    public Task<StageRenderResult> PreviewAsync(string relPath, CancellationToken token)
        => SendRenderRequestAsync("/preview", relPath, relPath, StageAirlockPolicy.DefaultStageWidth, StageAirlockPolicy.DefaultStageHeight, token);

    public Task<StageRenderResult> PreviewAsync(string relPath, int width, int height, CancellationToken token)
        => SendRenderRequestAsync("/preview", relPath, relPath, width, height, token);

    public async Task<StageTrialResult> StartTrialAsync(string relPath, int width, int height, int baselineWaitMs, CancellationToken token)
    {
        var (ready, failure) = await EnsureHostRunningAsync(token).ConfigureAwait(false);
        if (!ready) return StageTrialResult.Failure(failure, failure, path: relPath);
        if (!_hostSupportsTrialV1)
            return StageTrialResult.Failure("host_unsupported", "stage_host_does_not_support_trial", path: relPath);

        int clampedW = StageAirlockPolicy.ClampStageWidth(width);
        int clampedH = StageAirlockPolicy.ClampStageHeight(height);
        string body = JsonSerializer.Serialize(new
        {
            path = relPath,
            width = clampedW,
            height = clampedH,
            baseline_wait_ms = Math.Clamp(baselineWaitMs, 0, 600)
        });
        return await SendTrialRequestAsync("/trial/start", body, relPath, "", isSideEffectful: false, token).ConfigureAwait(false);
    }

    public async Task<StageTrialResult> ActTrialAsync(
        string trialId, string op, int expectedFrameSeq, string opId,
        int x, int y, int toX, int toY, int waitMs, CancellationToken token)
    {
        var (ready, failure) = await EnsureHostRunningAsync(token).ConfigureAwait(false);
        if (!ready) return StageTrialResult.Failure(failure, failure, trialId: trialId);
        if (!_hostSupportsTrialV1)
            return StageTrialResult.Failure("host_unsupported", "stage_host_does_not_support_trial", trialId: trialId);

        bool sideEffectful = !string.Equals(op, "wait", StringComparison.OrdinalIgnoreCase);
        string body = JsonSerializer.Serialize(new
        {
            trial_id = trialId,
            op,
            frame_seq = expectedFrameSeq,
            op_id = opId,
            x,
            y,
            to_x = toX,
            to_y = toY,
            wait_ms = waitMs
        });
        return await SendTrialRequestAsync("/trial/act", body, "", trialId, isSideEffectful: sideEffectful, token).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string Status)> CloseTrialAsync(string trialId, CancellationToken token)
    {
        bool running;
        lock (_procLock) running = _hostProcess is { HasExited: false } && _port > 0 && _token.Length > 0;
        if (!running || !_hostSupportsTrialV1)
            return (true, "not_running");
        try
        {
            string body = JsonSerializer.Serialize(new { trial_id = trialId ?? "" });
            using var req = CreateAuthorizedRequest(HttpMethod.Post, "/trial/close");
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _http.SendAsync(req, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, "http_" + (int)resp.StatusCode);
            return (true, "trial_closed");
        }
        catch
        {
            return (false, "close_failed");
        }
    }

    internal async Task<string> GetTrialStatusJsonAsync(CancellationToken token)
    {
        bool running;
        lock (_procLock) running = _hostProcess is { HasExited: false } && _port > 0 && _token.Length > 0;
        if (!running) return "{\"active\":false,\"host_running\":false}";
        try
        {
            using var req = CreateAuthorizedRequest(HttpMethod.Get, "/trial/status");
            using HttpResponseMessage resp = await _http.SendAsync(req, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return "{\"active\":false,\"status\":\"http_" + (int)resp.StatusCode + "\"}";
            return await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        catch
        {
            return "{\"active\":false,\"status\":\"error\"}";
        }
    }

    private async Task<StageTrialResult> SendTrialRequestAsync(
        string route, string body, string fallbackPath, string fallbackTrialId, bool isSideEffectful, CancellationToken token)
    {
        try
        {
            using var req = CreateAuthorizedRequest(HttpMethod.Post, route);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _http.SendAsync(req, token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return StageTrialResult.Failure("host_unsupported", "stage_host_does_not_support_trial", fallbackTrialId, fallbackPath);
            string json = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return StageTrialResult.Failure(
                    isSideEffectful ? "execution_uncertain" : "stage_host_error",
                    "http_" + (int)resp.StatusCode,
                    fallbackTrialId,
                    fallbackPath,
                    uncertain: isSideEffectful);

            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            string status = Str(root, "status", "unknown");
            string reason = Str(root, "reason", "");
            string trialId = Str(root, "trial_id", fallbackTrialId);
            string path = Str(root, "path", fallbackPath);
            string loadedSha = Str(root, "loaded_bytes_sha256", "");
            int loadedLen = Int(root, "loaded_bytes_len", 0);
            int frameSeq = Int(root, "frame_seq", 0);
            int opSeq = Int(root, "op_seq", 0);
            int width = Int(root, "width", 0);
            int height = Int(root, "height", 0);
            int imgW = Int(root, "image_width", width);
            int imgH = Int(root, "image_height", height);
            double scale = Dbl(root, "device_scale", 1.0);
            bool inputDispatched = Bool(root, "input_dispatched");
            string inputMech = Str(root, "input_mechanism", "none");
            bool animNoInput = Bool(root, "animated_without_input");
            bool frameChanged = Bool(root, "frame_changed");
            bool domChanged = Bool(root, "dom_text_changed");
            bool reloaded = Bool(root, "reloaded");
            bool vpChanged = Bool(root, "viewport_changed");
            string frameSha = Str(root, "frame_sha256", "");
            int framePngBytes = Int(root, "frame_png_bytes", 0);
            long elapsedMs = Lng(root, "elapsed_ms", 0);
            string[] jsErrors = StrArray(root, "js_errors");
            string[] privacyBlocks = StrArray(root, "privacy_blocks");
            string emitsJson = root.TryGetProperty("page_emits", out JsonElement emEl) ? emEl.GetRawText() : "[]";
            string a11yJson = root.TryGetProperty("a11y_snapshot", out JsonElement a11yEl) ? a11yEl.GetRawText() : "{}";
            string hitJson = root.TryGetProperty("hit_target", out JsonElement hitEl) ? hitEl.GetRawText() : "null";
            bool captured = Bool(root, "preview_captured");
            VisionImage? previewImg = null;
            if (captured && root.TryGetProperty("preview_png_base64", out JsonElement b64El) && b64El.ValueKind == JsonValueKind.String)
            {
                string b64 = b64El.GetString() ?? "";
                if (b64.Length > 0)
                {
                    previewImg = new VisionImage
                    {
                        DataUrl = "data:image/png;base64," + b64,
                        Width = imgW > 0 ? imgW : width,
                        Height = imgH > 0 ? imgH : height,
                        CapturedAt = DateTimeOffset.UtcNow,
                        CaptureOutcome = "stage_trial"
                    };
                }
            }
            bool ok = status is "trial_started" or "trial_step_ok";
            return new StageTrialResult(
                ok, status, reason, trialId, path, loadedSha, loadedLen, frameSeq, opSeq,
                width, height, imgW, imgH, scale, inputDispatched, false, inputMech,
                animNoInput, frameChanged, domChanged, reloaded, vpChanged, frameSha, framePngBytes,
                jsErrors, emitsJson, privacyBlocks, a11yJson, hitJson, elapsedMs, captured, previewImg)
            {
                StorageIsolated = Bool(root, "storage_isolated"),
                AudioMuted = Bool(root, "audio_muted"),
                PageResizeRequested = Str(root, "page_resize_requested", "")
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // If an input request failed/timed out in flight, the click/drag MAY have executed on host;
            // report explicit uncertainty and NEVER automatically replay!
            return StageTrialResult.Failure(
                isSideEffectful ? "execution_uncertain" : "stage_host_error",
                ex.GetType().Name,
                fallbackTrialId,
                fallbackPath,
                uncertain: isSideEffectful);
        }
    }

    private async Task<StageRenderResult> SendRenderRequestAsync(
        string route, string relPath, string title, int width, int height, CancellationToken token)
    {
        var (ready, failure) = await EnsureHostRunningAsync(token).ConfigureAwait(false);
        if (!ready)
        {
            return new StageRenderResult(false, failure, failure, Array.Empty<string>(), false, null);
        }

        try
        {
            int clampedW = StageAirlockPolicy.ClampStageWidth(width);
            int clampedH = StageAirlockPolicy.ClampStageHeight(height);
            string body = JsonSerializer.Serialize(new
            {
                path = relPath,
                title = title ?? "",
                width = clampedW,
                height = clampedH
            });
            using var req = CreateAuthorizedRequest(HttpMethod.Post, route);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _http.SendAsync(req, token).ConfigureAwait(false);
            string json = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new StageRenderResult(false, "stage_host_error", "http_" + (int)resp.StatusCode, Array.Empty<string>(), false, null);

            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            string status = Str(root, "status", "unknown");
            string reason = Str(root, "reason", "");
            string loadedSha = Str(root, "loaded_bytes_sha256", "");
            string[] jsErrors = StrArray(root, "js_errors");
            bool captured = Bool(root, "preview_captured");
            VisionImage? previewImg = null;
            if (captured && root.TryGetProperty("preview_png_base64", out JsonElement b64El) && b64El.ValueKind == JsonValueKind.String)
            {
                string b64 = b64El.GetString() ?? "";
                if (b64.Length > 0)
                {
                    previewImg = new VisionImage
                    {
                        DataUrl = "data:image/png;base64," + b64,
                        Width = clampedW,
                        Height = clampedH,
                        CapturedAt = DateTimeOffset.UtcNow,
                        CaptureOutcome = "stage_preview"
                    };
                }
            }
            bool ok = status is "presented" or "previewed";
            return new StageRenderResult(ok, status, reason, jsErrors, captured, previewImg)
            {
                LoadedBytesSha256 = loadedSha
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new StageRenderResult(false, "stage_host_error", ex.GetType().Name, Array.Empty<string>(), false, null);
        }
    }

    public async Task<IReadOnlyList<StageInteractionEvent>> PollEventsAsync(CancellationToken token) =>
        (await PollStatusAndEventsAsync(token).ConfigureAwait(false)).Events;

    public async Task<StagePollResult> PollStatusAndEventsAsync(CancellationToken token)
    {
        bool running;
        lock (_procLock) running = _hostProcess is { HasExited: false } && _port > 0 && _token.Length > 0;
        if (!running) return new StagePollResult(Array.Empty<StageInteractionEvent>(), false, false, "");

        try
        {
            using var req = CreateAuthorizedRequest(HttpMethod.Get, "/events");
            using HttpResponseMessage resp = await _http.SendAsync(req, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return new StagePollResult(Array.Empty<StageInteractionEvent>(), false, false, "");
            string json = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            bool statusKnown = doc.RootElement.TryGetProperty("window_visible", out JsonElement visEl)
                && (visEl.ValueKind == JsonValueKind.True || visEl.ValueKind == JsonValueKind.False);
            bool windowVisible = statusKnown && visEl.ValueKind == JsonValueKind.True;
            string presentedPath = Str(doc.RootElement, "presented_path", "");
            var list = new List<StageInteractionEvent>();
            if (doc.RootElement.TryGetProperty("events", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in arr.EnumerateArray())
                {
                    string rawItem = item.GetRawText();
                    if (StageAirlockPolicy.TrySanitizeWebMessage(rawItem, out string ev, out string detail))
                        list.Add(new StageInteractionEvent(ev, detail, DateTimeOffset.UtcNow)
                        { DocumentPath = Str(item, "document_path", "") });
                }
            }
            return new StagePollResult(list, statusKnown, windowVisible, presentedPath);
        }
        catch
        {
            return new StagePollResult(Array.Empty<StageInteractionEvent>(), false, false, "");
        }
    }

    private static string Str(JsonElement root, string key, string fallback) =>
        root.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? fallback) : fallback;

    private static int Int(JsonElement root, string key, int fallback) =>
        root.TryGetProperty(key, out JsonElement el) && el.TryGetInt32(out int v) ? v : fallback;

    private static long Lng(JsonElement root, string key, long fallback) =>
        root.TryGetProperty(key, out JsonElement el) && el.TryGetInt64(out long v) ? v : fallback;

    private static double Dbl(JsonElement root, string key, double fallback) =>
        root.TryGetProperty(key, out JsonElement el) && el.TryGetDouble(out double v) ? v : fallback;

    private static bool Bool(JsonElement root, string key) =>
        root.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.True;

    private static string[] StrArray(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        var list = new List<string>();
        foreach (JsonElement e in arr.EnumerateArray())
            if (e.ValueKind == JsonValueKind.String) list.Add(e.GetString() ?? "");
        return list.ToArray();
    }

    private HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string route)
    {
        var req = new HttpRequestMessage(method, $"http://127.0.0.1:{_port}{route}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return req;
    }

    private static int AllocateEphemeralLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private void StopHostLocked()
    {
        if (_hostProcess != null)
        {
            try { if (!_hostProcess.HasExited) _hostProcess.Kill(true); } catch { }
            try { _hostProcess.Dispose(); } catch { }
            _hostProcess = null;
        }
        _jobObject?.Dispose();
        _jobObject = null;
        _port = 0;
        _token = "";
        _hostProtocolVersion = 1;
        _hostSupportsTrialV1 = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_procLock) StopHostLocked();
        _http.Dispose();
    }
}
