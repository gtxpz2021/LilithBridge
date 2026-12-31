using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using LilithBridge;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LilithStageHost;

internal static class HostAssetAirlock
{
    public static bool TryServeRoomAsset(
        CoreWebView2Environment env,
        string roomRoot,
        string requestUri,
        string expectedMainRelPath,
        out CoreWebView2WebResourceResponse? response,
        out string servedMainSha256,
        out int servedMainByteLen,
        out bool blockedExternal)
    {
        response = null;
        servedMainSha256 = "";
        servedMainByteLen = 0;
        blockedExternal = false;

        if (!StageAirlockPolicy.IsAllowedResourceUri(requestUri))
        {
            blockedExternal = true;
            response = env.CreateWebResourceResponse(
                Stream.Null,
                403,
                "Blocked by LilithRoom Airlock",
                "Content-Type: text/plain; charset=utf-8");
            return true;
        }

        if (!Uri.TryCreate(requestUri, UriKind.Absolute, out Uri? uri))
            return false;

        string relRaw = Uri.UnescapeDataString(uri.AbsolutePath ?? "/").TrimStart('/');
        if (string.IsNullOrWhiteSpace(relRaw) || relRaw.Contains("..") || relRaw.Contains(':'))
        {
            response = env.CreateWebResourceResponse(
                Stream.Null, 403, "Invalid LilithRoom Path", "Content-Type: text/plain; charset=utf-8");
            return true;
        }

        string canonRoot = Path.GetFullPath(roomRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string candidate = Path.GetFullPath(Path.Combine(canonRoot, relRaw.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(canonRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            response = env.CreateWebResourceResponse(
                Stream.Null, 403, "Path Escape Blocked", "Content-Type: text/plain; charset=utf-8");
            return true;
        }

        if (!File.Exists(candidate))
        {
            response = env.CreateWebResourceResponse(
                Stream.Null, 404, "Not Found", "Content-Type: text/plain; charset=utf-8");
            return true;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(candidate);
            string normRel = relRaw.Replace('\\', '/');
            if (!string.IsNullOrEmpty(expectedMainRelPath)
                && string.Equals(normRel, expectedMainRelPath, StringComparison.OrdinalIgnoreCase))
            {
                servedMainSha256 = ComputeSha256Hex(bytes);
                servedMainByteLen = bytes.Length;
            }
            string mime = GuessMimeType(Path.GetExtension(candidate));
            response = env.CreateWebResourceResponse(
                new MemoryStream(bytes, writable: false),
                200,
                "OK",
                $"Content-Type: {mime}\r\nCache-Control: no-store, no-cache, must-revalidate");
            return true;
        }
        catch
        {
            response = env.CreateWebResourceResponse(
                Stream.Null, 500, "Read Failed", "Content-Type: text/plain; charset=utf-8");
            return true;
        }
    }

    public static string ComputeSha256Hex(byte[] bytes)
    {
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(bytes);
        var sb = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    public static bool TryReadPngDimensions(byte[] png, out int width, out int height)
    {
        width = 0;
        height = 0;
        // Standard PNG IHDR header: 8-byte signature + 4-byte length + 4-byte "IHDR" + 4-byte big-endian W + 4-byte big-endian H.
        if (png == null || png.Length < 24) return false;
        if (png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return false;
        width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        return width > 0 && height > 0;
    }

    private static string GuessMimeType(string ext)
    {
        switch ((ext ?? "").ToLowerInvariant())
        {
            case ".html":
            case ".htm": return "text/html; charset=utf-8";
            case ".svg": return "image/svg+xml; charset=utf-8";
            case ".css": return "text/css; charset=utf-8";
            case ".js": return "application/javascript; charset=utf-8";
            case ".json": return "application/json; charset=utf-8";
            case ".png": return "image/png";
            case ".jpg":
            case ".jpeg": return "image/jpeg";
            case ".gif": return "image/gif";
            case ".webp": return "image/webp";
            case ".txt":
            case ".md": return "text/plain; charset=utf-8";
            default: return "application/octet-stream";
        }
    }
}

internal sealed partial class StageForm : Form
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_NCHITTEST = 0x0084;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;
    private const int ResizeGripPx = 6;

    private readonly string _roomRoot;
    private readonly string _udfDir;
    private readonly long _idleTimeoutMs;
    private readonly long _trialIdleTimeoutMs;
    private readonly Action _onIdleShutdown;
    private readonly WebView2 _webView = new();
    private readonly Panel _header = new();
    private readonly Label _titleLabel = new();
    private readonly Button _folderBtn = new();
    private readonly Button _pinBtn = new();
    private readonly Button _hideBtn = new();
    private readonly ToolTip _toolTip = new();
    private readonly List<string> _jsErrors = new();
    private readonly ConcurrentQueue<object> _eventsQueue = new();
    private readonly object _errLock = new();
    private readonly SemaphoreSlim _renderGate = new(1, 1);
    private readonly SemaphoreSlim _previewGate = new(1, 1);
    private readonly SemaphoreSlim _trialGate = new(1, 1);
    private readonly System.Windows.Forms.Timer _idleTimer = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private CoreWebView2Environment? _env;
    private bool _initialized;
    private PreviewForm? _previewForm;
    private TrialForm? _trialForm;
    private TaskCompletionSource<bool>? _navTcs;
    private TaskCompletionSource<bool>? _rafTcs;
    private Point _dragStart;
    private bool _dragging;
    private bool _userManuallyMoved;
    private Size _preferredContentSize = new(StageAirlockPolicy.DefaultStageWidth, StageAirlockPolicy.DefaultStageHeight);
    private long _lastActivityMs;
    private volatile bool _renderInFlight;
    private volatile bool _previewInFlight;
    private volatile bool _trialInFlight;
    private volatile string _presentedPath = "";
    private volatile bool _windowVisiblyShown;
    private string _expectedPresentRelPath = "";
    private string _lastPresentedBytesSha256 = "";

    public bool WindowVisiblyShown => _windowVisiblyShown;
    public string PresentedPath => _presentedPath;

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

    public StageForm(string roomRoot, string udfDir, int idleTimeoutSeconds, int trialIdleTimeoutSeconds, Action onIdleShutdown)
    {
        _roomRoot = Path.GetFullPath(roomRoot);
        _udfDir = Path.GetFullPath(udfDir);
        int clampedIdle = idleTimeoutSeconds < 1 ? 1 : (idleTimeoutSeconds > 86400 ? 86400 : idleTimeoutSeconds);
        _idleTimeoutMs = clampedIdle * 1000L;
        int clampedTrialIdle = trialIdleTimeoutSeconds < 1 ? 1 : (trialIdleTimeoutSeconds > 600 ? 600 : trialIdleTimeoutSeconds);
        _trialIdleTimeoutMs = clampedTrialIdle * 1000L;
        _onIdleShutdown = onIdleShutdown;
        _lastActivityMs = _clock.ElapsedMilliseconds;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(38, 52, 66);
        Padding = new Padding(1);
        MinimumSize = new Size(StageAirlockPolicy.MinStageWidth + 2, StageAirlockPolicy.MinStageHeight + 30);
        MaximumSize = new Size(1280, 960);
        Size = new Size(StageAirlockPolicy.DefaultStageWidth + 2, StageAirlockPolicy.DefaultStageHeight + 30);

        _header.Dock = DockStyle.Top;
        _header.Height = 28;
        _header.BackColor = Color.FromArgb(20, 29, 38);
        _header.MouseDown += OnHeaderMouseDown;
        _header.MouseMove += OnHeaderMouseMove;
        _header.MouseUp += OnHeaderMouseUp;
        _header.DoubleClick += (_, _) => RestorePreferredSize();

        _titleLabel.Text = "Lilith Room";
        _titleLabel.ForeColor = Color.FromArgb(220, 234, 242);
        _titleLabel.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
        _titleLabel.AutoSize = false;
        _titleLabel.Dock = DockStyle.Fill;
        _titleLabel.TextAlign = ContentAlignment.MiddleLeft;
        _titleLabel.Padding = new Padding(8, 0, 0, 0);
        _titleLabel.MouseDown += OnHeaderMouseDown;
        _titleLabel.MouseMove += OnHeaderMouseMove;
        _titleLabel.MouseUp += OnHeaderMouseUp;
        _titleLabel.DoubleClick += (_, _) => RestorePreferredSize();

        _folderBtn.Text = "房间";
        _folderBtn.Dock = DockStyle.Right;
        _folderBtn.Width = 40;
        _folderBtn.FlatStyle = FlatStyle.Flat;
        _folderBtn.FlatAppearance.BorderSize = 0;
        _folderBtn.Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
        _folderBtn.ForeColor = Color.FromArgb(174, 206, 220);
        _folderBtn.BackColor = Color.Transparent;
        _folderBtn.TabStop = false;
        _folderBtn.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(_roomRoot);
                Process.Start(new ProcessStartInfo("explorer.exe", _roomRoot) { UseShellExecute = true });
            }
            catch { }
            TouchActivity();
        };

        _pinBtn.Text = "●";
        _pinBtn.Dock = DockStyle.Right;
        _pinBtn.Width = 26;
        _pinBtn.FlatStyle = FlatStyle.Flat;
        _pinBtn.FlatAppearance.BorderSize = 0;
        _pinBtn.ForeColor = Color.FromArgb(134, 214, 200);
        _pinBtn.BackColor = Color.Transparent;
        _pinBtn.TabStop = false;
        _pinBtn.Click += (_, _) =>
        {
            TopMost = !TopMost;
            _pinBtn.Text = TopMost ? "●" : "○";
            _pinBtn.ForeColor = TopMost ? Color.FromArgb(134, 214, 200) : Color.FromArgb(130, 148, 162);
            _toolTip.SetToolTip(_pinBtn, TopMost ? "已置顶（点击取消置顶）" : "未置顶（点击恢复置顶）");
            TouchActivity();
        };

        _hideBtn.Text = "×";
        _hideBtn.Dock = DockStyle.Right;
        _hideBtn.Width = 30;
        _hideBtn.FlatStyle = FlatStyle.Flat;
        _hideBtn.FlatAppearance.BorderSize = 0;
        _hideBtn.ForeColor = Color.FromArgb(180, 200, 212);
        _hideBtn.BackColor = Color.Transparent;
        _hideBtn.TabStop = false;
        _hideBtn.Click += (_, _) => HideFromHost();
        ConfigureHandoffButton();

        _toolTip.SetToolTip(_folderBtn, "打开莉莉丝的小房间文件夹");
        _toolTip.SetToolTip(_pinBtn, "已置顶（点击取消置顶）");
        _toolTip.SetToolTip(_hideBtn, "收起浮窗");
        _toolTip.SetToolTip(_titleLabel, "拖动移动，边缘拖拽缩放，双击还原默认大小");

        _header.Controls.Add(_titleLabel);
        _header.Controls.Add(_handoffButton);
        _header.Controls.Add(_relayButton);
        _header.Controls.Add(_folderBtn);
        _header.Controls.Add(_pinBtn);
        _header.Controls.Add(_hideBtn);

        _webView.Dock = DockStyle.Fill;
        _webView.DefaultBackgroundColor = Color.FromArgb(14, 19, 26);
        Controls.Add(_webView);
        Controls.Add(_header);

        PositionAtDesktopCorner();

        _idleTimer.Interval = 500;
        _idleTimer.Tick += (_, _) => CheckIdleSleep();
        _idleTimer.Start();
    }

    private void OnHeaderMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _dragging = true;
            _dragStart = e.Location;
            TouchActivity();
        }
    }

    private void OnHeaderMouseMove(object? sender, MouseEventArgs e)
    {
        if (_dragging)
        {
            Location = new Point(Left + e.X - _dragStart.X, Top + e.Y - _dragStart.Y);
            _userManuallyMoved = true;
        }
    }

    private void OnHeaderMouseUp(object? sender, MouseEventArgs e) => _dragging = false;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCHITTEST && Visible && Opacity > 0.5)
        {
            int lParam = m.LParam.ToInt32();
            int screenX = (short)(lParam & 0xFFFF);
            int screenY = (short)((lParam >> 16) & 0xFFFF);
            Point pt = PointToClient(new Point(screenX, screenY));
            bool left = pt.X <= ResizeGripPx;
            bool right = pt.X >= ClientSize.Width - ResizeGripPx;
            bool top = pt.Y <= ResizeGripPx;
            bool bottom = pt.Y >= ClientSize.Height - ResizeGripPx;

            if (top && left) { m.Result = (IntPtr)HTTOPLEFT; return; }
            if (top && right) { m.Result = (IntPtr)HTTOPRIGHT; return; }
            if (bottom && left) { m.Result = (IntPtr)HTBOTTOMLEFT; return; }
            if (bottom && right) { m.Result = (IntPtr)HTBOTTOMRIGHT; return; }
            if (left) { m.Result = (IntPtr)HTLEFT; return; }
            if (right) { m.Result = (IntPtr)HTRIGHT; return; }
            if (top) { m.Result = (IntPtr)HTTOP; return; }
            if (bottom) { m.Result = (IntPtr)HTBOTTOM; return; }
        }
        base.WndProc(ref m);
    }

    private void RestorePreferredSize()
    {
        ApplyContentSize(_preferredContentSize.Width, _preferredContentSize.Height, clampToWorkArea: true);
        EnsureInsideWorkArea();
        TouchActivity();
    }

    private (int Width, int Height) ApplyContentSize(int requestedWidth, int requestedHeight, bool clampToWorkArea)
    {
        int w = StageAirlockPolicy.ClampStageWidth(requestedWidth);
        int h = StageAirlockPolicy.ClampStageHeight(requestedHeight);
        if (clampToWorkArea)
        {
            Rectangle area = CurrentWorkingArea();
            int maxW = Math.Max(StageAirlockPolicy.MinStageWidth, area.Width - 48);
            int maxH = Math.Max(StageAirlockPolicy.MinStageHeight, area.Height - _header.Height - 64);
            if (w > maxW) w = maxW;
            if (h > maxH) h = maxH;
        }
        Size = new Size(w + Padding.Horizontal, h + _header.Height + Padding.Vertical);
        return (w, h);
    }

    private Rectangle CurrentWorkingArea()
    {
        Screen? scr = IsHandleCreated ? Screen.FromHandle(Handle) : Screen.PrimaryScreen;
        return scr?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
    }

    private void EnsureInsideWorkArea()
    {
        Rectangle area = CurrentWorkingArea();
        int x = Left;
        int y = Top;
        if (x + Width > area.Right - 8) x = area.Right - Width - 16;
        if (y + Height > area.Bottom - 8) y = area.Bottom - Height - 16;
        if (x < area.Left + 8) x = area.Left + 16;
        if (y < area.Top + 8) y = area.Top + 16;
        Location = new Point(x, y);
    }

    public void HideFromHost()
    {
        ResetPublicSession("window_hidden");
        _windowVisiblyShown = false;
        Hide();
        TouchActivity();
    }

    public void TouchActivity()
    {
        Interlocked.Exchange(ref _lastActivityMs, _clock.ElapsedMilliseconds);
    }

    private void CheckIdleSleep()
    {
        RefreshHandoff();
        ProbeRelay();
        // Reclaim idle private trial instance independently without disturbing the public stage window!
        if (_trialForm != null && !_trialForm.IsDisposed && !_trialInFlight
            && _trialForm.IdleMilliseconds >= _trialIdleTimeoutMs)
        {
            DisposeTrialFormOnUiThread();
        }

        if (_renderInFlight || _previewInFlight || _trialInFlight || _cellInFlight || (Visible && Opacity > 0.5))
        {
            TouchActivity();
            return;
        }
        long elapsedMs = _clock.ElapsedMilliseconds - Interlocked.Read(ref _lastActivityMs);
        if (elapsedMs >= _idleTimeoutMs)
        {
            _idleTimer.Stop();
            DisposeTrialFormOnUiThread();
            try { _onIdleShutdown(); } catch { }
            Application.ExitThread();
        }
    }

    private void DisposeTrialFormOnUiThread()
    {
        if (_trialForm != null)
        {
            try { _trialForm.CloseAndCleanup(); } catch { }
            try { _trialForm.Dispose(); } catch { }
            _trialForm = null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ResetPublicSession("window_closed");
            try { _idleTimer.Stop(); _idleTimer.Dispose(); } catch { }
            try { DisposeTrialFormOnUiThread(); } catch { }
            try { _previewForm?.Dispose(); } catch { }
            try { _toolTip.Dispose(); } catch { }
            try { _renderGate.Dispose(); } catch { }
            try { _previewGate.Dispose(); } catch { }
            try { _trialGate.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }

    private void PositionAtDesktopCorner()
    {
        Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(
            Math.Max(area.Left + 16, area.Right - Width - 24),
            Math.Max(area.Top + 16, area.Bottom - Height - 24));
    }

    private void SetClickThrough(bool clickThrough)
    {
        if (!IsHandleCreated) return;
        try
        {
            long ex = GetWindowLongPtrCompat(Handle, GWL_EXSTYLE).ToInt64();
            long next = clickThrough ? (ex | WS_EX_TRANSPARENT) : (ex & ~WS_EX_TRANSPARENT);
            if (next != ex)
                SetWindowLongPtrCompat(Handle, GWL_EXSTYLE, new IntPtr(next));
        }
        catch { }
    }

    public async Task<CoreWebView2Environment> EnsureEnvironmentAsync()
    {
        if (_env == null)
        {
            Directory.CreateDirectory(_udfDir);
            _env = await CoreWebView2Environment.CreateAsync(null, _udfDir);
        }
        return _env;
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        CoreWebView2Environment env = await EnsureEnvironmentAsync();
        await _webView.EnsureCoreWebView2Async(env);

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
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;

        core.NavigationStarting += (_, e) =>
        {
            if (_initialNavigation) _initialNavigation = false;
            else ResetPublicSession("navigation_changed");
        };
        core.ProcessFailed += (_, _) => ResetPublicSession("renderer_lost");
        // Use the same exclusive asset handler as TrialForm. Virtual-host
        // mapping bypasses WebResourceRequested and loses the served hash.
        s.AreDefaultScriptDialogsEnabled = false;
        core.NavigationStarting += (_, e) =>
        {
            if (!StageAirlockPolicy.IsAllowedResourceUri(e.Uri)) e.Cancel = true;
        };

        // Layer 2: 100% network airlock + exact served-bytes SHA-256 capture.
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (sender, e) =>
        {
            if (HostAssetAirlock.TryServeRoomAsset(
                env, _roomRoot, e.Request.Uri, _expectedPresentRelPath,
                out CoreWebView2WebResourceResponse? resp, out string sha, out int _, out bool _))
            {
                if (resp != null) e.Response = resp;
                if (sha.Length > 0 && e.ResourceContext == CoreWebView2WebResourceContext.Document
                    && _lastPresentedBytesSha256.Length == 0) _lastPresentedBytesSha256 = sha;
            }
        };

        // Layer 3 & 5 & 6: Inject CSP + window.lilithStage.{emit,resize,getSize} + window.onerror hooks.
        await core.AddScriptToExecuteOnDocumentCreatedAsync(StageAirlockPolicy.BuildInteractiveBridgeScript(_playKey));

        core.WebMessageReceived += (_, e) => HandleWebMessage(e);
        core.NavigationCompleted += (_, e) => _navTcs?.TrySetResult(e.IsSuccess);

        _initialized = true;
    }

    private void HandleWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            string raw = e.TryGetWebMessageAsString();
            if (raw != null && raw.StartsWith("!sun:", StringComparison.Ordinal))
            {
                if(raw.Length<=9200)ReceiveShade(raw);
                return;
            }
            if (raw != null && raw.StartsWith("!book:", StringComparison.Ordinal))
            {
                if (raw.Length <= 13178) ReceiveCards(raw);
                return;
            }
            if (raw != null && raw.StartsWith("!play:", StringComparison.Ordinal))
            {
                if (raw.Length <= 2400) ReceiveGameRequest(raw);
                return;
            }
            if (string.IsNullOrEmpty(raw) || Encoding.UTF8.GetByteCount(raw) > StageAirlockPolicy.MaxWebMessageBytes)
                return;
            var ser = new JavaScriptSerializer { MaxJsonLength = StageAirlockPolicy.MaxWebMessageBytes * 2 };
            var root = ser.DeserializeObject(raw) as Dictionary<string, object>;
            if (root == null) return;
            string kind = root.TryGetValue("kind", out object? kObj) && kObj is string kStr ? kStr : "";
            if (kind == "raf_settled")
            {
                _rafTcs?.TrySetResult(true);
            }
            else if (kind == "js_error")
            {
                string msg = root.TryGetValue("message", out object? mObj) && mObj is string mStr ? mStr : "js_error";
                int line = 0;
                if (root.TryGetValue("line", out object? lObj) && lObj != null)
                {
                    try { line = Convert.ToInt32(lObj); } catch { line = 0; }
                }
                lock (_errLock)
                {
                    if (_jsErrors.Count < 8)
                        _jsErrors.Add(line > 0 ? $"L{line}: {msg}" : msg);
                }
            }
            else if (kind == "stage_event")
            {
                if (StageAirlockPolicy.TrySanitizeWebMessage(raw, out string ev, out string detail))
                {
                    if (_book != null)
                    {
                        // Only the exact embedded document owns native paper events.
                        if (ev.StartsWith("atelier_", StringComparison.Ordinal) &&
                            string.Equals(e.Source, _webView.CoreWebView2.Source, StringComparison.Ordinal))
                            PaperEvent(ev.Substring(8));
                        return;
                    }
                    while (_eventsQueue.Count >= 16) _eventsQueue.TryDequeue(out _);
                    _eventsQueue.Enqueue(new { @event = ev, detail, at_utc = DateTimeOffset.UtcNow.ToString("O"),
                        document_path = _renderInFlight ? "" : _presentedPath });
                }
            }
            else if (kind == "stage_resize")
            {
                if (Visible && Opacity > 0.5 && !_dragging && !_renderInFlight
                    && StageAirlockPolicy.TrySanitizeResizeMessage(raw, out int rw, out int rh))
                {
                    ApplyContentSize(rw, rh, clampToWorkArea: true);
                    EnsureInsideWorkArea();
                    TouchActivity();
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

    public async Task<object> RenderPreviewIsolatedAsync(string relPath, int width, int height)
    {
        await _previewGate.WaitAsync();
        _previewInFlight = true;
        TouchActivity();
        try
        {
            CoreWebView2Environment env = await EnsureEnvironmentAsync();
            if (_previewForm == null || _previewForm.IsDisposed)
                _previewForm = new PreviewForm(_roomRoot, env);
            return await _previewForm.RenderPreviewAsync(relPath, width, height);
        }
        finally
        {
            _previewInFlight = false;
            TouchActivity();
            _previewGate.Release();
        }
    }

    public async Task<object> StartTrialAsync(string relPath, int width, int height, int baselineWaitMs)
    {
        await _trialGate.WaitAsync();
        _trialInFlight = true;
        TouchActivity();
        try
        {
            CoreWebView2Environment env = await EnsureEnvironmentAsync();
            // Always start a fresh isolated in-private trial instance so prior trial state never leaks across starts.
            DisposeTrialFormOnUiThread();
            _trialForm = new TrialForm(_roomRoot, _udfDir, env);
            return await _trialForm.StartAsync(relPath, width, height, baselineWaitMs);
        }
        finally
        {
            _trialInFlight = false;
            TouchActivity();
            _trialGate.Release();
        }
    }

    public async Task<object> ActTrialAsync(string trialId, string op, int expectedFrameSeq, string opId, int x, int y, int toX, int toY, int waitMs, TrialAnswer? reply)
    {
        await _trialGate.WaitAsync();
        _trialInFlight = true;
        TouchActivity();
        try
        {
            if (_trialForm == null || _trialForm.IsDisposed || !_trialForm.IsActive)
            {
                return new
                {
                    status = "trial_expired",
                    reason = "no_active_trial_instance",
                    trial_id = trialId,
                    input_dispatched = false
                };
            }
            return await _trialForm.ActAsync(trialId, op, expectedFrameSeq, opId, x, y, toX, toY, waitMs, reply);
        }
        finally
        {
            _trialInFlight = false;
            TouchActivity();
            _trialGate.Release();
        }
    }

    public async Task<object> CloseTrialAsync(string trialId)
    {
        await _trialGate.WaitAsync();
        _trialInFlight = true;
        TouchActivity();
        try
        {
            bool hadActive = _trialForm != null && !_trialForm.IsDisposed && _trialForm.IsActive;
            string closedId = _trialForm?.TrialId ?? "";
            if (hadActive && !string.IsNullOrEmpty(trialId)
                && !string.Equals(closedId, trialId, StringComparison.Ordinal))
            {
                return new { status = "trial_mismatch", reason = "trial_id_mismatch", active_trial_id = closedId };
            }
            DisposeTrialFormOnUiThread();
            return new { status = "trial_closed", closed_trial_id = closedId, had_active = hadActive };
        }
        finally
        {
            _trialInFlight = false;
            TouchActivity();
            _trialGate.Release();
        }
    }

    public object GetTrialStatus()
    {
        TrialForm? tf = _trialForm;
        if (tf == null || tf.IsDisposed || !tf.IsActive)
        {
            return new { active = false, trial_id = "", path = "", frame_seq = 0, op_seq = 0, idle_ms = 0L };
        }
        return new
        {
            active = true,
            trial_id = tf.TrialId,
            path = tf.LoadedRelPath,
            loaded_bytes_sha256 = tf.LoadedBytesSha256,
            frame_seq = tf.FrameSeq,
            op_seq = tf.OpSeq,
            idle_ms = tf.IdleMilliseconds
        };
    }

    public Task<object> RenderAsync(string relPath, string title, int width, int height, bool showWindow, bool allowHandoff = false, string autoSha256 = "")
        => RenderPublicAsync(relPath,title,width,height,showWindow,allowHandoff,autoSha256,"");

    public async Task<object> RenderPublicAsync(string relPath, string title, int width, int height, bool showWindow, bool allowHandoff, string autoSha256, string ferrySign)
    {
        if (!showWindow)
            return await RenderPreviewIsolatedAsync(relPath, width, height);

        await _renderGate.WaitAsync();
        _renderInFlight = true;
        TouchActivity();
        try
        {
            if (_grant.Length != 0 || _sending)
                return new { status = "handoff_busy", window_shown = false };
            ResetPublicSession("replaced");
            _windowVisiblyShown = false;
            await EnsureInitializedAsync();

            var (w, h) = ApplyContentSize(width, height, clampToWorkArea: true);
            _preferredContentSize = new Size(w, h);
            _titleLabel.Text = string.IsNullOrWhiteSpace(title) ? relPath : title;

            SetClickThrough(false);
            Opacity = 1.0;
            if (!Visible)
            {
                if (!_userManuallyMoved)
                    PositionAtDesktopCorner();
                else
                    EnsureInsideWorkArea();
                Show();
            }
            else
            {
                EnsureInsideWorkArea();
            }

            lock (_errLock) _jsErrors.Clear();

            string cleanRel = relPath.Replace('\\', '/').TrimStart('/');
            _expectedPresentRelPath = cleanRel;
            _lastPresentedBytesSha256 = "";
            string uri = $"https://{StageAirlockPolicy.VirtualHost}/{cleanRel}";

            _navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int epoch = _publicEpoch;
            _initialNavigation = true;
            _webView.CoreWebView2.Navigate(uri);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Task completed = await Task.WhenAny(_navTcs.Task, Task.Delay(Timeout.Infinite, cts.Token));
            bool navOk = completed == _navTcs.Task && _navTcs.Task.Result;

            if (navOk && epoch == _publicEpoch && allowHandoff && ferrySign.Length > 0)
                await PostFerrySign(autoSha256, ferrySign);

            // Wait for 2 requestAnimationFrame paints + 80ms composition settle.
            _rafTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await _webView.CoreWebView2.ExecuteScriptAsync(
                    "requestAnimationFrame(function(){requestAnimationFrame(function(){try{if(window.chrome&&window.chrome.webview)window.chrome.webview.postMessage(JSON.stringify({kind:'raf_settled'}));}catch(_){}});});");
                await Task.WhenAny(_rafTcs.Task, Task.Delay(300));
            }
            catch { }
            await Task.Delay(80);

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

            string[] errors;
            lock (_errLock) errors = _jsErrors.ToArray();

            if (navOk)
            {
                _presentedPath = cleanRel;
                _windowVisiblyShown = Visible && Opacity > 0.5;
                if (epoch == _publicEpoch && _windowVisiblyShown && _lastPresentedBytesSha256.Length == 64 && allowHandoff)
                {
                    _session = Guid.NewGuid().ToString("N");
                    // Only the authenticated presenter supplies this digest. Compare with
                    // bytes served for this document, never a path or later disk read.
                    if (autoSha256.StartsWith("play:", StringComparison.Ordinal)
                        && string.Equals(autoSha256.Substring(5), _lastPresentedBytesSha256, StringComparison.OrdinalIgnoreCase))
                        _relay = new Relay { Play = true };
                    else if (autoSha256.Length == 64 && string.Equals(autoSha256, _lastPresentedBytesSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        _relay = new Relay();
                        if (string.Equals(_lastPresentedBytesSha256, AtelierHash.Value, StringComparison.OrdinalIgnoreCase)
                            && !await ActivateAtelierAsync())
                            ResetPublicSession("book_unavailable");
                    }
                    RefreshRelayButtons();
                }
            }

            return new
            {
                status = navOk ? "presented" : "navigation_failed",
                window_shown = navOk && _windowVisiblyShown,
                shared_session = _session, play_enabled = _relay?.Play == true,
                uri,
                width = w,
                height = h,
                loaded_bytes_sha256 = _lastPresentedBytesSha256,
                js_errors = errors,
                preview_captured = previewCaptured,
                preview_png_base64 = pngBase64
            };
        }
        finally
        {
            _renderInFlight = false;
            TouchActivity();
            _renderGate.Release();
        }
    }

    private static IntPtr GetWindowLongPtrCompat(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    private static IntPtr SetWindowLongPtrCompat(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLong32(hWnd, nIndex, dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}

/// <summary>
/// Dedicated invisible, muted, dialog-blocked, click-through offscreen preview window
/// so silent background craft self-checks and single-frame previews NEVER hijack, resize,
/// navigate, or play audio on the user's visibly presented StageForm.
/// </summary>
internal sealed class PreviewForm : Form
{
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private readonly string _roomRoot;
    private readonly CoreWebView2Environment _env;
    private readonly WebView2 _webView = new();
    private readonly List<string> _jsErrors = new();
    private readonly object _errLock = new();
    private bool _initialized;
    private TaskCompletionSource<bool>? _navTcs;
    private TaskCompletionSource<bool>? _rafTcs;
    private string _expectedRelPath = "";
    private string _lastLoadedBytesSha256 = "";

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    public PreviewForm(string roomRoot, CoreWebView2Environment env)
    {
        _roomRoot = roomRoot;
        _env = env;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = false;
        ShowInTaskbar = false;
        Opacity = 0.01;
        BackColor = Color.FromArgb(14, 19, 26);
        Size = new Size(StageAirlockPolicy.DefaultStageWidth, StageAirlockPolicy.DefaultStageHeight);
        _webView.Dock = DockStyle.Fill;
        _webView.DefaultBackgroundColor = Color.FromArgb(14, 19, 26);
        Controls.Add(_webView);
        PositionAtCorner();
    }

    private void PositionAtCorner()
    {
        Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(
            Math.Max(area.Left + 8, area.Right - Width - 8),
            Math.Max(area.Top + 8, area.Bottom - Height - 8));
    }

    private async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        try
        {
            CoreWebView2ControllerOptions opts = _env.CreateCoreWebView2ControllerOptions();
            opts.IsInPrivateModeEnabled = true;
            opts.ProfileName = "lilith_preview_isolated";
            await _webView.EnsureCoreWebView2Async(_env, opts);
        }
        catch
        {
            await _webView.EnsureCoreWebView2Async(_env);
        }
        CoreWebView2 core = _webView.CoreWebView2;
        core.IsMuted = true;
        CoreWebView2Settings s = core.Settings;
        s.AreHostObjectsAllowed = false;
        s.AreDevToolsEnabled = false;
        s.AreDefaultContextMenusEnabled = false;
        s.AreDefaultScriptDialogsEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsWebMessageEnabled = true;

        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.ScriptDialogOpening += (_, _) => { /* Suppress silently */ };
        // Do NOT call SetVirtualHostNameToFolderMapping here so WebResourceRequested
        // intercepts 100% of https://lilith.room/... requests and computes exact loaded_bytes_sha256!
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (sender, e) =>
        {
            if (HostAssetAirlock.TryServeRoomAsset(
                _env, _roomRoot, e.Request.Uri, _expectedRelPath,
                out CoreWebView2WebResourceResponse? resp, out string sha, out int _, out bool _))
            {
                if (resp != null) e.Response = resp;
                if (sha.Length > 0) _lastLoadedBytesSha256 = sha;
            }
        };
        await core.AddScriptToExecuteOnDocumentCreatedAsync(StageAirlockPolicy.BuildInitBridgeScript());
        core.WebMessageReceived += (_, e) => HandleWebMessage(e);
        core.NavigationCompleted += (_, e) => _navTcs?.TrySetResult(e.IsSuccess);
        _initialized = true;
    }

    private void HandleWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            string raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(raw) || Encoding.UTF8.GetByteCount(raw) > StageAirlockPolicy.MaxWebMessageBytes)
                return;
            var ser = new JavaScriptSerializer { MaxJsonLength = StageAirlockPolicy.MaxWebMessageBytes * 2 };
            var root = ser.DeserializeObject(raw) as Dictionary<string, object>;
            if (root == null) return;
            string kind = root.TryGetValue("kind", out object? kObj) && kObj is string kStr ? kStr : "";
            if (kind == "raf_settled")
            {
                _rafTcs?.TrySetResult(true);
            }
            else if (kind == "js_error")
            {
                string msg = root.TryGetValue("message", out object? mObj) && mObj is string mStr ? mStr : "js_error";
                int line = 0;
                if (root.TryGetValue("line", out object? lObj) && lObj != null)
                {
                    try { line = Convert.ToInt32(lObj); } catch { line = 0; }
                }
                lock (_errLock)
                {
                    if (_jsErrors.Count < 8)
                        _jsErrors.Add(line > 0 ? $"L{line}: {msg}" : msg);
                }
            }
        }
        catch { }
    }

    public async Task<object> RenderPreviewAsync(string relPath, int width, int height)
    {
        await EnsureInitializedAsync();
        int w = StageAirlockPolicy.ClampStageWidth(width);
        int h = StageAirlockPolicy.ClampStageHeight(height);
        Size = new Size(w, h);
        PositionAtCorner();
        Opacity = 0.01;
        if (!Visible)
            Show();

        try
        {
            lock (_errLock) _jsErrors.Clear();
            string cleanRel = relPath.Replace('\\', '/').TrimStart('/');
            _expectedRelPath = cleanRel;
            _lastLoadedBytesSha256 = "";
            string uri = $"https://{StageAirlockPolicy.VirtualHost}/{cleanRel}";

            _navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _webView.CoreWebView2.Navigate(uri);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Task completed = await Task.WhenAny(_navTcs.Task, Task.Delay(Timeout.Infinite, cts.Token));
            bool navOk = completed == _navTcs.Task && _navTcs.Task.Result;

            _rafTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await _webView.CoreWebView2.ExecuteScriptAsync(
                    "requestAnimationFrame(function(){requestAnimationFrame(function(){try{if(window.chrome&&window.chrome.webview)window.chrome.webview.postMessage(JSON.stringify({kind:'raf_settled'}));}catch(_){}});});");
                await Task.WhenAny(_rafTcs.Task, Task.Delay(300));
            }
            catch { }
            await Task.Delay(80);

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

            string[] errors;
            lock (_errLock) errors = _jsErrors.ToArray();

            return new
            {
                status = navOk ? "previewed" : "navigation_failed",
                uri,
                width = w,
                height = h,
                loaded_bytes_sha256 = _lastLoadedBytesSha256,
                js_errors = errors,
                preview_captured = previewCaptured,
                preview_png_base64 = pngBase64
            };
        }
        finally
        {
            Hide();
            try { _webView.CoreWebView2?.Navigate("about:blank"); } catch { }
        }
    }
}

/// <summary>
/// Dedicated, short-lived, InPrivate, muted, dialog/download/permission-blocked offscreen
/// interactive trial window strictly isolated from BOTH StageForm (public) and PreviewForm (worker).
/// Dispatches genuine Chromium trusted mouse events exclusively to its own offscreen CoreWebView2
/// via in-process CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", ...) without any
/// remote debugging port, arbitrary user script eval, or OS desktop mouse/keyboard interference.
/// </summary>
internal sealed partial class TrialForm : Form
{
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private readonly string _roomRoot;
    private readonly string _udfDir;
    private readonly CoreWebView2Environment _sharedEnv;
    private CoreWebView2Environment? _dedicatedEnv;
    private string _dedicatedUdfPath = "";
    private readonly WebView2 _webView = new();
    private readonly Stopwatch _idleClock = Stopwatch.StartNew();
    private readonly object _lock = new();

    private readonly List<string> _jsErrors = new();
    private readonly List<object> _pageEmits = new();
    private readonly List<string> _privacyBlocks = new();
    private readonly HashSet<string> _executedOpIds = new(StringComparer.Ordinal);

    private bool _initialized;
    private bool _active;
    private bool _allowInitialNav;
    private bool _reloadedSinceStart;
    private bool _reloadedThisStep;
    private bool _storageIsolatedInPrivate;
    private string _trialId = "";
    private string _loadedRelPath = "";
    private string _loadedBytesSha256 = "";
    private int _loadedBytesLen;
    private int _viewportW = StageAirlockPolicy.DefaultStageWidth;
    private int _viewportH = StageAirlockPolicy.DefaultStageHeight;
    private double _cssViewportW;
    private double _cssViewportH;
    private double _deviceScale = 1.0;
    private int _imageW;
    private int _imageH;
    private int _frameSeq;
    private int _opSeq;
    private string _lastFrameSha256 = "";
    private string _lastDomTextDigest = "";
    private string _pageResizeRequested = "";

    private TaskCompletionSource<bool>? _navTcs;
    private TaskCompletionSource<bool>? _rafTcs;

    public bool IsActive => _active;
    public string TrialId => _trialId;
    public string LoadedRelPath => _loadedRelPath;
    public string LoadedBytesSha256 => _loadedBytesSha256;
    public int FrameSeq => _frameSeq;
    public int OpSeq => _opSeq;
    public long IdleMilliseconds => _idleClock.ElapsedMilliseconds;

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    public TrialForm(string roomRoot, string udfDir, CoreWebView2Environment sharedEnv)
    {
        _roomRoot = roomRoot;
        _udfDir = udfDir;
        _sharedEnv = sharedEnv;
        _trialId = "tr_" + Guid.NewGuid().ToString("N").Substring(0, 10);

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = false;
        ShowInTaskbar = false;
        Opacity = 0.01;
        BackColor = Color.FromArgb(14, 19, 26);
        Size = new Size(StageAirlockPolicy.DefaultStageWidth, StageAirlockPolicy.DefaultStageHeight);
        _webView.Dock = DockStyle.Fill;
        _webView.DefaultBackgroundColor = Color.FromArgb(14, 19, 26);
        Controls.Add(_webView);
        PositionOffCorner();
    }

    private void PositionOffCorner()
    {
        Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(
            Math.Max(area.Left + 4, area.Right - Width - 4),
            Math.Max(area.Top + 4, area.Bottom - Height - 4));
    }

    private async Task EnsureInitializedAsync()
    {
        if (_initialized) return;

        CoreWebView2Environment activeEnv = _sharedEnv;
        try
        {
            CoreWebView2ControllerOptions opts = _sharedEnv.CreateCoreWebView2ControllerOptions();
            opts.IsInPrivateModeEnabled = true;
            opts.ProfileName = "trial_" + _trialId;
            await _webView.EnsureCoreWebView2Async(_sharedEnv, opts);
            _storageIsolatedInPrivate = true;
        }
        catch
        {
            // Fallback: physically isolated temp UDF directory deleted on cleanup.
            _dedicatedUdfPath = Path.Combine(_udfDir, "trial-udf-" + _trialId);
            Directory.CreateDirectory(_dedicatedUdfPath);
            _dedicatedEnv = await CoreWebView2Environment.CreateAsync(null, _dedicatedUdfPath);
            activeEnv = _dedicatedEnv;
            await _webView.EnsureCoreWebView2Async(_dedicatedEnv);
            _storageIsolatedInPrivate = true;
        }

        CoreWebView2 core = _webView.CoreWebView2;
        core.IsMuted = true; // Never emit audio from private trial!

        CoreWebView2Settings s = core.Settings;
        s.AreHostObjectsAllowed = false;
        s.AreDevToolsEnabled = false;
        s.AreDefaultContextMenusEnabled = false;
        s.AreDefaultScriptDialogsEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsWebMessageEnabled = true;

        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            RecordPrivacyBlock("new_window_blocked");
        };
        core.DownloadStarting += (_, e) =>
        {
            e.Cancel = true;
            RecordPrivacyBlock("download_blocked");
        };
        core.PermissionRequested += (_, e) =>
        {
            e.State = CoreWebView2PermissionState.Deny;
            RecordPrivacyBlock("permission_denied:" + e.PermissionKind);
        };
        core.ScriptDialogOpening += (_, e) =>
        {
            RecordPrivacyBlock("script_dialog_suppressed:" + e.Kind);
        };
        core.NavigationStarting += (_, e) =>
        {
            if (string.Equals(e.Uri, "about:blank", StringComparison.OrdinalIgnoreCase))
                return;
            if (!StageAirlockPolicy.IsAllowedResourceUri(e.Uri))
            {
                e.Cancel = true;
                RecordPrivacyBlock("external_navigation_blocked");
                return;
            }
            if (!_allowInitialNav)
            {
                _rehearsal=null;
                _reloadedSinceStart = true;
                _reloadedThisStep = true;
            }
        };

        // Serve https://lilith.room/... exclusively through WebResourceRequested so
        // the host computes exact loaded_bytes_sha256 from the exact bytes handed to Chromium!
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            if (HostAssetAirlock.TryServeRoomAsset(
                activeEnv, _roomRoot, e.Request.Uri, _loadedRelPath,
                out CoreWebView2WebResourceResponse? resp, out string sha, out int len, out bool blockedExt))
            {
                if (resp != null) e.Response = resp;
                if (blockedExt) RecordPrivacyBlock("external_resource_blocked");
                if (sha.Length > 0 && _allowInitialNav)
                {
                    _loadedBytesSha256 = sha;
                    _loadedBytesLen = len;
                }
            }
        };

        await core.AddScriptToExecuteOnDocumentCreatedAsync(StageAirlockPolicy.BuildTrialBridgeScript(_rehearsalKey));
        core.WebMessageReceived += (_, e) => HandleTrialWebMessage(e);
        core.NavigationCompleted += (_, e) => _navTcs?.TrySetResult(e.IsSuccess);
        _initialized = true;
    }

    private void RecordPrivacyBlock(string tag)
    {
        lock (_lock)
        {
            if (_privacyBlocks.Count < 16)
                _privacyBlocks.Add(tag);
        }
    }

    private void HandleTrialWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        // Strictly private: NEVER forwards to StageForm._eventsQueue or room.stage_interaction!
        try
        {
            string raw = e.TryGetWebMessageAsString();
            if (raw?.StartsWith("!play:",StringComparison.Ordinal)==true) { ReceivePrivateTurn(raw); return; }
            if (string.IsNullOrEmpty(raw) || Encoding.UTF8.GetByteCount(raw) > StageAirlockPolicy.MaxWebMessageBytes)
                return;
            var ser = new JavaScriptSerializer { MaxJsonLength = StageAirlockPolicy.MaxWebMessageBytes * 2 };
            var root = ser.DeserializeObject(raw) as Dictionary<string, object>;
            if (root == null) return;
            string kind = root.TryGetValue("kind", out object? kObj) && kObj is string kStr ? kStr : "";
            if (kind == "raf_settled")
            {
                _rafTcs?.TrySetResult(true);
            }
            else if (kind == "js_error")
            {
                string msg = root.TryGetValue("message", out object? mObj) && mObj is string mStr ? mStr : "js_error";
                int line = 0;
                if (root.TryGetValue("line", out object? lObj) && lObj != null)
                {
                    try { line = Convert.ToInt32(lObj); } catch { line = 0; }
                }
                lock (_lock)
                {
                    if (_jsErrors.Count < 12)
                        _jsErrors.Add(line > 0 ? $"L{line}: {msg}" : msg);
                }
            }
            else if (kind == "stage_event")
            {
                if (StageAirlockPolicy.TrySanitizeWebMessage(raw, out string ev, out string detail))
                {
                    lock (_lock)
                    {
                        if (_pageEmits.Count < 16)
                            _pageEmits.Add(new { @event = ev, detail, untrusted_page_claim = true });
                    }
                }
            }
            else if (kind == "stage_resize")
            {
                if (StageAirlockPolicy.TrySanitizeResizeMessage(raw, out int rw, out int rh))
                    _pageResizeRequested = $"{rw}x{rh}";
            }
        }
        catch { }
    }

    private async Task WaitPaintSettleAsync(int delayMs)
    {
        _rafTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(
                "requestAnimationFrame(function(){requestAnimationFrame(function(){try{if(window.chrome&&window.chrome.webview)window.chrome.webview.postMessage(JSON.stringify({kind:'raf_settled'}));}catch(_){}});});");
            await Task.WhenAny(_rafTcs.Task, Task.Delay(350));
        }
        catch { }
        if (delayMs > 0)
            await Task.Delay(delayMs);
    }

    private async Task<(bool Captured, string PngBase64, string FrameSha256, int ImgW, int ImgH, int ByteLen)> CaptureFrameAsync()
    {
        try
        {
            using var ms = new MemoryStream();
            await _webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
            byte[] bytes = ms.ToArray();
            if (bytes.Length > 0 && bytes.Length <= 2_500_000)
            {
                HostAssetAirlock.TryReadPngDimensions(bytes, out int iw, out int ih);
                string sha = HostAssetAirlock.ComputeSha256Hex(bytes);
                return (true, Convert.ToBase64String(bytes), sha, iw > 0 ? iw : _viewportW, ih > 0 ? ih : _viewportH, bytes.Length);
            }
        }
        catch { }
        return (false, "", "", _viewportW, _viewportH, 0);
    }

    // Read-only bounded DOM & accessibility snapshot (pure inspection; no mutation; no lamp-specific logic).
    private async Task<(Dictionary<string, object> Snapshot, double CssW, double CssH, double Dpr, string Digest)> ReadA11ySnapshotAsync(int imgW, int imgH)
    {
        double cssW = _viewportW;
        double cssH = _viewportH;
        double dpr = 1.0;
        var empty = new Dictionary<string, object>
        {
            ["untrusted_page_material"] = true,
            ["visible_text"] = "",
            ["controls"] = Array.Empty<object>()
        };
        try
        {
            const string probeScript = @"(function(){
                var vw = window.innerWidth || 1, vh = window.innerHeight || 1, dpr = window.devicePixelRatio || 1;
                var rawText = (document.body && typeof document.body.innerText === 'string') ? document.body.innerText : (document.documentElement ? (document.documentElement.textContent || '') : '');
                rawText = rawText.replace(/\s+/g, ' ').trim();
                var truncated = rawText.length > 700;
                if (truncated) rawText = rawText.slice(0, 700);
                var sel = 'button,input,select,textarea,a,[role=""button""],[role=""slider""],[role=""switch""],[role=""checkbox""],[tabindex],[onclick],[onpointerdown],[onmousedown],canvas,svg';
                var seen = new Set();
                var candidates = Array.prototype.slice.call(document.querySelectorAll(sel));
                var all = document.querySelectorAll('div,span,label,g,rect,circle,ellipse,path,polygon');
                for (var j = 0; j < all.length && candidates.length < 160; j++) {
                    var n = all[j];
                    if (seen.has(n)) continue;
                    var cs = window.getComputedStyle ? window.getComputedStyle(n) : null;
                    var cur = cs ? (cs.cursor || '') : '';
                    if (cur === 'pointer' || cur === 'grab' || cur === 'grabbing' || cur === 'ew-resize' || cur === 'ns-resize') {
                        candidates.push(n);
                    }
                }
                var controls = [];
                for (var i = 0; i < candidates.length && controls.length < 24; i++) {
                    var el = candidates[i];
                    if (seen.has(el)) continue;
                    seen.add(el);
                    var cs2 = window.getComputedStyle ? window.getComputedStyle(el) : null;
                    if (cs2 && (cs2.display === 'none' || cs2.visibility === 'hidden' || Number(cs2.opacity) === 0)) continue;
                    var r = el.getBoundingClientRect ? el.getBoundingClientRect() : null;
                    if (!r || r.width < 4 || r.height < 4) continue;
                    if (r.bottom < 0 || r.right < 0 || r.top > vh || r.left > vw) continue;
                    var tag = (el.tagName || '').toLowerCase();
                    var cur2 = cs2 ? (cs2.cursor || '') : '';
                    if ((tag === 'svg' || tag === 'div' || tag === 'g') && (r.width * r.height) > (vw * vh * 0.85) && cur2 !== 'pointer' && cur2 !== 'grab') {
                        // Keep full-canvas/svg only if no smaller interactive child controls exist later; mark as container
                        if (tag === 'div' || tag === 'g') continue;
                    }
                    var role = el.getAttribute('role') || (tag === 'input' ? (el.type || 'input') : (cur2 === 'grab' || cur2 === 'ew-resize' ? 'draggable' : (cur2 === 'pointer' ? 'interactive' : tag)));
                    var label = (el.getAttribute('aria-label') || el.getAttribute('title') || (el.innerText || el.textContent || '') || el.getAttribute('placeholder') || '').replace(/\s+/g, ' ').trim().slice(0, 48);
                    var val = (typeof el.value === 'string' || typeof el.value === 'number') ? String(el.value).slice(0, 32) : '';
                    var pressed = el.getAttribute('aria-pressed') || (typeof el.checked === 'boolean' ? String(el.checked) : '');
                    controls.push({
                        tag: tag,
                        role: role,
                        cursor: cur2,
                        label: label,
                        value: val,
                        state: pressed,
                        disabled: !!el.disabled,
                        x: Math.round(r.left),
                        y: Math.round(r.top),
                        w: Math.round(r.width),
                        h: Math.round(r.height)
                    });
                }
                var clipped = (document.documentElement && (document.documentElement.scrollWidth > vw + 4 || document.documentElement.scrollHeight > vh + 4));
                return JSON.stringify({
                    vw: vw, vh: vh, dpr: dpr,
                    title: String(document.title || '').slice(0, 80),
                    visible_text: rawText,
                    text_truncated: truncated,
                    viewport_clipped: !!clipped,
                    controls: controls
                });
            })();";

            string rawResult = await _webView.CoreWebView2.ExecuteScriptAsync(probeScript);
            var ser = new JavaScriptSerializer { MaxJsonLength = 256 * 1024 };
            string? innerJson = ser.DeserializeObject(rawResult) as string;
            if (string.IsNullOrEmpty(innerJson)) return (empty, cssW, cssH, dpr, "");
            var parsed = ser.DeserializeObject(innerJson) as Dictionary<string, object>;
            if (parsed == null) return (empty, cssW, cssH, dpr, "");

            if (parsed.TryGetValue("vw", out object? vwO) && vwO != null) cssW = Math.Max(1.0, Convert.ToDouble(vwO));
            if (parsed.TryGetValue("vh", out object? vhO) && vhO != null) cssH = Math.Max(1.0, Convert.ToDouble(vhO));
            if (parsed.TryGetValue("dpr", out object? dprO) && dprO != null) dpr = Math.Max(0.5, Convert.ToDouble(dprO));

            double scaleX = imgW / cssW;
            double scaleY = imgH / cssH;

            var mappedControls = new List<object>();
            if (parsed.TryGetValue("controls", out object? ctrlsObj) && ctrlsObj is object[] arr)
            {
                foreach (object cItem in arr)
                {
                    if (cItem is not Dictionary<string, object> cd) continue;
                    int cx = (int)Math.Round(Convert.ToDouble(cd["x"]) * scaleX);
                    int cy = (int)Math.Round(Convert.ToDouble(cd["y"]) * scaleY);
                    int cw = (int)Math.Round(Convert.ToDouble(cd["w"]) * scaleX);
                    int ch = (int)Math.Round(Convert.ToDouble(cd["h"]) * scaleY);
                    mappedControls.Add(new
                    {
                        tag = cd.TryGetValue("tag", out object? t) ? t : "",
                        role = cd.TryGetValue("role", out object? r) ? r : "",
                        label = cd.TryGetValue("label", out object? l) ? l : "",
                        value = cd.TryGetValue("value", out object? v) ? v : "",
                        state = cd.TryGetValue("state", out object? st) ? st : "",
                        disabled = cd.TryGetValue("disabled", out object? dis) && Convert.ToBoolean(dis),
                        img_rect = new[] { cx, cy, cw, ch },
                        img_center = new[] { cx + cw / 2, cy + ch / 2 }
                    });
                }
            }

            string visText = parsed.TryGetValue("visible_text", out object? vt) && vt is string vts ? vts : "";
            var snap = new Dictionary<string, object>
            {
                ["untrusted_page_material"] = true,
                ["title"] = parsed.TryGetValue("title", out object? ti) ? ti : "",
                ["visible_text"] = visText,
                ["text_truncated"] = parsed.TryGetValue("text_truncated", out object? tt) && Convert.ToBoolean(tt),
                ["viewport_clipped"] = parsed.TryGetValue("viewport_clipped", out object? vc) && Convert.ToBoolean(vc),
                ["controls"] = mappedControls.ToArray()
            };
            string digest = HostAssetAirlock.ComputeSha256Hex(Encoding.UTF8.GetBytes(ser.Serialize(snap)));
            return (snap, cssW, cssH, dpr, digest);
        }
        catch
        {
            return (empty, cssW, cssH, dpr, "");
        }
    }

    private async Task<object> ProbeHitTargetAsync(double cssX, double cssY)
    {
        try
        {
            string script = $"(function(){{var e=document.elementFromPoint({cssX.ToString("F2", CultureInfo.InvariantCulture)},{cssY.ToString("F2", CultureInfo.InvariantCulture)});if(!e)return JSON.stringify({{hit:false}});return JSON.stringify({{hit:true,tag:(e.tagName||'').toLowerCase(),role:e.getAttribute('role')||(e.tagName==='INPUT'?(e.type||'input'):(e.tagName||'').toLowerCase()),disabled:!!e.disabled}});}})();";
            string raw = await _webView.CoreWebView2.ExecuteScriptAsync(script);
            var ser = new JavaScriptSerializer();
            string? inner = ser.DeserializeObject(raw) as string;
            if (!string.IsNullOrEmpty(inner) && ser.DeserializeObject(inner) is Dictionary<string, object> d)
                return d;
        }
        catch { }
        return new { hit = false };
    }

    private Task DispatchTrustedMouseAsync(string type, double cssX, double cssY, string button = "none", int buttons = 0, int clickCount = 0)
    {
        var ser = new JavaScriptSerializer();
        var payload = new Dictionary<string, object>
        {
            ["type"] = type,
            ["x"] = Math.Round(cssX, 2),
            ["y"] = Math.Round(cssY, 2),
            ["button"] = button,
            ["buttons"] = buttons,
            ["clickCount"] = clickCount,
            ["pointerType"] = "mouse"
        };
        return _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", ser.Serialize(payload));
    }

    public async Task<object> StartAsync(string relPath, int width, int height, int baselineWaitMs)
    {
        var sw = Stopwatch.StartNew();
        _idleClock.Restart();
        await EnsureInitializedAsync();

        _viewportW = StageAirlockPolicy.ClampStageWidth(width);
        _viewportH = StageAirlockPolicy.ClampStageHeight(height);
        Size = new Size(_viewportW, _viewportH);
        PositionOffCorner();
        Opacity = 0.01;
        if (!Visible) Show();

        lock (_lock)
        {
            _jsErrors.Clear();
            _pageEmits.Clear();
            _privacyBlocks.Clear();
            _executedOpIds.Clear();
        }
        _reloadedSinceStart = false;
        _reloadedThisStep = false;
        _pageResizeRequested = "";
        _loadedRelPath = relPath.Replace('\\', '/').TrimStart('/');
        _loadedBytesSha256 = "";
        _loadedBytesLen = 0;

        string uri = $"https://{StageAirlockPolicy.VirtualHost}/{_loadedRelPath}";
        _allowInitialNav = true;
        _navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _webView.CoreWebView2.Navigate(uri);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        Task completed = await Task.WhenAny(_navTcs.Task, Task.Delay(Timeout.Infinite, cts.Token));
        bool navOk = completed == _navTcs.Task && _navTcs.Task.Result;
        _allowInitialNav = false;

        if (!navOk || _loadedBytesSha256.Length == 0)
        {
            _active = false;
            Hide();
            string[] errsFail;
            lock (_lock) errsFail = _jsErrors.ToArray();
            return new
            {
                status = "navigation_failed",
                reason = _loadedBytesSha256.Length == 0 ? "document_not_loaded" : "navigation_failed",
                trial_id = _trialId,
                path = _loadedRelPath,
                loaded_bytes_sha256 = _loadedBytesSha256,
                js_errors = errsFail,
                elapsed_ms = sw.ElapsedMilliseconds,
                window_shown = false,
                input_dispatched = false
            };
        }

        await WaitPaintSettleAsync(90);
        var frame0 = await CaptureFrameAsync();

        // No-input baseline observation so self-animating/clock/timer pages are honestly distinguished!
        int controlWait = baselineWaitMs < 0 ? 0 : (baselineWaitMs > 600 ? 600 : baselineWaitMs);
        bool animatedWithoutInput = false;
        var finalFrame = frame0;
        if (controlWait > 0 && frame0.Captured)
        {
            await Task.Delay(controlWait);
            var frame1 = await CaptureFrameAsync();
            if (frame1.Captured)
            {
                animatedWithoutInput = !string.Equals(frame0.FrameSha256, frame1.FrameSha256, StringComparison.Ordinal);
                finalFrame = frame1;
            }
        }

        var (a11y, cssW, cssH, dpr, domDigest) = await ReadA11ySnapshotAsync(finalFrame.ImgW, finalFrame.ImgH);
        _cssViewportW = cssW;
        _cssViewportH = cssH;
        _deviceScale = dpr;
        _imageW = finalFrame.ImgW;
        _imageH = finalFrame.ImgH;
        _frameSeq = 1;
        _opSeq = 0;
        _lastFrameSha256 = finalFrame.FrameSha256;
        _lastDomTextDigest = domDigest;
        _active = true;
        _idleClock.Restart();

        string[] errors;
        object[] emits;
        string[] blocks;
        lock (_lock)
        {
            errors = _jsErrors.ToArray();
            emits = _pageEmits.ToArray();
            blocks = _privacyBlocks.ToArray();
        }

        return new
        {
            status = "trial_started",
            trial_id = _trialId,
            path = _loadedRelPath,
            uri,
            loaded_bytes_sha256 = _loadedBytesSha256,
            loaded_bytes_len = _loadedBytesLen,
            frame_seq = _frameSeq,
            op_seq = _opSeq,
            width = _viewportW,
            height = _viewportH,
            viewport_css_width = Math.Round(_cssViewportW, 2),
            viewport_css_height = Math.Round(_cssViewportH, 2),
            image_width = _imageW,
            image_height = _imageH,
            device_scale = Math.Round(_deviceScale, 3),
            coordinate_space = "image_pixels_origin_top_left",
            input_mechanism = "webview2_cdp_trusted_mouse",
            storage_isolated = _storageIsolatedInPrivate,
            audio_muted = true,
            window_shown = false,
            input_dispatched = false,
            animated_without_input = animatedWithoutInput,
            baseline_control_wait_ms = controlWait,
            reloaded = _reloadedSinceStart,
            frame_sha256 = finalFrame.FrameSha256,
            frame_png_bytes = finalFrame.ByteLen,
            js_errors = errors,
            page_emits = emits,
            privacy_blocks = blocks,
            page_resize_requested = _pageResizeRequested,
            a11y_snapshot = a11y,
            elapsed_ms = sw.ElapsedMilliseconds,
            preview_captured = finalFrame.Captured,
            preview_png_base64 = finalFrame.PngBase64
        };
    }

    public async Task<object> ActAsync(string trialId, string op, int expectedFrameSeq, string opId, int x, int y, int toX, int toY, int waitMs, TrialAnswer? reply)
    {
        var sw = Stopwatch.StartNew();
        _idleClock.Restart();

        if (!_active || !string.Equals(trialId, _trialId, StringComparison.Ordinal))
        {
            return new
            {
                status = "trial_expired",
                reason = "trial_id_not_found_or_expired",
                trial_id = trialId,
                active_trial_id = _active ? _trialId : "",
                input_dispatched = false
            };
        }

        string normOp = (op ?? "").Trim().ToLowerInvariant();
        if (normOp is not ("click" or "double_click" or "drag" or "wait" or "reply"))
        {
            return new
            {
                status = "unsupported_action",
                reason = "unsupported_trial_op:" + normOp,
                supported_ops = new[] { "click", "double_click", "drag", "wait", "reply" },
                trial_id = _trialId,
                frame_seq = _frameSeq,
                op_seq = _opSeq,
                input_dispatched = false
            };
        }

        if (normOp != "wait" && expectedFrameSeq != _frameSeq)
        {
            return new
            {
                status = "stale_frame",
                reason = "frame_seq_mismatch",
                trial_id = _trialId,
                expected_frame_seq = _frameSeq,
                supplied_frame_seq = expectedFrameSeq,
                loaded_bytes_sha256 = _loadedBytesSha256,
                input_dispatched = false
            };
        }

        if (!string.IsNullOrEmpty(opId))
        {
            lock (_lock)
            {
                if (_executedOpIds.Contains(opId))
                {
                    return new
                    {
                        status = "duplicate_op_rejected",
                        reason = "op_id_already_executed",
                        trial_id = _trialId,
                        op_id = opId,
                        frame_seq = _frameSeq,
                        op_seq = _opSeq,
                        input_dispatched = false
                    };
                }
            }
        }

        if (normOp=="reply" && !CanReplyToTrial(reply))
            return new { status="expired_question", input_dispatched=false, trial_id=_trialId, frame_seq=_frameSeq };
        if (normOp is "click" or "double_click" or "drag")
        {
            if (x < 0 || y < 0 || x >= _imageW || y >= _imageH)
            {
                return new
                {
                    status = "out_of_bounds",
                    reason = $"point ({x},{y}) outside image bounds {_imageW}x{_imageH}",
                    trial_id = _trialId,
                    image_width = _imageW,
                    image_height = _imageH,
                    frame_seq = _frameSeq,
                    input_dispatched = false
                };
            }
            if (normOp == "drag" && (toX < 0 || toY < 0 || toX >= _imageW || toY >= _imageH))
            {
                return new
                {
                    status = "out_of_bounds",
                    reason = $"drag target ({toX},{toY}) outside image bounds {_imageW}x{_imageH}",
                    trial_id = _trialId,
                    image_width = _imageW,
                    image_height = _imageH,
                    frame_seq = _frameSeq,
                    input_dispatched = false
                };
            }
        }

        int errStart, emitStart, blockStart;
        lock (_lock)
        {
            errStart = _jsErrors.Count;
            emitStart = _pageEmits.Count;
            blockStart = _privacyBlocks.Count;
            if (!string.IsNullOrEmpty(opId)) _executedOpIds.Add(opId);
        }
        _reloadedThisStep = false;

        double scaleX = _imageW > 0 && _cssViewportW > 0 ? (_cssViewportW / _imageW) : 1.0;
        double scaleY = _imageH > 0 && _cssViewportH > 0 ? (_cssViewportH / _imageH) : 1.0;
        double cssX = x * scaleX;
        double cssY = y * scaleY;
        double cssToX = toX * scaleX;
        double cssToY = toY * scaleY;

        object? hitTarget = null;
        bool inputDispatched = false;
        string dispatchError = "";
        int clampedWait = normOp == "wait"
            ? (waitMs <= 0 ? 500 : Math.Min(Math.Max(waitMs, 100), 2000))
            : (waitMs <= 0 ? 140 : Math.Min(Math.Max(waitMs, 60), 2000));

        try
        {
            if(normOp=="reply")
            {
                PostPrivateAnswer(reply!.Question,new {move=reply.Move,line=reply.Line});
                _rehearsal=null;
                inputDispatched=true;
            }
            else if (normOp == "click")
            {
                hitTarget = await ProbeHitTargetAsync(cssX, cssY);
                await DispatchTrustedMouseAsync("mouseMoved", cssX, cssY);
                await DispatchTrustedMouseAsync("mousePressed", cssX, cssY, "left", 1, 1);
                await Task.Delay(25);
                await DispatchTrustedMouseAsync("mouseReleased", cssX, cssY, "left", 0, 1);
                inputDispatched = true;
            }
            else if (normOp == "double_click")
            {
                hitTarget = await ProbeHitTargetAsync(cssX, cssY);
                await DispatchTrustedMouseAsync("mouseMoved", cssX, cssY);
                await DispatchTrustedMouseAsync("mousePressed", cssX, cssY, "left", 1, 1);
                await Task.Delay(20);
                await DispatchTrustedMouseAsync("mouseReleased", cssX, cssY, "left", 0, 1);
                await Task.Delay(45);
                await DispatchTrustedMouseAsync("mousePressed", cssX, cssY, "left", 1, 2);
                await Task.Delay(20);
                await DispatchTrustedMouseAsync("mouseReleased", cssX, cssY, "left", 0, 2);
                inputDispatched = true;
            }
            else if (normOp == "drag")
            {
                hitTarget = await ProbeHitTargetAsync(cssX, cssY);
                await DispatchTrustedMouseAsync("mouseMoved", cssX, cssY);
                await DispatchTrustedMouseAsync("mousePressed", cssX, cssY, "left", 1, 1);
                const int steps = 8;
                for (int i = 1; i <= steps; i++)
                {
                    double t = i / (double)steps;
                    double mx = cssX + (cssToX - cssX) * t;
                    double my = cssY + (cssToY - cssY) * t;
                    await Task.Delay(18);
                    await DispatchTrustedMouseAsync("mouseMoved", mx, my, "left", 1, 0);
                }
                await Task.Delay(20);
                await DispatchTrustedMouseAsync("mouseReleased", cssToX, cssToY, "left", 0, 1);
                inputDispatched = true;
            }
            else if (normOp == "wait")
            {
                inputDispatched = false;
            }
        }
        catch (Exception ex)
        {
            dispatchError = ex.GetType().Name + ": " + ex.Message;
        }

        await WaitPaintSettleAsync(clampedWait);
        var nextFrame = await CaptureFrameAsync();
        var (a11y, newCssW, newCssH, newDpr, newDomDigest) = await ReadA11ySnapshotAsync(nextFrame.ImgW, nextFrame.ImgH);
        DescribePrivateTurn(a11y);
        bool viewportChanged = Math.Abs(newCssW - _cssViewportW) > 1.0 || Math.Abs(newCssH - _cssViewportH) > 1.0
            || nextFrame.ImgW != _imageW || nextFrame.ImgH != _imageH;
        _cssViewportW = newCssW;
        _cssViewportH = newCssH;
        _deviceScale = newDpr;
        _imageW = nextFrame.ImgW;
        _imageH = nextFrame.ImgH;

        bool frameChanged = nextFrame.Captured && !string.Equals(nextFrame.FrameSha256, _lastFrameSha256, StringComparison.Ordinal);
        bool domTextChanged = !string.Equals(newDomDigest, _lastDomTextDigest, StringComparison.Ordinal);
        _lastFrameSha256 = nextFrame.FrameSha256;
        _lastDomTextDigest = newDomDigest;
        _frameSeq++;
        _opSeq++;
        _idleClock.Restart();

        string[] newErrors;
        object[] newEmits;
        string[] newBlocks;
        lock (_lock)
        {
            newErrors = _jsErrors.Skip(errStart).ToArray();
            newEmits = _pageEmits.Skip(emitStart).ToArray();
            newBlocks = _privacyBlocks.Skip(blockStart).ToArray();
        }

        return new
        {
            status = dispatchError.Length > 0 ? "dispatch_failed" : "trial_step_ok",
            reason = dispatchError,
            trial_id = _trialId,
            op = normOp,
            path = _loadedRelPath,
            loaded_bytes_sha256 = _loadedBytesSha256,
            frame_seq = _frameSeq,
            op_seq = _opSeq,
            input_dispatched = inputDispatched,
            input_mechanism = !inputDispatched ? "none" : normOp=="reply" ? "private_game_reply" : "webview2_cdp_trusted_mouse",
            input_point = normOp is "wait" or "reply" ? null : new { x, y, css_x = Math.Round(cssX, 2), css_y = Math.Round(cssY, 2) },
            drag_to = normOp == "drag" ? new { x = toX, y = toY, css_x = Math.Round(cssToX, 2), css_y = Math.Round(cssToY, 2) } : null,
            hit_target = hitTarget,
            wait_ms = clampedWait,
            frame_changed = frameChanged,
            dom_text_changed = domTextChanged,
            reloaded = _reloadedThisStep,
            viewport_changed = viewportChanged,
            image_width = _imageW,
            image_height = _imageH,
            device_scale = Math.Round(_deviceScale, 3),
            frame_sha256 = nextFrame.FrameSha256,
            frame_png_bytes = nextFrame.ByteLen,
            js_errors = newErrors,
            page_emits = newEmits,
            privacy_blocks = newBlocks,
            a11y_snapshot = a11y,
            elapsed_ms = sw.ElapsedMilliseconds,
            window_shown = false,
            preview_captured = nextFrame.Captured,
            preview_png_base64 = nextFrame.PngBase64
        };
    }

    public void CloseAndCleanup()
    {
        _active = false;
        try { Hide(); } catch { }
        try { _webView.CoreWebView2?.Navigate("about:blank"); } catch { }
        try { _webView.Dispose(); } catch { }
        if (!string.IsNullOrEmpty(_dedicatedUdfPath))
        {
            string dirToRemove = _dedicatedUdfPath;
            _dedicatedUdfPath = "";
            Task.Run(async () =>
            {
                await Task.Delay(300);
                try { if (Directory.Exists(dirToRemove)) Directory.Delete(dirToRemove, true); } catch { }
            });
        }
    }
}

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [STAThread]
    private static void Main(string[] args)
    {
        string roomRoot = "";
        string udfDir = "";
        string token = "";
        int port = 0;
        int idleTimeoutSec = 300;
        int trialIdleSec = 90;

        for (int i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--room": roomRoot = args[++i]; break;
                case "--udf": udfDir = args[++i]; break;
                case "--token": token = args[++i]; break;
                case "--port": int.TryParse(args[++i], out port); break;
                case "--idle-timeout-sec":
                    if (int.TryParse(args[++i], out int parsedIdle) && parsedIdle > 0)
                        idleTimeoutSec = parsedIdle;
                    break;
                case "--trial-idle-sec":
                    if (int.TryParse(args[++i], out int parsedTrialIdle) && parsedTrialIdle > 0)
                        trialIdleSec = parsedTrialIdle;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(roomRoot) || string.IsNullOrWhiteSpace(udfDir)
            || string.IsNullOrWhiteSpace(token) || port <= 0)
        {
            Environment.ExitCode = 2;
            return;
        }

        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        using var form = new StageForm(roomRoot, udfDir, idleTimeoutSec, trialIdleSec, () =>
        {
            try { listener.Stop(); } catch { }
        });
        _ = form.Handle;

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
                        await WriteJsonAsync(ctx.Response, 200, new
                        {
                            ok = true,
                            host = "lilith-stage-host",
                            runtime = "net48",
                            protocol_version = 2,
                            capabilities = new[] { "present", "preview", "trial_v1", "shared_v1", "cell_v1", "atelier_v1", "play_v1" }
                        });
                        return;
                    }

                    if (ctx.Request.HttpMethod == "GET" && path == "/events")
                    {
                        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                        form.BeginInvoke((Action)(() => tcs.TrySetResult(form.PublicStatus())));
                        await WriteJsonAsync(ctx.Response, 200, await tcs.Task);
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && path == "/hunt")
                    {
                        if (ctx.Request.ContentLength64 is <=0 or > 18000000)
                        {
                            await WriteJsonAsync(ctx.Response,413,new {status="picture_size"});
                            return;
                        }
                        var root = await ReadHuntPacket(ctx.Request);
                        if (GetStr(root,"op")=="reprint")
                        {
                            var result=StageForm.Reprint(GetStr(root,"png"),GetStr(root,"name"),GetStr(root,"digest"));
                            await WriteJsonAsync(ctx.Response,200,result);
                            return;
                        }
                        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                        form.BeginInvoke((Action)(async () =>
                        {
                            try { tcs.TrySetResult(await form.SetHuntAsync(GetStr(root,"session"),GetStr(root,"png"),
                                GetStr(root,"name"),GetStr(root,"digest"))); }
                            catch { tcs.TrySetResult(new {status="image_unavailable"}); }
                        }));
                        await WriteJsonAsync(ctx.Response,200,await tcs.Task);
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && path == "/cell")
                    {
                        if (ctx.Request.ContentLength64 <= 0 || ctx.Request.ContentLength64 > 20 * 1024 * 1024)
                        {
                            await WriteJsonAsync(ctx.Response, 413, new { status = "packet_size" });
                            return;
                        }
                        string body;
                        using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                            body = await reader.ReadToEndAsync();
                        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                        form.BeginInvoke((Action)(async () =>
                        {
                            try { tcs.TrySetResult(await form.RunCellAsync(body)); }
                            catch { tcs.TrySetResult(new { status = "failed", reason = "execution" }); }
                        }));
                        await WriteJsonAsync(ctx.Response, 200, await tcs.Task, 18500000);
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && path == "/shared")
                    {
                        var root = await ReadJsonObjectAsync(ctx.Request);
                        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                        form.BeginInvoke((Action)(async () =>
                        {
                            try
                            {
                                if (GetStr(root, "op") == "paper")
                                    tcs.TrySetResult(await form.AtTableAsync(GetStr(root, "session")));
                                else if (GetStr(root,"op")=="sunlight")
                                    tcs.TrySetResult(form.LightFrame(GetStr(root,"session"),GetStr(root,"sheet"),GetInt(root,"ack",0)));
                                else if (GetStr(root,"op")=="sideline")
                                    tcs.TrySetResult(await form.ReportHeat(GetStr(root,"session"),GetStr(root,"run"),
                                        GetStr(root,"route"),GetStr(root,"idea"),GetStr(root,"move")));
                                else if (GetStr(root, "op") == "play")
                                    tcs.TrySetResult(form.PlayFromModel(GetStr(root, "grant"), GetInt(root,"frame_seq",0),
                                        GetStr(root,"move"), GetStr(root,"line"),GetStr(root,"pull"),GetStr(root,"samples")));
                                else if (GetStr(root, "op") is "draw" or "lend")
                                    tcs.TrySetResult(await form.PaintSharedAsync(GetStr(root, "grant"), GetInt(root,"frame_seq",0),
                                        GetStr(root,"strokes"), root.TryGetValue("replace_last", out var replaceInk) && replaceInk is true,
                                        root.TryGetValue("sketch", out var sketch) && sketch is true, GetStr(root,"pen_name"), GetStr(root,"pen_source"),
                                        GetInt(root,"sample",0), GetStr(root,"op")=="lend"));
                                else tcs.TrySetResult(await form.SharedAsync(GetStr(root, "grant"), GetStr(root, "op"),
                                    GetInt(root,"frame_seq",0), GetInt(root,"x",-1), GetInt(root,"y",-1),
                                    GetInt(root,"to_x",-1), GetInt(root,"to_y",-1)));
                            }
                            catch { tcs.TrySetResult(new { status = "execution_uncertain" }); }
                        }));
                        await WriteJsonAsync(ctx.Response, 200, await tcs.Task);
                        return;
                    }

                    if (ctx.Request.HttpMethod == "GET" && path == "/trial/status")
                    {
                        await WriteJsonAsync(ctx.Response, 200, form.GetTrialStatus());
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && path == "/hide")
                    {
                        form.BeginInvoke((Action)(() => form.HideFromHost()));
                        await WriteJsonAsync(ctx.Response, 200, new { status = "hidden" });
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && path == "/shutdown")
                    {
                        await WriteJsonAsync(ctx.Response, 200, new { status = "shutting_down" });
                        try { listener.Stop(); } catch { }
                        form.BeginInvoke((Action)(() => Application.ExitThread()));
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && path == "/trial/start")
                    {
                        form.TouchActivity();
                        var root = await ReadJsonObjectAsync(ctx.Request);
                        string rel = GetStr(root, "path");
                        int width = GetInt(root, "width", StageAirlockPolicy.DefaultStageWidth);
                        int height = GetInt(root, "height", StageAirlockPolicy.DefaultStageHeight);
                        int baselineWait = GetInt(root, "baseline_wait_ms", 150);

                        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                        form.BeginInvoke((Action)(async () =>
                        {
                            try { tcs.TrySetResult(await form.StartTrialAsync(rel, width, height, baselineWait)); }
                            catch (Exception ex) { tcs.TrySetResult(new { status = "trial_error", reason = ex.GetType().Name, detail = ex.Message }); }
                        }));
                        await WriteJsonAsync(ctx.Response, 200, await tcs.Task);
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && path == "/trial/act")
                    {
                        form.TouchActivity();
                        var root = await ReadJsonObjectAsync(ctx.Request);
                        string trialId = GetStr(root, "trial_id");
                        string op = GetStr(root, "op");
                        int frameSeq = GetInt(root, "frame_seq", 0);
                        string opId = GetStr(root, "op_id");
                        int x = GetInt(root, "x", -1);
                        int y = GetInt(root, "y", -1);
                        int toX = GetInt(root, "to_x", -1);
                        int toY = GetInt(root, "to_y", -1);
                        int waitMs = GetInt(root, "wait_ms", 0);
                        TrialAnswer? reply = op!="reply" ? null : new TrialAnswer(GetInt(root,"question",0),GetStr(root,"move"),GetStr(root,"line"));

                        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                        form.BeginInvoke((Action)(async () =>
                        {
                            try { tcs.TrySetResult(await form.ActTrialAsync(trialId, op, frameSeq, opId, x, y, toX, toY, waitMs, reply)); }
                            catch (Exception ex) { tcs.TrySetResult(new { status = "trial_error", reason = ex.GetType().Name, detail = ex.Message, input_dispatched = false }); }
                        }));
                        await WriteJsonAsync(ctx.Response, 200, await tcs.Task);
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && path == "/trial/close")
                    {
                        form.TouchActivity();
                        var root = await ReadJsonObjectAsync(ctx.Request);
                        string trialId = GetStr(root, "trial_id");

                        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                        form.BeginInvoke((Action)(async () =>
                        {
                            try { tcs.TrySetResult(await form.CloseTrialAsync(trialId)); }
                            catch (Exception ex) { tcs.TrySetResult(new { status = "trial_error", reason = ex.GetType().Name }); }
                        }));
                        await WriteJsonAsync(ctx.Response, 200, await tcs.Task);
                        return;
                    }

                    if (ctx.Request.HttpMethod == "POST" && (path == "/present" || path == "/preview"))
                    {
                        form.TouchActivity();
                        var root = await ReadJsonObjectAsync(ctx.Request);
                        string rel = GetStr(root, "path");
                        string title = GetStr(root, "title");
                        int width = GetInt(root, "width", StageAirlockPolicy.DefaultStageWidth);
                        int height = GetInt(root, "height", StageAirlockPolicy.DefaultStageHeight);
                        bool show = path == "/present";

                        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                        form.BeginInvoke((Action)(async () =>
                        {
                            try { tcs.TrySetResult(await form.RenderPublicAsync(rel, title, width, height, show,
                                GetInt(root,"handoff",0) == 1, show ? GetStr(root,"play_sha256").Length == 64
                                    ? "play:" + GetStr(root,"play_sha256") : GetStr(root,"auto_sha256") : "",
                                show ? GetStr(root,"ferry_sign") : "")); }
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

    private static async Task<Dictionary<string, object>> ReadJsonObjectAsync(HttpListenerRequest req)
    {
        using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
        string body = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(body)) return new Dictionary<string, object>();
        var ser = new JavaScriptSerializer { MaxJsonLength = 65536 };
        return ser.DeserializeObject(body) as Dictionary<string, object> ?? new Dictionary<string, object>();
    }

    private static async Task<Dictionary<string,object>> ReadHuntPacket(HttpListenerRequest request)
    {
        using var reader=new StreamReader(request.InputStream,Encoding.UTF8);
        var json=new JavaScriptSerializer { MaxJsonLength=18000000,RecursionLimit=4 };
        return json.DeserializeObject(await reader.ReadToEndAsync()) as Dictionary<string,object> ?? new Dictionary<string,object>();
    }

    private static string GetStr(Dictionary<string, object> root, string key) =>
        root.TryGetValue(key, out object? v) && v is string s ? s : "";

    private static int GetInt(Dictionary<string, object> root, string key, int fallback)
    {
        if (!root.TryGetValue(key, out object? v) || v == null) return fallback;
        try { return Convert.ToInt32(v); }
        catch { return fallback; }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int status, object payload, int maxLength = 8 * 1024 * 1024)
    {
        resp.StatusCode = status;
        resp.ContentType = "application/json; charset=utf-8";
        var ser = new JavaScriptSerializer { MaxJsonLength = maxLength };
        byte[] data = Encoding.UTF8.GetBytes(ser.Serialize(payload));
        resp.ContentLength64 = data.Length;
        await resp.OutputStream.WriteAsync(data, 0, data.Length);
        resp.Close();
    }
}
