using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed record WorkbenchDelegateArgs(string Goal, string TargetFile, string StyleNotes);

internal sealed record WorkbenchJobResult(bool Ok, string Status, string JobId, string DraftRelativePath, string Reason);

/// <summary>
/// Optional loopback exoskeleton client for @deepseek-ai/dsh Cordis workbench plugin.
/// Default disabled (zero Node.js dependency for normal players). When enabled and healthy,
/// exposes workbench_delegate whose output is locked strictly to LilithRoom/drafts/ and
/// requires Lilith's personal room_read / room_preview before room_present.
/// </summary>
internal sealed class WorkbenchExoskeletonClient : IDisposable
{
    public const string ToolName = "workbench_delegate";
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly string _tokenPath;
    private bool _isHealthyOnline;
    private DateTimeOffset _lastProbeUtc = DateTimeOffset.MinValue;

    public bool IsHealthyOnline => _isHealthyOnline;

    public WorkbenchExoskeletonClient(string dataRoot)
    {
        _tokenPath = Path.Combine(Path.GetFullPath(dataRoot), "state", "workbench.token");
    }

    public static object ToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = ToolName,
            description = "把较复杂的小网页/交互原型初稿委派给本地隔离工坊（dsh）在 LilithRoom/drafts/ 中搭建。工坊产出不会直接展示给玩家——你必须先自己调用 room_read 或 room_preview 过目/改台词后，才能用 room_present 端上桌面。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    goal = new { type = "string", description = "你要工坊搭建的目标原型描述（<=300字）" },
                    target_file = new { type = "string", description = "可选，草稿文件名（自动锁定在 drafts/ 下，如 clock.html）" },
                    style_notes = new { type = "string", description = "可选，视觉风格或交互要求（<=180字）" }
                },
                required = new[] { "goal" },
                additionalProperties = false
            }
        }
    };

    public static bool TryParseArguments(string json, out WorkbenchDelegateArgs? args, out string error)
    {
        args = null;
        error = "";
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { error = "arguments were not valid JSON"; return false; }
        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "arguments must be an object"; return false; }
            if (!root.TryGetProperty("goal", out JsonElement gEl) || gEl.ValueKind != JsonValueKind.String)
            { error = "goal string is required"; return false; }
            string goal = MemoryStore.Clean(gEl.GetString() ?? "").Trim();
            if (goal.Length == 0) { error = "goal cannot be empty"; return false; }
            if (goal.Length > 300) goal = goal[..300].TrimEnd();

            string targetFile = "";
            if (root.TryGetProperty("target_file", out JsonElement tEl) && tEl.ValueKind != JsonValueKind.Null)
            {
                if (tEl.ValueKind != JsonValueKind.String) { error = "target_file must be a string"; return false; }
                targetFile = (tEl.GetString() ?? "").Trim();
            }
            string styleNotes = "";
            if (root.TryGetProperty("style_notes", out JsonElement sEl) && sEl.ValueKind != JsonValueKind.Null)
            {
                if (sEl.ValueKind != JsonValueKind.String) { error = "style_notes must be a string"; return false; }
                styleNotes = MemoryStore.Clean(sEl.GetString() ?? "").Trim();
                if (styleNotes.Length > 180) styleNotes = styleNotes[..180].TrimEnd();
            }
            args = new WorkbenchDelegateArgs(goal, targetFile, styleNotes);
            return true;
        }
    }

    /// <summary>
    /// Locks any requested target_file strictly inside drafts/ with zero path escape.
    /// </summary>
    public static bool TryNormalizeDraftTarget(string? rawTarget, out string draftRelPath, out string error)
    {
        draftRelPath = "";
        error = "";
        string raw = (rawTarget ?? "").Trim().Replace('\\', '/');
        if (raw.Length == 0)
        {
            draftRelPath = $"drafts/proto-{DateTimeOffset.UtcNow:HHmmss}.html";
            return true;
        }
        if (raw.Contains("..") || raw.Contains(':') || raw.StartsWith("/", StringComparison.Ordinal))
        {
            error = "target_file_must_stay_inside_drafts";
            return false;
        }
        if (!raw.StartsWith("drafts/", StringComparison.OrdinalIgnoreCase))
            raw = "drafts/" + raw;
        if (!LilithRoomSandbox.IsDraftPath(raw))
        {
            error = "target_file_must_stay_inside_drafts";
            return false;
        }
        string ext = Path.GetExtension(raw);
        if (ext.Length == 0) raw += ".html";
        draftRelPath = raw;
        return true;
    }

    public string EnsureToken()
    {
        try
        {
            if (File.Exists(_tokenPath))
            {
                string existing = File.ReadAllText(_tokenPath, Encoding.UTF8).Trim();
                if (existing.Length >= 32) return existing;
            }
            string? dir = Path.GetDirectoryName(_tokenPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string generated = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            File.WriteAllText(_tokenPath, generated, new UTF8Encoding(false));
            return generated;
        }
        catch
        {
            return "";
        }
    }

    public static bool IsLoopbackEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return false;
        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out Uri? uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;
    }

    public async Task<bool> ProbeHealthAsync(BridgeConfig config, CancellationToken token)
    {
        _lastProbeUtc = DateTimeOffset.UtcNow;
        if (config == null || !config.WorkbenchEnabled || !IsLoopbackEndpoint(config.WorkbenchEndpoint))
        {
            _isHealthyOnline = false;
            return false;
        }

        string authToken = EnsureToken();
        if (authToken.Length == 0)
        {
            _isHealthyOnline = false;
            return false;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            string url = config.WorkbenchEndpoint.TrimEnd('/') + "/health";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
            using HttpResponseMessage resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _isHealthyOnline = false;
                return false;
            }
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(body);
            _isHealthyOnline = doc.RootElement.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
            return _isHealthyOnline;
        }
        catch
        {
            _isHealthyOnline = false;
            return false;
        }
    }

    public bool ShouldProbeNow(DateTimeOffset nowUtc) => (nowUtc - _lastProbeUtc).TotalSeconds >= 20;

    public async Task<WorkbenchJobResult> SubmitJobAsync(
        BridgeConfig config, WorkbenchDelegateArgs args, CancellationToken token)
    {
        if (config == null || !config.WorkbenchEnabled || !IsLoopbackEndpoint(config.WorkbenchEndpoint))
            return new WorkbenchJobResult(false, "offline", "", "", "workbench_disabled_or_non_loopback");

        if (!TryNormalizeDraftTarget(args.TargetFile, out string draftRel, out string normErr))
            return new WorkbenchJobResult(false, "invalid_arguments", "", "", normErr);

        string authToken = EnsureToken();
        string jobId = "job-" + Guid.NewGuid().ToString("N")[..12];

        try
        {
            string url = config.WorkbenchEndpoint.TrimEnd('/') + "/jobs";
            string body = JsonSerializer.Serialize(new
            {
                job_id = jobId,
                goal = args.Goal,
                target_file = draftRel,
                style_notes = args.StyleNotes
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
            using HttpResponseMessage resp = await _http.SendAsync(req, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _isHealthyOnline = false;
                return new WorkbenchJobResult(false, "offline", jobId, draftRel, "http_" + (int)resp.StatusCode);
            }
            return new WorkbenchJobResult(true, "submitted", jobId, draftRel, "");
        }
        catch (Exception ex)
        {
            _isHealthyOnline = false;
            return new WorkbenchJobResult(false, "offline", jobId, draftRel, ex.GetType().Name);
        }
    }

    public void Dispose() => _http.Dispose();
}
