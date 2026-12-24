using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace LilithStageHost;

// Grants are owned by the WinForms UI thread. The native header or a
// presenter-authorized relay can issue one. Never send them to the page or model.
internal sealed partial class StageForm
{
    private readonly Button _handoffButton = new();
    private readonly Button _relayButton = new();
    private sealed class Relay
    {
        internal bool Paused, Probing, Play;
        internal int Revision, LastOffer;
        internal PlaySheet? Granted;
    }
    private Relay? _relay;
    private string _session = "", _grant = "";
    private int _publicEpoch, _frame, _handoffNumber;
    private bool _initialNavigation, _sending, _observing;
    private long _deadline;
    private string _savedTitle = "";
    // Keep only the last retired grant in memory, so a late request can learn
    // why *its own* turn ended. Never disclose a grant to the page or model.
    private string _retiredGrant = "", _retiredReason = "";
    private byte[]? _basis;
    private double _zoom;

    private void ConfigureHandoffButton()
    {
        var b = _handoffButton;
        b.Text = "交给她";
        b.Dock = DockStyle.Right;
        b.Width = 68;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.ForeColor = Color.FromArgb(134, 214, 200);
        b.Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
        b.TabStop = false;
        b.Visible = false;
        b.Click += (_, _) => ToggleHandoff();
        _toolTip.SetToolTip(b, "邀请莉莉丝看这一局并走一步（将作品画面、可见规则和可选动作发给对话模型）。再点收回，90 秒后自动交还。");

        var r = _relayButton;
        r.Text = "暂停轮流";
        r.Dock = DockStyle.Right;
        r.Width = 78;
        r.FlatStyle = FlatStyle.Flat;
        r.FlatAppearance.BorderSize = 0;
        r.Font = b.Font;
        r.TabStop = false;
        r.Visible = false;
        r.Click += (_, _) => ToggleRelay();
        _toolTip.SetToolTip(r, "轮到莉莉丝时自动交给她一步，发送当前画面、规则和可选动作给对话模型。暂停会收回尚未走的一步，也可手动交给她。");
        SizeChanged += (_, _) => RefreshRelayButtons();
    }

    private void RefreshRelayButtons()
    {
        if (Disposing || IsDisposed) return;
        bool paused = _relay?.Paused == true;
        _relayButton.Visible = _relay != null;
        _relayButton.Text = paused ? "恢复轮流" : "暂停轮流";
        _relayButton.ForeColor = paused ? Color.PeachPuff : Color.FromArgb(134, 214, 200);
        _relayButton.Enabled = !_sending && !(paused && _grant.Length > 0);
        _handoffButton.Visible = _session.Length > 0 && !IsSunWindow && (_relay == null || paused && !_relay.Play || _grant.Length > 0);
        _toolTip.SetToolTip(_relayButton, _relay?.Play == true
            ? "你在游戏里点击后，作品可以把规则、这一步的局面和提问发给莉莉丝。不发送截图。暂停后不再邀请。"
            : _book != null ? "停笔后可以自动邀请莉莉丝接着画。暂停会收回尚未落下的笔。"
            : "轮到莉莉丝时自动交给她一步，发送当前画面、规则和可选动作给对话模型。暂停会收回尚未走的一步。");
        // Leave room for the countdown when resized to the narrowest width.
        bool compact = _relay != null && ClientSize.Width < 330 && (paused || _grant.Length > 0);
        _folderBtn.Visible = _pinBtn.Visible = !compact;
    }

    private void ToggleRelay()
    {
        if (_relay == null || _sending || (_relay.Paused && _grant.Length > 0)) return;
        _relay.Paused = !_relay.Paused;
        if (_book is { } book) RelayPaused(book, _relay.Paused);
        _relay.Revision++;
        _relay.Probing = false; // A pending timer reply cannot block a new manual handoff.
        if (_relay.Paused && _relay.Granted != null) ReleaseGrant("withdrawn");
        RefreshRelayButtons();
        TouchActivity();
    }

    private bool CanStartHandoff => _sheets == null && !_changingPaper && !IsDisposed && !Disposing && _session.Length > 0 && _windowVisiblyShown
        && Visible && Opacity > 0.5 && WindowState != FormWindowState.Minimized
        && _grant.Length == 0 && !_renderInFlight && !_observing && !_sending;

    private void ToggleHandoff()
    {
        if (_sending) return;
        if (_grant.Length > 0)
        {
            if (_relay?.Granted != null && _relay.Paused == false) ToggleRelay();
            else ReleaseGrant("withdrawn");
            return;
        }
        if (!CanStartHandoff) return;
        if (_relay == null) StartHandoff(null);
        else if (_relay.Paused) ProbeRelay(manual: true);
    }

    // Timer and header share a single in-flight probe per authorized document.
    // A pause/resume or a new document invalidates replies still in flight.
    private async void ProbeRelay(bool manual = false)
    {
        var relay = _relay;
        if (relay == null || relay.Play || relay.Probing || relay.Paused != manual || !CanStartHandoff) return;
        int revision = relay.Revision;
        Size size = _webView.ClientSize;
        if (size.Width < 1 || size.Height < 1) return;
        relay.Probing = true;
        try
        {
            var book = _book;
            var sheet = book == null ? await ReadPlaySheetAsync(size.Width, size.Height, relay.LastOffer)
                : await PaperOfferAsync(book, manual ? -1 : relay.LastOffer);
            if (_relay != relay || relay.Revision != revision || !CanStartHandoff || _webView.ClientSize != size) return;
            if (book != null && sheet == null) return;
            bool fresh = sheet != null && sheet.Offer > relay.LastOffer && (book != null || sheet.Choices.Count > 0);
            if (!manual && !fresh) return;
            // Consume at issuance, not at dispatch. Pass, expiry, withdrawal
            // and errors never re-arm the same turn, even after a resume.
            if (fresh) relay.LastOffer = sheet!.Offer;
            StartHandoff(manual && book == null ? null : sheet);
        }
        catch
        {
            if (_relay == relay && relay.Revision == revision && !relay.Paused && !Disposing && !IsDisposed)
            {
                relay.Paused = true;
                RefreshRelayButtons();
            }
        }
        finally { if (relay.Revision == revision) relay.Probing = false; }
    }

    private void StartHandoff(PlaySheet? authorized)
    {
        if (_relay != null) _relay.Granted = authorized;
        _grant = Guid.NewGuid().ToString("N");
        _handoffNumber++;
        _deadline = _clock.ElapsedMilliseconds + 90000;
        _savedTitle = _titleLabel.Text;
        RefreshRelayButtons();
        RefreshHandoff();
        // New player ink cancels a paper invitation without an extra click.
        // No pointer injection in a text round, so the rest of the game
        // can still be played while she writes.
        if (_book == null && _turnCard == null) _webView.Enabled = false;
        _handoffButton.Text = "收回";
        _handoffButton.ForeColor = Color.PeachPuff;
        TouchActivity();
    }

    // Use the existing idle timer. A slow request should stay visibly distinct
    // from a frozen page, without extending the grant or claiming a move.
    private void RefreshHandoff()
    {
        if (_grant.Length == 0) return;
        long remaining = _deadline - _clock.ElapsedMilliseconds;
        if (remaining <= 0) { ReleaseGrant("timed_out"); return; }
        string state = _turnCard != null ? _turnCard.Seen ? "她在想" : "轮到她了"
            : _book != null ? _sending ? "落笔中" : _basis != null ? "她在看画" : "等她接笔"
            : _sending ? "派发中" : _basis != null ? "已取图" : "待接手";
        string title = $"{state} {(remaining + 999) / 1000}s";
        if (_titleLabel.Width > 160) title += "  ·  " + _savedTitle;
        if (_titleLabel.Text != title) _titleLabel.Text = title;
    }

    private void ReleaseGrant(string reason)
    {
        if (_grant.Length > 0)
        {
            _retiredGrant = _grant;
            _retiredReason = reason;
            if (!IsDisposed) _titleLabel.Text = _savedTitle;
        }
        if (_turnCard != null) FinishGameTurn(null);
        _grant = "";
        _basis = null;
        _playBasis = null;
        if (_relay != null) _relay.Granted = null;
        RefreshRelayButtons();
        if (_sending || IsDisposed) return;
        _webView.Enabled = true;
        _handoffButton.Text = "交给她";
        _handoffButton.Enabled = true;
        _handoffButton.ForeColor = Color.FromArgb(134, 214, 200);
    }

    private void ResetPublicSession(string reason)
    {
        _publicEpoch++;
        RetirePaper();
        _sunlight=false;_sunMove="";_sunSeq=0;
        _session = "";
        _hunt=null;
        _relay = null;
        _lastGameAnswer = null;
        _handoffNumber = 0;
        _handoffButton.Visible = false;
        ReleaseGrant(reason);
    }

    private bool Current(string id) => id.Length == 32 && id == _grant && _session.Length != 0
        && !_renderInFlight && !IsDisposed && !Disposing && Visible && _windowVisiblyShown
        && WindowState != FormWindowState.Minimized && _clock.ElapsedMilliseconds < _deadline;

    public object PublicStatus() => new
    {
        ok = true, events = DrainEvents(), window_visible = _windowVisiblyShown,
        sun_move = _sunMove, sun_seq = _sunSeq,
        presented_path = _presentedPath, shared_session = _session,
        shared_grant = Current(_grant) && !_sending ? _grant : "",
        handoff_number = _handoffNumber, play_turn = _turnCard != null, loaded_bytes_sha256 = _lastPresentedBytesSha256
    };

    private async Task<byte[]?> CapturePublicAsync()
    {
        using var buffer = new MemoryStream();
        await _webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, buffer);
        if (buffer.Length < 24 || buffer.Length > 1500000) return null;
        var bytes = buffer.ToArray();
        return HostAssetAirlock.TryReadPngDimensions(bytes, out _, out _) ? bytes : null;
    }

    // Animation elsewhere in the game need not prevent a move. Check the
    // visible contact patches again after inference. No prediction of game state.
    private static bool SameTarget(Bitmap a, Bitmap b, int x, int y)
    {
        for (int i = Math.Max(0, x - 12); i <= Math.Min(a.Width - 1, x + 12); i++)
            for (int j = Math.Max(0, y - 12); j <= Math.Min(a.Height - 1, y + 12); j++)
                if (a.GetPixel(i,j) != b.GetPixel(i,j)) return false;
        return true;
    }

    private Task Mouse(string type, double x, double y, int buttons) =>
        _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
            new JavaScriptSerializer().Serialize(new { type, x, y, button = "left", buttons,
                clickCount = type == "mouseMoved" ? 0 : 1, pointerType = "mouse" }));

    public async Task<object> SharedAsync(string grant, string op, int frame, int x, int y, int tx, int ty)
    {
        var authorized = _relay?.Granted;
        object Fail(string status)
        {
            if (authorized != null && status != "handoff_busy" && _grant == grant && !_sending)
                ReleaseGrant(status);
            return new { status, input_dispatched = false };
        }
        object Expired() => new
        {
            status = "handoff_expired", input_dispatched = false,
            reason = grant.Length != 32 ? "unknown"
                : grant == _retiredGrant ? _retiredReason
                : grant != _grant ? "grant_changed"
                : _clock.ElapsedMilliseconds >= _deadline ? "timed_out"
                : "window_unavailable"
        };
        if (!Current(grant)) return Expired();
        if (_sending) return Fail("handoff_busy");
        if (op == "pass") { ReleaseGrant("returned"); return Fail("handed_back"); }
        if (_observing) return Fail("handoff_busy");
        if (_relay?.Play == true) return op == "observe" && _turnCard != null ? ReadGameTurn(_turnCard) : Fail("unsupported_op");
        if (_book != null) return op == "observe" ? await PaperViewAsync(grant, false) : Fail("unsupported_op");
        bool move = op == "click" || op == "drag";
        if (!move && op != "observe") return Fail("unsupported_op");
        if (authorized != null && move && op != "click") return Fail("choice_unavailable");
        if (move && (_basis == null || frame != _frame)) return Fail("stale_frame");
        string session = _session, path = _presentedPath, sha = _lastPresentedBytesSha256;
        bool started = false, sent = false;
        _observing = true;
        try
        {
            byte[]? png = await CapturePublicAsync();
            if (!Current(grant)) return Expired();
            if (png == null || !HostAssetAirlock.TryReadPngDimensions(png, out int w, out int h))
                return Fail("frame_unavailable");
            var sheet = await ReadPlaySheetAsync(w, h);
            if (!Current(grant)) return Expired();
            if (authorized != null && !authorized.SameOffer(sheet)) return Fail("target_changed");
            if (!move)
            {
                _playBasis = sheet;
                _basis = png;
                _zoom = _webView.ZoomFactor;
                _frame++;
                RefreshHandoff();
                if (!Current(grant)) return Expired();
            }
            else
            {
                if ((_playBasis == null ? sheet != null : !_playBasis.Same(sheet)))
                {
                    _basis = null;
                    return Fail("target_changed");
                }
                if (sheet != null && (op != "click" || sheet.At(x,y) == null))
                    return Fail("choice_unavailable");
                int exact = sheet?.Choices.FindIndex(c => c.x == x && c.y == y) ?? -1;
                if (authorized != null && exact < 0) return Fail("choice_unavailable");
                if (op == "click") { tx = x; ty = y; }
                if (x < 0 || y < 0 || tx < 0 || ty < 0 || x >= w || y >= h || tx >= w || ty >= h)
                    return Fail("out_of_bounds");
                using var oldStream = new MemoryStream(_basis!);
                using var newStream = new MemoryStream(png);
                using var before = new Bitmap(oldStream);
                using var current = new Bitmap(newStream);
                if (before.Size != current.Size || _zoom != _webView.ZoomFactor
                    || !SameTarget(before, current, x, y) || !SameTarget(before, current, tx, ty))
                {
                    _basis = null;
                    return Fail("target_changed");
                }
                if (!Current(grant)) return Expired();
                double ratio = _webView.DeviceDpi / 96.0 * _zoom;
                _sending = true;
                RefreshRelayButtons();
                _handoffButton.Enabled = false;
                _handoffButton.Text = "落子中";
                started = true;
                double px = x / ratio, py = y / ratio;
                if (_relay != null && sheet != null && exact >= 0)
                {
                    // CDP receives CSS pixels. Only the exact choice selected
                    // from the returned PNG can reach its revalidated center.
                    px = sheet.Centers[exact].x;
                    py = sheet.Centers[exact].y;
                }
                try
                {
                    await Mouse("mousePressed", px, py, 1);
                    if (op == "drag")
                        for (int i = 1; i <= 8 && Current(grant); i++)
                        {
                            px = (x + (tx - x) * i / 8.0) / ratio;
                            py = (y + (ty - y) * i / 8.0) / ratio;
                            await Mouse("mouseMoved", px, py, 1);
                        }
                }
                finally
                {
                    if (_session == session) await Mouse("mouseReleased", px, py, 0);
                }
                if (!Current(grant)) return Fail("execution_uncertain");
                sent = true;
                await Task.Delay(180);
                png = await CapturePublicAsync();
                if (!Current(grant) || png == null || !HostAssetAirlock.TryReadPngDimensions(png, out w, out h))
                    return new { status = "shared_sent_no_frame", input_dispatched = true };
                sheet = await ReadPlaySheetAsync(w, h);
                if (!Current(grant)) return new { status = "shared_sent_no_frame", input_dispatched = true };
            }
            string hash = HostAssetAirlock.ComputeSha256Hex(png);
            return new
            {
                status = move ? "shared_moved" : "shared_observed",
                path, loaded_bytes_sha256 = sha, frame_seq = _frame, image_width = w, image_height = h,
                a11y_snapshot = sheet?.View(sent ? _playBasis?.At(x,y) : null),
                input_dispatched = sent, input_mechanism = sent ? "cdp" : "none",
                frame_changed = sent && _basis != null && hash != HostAssetAirlock.ComputeSha256Hex(_basis),
                preview_captured = true, preview_png_base64 = Convert.ToBase64String(png)
            };
        }
        catch
        {
            if (sent) return new { status = "shared_sent_no_frame", input_dispatched = true };
            return Fail(started ? "execution_uncertain" : "frame_unavailable");
        }
        finally
        {
            _observing = false;
            if (started) { _sending = false; ReleaseGrant("finished"); }
        }
    }
}
