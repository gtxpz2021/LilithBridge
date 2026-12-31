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
    internal string SharedSession { get; init; } = "";
    internal bool PlayEnabled { get; init; }
    internal int ViewportWidth { get; init; }
    internal int ViewportHeight { get; init; }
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
    internal string PenSheet { get; init; } = "";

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
    string PresentedPath)
{
    internal string Session { get; init; } = "";
    internal string Grant { get; init; } = "";
    internal string EntryHash { get; init; } = "";
    internal int HandoffNumber { get; init; }
    internal bool PlayTurn { get; init; }
    internal string ShadeMove {get;init;}="";
    internal int ShadeSeq {get;init;}
}

/// <summary>
/// Out-of-process manager for LilithStageHost.exe (zero WebView2Loader.dll in Lilith.exe!).
/// Binds LilithStageHost.exe to ChildProcessJobObject (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE),
/// speaks over loopback HTTP with ephemeral port + random Bearer token, returns CapturePreviewAsync
/// visual feedback + window.onerror diagnostics, supports isolated private trial_v1 when host
/// advertises capability, and degrades cleanly on older hosts or missing WebView2 Runtime.
/// </summary>
internal sealed partial class LilithStageClient : IDisposable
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
    internal bool IsHostRunning
    {
        get { lock (_procLock) return _hostProcess is { HasExited: false }; }
    }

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
            _token = PortCompat.ToHexString(PortCompat.RandomBytes(32)).ToLowerInvariant();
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
            psi.AddArgument("--room");
            psi.AddArgument(_roomRoot);
            psi.AddArgument("--udf");
            psi.AddArgument(udfDir);
            psi.AddArgument("--port");
            psi.AddArgument(_port.ToString());
            psi.AddArgument("--token");
            psi.AddArgument(_token);
            psi.AddArgument("--idle-timeout-sec");
            psi.AddArgument("300");
            if (TrialIdleSecondsOverrideForTests > 0)
            {
                psi.AddArgument("--trial-idle-sec");
                psi.AddArgument(TrialIdleSecondsOverrideForTests.ToString());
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

    internal Task<StageRenderResult> PresentWithHandoffAsync(string path, string title, int width, int height, CancellationToken token)
        => SendRenderRequestAsync("/present", path, title, width, height, token, true);

    // Only a locally embedded, unmodified work can opt into polling offers.
    internal Task<StageRenderResult> PresentTideAsync(string path, string title, int width, int height,
        string expectedHash, CancellationToken token)
        => SendRenderRequestAsync("/present", path, title, width, height, token, true, expectedHash);

    // Games she builds can instead wait for one reply to a real player gesture.
    internal Task<StageRenderResult> PresentPlayAsync(string path, string title, int width, int height,
        string expectedHash, CancellationToken token, string ferrySign = "")
        => SendRenderRequestAsync("/present", path, title, width, height, token, true, playHash:expectedHash, ferrySign:ferrySign);

    internal Task<StageTrialResult> PlayAsync(string grant, int frame, string move, string line, CancellationToken token, RopePull? grip = null)
    {
        lock (_procLock)
        {
            if (_hostProcess is not { HasExited: false } || grant.Length != 32)
                return Task.FromResult(StageTrialResult.Failure("handoff_expired", "no_live_window"));
        }
        string body = grip == null ? JsonSerializer.Serialize(new { grant, op = "play", frame_seq = frame, move, line })
            : JsonSerializer.Serialize(new { grant, op = "play", frame_seq = frame, move, line, pull=grip.rule, samples=grip.samples });
        return SendTrialRequestAsync("/shared", body, "", "", true, token);
    }

    internal Task<StageTrialResult> TestOrLendAsync(string grant,int frame,string strokes,int sample,string pen,string program,bool lend,CancellationToken token)
    {
        lock (_procLock)
        {
            if (_hostProcess is not { HasExited: false } || grant.Length!=32)
                return Task.FromResult(StageTrialResult.Failure("handoff_expired","no_live_window"));
        }
        string body=lend
            ? JsonSerializer.Serialize(new { grant, op="lend",frame_seq=frame,pen_name=pen,pen_source=program })
            : JsonSerializer.Serialize(new { grant, op="draw",frame_seq=frame,strokes,sketch=true,sample });
        if(body.Length>63000)
            return Task.FromResult(StageTrialResult.Failure("invalid_strokes","program_too_large"));
        return SendTrialRequestAsync("/shared",body,"","",lend,token);
    }

    internal Task<StageTrialResult> DrawAsync(string grant, int frame, string strokes, bool replaceLast, bool sketch, CancellationToken token, string pen = "", string source = "")
    {
        lock (_procLock)
        {
            if (_hostProcess is not { HasExited: false } || grant.Length != 32)
                return Task.FromResult(StageTrialResult.Failure("handoff_expired", "no_live_window"));
        }
        // Lending is optional. A large escaped program must never spoil a drawing.
        string body = !sketch && pen.Length > 0 && source.Length > 0
            ? JsonSerializer.Serialize(new { grant, op = "draw", frame_seq = frame, strokes, replace_last = replaceLast, sketch, pen_name=pen, pen_source=source }) : "";
        if (body.Length is 0 or > 63000)
            body = JsonSerializer.Serialize(new { grant, op = "draw", frame_seq = frame, strokes, replace_last = replaceLast, sketch });
        return SendTrialRequestAsync("/shared", body, "", "", !sketch, token);
    }

    // A vanished public session never starts a fresh host or replays an input.
    internal Task<StageTrialResult> SharedAsync(string grant, string op, int frame, int x, int y, int toX, int toY, CancellationToken token)
    {
        lock (_procLock)
        {
            if (_hostProcess is not { HasExited: false } || grant.Length != 32)
                return Task.FromResult(StageTrialResult.Failure("handoff_expired", "no_live_window"));
        }
        string body = JsonSerializer.Serialize(new { grant, op, frame_seq = frame, x, y, to_x = toX, to_y = toY });
        return SendTrialRequestAsync("/shared", body, "", "", op is "click" or "drag", token);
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

    internal Task<StageTrialResult> ReplyInTrialAsync(string trialId, string opId, LilithRoomToolArgs args, CancellationToken token)
    {
        string body = JsonSerializer.Serialize(new {
            trial_id=trialId, op="reply", frame_seq=args.TrialFrameSeq, op_id=opId,
            question=args.PrivateQuestion, move=args.GameMove, line=args.Content
        });
        return SendTrialRequestAsync("/trial/act",body,"",trialId,isSideEffectful:true,token);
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
                        CaptureOutcome = route == "/shared" ? "stage_shared" : "stage_trial"
                    };
                }
            }
            bool ok = route == "/shared"
                ? status is "paper_sketch" or "pen_lent" or "shared_observed" or "shared_moved" or "handed_back" or "shared_sent_no_frame"
                : status is "trial_started" or "trial_step_ok";
            return new StageTrialResult(
                ok, status, reason, trialId, path, loadedSha, loadedLen, frameSeq, opSeq,
                width, height, imgW, imgH, scale, inputDispatched, status == "execution_uncertain", inputMech,
                animNoInput, frameChanged, domChanged, reloaded, vpChanged, frameSha, framePngBytes,
                jsErrors, emitsJson, privacyBlocks, a11yJson, hitJson, elapsedMs, captured, previewImg)
            {
                StorageIsolated = Bool(root, "storage_isolated"),
                AudioMuted = Bool(root, "audio_muted"),
                PageResizeRequested = Str(root, "page_resize_requested", ""),
                PenSheet = route == "/shared" && status == "shared_observed" ? Str(root, "pen_sheet", "") : ""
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
        string route, string relPath, string title, int width, int height, CancellationToken token, bool handoff = false, string autoHash = "", string playHash = "", string ferrySign = "")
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
                handoff = handoff ? 1 : 0,
                auto_sha256 = autoHash,
                play_sha256 = playHash,
                ferry_sign = ferrySign,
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
            // The public host can shrink the content area to the monitor work area.
            int actualW = Int(root, "width", 0), actualH = Int(root, "height", 0);
            if (!LilithRoomSandbox.ValidViewport(actualW, actualH)) actualW = actualH = 0;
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
                        Width = actualW > 0 ? actualW : clampedW,
                        Height = actualH > 0 ? actualH : clampedH,
                        CapturedAt = DateTimeOffset.UtcNow,
                        CaptureOutcome = "stage_preview"
                    };
                }
            }
            bool ok = status is "presented" or "previewed";
            return new StageRenderResult(ok, status, reason, jsErrors, captured, previewImg)
            {
                SharedSession = Str(root, "shared_session", ""),
                PlayEnabled = Bool(root, "play_enabled"),
                ViewportWidth = actualW,
                ViewportHeight = actualH,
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

    public Task<StagePollResult> PollStatusAndEventsAsync(CancellationToken token) => ReadPublicAsync("", token);
    internal async Task<bool> ReportHeatAsync(string session, string run, string route, string idea, string move, CancellationToken token)
    {
        string body=JsonSerializer.Serialize(new {op="sideline",session,run,route,idea,move});
        var step=await SendTrialRequestAsync("/shared",body,"","",true,token).ConfigureAwait(false);
        return step.Status=="at_track";
    }

    internal Task<StagePollResult> OpenPaperAsync(string session, CancellationToken token) => ReadPublicAsync(session, token);

    private async Task<StagePollResult> ReadPublicAsync(string session, CancellationToken token)
    {
        bool running;
        lock (_procLock) running = _hostProcess is { HasExited: false } && _port > 0 && _token.Length > 0;
        if (!running) return new StagePollResult(Array.Empty<StageInteractionEvent>(), false, false, "");

        try
        {
            using var req = session.Length == 32 ? CreateAuthorizedRequest(HttpMethod.Post, "/shared")
                : CreateAuthorizedRequest(HttpMethod.Get, "/events");
            if (session.Length == 32)
                req.Content = new StringContent(JsonSerializer.Serialize(new { op = "paper", session }), Encoding.UTF8, "application/json");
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
            return new StagePollResult(list, statusKnown, windowVisible, presentedPath)
            {
                Session = Str(doc.RootElement, "shared_session", ""),
                Grant = Str(doc.RootElement, "shared_grant", ""),
                EntryHash = Str(doc.RootElement, "loaded_bytes_sha256", ""),
                HandoffNumber = Int(doc.RootElement, "handoff_number", 0),
                ShadeMove=Str(doc.RootElement,"sun_move",""),ShadeSeq=Int(doc.RootElement,"sun_seq",0),
                PlayTurn = Bool(doc.RootElement, "play_turn")
            };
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
            try { if (!_hostProcess.HasExited) PortCompat.KillProcessTree(_hostProcess); } catch { }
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
