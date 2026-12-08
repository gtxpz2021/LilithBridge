using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LilithStageHost;

internal static class StageAirlock
{
    public const string VirtualHost = "lilith.room";
    public const int MaxWebMessageBytes = 1024;
    public const string StrictCsp =
        "default-src 'self' https://lilith.room 'unsafe-inline' data: blob:; " +
        "connect-src https://lilith.room; frame-src 'none'; object-src 'none';";

    /// <summary>
    /// Layer 2 Airlock: Strictly allows ONLY https://lilith.room/...
    /// Blocks 100% of external internet domains, loopback ports (127.0.0.1 / localhost),
    /// LAN IPs, file://, ws://, wss://, and http://.
    /// </summary>
    public static bool IsAllowedResourceUri(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
            return false;
        if (!Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out Uri? uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(uri.Host, VirtualHost, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return false;
        if (uri.Port != 443)
            return false;
        return true;
    }

    public static string BuildInitBridgeScript()
    {
        string escapedCsp = StrictCsp.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return
            "(function(){" +
            "try{" +
            "  var head = document.head || document.documentElement;" +
            "  if (head && !document.querySelector('meta[http-equiv=\"Content-Security-Policy\"]')){" +
            "    var m = document.createElement('meta');" +
            "    m.httpEquiv = 'Content-Security-Policy';" +
            "    m.content = \"" + escapedCsp + "\";" +
            "    head.insertBefore(m, head.firstChild);" +
            "  }" +
            "}catch(_){}" +
            "function post(obj){" +
            "  try{" +
            "    var s = JSON.stringify(obj);" +
            "    if (s.length <= 1024 && window.chrome && window.chrome.webview) window.chrome.webview.postMessage(s);" +
            "  }catch(_){}" +
            "}" +
            "window.lilithStage = Object.freeze({" +
            "  emit: function(event, detail){" +
            "    post({ kind: 'stage_event', event: String(event || '').slice(0, 80), detail: detail == null ? '' : String(detail).slice(0, 600) });" +
            "  }" +
            "});" +
            "window.addEventListener('error', function(e){" +
            "  post({ kind: 'js_error', message: String((e && e.message) || 'runtime error').slice(0, 300), line: (e && e.lineno) || 0 });" +
            "});" +
            "window.addEventListener('unhandledrejection', function(e){" +
            "  var r = e && e.reason ? (e.reason.message || String(e.reason)) : 'unhandledrejection';" +
            "  post({ kind: 'js_error', message: String(r).slice(0, 300), line: 0 });" +
            "});" +
            "})();";
    }
}

internal sealed class StageForm : Form
{
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly string _roomRoot;
    private readonly string _udfDir;
    private readonly WebView2 _webView = new();
    private readonly Panel _header = new();
    private readonly Label _titleLabel = new();
    private readonly Button _hideBtn = new();
    private readonly List<string> _jsErrors = new();
    private readonly ConcurrentQueue<object> _eventsQueue = new();
    private readonly object _errLock = new();

    private CoreWebView2Environment? _env;
    private bool _initialized;
    private TaskCompletionSource<bool>? _navTcs;
    private Point _dragStart;
    private bool _dragging;

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    public StageForm(string roomRoot, string udfDir)
    {
        _roomRoot = Path.GetFullPath(roomRoot);
        _udfDir = Path.GetFullPath(udfDir);

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(14, 19, 26);
        Size = new Size(380, 320);

        _header.Dock = DockStyle.Top;
        _header.Height = 28;
        _header.BackColor = Color.FromArgb(20, 29, 38);
        _header.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) { _dragging = true; _dragStart = e.Location; } };
        _header.MouseMove += (_, e) => { if (_dragging) Location = new Point(Left + e.X - _dragStart.X, Top + e.Y - _dragStart.Y); };
        _header.MouseUp += (_, _) => _dragging = false;

        _titleLabel.Text = "Lilith Room";
        _titleLabel.ForeColor = Color.FromArgb(220, 234, 242);
        _titleLabel.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
        _titleLabel.AutoSize = false;
        _titleLabel.Dock = DockStyle.Fill;
        _titleLabel.TextAlign = ContentAlignment.MiddleLeft;
        _titleLabel.Padding = new Padding(8, 0, 0, 0);
        _titleLabel.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) { _dragging = true; _dragStart = e.Location; } };
        _titleLabel.MouseMove += (_, e) => { if (_dragging) Location = new Point(Left + e.X - _dragStart.X, Top + e.Y - _dragStart.Y); };
        _titleLabel.MouseUp += (_, _) => _dragging = false;

        _hideBtn.Text = "×";
        _hideBtn.Dock = DockStyle.Right;
        _hideBtn.Width = 30;
        _hideBtn.FlatStyle = FlatStyle.Flat;
        _hideBtn.FlatAppearance.BorderSize = 0;
        _hideBtn.ForeColor = Color.FromArgb(180, 200, 212);
        _hideBtn.BackColor = Color.Transparent;
        _hideBtn.TabStop = false;
        _hideBtn.Click += (_, _) => Hide();

        _header.Controls.Add(_titleLabel);
        _header.Controls.Add(_hideBtn);

        _webView.Dock = DockStyle.Fill;
        Controls.Add(_webView);
        Controls.Add(_header);

        PositionAtDesktopCorner();
    }

    private void PositionAtDesktopCorner()
    {
        Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(
            Math.Max(area.Left + 16, area.Right - Width - 24),
            Math.Max(area.Top + 16, area.Bottom - Height - 24));
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        Directory.CreateDirectory(_udfDir);
        _env = await CoreWebView2Environment.CreateAsync(null, _udfDir);
        await _webView.EnsureCoreWebView2Async(_env);

        CoreWebView2 core = _webView.CoreWebView2;

        // Layer 4: Disable dangerous host surfaces completely.
        CoreWebView2Settings s = core.Settings;
        s.AreHostObjectsAllowed = false;
        s.AreDevToolsEnabled = false;
        s.AreDefaultContextMenusEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsWebMessageEnabled = true;

        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) => e.Cancel = true;

        // Layer 1: Virtual host mapping locked strictly to canonical LilithRoom path.
        core.SetVirtualHostNameToFolderMapping(
            StageAirlock.VirtualHost,
            _roomRoot,
            CoreWebView2HostResourceAccessKind.Allow);

        // Layer 2: 100% network airlock filter — blocks all non-https://lilith.room requests!
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            if (!StageAirlock.IsAllowedResourceUri(e.Request.Uri))
            {
                e.Response = _env.CreateWebResourceResponse(
                    Stream.Null,
                    403,
                    "Blocked by LilithRoom Airlock",
                    "Content-Type: text/plain; charset=utf-8");
            }
        };

        // Layer 3 & 5 & 6: Inject CSP + window.lilithStage.emit + window.onerror hooks at document start.
        await core.AddScriptToExecuteOnDocumentCreatedAsync(StageAirlock.BuildInitBridgeScript());

        core.WebMessageReceived += (_, e) => HandleWebMessage(e);
        core.NavigationCompleted += (_, e) => _navTcs?.TrySetResult(e.IsSuccess);

        _initialized = true;
    }

    private void HandleWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            string raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(raw) || Encoding.UTF8.GetByteCount(raw) > StageAirlock.MaxWebMessageBytes)
                return;
            using JsonDocument doc = JsonDocument.Parse(raw);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string kind = root.TryGetProperty("kind", out JsonElement k) && k.ValueKind == JsonValueKind.String ? (k.GetString() ?? "") : "";
            if (kind == "js_error")
            {
                string msg = root.TryGetProperty("message", out JsonElement m) && m.ValueKind == JsonValueKind.String ? (m.GetString() ?? "") : "js_error";
                int line = root.TryGetProperty("line", out JsonElement l) && l.TryGetInt32(out int ln) ? ln : 0;
                lock (_errLock)
                {
                    if (_jsErrors.Count < 8)
                        _jsErrors.Add(line > 0 ? $"L{line}: {msg}" : msg);
                }
            }
            else if (kind == "stage_event")
            {
                string ev = root.TryGetProperty("event", out JsonElement evEl) && evEl.ValueKind == JsonValueKind.String ? (evEl.GetString() ?? "") : "";
                string detail = root.TryGetProperty("detail", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String ? (dEl.GetString() ?? "") : "";
                if (ev.Length > 0)
                {
                    while (_eventsQueue.Count >= 16) _eventsQueue.TryDequeue(out _);
                    _eventsQueue.Enqueue(new { @event = ev, detail, at_utc = DateTimeOffset.UtcNow.ToString("O") });
                }
            }
        }
        catch { }
    }

    public object[] DrainEvents()
    {
        var list = new List<object>();
        while (_eventsQueue.TryDequeue(out object? item))
            list.Add(item);
        return list.ToArray();
    }

    public async Task<object> RenderAsync(string relPath, string title, int width, int height, bool showWindow)
    {
        await EnsureInitializedAsync();

        int w = Math.Clamp(width, 240, 560);
        int h = Math.Clamp(height, 180, 480);
        Size = new Size(w, h + _header.Height);
        _titleLabel.Text = string.IsNullOrWhiteSpace(title) ? relPath : title;

        if (showWindow)
        {
            if (!Visible)
            {
                PositionAtDesktopCorner();
                Show();
            }
        }
        else if (!Visible)
        {
            // Keep off-screen for preview without flashing or stealing focus.
            Opacity = 0.0;
            Location = new Point(-32000, -32000);
            Show();
        }

        lock (_errLock) _jsErrors.Clear();

        string cleanRel = relPath.Replace('\\', '/').TrimStart('/');
        string uri = $"https://{StageAirlock.VirtualHost}/{cleanRel}";

        _navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _webView.CoreWebView2.Navigate(uri);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        Task completed = await Task.WhenAny(_navTcs.Task, Task.Delay(Timeout.Infinite, cts.Token));
        bool navOk = completed == _navTcs.Task && _navTcs.Task.Result;

        // Wait 350ms for CSS/Canvas/JS initial render stabilization (Section 3.2.6).
        await Task.Delay(350);

        string pngBase64 = "";
        bool previewCaptured = false;
        try
        {
            using var ms = new MemoryStream();
            await _webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
            byte[] bytes = ms.ToArray();
            if (bytes.Length > 0 && bytes.Length <= 2_000_000)
            {
                pngBase64 = Convert.ToBase64String(bytes);
                previewCaptured = true;
            }
        }
        catch { }

        if (!showWindow)
        {
            Hide();
            Opacity = 1.0;
            PositionAtDesktopCorner();
        }

        string[] errors;
        lock (_errLock) errors = _jsErrors.ToArray();

        return new
        {
            status = navOk ? (showWindow ? "presented" : "previewed") : "navigation_failed",
            uri,
            width = w,
            height = h,
            js_errors = errors,
            preview_captured = previewCaptured,
            preview_png_base64 = pngBase64
        };
    }
}

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        string roomRoot = "";
        string udfDir = "";
        string token = "";
        int port = 0;

        for (int i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--room": roomRoot = args[++i]; break;
                case "--udf": udfDir = args[++i]; break;
                case "--token": token = args[++i]; break;
                case "--port": int.TryParse(args[++i], out port); break;
            }
        }

        if (string.IsNullOrWhiteSpace(roomRoot) || string.IsNullOrWhiteSpace(udfDir)
            || string.IsNullOrWhiteSpace(token) || port <= 0)
        {
            Environment.ExitCode = 2;
            return;
        }

        ApplicationConfiguration.Initialize();
        using var form = new StageForm(roomRoot, udfDir);
        // Force handle creation on the UI STA thread before HTTP server dispatches Invoke.
        _ = form.Handle;

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        _ = Task.Run(() => ServeLoopAsync(listener, form, token));
        Application.Run();
    }

    private static async Task ServeLoopAsync(HttpListener listener, StageForm form, string expectedToken)
    {
        string expectedAuth = "Bearer " + expectedToken;
        while (listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync(); }
            catch { break; }

            _ = Task.Run(async () =>
            {
                try
                {
                    string? auth = ctx.Request.Headers["Authorization"];
                    if (!string.Equals(auth, expectedAuth, StringComparison.Ordinal))
                    {
                        await WriteJsonAsync(ctx.Response, 401, new { status = "unauthorized" });
                        return;
                    }

                    string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
                    if (ctx.Request.HttpMethod == "GET" && path == "/health")
                    {
                        await WriteJsonAsync(ctx.Response, 200, new { ok = true, host = "lilith-stage-host" });
                        return;
                    }

                    if (ctx.Request.HttpMethod == "GET" && path == "/events")
                    {
                        object[] events = form.DrainEvents();
                        await WriteJsonAsync(ctx.Response, 200, new { ok = true, events });
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && path == "/hide")
                    {
                        form.BeginInvoke((Action)(() => form.Hide()));
                        await WriteJsonAsync(ctx.Response, 200, new { status = "hidden" });
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && path == "/shutdown")
                    {
                        await WriteJsonAsync(ctx.Response, 200, new { status = "shutting_down" });
                        form.BeginInvoke((Action)(() => Application.Exit()));
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && (path == "/present" || path == "/preview"))
                    {
                        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                        string body = await reader.ReadToEndAsync();
                        using JsonDocument doc = JsonDocument.Parse(body);
                        JsonElement root = doc.RootElement;
                        string rel = root.TryGetProperty("path", out JsonElement p) ? (p.GetString() ?? "") : "";
                        string title = root.TryGetProperty("title", out JsonElement t) ? (t.GetString() ?? "") : "";
                        int width = root.TryGetProperty("width", out JsonElement w) && w.TryGetInt32(out int wi) ? wi : 380;
                        int height = root.TryGetProperty("height", out JsonElement h) && h.TryGetInt32(out int hi) ? hi : 320;
                        bool show = path == "/present";

                        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                        form.BeginInvoke((Action)(async () =>
                        {
                            try { tcs.TrySetResult(await form.RenderAsync(rel, title, width, height, show)); }
                            catch (Exception ex) { tcs.TrySetResult(new { status = "render_error", reason = ex.GetType().Name, detail = ex.Message }); }
                        }));
                        object result = await tcs.Task;
                        await WriteJsonAsync(ctx.Response, 200, result);
                        return;
                    }

                    await WriteJsonAsync(ctx.Response, 404, new { status = "not_found" });
                }
                catch (Exception ex)
                {
                    try { await WriteJsonAsync(ctx.Response, 500, new { status = "error", reason = ex.GetType().Name }); }
                    catch { }
                }
            });
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int status, object payload)
    {
        resp.StatusCode = status;
        resp.ContentType = "application/json; charset=utf-8";
        byte[] data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        resp.ContentLength64 = data.Length;
        await resp.OutputStream.WriteAsync(data, 0, data.Length);
        resp.Close();
    }
}
