using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using LilithBridge;

namespace LilithStageHost;

internal sealed partial class StageForm
{
    private static readonly Lazy<string> HarborEdition = new(() => EditionOf("MistHarbor"));
    private static readonly Lazy<string> FerryEdition = new(() => EditionOf("LastFerry"));
    private static readonly Lazy<string> CloudEdition = new(() => EditionOf("CloudTug"));
    private static readonly Lazy<string> WindEdition = new(() => EditionOf("WindPost"));
    private static readonly Lazy<string> NightEdition = new(() => EditionOf("NightTrain"));
    private static string EditionOf(string name)
    {
        using var stream = typeof(StageForm).Assembly.GetManifestResourceStream("LilithStageHost." + name + ".html");
        if (stream == null) return "";
        using var reader = new StreamReader(stream);
        return HostAssetAirlock.ComputeSha256Hex(Encoding.UTF8.GetBytes(reader.ReadToEnd()));
    }
    // A new turn or navigation retires the last reply. The page supplies
    // only its own side of a card, never the model's move or words.
    private (string Move,string Line,CardMoment? Moment,string? Track,RopePull? Pull)? _lastGameAnswer;
    private string GameEdition() => HuntEdition.Value.Length==64 && string.Equals(_lastPresentedBytesSha256,HuntEdition.Value,StringComparison.OrdinalIgnoreCase)
        ? "hunt" : string.Equals(_lastPresentedBytesSha256, HarborEdition.Value, StringComparison.OrdinalIgnoreCase)
        ? "harbor" : string.Equals(_lastPresentedBytesSha256,FerryEdition.Value,StringComparison.OrdinalIgnoreCase)
        ? "ferry" : string.Equals(_lastPresentedBytesSha256, NightEdition.Value, StringComparison.OrdinalIgnoreCase)
        ? "train" : string.Equals(_lastPresentedBytesSha256,WindEdition.Value,StringComparison.OrdinalIgnoreCase)
        ? "wind" : string.Equals(_lastPresentedBytesSha256,CloudEdition.Value,StringComparison.OrdinalIgnoreCase)
        ? "tug" : string.Equals(_lastPresentedBytesSha256,SportsEdition.Value,StringComparison.OrdinalIgnoreCase)
        ? "sports" : _lastPresentedBytesSha256.ToLowerInvariant();
    // One public sign for this opening. Keep the installed game byte-identical
    // across nights; the sign is not saved as a fresh work on every visit.
    private async System.Threading.Tasks.Task PostFerrySign(string autoSha256, string sign)
    {
        if (sign.Length is 0 or > 240 || FerryEdition.Value.Length != 64
            || !string.Equals(autoSha256, "play:"+FerryEdition.Value, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_lastPresentedBytesSha256,FerryEdition.Value,StringComparison.OrdinalIgnoreCase)) return;
        string data = Convert.ToBase64String(Encoding.UTF8.GetBytes(sign));
        await _webView.CoreWebView2.ExecuteScriptAsync(
            "window.dispatchEvent(new CustomEvent('ferry-open',{detail:new TextDecoder().decode(" +
            "Uint8Array.from(atob('"+data+"'),c=>c.charCodeAt(0)))}));");
    }

    private void ReceiveCards(string raw)
    {
        string prefix = "!book:" + _playKey + ":";
        if (!raw.StartsWith(prefix, StringComparison.Ordinal)) return;
        int end = raw.IndexOf(':', prefix.Length);
        if (end < 0 || !int.TryParse(raw.Substring(prefix.Length,end-prefix.Length),NumberStyles.None,
            CultureInfo.InvariantCulture,out int id) || id < 1) return;
        var json = new JavaScriptSerializer { MaxJsonLength = 1024*1024, RecursionLimit = 8 };
        object result = new { ok=false, cards=Array.Empty<object>() };
        try
        {
            if (_session.Length != 0 && _relay is { Play:true } && _windowVisiblyShown && !_renderInFlight
                && GameCardBook.IsEdition(_lastPresentedBytesSha256)
                && json.DeserializeObject(raw.Substring(end+1)) is object[] row && row.Length is 2 or 3
                && row[0] is string op && row[1] is string value && value.Length<=1024
                && (row.Length==2 || op=="keep" && row[2] is string cells && SharedGameCard.SheetFits(cells)))
            {
                string game = GameEdition();
                var root = Directory.GetParent(Path.GetFullPath(_roomRoot).TrimEnd(Path.DirectorySeparatorChar))!.FullName;
                var book = new GameCardBook(root);
                bool ok = op=="cards";
                if (op=="sheet")
                {
                    if(book.RestoreSheet(game,value) is { } sheet)
                        result=new {ok=true,sheet};
                }
                else
                {
                    if (op=="keep" && _lastGameAnswer is { } last && value.Length is >0 and <=1024)
                    {
                        var card = new SharedGameCard {
                            game=game, edition=_lastPresentedBytesSha256.ToLowerInvariant(), work=_presentedPath,
                            id=Guid.NewGuid().ToString("N"), at=DateTimeOffset.UtcNow.ToString("o",CultureInfo.InvariantCulture),
                            move=last.Move, line=last.Line, text=value, moment=last.Moment, track=last.Track, pull=last.Pull,
                            sheet=row.Length==3?(string)row[2]:null,
                            picture=game=="hunt" ? _hunt?.Name : null, picture_hash=game=="hunt" ? _hunt?.Digest : null
                        };
                        ok = book.Store(card);
                        if (ok) _lastGameAnswer = null;
                    }
                    else if (op=="discard") ok=book.Discard(game,value);
                    int start = op=="cards" && int.TryParse(value,out int offset) && offset>0 ? offset : 0;
                    var cards = book.Recent(game).Skip(start).Take(65).ToArray();
                    result = new { ok, cards=cards.Take(64).Select(c=>new { c.id, c.at, c.text, c.move, c.line,sheet=c.sheet!=null }).ToArray(),
                        next=cards.Length>64 ? start+64 : -1 };
                }
            }
        }
        catch { }
        try { _webView.CoreWebView2.PostWebMessageAsJson(json.Serialize(new { kind="cards_result", id, result })); }
        catch { }
    }
}
