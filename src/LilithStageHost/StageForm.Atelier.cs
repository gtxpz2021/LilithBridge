using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace LilithStageHost;

internal sealed partial class StageForm
{
    private AtelierBook? _book;
    private FlowLayoutPanel? _sheets;
    private readonly SemaphoreSlim _paperIO = new(1,1);
    private bool _changingPaper;
    private static readonly Lazy<string> AtelierHash = new(() =>
    {
        using var stream = typeof(StageForm).Assembly.GetManifestResourceStream("LilithStageHost.SharedAtelier.html");
        if (stream == null) return "";
        using var reader = new StreamReader(stream);
        return HostAssetAirlock.ComputeSha256Hex(Encoding.UTF8.GetBytes(reader.ReadToEnd()));
    });
    private const string Art = "window.lilithAtelier";
    private static readonly JavaScriptSerializer PaperJson = new() { MaxJsonLength = 16777216, RecursionLimit = 18 };
    private bool Own(AtelierBook book) => _book == book && _session.Length != 0 && _windowVisiblyShown
        && !IsDisposed && !Disposing && _relay != null && string.Equals(_lastPresentedBytesSha256, AtelierHash.Value, StringComparison.OrdinalIgnoreCase);
    private Task<string> JsPaper(string call) => _webView.CoreWebView2.ExecuteScriptAsync(Art + "." + call);
    private async void Indicate(AtelierBook book, string text)
    {
        if (!Own(book)) return;
        try { await JsPaper("notice(" + PaperJson.Serialize(text) + ")"); }
        catch { }
    }
    private async void RelayPaused(AtelierBook book, bool stop)
    {
        if (!Own(book)) return;
        try { await JsPaper(stop ? "relay(true)" : "relay(false)"); }
        catch { }
    }
    private async Task<bool> ActivateAtelierAsync()
    {
        // The authenticated main-document digest must *also* be in this
        // assembly. No artist-authored page or private preview gets a book.
        try
        {
            var book = _book = new AtelierBook(_roomRoot);
            string? data = book.LoadedPage;
            if (data == null || !await RestorePaperAsync(book, data))
            {
                if (!Own(book)) return false;
                if (await JsPaper("restore(null)") != "true" || !Own(book)) return false;
                book.Select(AtelierBook.Next());
                if (data != null) Indicate(book, "上页暂时打不开，保留了原页。");
            }
            if (!Own(book)) return false;
            _toolTip.SetToolTip(_relayButton, "停笔后，莉莉丝可以看到这张画和笔迹位置，再添几笔。继续画会收回邀请。");
            _toolTip.SetToolTip(_handoffButton, "请她看看这张画，按自己的想法落笔。随时可以收回。");
            return true;
        }
        catch { return false; }
    }
    private async Task<bool> RestorePaperAsync(AtelierBook book, string? data)
    {
        if (!Own(book)) return false;
        // Serialize the input as a string. No part of the saved file can be
        // interpreted as executable script.
        var arg = data == null ? "null" : "JSON.parse(" + PaperJson.Serialize(data) + ")";
        try { return await JsPaper("restore(" + arg + ")") == "true" && Own(book); }
        catch { return false; }
    }
    private async Task<bool> KeepPaperAsync(AtelierBook book)
    {
        if (!Own(book)) return false;
        string page = book.Page;
        string raw = await _webView.CoreWebView2.ExecuteScriptAsync(
            "(()=>{const a=" + Art + ",s=a.state();return [s.rev,JSON.stringify(a.snapshot()),a.thumb()]})()");
        if (!Own(book) || page != book.Page || raw.Length > 1048576 || PaperJson.DeserializeObject(raw) is not object[] values
            || values.Length != 3 || values[0] is not int rev || values[1] is not string data || values[2] is not string thumb) return false;
        if (data.Contains("\"ops\":[]")) return true; // Never fill the book with abandoned blank pages.
        book.Save(page, data, thumb, rev);
        return true;
    }
    private void RetirePaper()
    {
        _lentPen = null;
        _book = null;
        _changingPaper = false;
        DismissSheets();
    }
    private void DismissSheets()
    {
        if (_sheets == null) return;
        var panel = _sheets;
        _sheets = null;
        foreach (Control row in panel.Controls)
            if (row is Button { Image: { } img }) img.Dispose();
        panel.Dispose();
    }

    private void BrowsePages(AtelierBook book, int first = 0)
    {
        DismissSheets();
        if (!Own(book)) return;
        var all = book.Pages();
        if (all.Count == 0) { Indicate(book, "画册还空着，随手画几笔就会收好。"); return; }
        var gallery = _sheets = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(12), AutoScroll = true,
            WrapContents = true, BackColor = Color.FromArgb(244,237,222)
        };
        Button Add(string text, Bitmap? image, Action choose)
        {
            var b = new Button
            {
                Size = new Size(162,132), Margin = new Padding(6), TabStop = false, Text = text,
                Image = image, TextImageRelation = TextImageRelation.ImageAboveText,
                FlatStyle = FlatStyle.Flat, Font = _header.Font, ForeColor = Color.FromArgb(46,65,77),
                BackColor = Color.FromArgb(255,252,242), UseVisualStyleBackColor = false
            };
            b.FlatAppearance.BorderSize = 0;
            b.Click += (_, _) => { if (Own(book) && _sheets == gallery) choose(); };
            gallery.Controls.Add(b);
            return b;
        }
        Add("←   回到画桌", null, DismissSheets).BackColor = Color.FromArgb(204,224,211);
        const int per = 18;
        if (first > 0) Add("上一组", null, () => BrowsePages(book, Math.Max(0, first - per)));
        for (int i = first; i < Math.Min(all.Count, first + per); ++i)
        {
            var f = all[i];
            string id = Path.GetFileNameWithoutExtension(f.Name);
            var b = Add((id == book.Page ? "此页  " : "") + f.LastWriteTime.ToString("MM.dd   HH:mm"),
                book.Thumbnail(id), () => { DismissSheets(); if (book.Page != id) PaperEvent("open", id); });
            if (id == book.Page) b.BackColor = Color.FromArgb(250,210,177);
        }
        if (first + per < all.Count) Add("下一组", null, () => BrowsePages(book, first + per));
        Controls.Add(gallery);
        gallery.BringToFront();
    }

    private async void PaperEvent(string ev, string key = "")
    {
        if (_book is not { } book || !Own(book)) return;
        if (ev == "borrow") { await BorrowAsync(book); return; }
        if (ev == "touch" || ev == "changed" && !_sending || ev is "new" or "open" or "pages")
        {
            if (_relay is { } relay) { ++relay.Revision; relay.Probing = false; }
            if (!_sending && _grant.Length > 0) ReleaseGrant("target_changed");
        }
        if (ev is not ("changed" or "save" or "new" or "pages" or "open")) return;
        await _paperIO.WaitAsync();
        bool change = ev is "open" or "new" or "pages";
        try
        {
            if (!Own(book)) return;
            if (change)
            {
                _changingPaper = true;
                _webView.Enabled = false;
            }
            if (!await KeepPaperAsync(book)) return;
            if (ev == "save")
            {
                string raw = await JsPaper("png()");
                if (!Own(book) || raw.Length > PaperJson.MaxJsonLength || PaperJson.DeserializeObject(raw) is not string image) return;
                string name = book.Export(Convert.FromBase64String(image));
                Indicate(book, "已存入工作台的「结果」  " + name);
            }
            else if (ev == "pages") BrowsePages(book);
            else if (ev == "open" || ev == "new")
            {
                var data = ev == "open" ? book.Read(key) : null;
                if (ev == "open" && data == null || !await RestorePaperAsync(book, data))
                {
                    Indicate(book, "没有换页，原画保留。");
                    return;
                }
                book.Select(ev == "open" ? key : AtelierBook.Next());
                Indicate(book, ev == "open" ? "这一页又摊开了。" : "换了一张新纸。");
            }
        }
        catch { Indicate(book, ev == "save" ? "图片没有导出，请稍后再试。" : "画册没有写好，暂时别关画桌。"); }
        finally
        {
            if (change && Own(book)) { _changingPaper = false; _webView.Enabled = true; }
            _paperIO.Release();
        }
    }
}
