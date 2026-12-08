using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using LilithBridge;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LilithStageHost;

internal sealed class StageForm : Form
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
    private readonly System.Windows.Forms.Timer _idleTimer = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private CoreWebView2Environment? _env;
    private bool _initialized;
    private PreviewForm? _previewForm;
    private TaskCompletionSource<bool>? _navTcs;
    private TaskCompletionSource<bool>? _rafTcs;
    private Point _dragStart;
    private bool _dragging;
    private bool _userManuallyMoved;
    private Size _preferredContentSize = new(StageAirlockPolicy.DefaultStageWidth, StageAirlockPolicy.DefaultStageHeight);
    private long _lastActivityMs;
    private volatile bool _renderInFlight;
    private volatile bool _previewInFlight;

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

    public StageForm(string roomRoot, string udfDir, int idleTimeoutSeconds, Action onIdleShutdown)
    {
        _roomRoot = Path.GetFullPath(roomRoot);
        _udfDir = Path.GetFullPath(udfDir);
        int clampedIdle = idleTimeoutSeconds < 1 ? 1 : (idleTimeoutSeconds > 86400 ? 86400 : idleTimeoutSeconds);
        _idleTimeoutMs = clampedIdle * 1000L;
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
        _hideBtn.Click += (_, _) =>
        {
            Hide();
            TouchActivity();
        };

        _toolTip.SetToolTip(_folderBtn, "打开莉莉丝的小房间文件夹");
        _toolTip.SetToolTip(_pinBtn, "已置顶（点击取消置顶）");
        _toolTip.SetToolTip(_hideBtn, "收起浮窗");
        _toolTip.SetToolTip(_titleLabel, "拖动移动，边缘拖拽缩放，双击还原默认大小");

        _header.Controls.Add(_titleLabel);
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

    private void OnHeaderMouseUp(object? sender, MouseEventArgs e)
    {
        _dragging = false;
    }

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

    public void TouchActivity()
    {
        Interlocked.Exchange(ref _lastActivityMs, _clock.ElapsedMilliseconds);
    }

    private void CheckIdleSleep()
    {
        if (_renderInFlight || _previewInFlight || (Visible && Opacity > 0.5))
        {
            TouchActivity();
            return;
        }
        long elapsedMs = _clock.ElapsedMilliseconds - Interlocked.Read(ref _lastActivityMs);
        if (elapsedMs >= _idleTimeoutMs)
        {
            _idleTimer.Stop();
            try { _onIdleShutdown(); } catch { }
            Application.ExitThread();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _idleTimer.Stop(); _idleTimer.Dispose(); } catch { }
            try { _previewForm?.Dispose(); } catch { }
            try { _toolTip.Dispose(); } catch { }
            try { _renderGate.Dispose(); } catch { }
            try { _previewGate.Dispose(); } catch { }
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

        // Layer 1: Virtual host mapping locked strictly to canonical LilithRoom path.
        core.SetVirtualHostNameToFolderMapping(
            StageAirlockPolicy.VirtualHost,
            _roomRoot,
            CoreWebView2HostResourceAccessKind.Allow);

        // Layer 2: 100% network airlock filter — shared single-source StageAirlockPolicy!
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            if (!StageAirlockPolicy.IsAllowedResourceUri(e.Request.Uri))
            {
                e.Response = _env.CreateWebResourceResponse(
                    Stream.Null,
                    403,
                    "Blocked by LilithRoom Airlock",
                    "Content-Type: text/plain; charset=utf-8");
            }
        };

        // Layer 3 & 5 & 6: Inject CSP + window.lilithStage.{emit,resize,getSize} + window.onerror hooks.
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
            else if (kind == "stage_event")
            {
                if (StageAirlockPolicy.TrySanitizeWebMessage(raw, out string ev, out string detail))
                {
                    while (_eventsQueue.Count >= 16) _eventsQueue.TryDequeue(out _);
                    _eventsQueue.Enqueue(new { @event = ev, detail, at_utc = DateTimeOffset.UtcNow.ToString("O") });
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

    public async Task<object> RenderAsync(string relPath, string title, int width, int height, bool showWindow)
    {
        if (!showWindow)
            return await RenderPreviewIsolatedAsync(relPath, width, height);

        await _renderGate.WaitAsync();
        _renderInFlight = true;
        TouchActivity();
        try
        {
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
            string uri = $"https://{StageAirlockPolicy.VirtualHost}/{cleanRel}";

            _navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _webView.CoreWebView2.Navigate(uri);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Task completed = await Task.WhenAny(_navTcs.Task, Task.Delay(Timeout.Infinite, cts.Token));
            bool navOk = completed == _navTcs.Task && _navTcs.Task.Result;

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

            return new
            {
                status = navOk ? "presented" : "navigation_failed",
                uri,
                width = w,
                height = h,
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
/// Dedicated invisible, click-through offscreen preview window sharing the same
/// CoreWebView2Environment so silent background craft previews NEVER hijack,
/// resize, or navigate the user's visibly presented StageForm.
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
        await _webView.EnsureCoreWebView2Async(_env);
        CoreWebView2 core = _webView.CoreWebView2;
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
        core.SetVirtualHostNameToFolderMapping(
            StageAirlockPolicy.VirtualHost,
            _roomRoot,
            CoreWebView2HostResourceAccessKind.Allow);
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            if (!StageAirlockPolicy.IsAllowedResourceUri(e.Request.Uri))
            {
                e.Response = _env.CreateWebResourceResponse(
                    Stream.Null, 403, "Blocked by LilithRoom Airlock", "Content-Type: text/plain; charset=utf-8");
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

        using var form = new StageForm(roomRoot, udfDir, idleTimeoutSec, () =>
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
                        await WriteJsonAsync(ctx.Response, 200, new { ok = true, host = "lilith-stage-host", runtime = "net48" });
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
                        form.BeginInvoke((Action)(() =>
                        {
                            form.Hide();
                            form.TouchActivity();
                        }));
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

                    if (ctx.Request.HttpMethod == "POST" && (path == "/present" || path == "/preview"))
                    {
                        form.TouchActivity();
                        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                        string body = await reader.ReadToEndAsync();
                        var ser = new JavaScriptSerializer { MaxJsonLength = 65536 };
                        var root = ser.DeserializeObject(body) as Dictionary<string, object> ?? new Dictionary<string, object>();
                        string rel = root.TryGetValue("path", out object? p) && p is string ps ? ps : "";
                        string title = root.TryGetValue("title", out object? t) && t is string ts ? ts : "";
                        int width = root.TryGetValue("width", out object? w) && w != null ? TryToInt(w, StageAirlockPolicy.DefaultStageWidth) : StageAirlockPolicy.DefaultStageWidth;
                        int height = root.TryGetValue("height", out object? h) && h != null ? TryToInt(h, StageAirlockPolicy.DefaultStageHeight) : StageAirlockPolicy.DefaultStageHeight;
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

    private static int TryToInt(object raw, int fallback)
    {
        try { return Convert.ToInt32(raw); }
        catch { return fallback; }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int status, object payload)
    {
        resp.StatusCode = status;
        resp.ContentType = "application/json; charset=utf-8";
        var ser = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
        byte[] data = Encoding.UTF8.GetBytes(ser.Serialize(payload));
        resp.ContentLength64 = data.Length;
        await resp.OutputStream.WriteAsync(data, 0, data.Length);
        resp.Close();
    }
}
