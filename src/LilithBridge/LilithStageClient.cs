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
    VisionImage? PreviewImage);

internal sealed record StageInteractionEvent(string Event, string Detail, DateTimeOffset AtUtc);

/// <summary>
/// Out-of-process manager for LilithStageHost.exe (zero WebView2Loader.dll in Lilith.exe!).
/// Binds LilithStageHost.exe to ChildProcessJobObject (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE),
/// speaks over loopback HTTP with ephemeral port + random Bearer token, returns CapturePreviewAsync
/// visual feedback + window.onerror diagnostics, and degrades cleanly when WebView2 Runtime is missing.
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
    private bool _disposed;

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

            _hostProcess = Process.Start(psi);
            if (_hostProcess == null)
                return (false, "stage_host_start_failed");

            // Kernel-guaranteed cleanup on Lilith.exe exit (no zombie browser processes!).
            _jobObject = ChildProcessJobObject.TryAttach(_hostProcess);
        }

        // Wait up to 4 seconds for /health to come online.
        for (int i = 0; i < 20; i++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var req = CreateAuthorizedRequest(HttpMethod.Get, "/health");
                using HttpResponseMessage resp = await _http.SendAsync(req, token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                    return (true, "");
            }
            catch { }
            await Task.Delay(200, token).ConfigureAwait(false);
        }

        return (false, "stage_host_health_timeout");
    }

    public Task<StageRenderResult> PresentAsync(string relPath, string title, int width, int height, CancellationToken token)
        => SendRenderRequestAsync("/present", relPath, title, width, height, token);

    public Task<StageRenderResult> PreviewAsync(string relPath, CancellationToken token)
        => SendRenderRequestAsync("/preview", relPath, relPath, StageAirlockPolicy.DefaultStageWidth, StageAirlockPolicy.DefaultStageHeight, token);

    public Task<StageRenderResult> PreviewAsync(string relPath, int width, int height, CancellationToken token)
        => SendRenderRequestAsync("/preview", relPath, relPath, width, height, token);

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
            string status = root.TryGetProperty("status", out JsonElement st) ? (st.GetString() ?? "unknown") : "unknown";
            string reason = root.TryGetProperty("reason", out JsonElement rs) ? (rs.GetString() ?? "") : "";
            var jsErrors = new List<string>();
            if (root.TryGetProperty("js_errors", out JsonElement errs) && errs.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement e in errs.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.String) jsErrors.Add(e.GetString() ?? "");
            }
            bool captured = root.TryGetProperty("preview_captured", out JsonElement pc) && pc.ValueKind == JsonValueKind.True;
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
            return new StageRenderResult(ok, status, reason, jsErrors.ToArray(), captured, previewImg);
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

    public async Task<IReadOnlyList<StageInteractionEvent>> PollEventsAsync(CancellationToken token)
    {
        bool running;
        lock (_procLock) running = _hostProcess is { HasExited: false } && _port > 0 && _token.Length > 0;
        if (!running) return Array.Empty<StageInteractionEvent>();

        try
        {
            using var req = CreateAuthorizedRequest(HttpMethod.Get, "/events");
            using HttpResponseMessage resp = await _http.SendAsync(req, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return Array.Empty<StageInteractionEvent>();
            string json = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("events", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
                return Array.Empty<StageInteractionEvent>();
            var list = new List<StageInteractionEvent>();
            foreach (JsonElement item in arr.EnumerateArray())
            {
                string rawItem = item.GetRawText();
                if (StageAirlockPolicy.TrySanitizeWebMessage(rawItem, out string ev, out string detail))
                    list.Add(new StageInteractionEvent(ev, detail, DateTimeOffset.UtcNow));
            }
            return list;
        }
        catch
        {
            return Array.Empty<StageInteractionEvent>();
        }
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
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_procLock) StopHostLocked();
        _http.Dispose();
    }
}
