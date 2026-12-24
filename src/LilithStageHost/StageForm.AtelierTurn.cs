using System;
using System.Threading.Tasks;

namespace LilithStageHost;

internal sealed partial class StageForm
{
    private async Task<PlaySheet?> PaperOfferAsync(AtelierBook book, int after)
    {
        if (!Own(book) || _changingPaper || _sheets != null) return null;
        string script = "(()=>{if(+(document.body.dataset.lilithOffer||0)<=" +
            after.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")return null;" +
            "const s=" + Art + ".state();return s.ready?[s.offer,s.rev]:null})()";
        string raw = await _webView.CoreWebView2.ExecuteScriptAsync(script);
        if (raw.Length > 100 || !Own(book) || PaperJson.DeserializeObject(raw) is not object[] pair ||
            pair.Length != 2 || pair[0] is not int offer || pair[1] is not int rev) return null;
        return new PlaySheet { Mode = "atelier", Offer = offer, PageRevision = rev };
    }

    // One atomic view of the paper, independent of WebView zoom, host DPI or
    // temporary chrome. The logical 900 x 600 grid is also the model's grid.
    private async Task<object> PaperViewAsync(string grant, bool moved)
    {
        object Missing()
        {
            if (Current(grant) && !moved) ReleaseGrant("target_changed");
            return new { status = moved ? "shared_sent_no_frame" : "target_changed", input_dispatched = moved };
        }
        if (_book is not { } book || !Own(book) || !Current(grant) || _relay?.Granted is not { Mode: "atelier" } sheet) return Missing();
        if (!moved) _observing = true;
        try
        {
            string raw = await _webView.CoreWebView2.ExecuteScriptAsync(
                "(()=>{const a=" + Art + ",s=a.state();return s.ready?[s.rev,s.text,s.undo,s.redo,a.view(),a.penSheet()]:null})()");
            if (!Own(book) || !Current(grant) || raw.Length > 3145728 ||
                PaperJson.DeserializeObject(raw) is not object[] data || data.Length != 6 || data[0] is not int rev ||
                rev != sheet.PageRevision + (moved ? 1 : 0) || data[1] is not string desc || desc.Length > 1600 ||
                data[2] is not bool undo || data[3] is not bool redo || data[4] is not string image || data[5] is not string ink || ink.Length > 64000) return Missing();
            byte[] png = Convert.FromBase64String(image);
            if (!HostAssetAirlock.TryReadPngDimensions(png, out int w, out int h) || w != 900 || h != 600) return Missing();
            bool changed = moved && _basis != null && HostAssetAirlock.ComputeSha256Hex(_basis) != HostAssetAirlock.ComputeSha256Hex(png);
            if (!moved)
            {
                _basis = png; _frame++;
                _playBasis = sheet;
                RefreshHandoff();
            }
            return new
            {
                status = moved ? "shared_moved" : "shared_observed", path = _presentedPath, loaded_bytes_sha256 = _lastPresentedBytesSha256,
                frame_seq = _frame, image_width = w, image_height = h, input_dispatched = moved,
                input_mechanism = moved ? "layer" : "none", frame_changed = changed,
                a11y_snapshot = new { mode = "atelier", state = desc, undo, redo, revision = rev },
                pen_sheet = moved ? null : ink, preview_captured = true, preview_png_base64 = image
            };
        }
        catch { return Missing(); }
        finally { if (!moved) _observing = false; }
    }

    // A new dialogue can itself be an invitation. It may pick up the open
    // pencil, never resume a paused relay or act on a different public window.
    public async Task<object> AtTableAsync(string session)
    {
        object Empty() => new { status = "paper_unavailable" };
        var relay = _relay;
        if (_book is not { } book || !Own(book) || session != _session || relay == null || relay.Paused) return Empty();
        if (Current(_grant) && !_sending && relay.Granted?.Mode == "atelier") return PublicStatus();
        if (!CanStartHandoff) return Empty();
        int revision = ++relay.Revision;
        relay.Probing = true;
        try
        {
            var sheet = await PaperOfferAsync(book, -1);
            if (sheet == null || !Own(book) || session != _session || !CanStartHandoff
                || relay.Revision != revision || relay.Paused) return Empty();
            relay.LastOffer = Math.Max(relay.LastOffer, sheet.Offer);
            StartHandoff(sheet);
            return PublicStatus();
        }
        finally { if (relay.Revision == revision) relay.Probing = false; }
    }

    public async Task<object> PaintSharedAsync(string grant, int seq, string strokes, bool replace = false, bool sketch = false, string penName = "", string penSource = "", int sample = 0, bool lend = false)
    {
        object Fail(string status, string reason = "") => new { status, reason, input_dispatched = false };
        if (!Current(grant)) return Fail("handoff_expired", grant == _retiredGrant ? _retiredReason : "grant_changed");
        if (_sending || _observing) return Fail("handoff_busy");
        if (_book is not { } book || !Own(book) || _sheets != null || _changingPaper ||
            _relay?.Granted is not { Mode: "atelier" } sheet) return Fail("unsupported_op");
        if (seq != _frame || _basis == null || _playBasis != sheet) return Fail("stale_frame");
        if (lend ? sketch || replace || sample != 0 || strokes.Length != 0 :
            strokes.Length is < 1 or > 6144 || sample < 0 || sample > 3 || sample != 0 && (!sketch || replace))
            return Fail("invalid_strokes", "bad_command");
        bool end = true;
        try
        {
            _sending = true;
            RefreshRelayButtons();
            _handoffButton.Enabled = false;
            _handoffButton.Text = lend ? "递笔中" : sketch ? "试笔中" : "落笔中";
            if (lend)
            {
                if (!await LendPenAsync(book,penName,penSource,sheet.PageRevision)) return Fail("target_changed");
                return new { status="pen_lent", input_dispatched=false, path=_presentedPath,
                    loaded_bytes_sha256=_lastPresentedBytesSha256, frame_seq=seq };
            }
            string raw = await JsPaper("paint(" + sheet.PageRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "," + PaperJson.Serialize(strokes) + "," + (replace ? "true" : "false") + "," + (sketch ? "true" : "false") + ","
                + sample.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
            if (PaperJson.DeserializeObject(raw) is not System.Collections.Generic.Dictionary<string,object> result
                || !result.TryGetValue("ok", out var success) || success is not bool ok)
                return Fail("execution_uncertain");
            if (!ok)
            {
                if (result.TryGetValue("reason", out var cause) && cause is string text &&
                    text is "bad_command" or "bad_count" or "bad_points" or "bad_color" or "bad_width" or "unknown_tool"
                        or "out_of_bounds" or "nothing_to_undo" or "nothing_to_redo" or "page_full")
                {
                    end = !Current(grant);
                    int line = result.TryGetValue("at", out var i) && i is int n ? n : 0;
                    return Fail("invalid_strokes", line > 0 ? text + "@" + line : text);
                }
                return Fail("target_changed");
            }
            if (sketch)
            {
                if (!Current(grant) || !Own(book) || _relay?.Granted!=sheet || _frame!=seq)
                    return Fail("target_changed");
                if (!result.TryGetValue("image", out var bitmap) || bitmap is not string image || image.Length>3100000 ||
                    !result.TryGetValue("detail",out var desc) || desc is not string detail ||
                    !result.TryGetValue("lines",out var count) || count is not int lines) return Fail("target_changed");
                end=false;RefreshHandoff();
                return new { status="paper_sketch", input_dispatched=false, path=_presentedPath,
                    loaded_bytes_sha256=_lastPresentedBytesSha256, frame_seq=seq, image_width=900, image_height=600,
                    preview_captured=true, preview_png_base64=image,
                    a11y_snapshot=new {mode="paper_sketch",lines,detail,replace_last=replace} };
            }
            if (penName.Length!=0 && Own(book) && Current(grant))
                await LendPenAsync(book, penName, penSource);
            return await PaperViewAsync(grant, true);
        }
        catch { return Fail("execution_uncertain"); }
        finally
        {
            _sending = false;
            if (end) ReleaseGrant("finished");
            else
            {
                _handoffButton.Enabled = true;
                _handoffButton.Text = "收回";
                RefreshRelayButtons();
            }
        }
    }
}
