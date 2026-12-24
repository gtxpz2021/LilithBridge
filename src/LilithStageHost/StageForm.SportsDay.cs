using System;
using System.Threading.Tasks;

namespace LilithStageHost;

internal sealed partial class StageForm
{
    private static readonly Lazy<string> SportsEdition = new(() => EditionOf("SportsDay"));
    // An audience can watch the moves that the model already made, one at
    // a time. The person on the other track can play without revealing a move.
    internal async Task<object> ReportHeat(string session, string run, string route, string idea, string move)
    {
        object Miss() => new { status="not_at_track" };
        bool Here() => session.Length==32 && _session==session && _windowVisiblyShown && !_renderInFlight
            && _relay is {Play:true,Paused:false}
            && string.Equals(_lastPresentedBytesSha256,SportsEdition.Value,StringComparison.OrdinalIgnoreCase);
        if (!Here() || !Guid.TryParseExact(run,"N",out _) || route.Length>3 || route.Trim('1','2').Length!=0
            || idea.Length>120 || move.Length>40) return Miss();
        try
        {
            string code="typeof window.receiveRelay==='function'&&window.receiveRelay("
                + _playJson.Serialize(run) + "," + _playJson.Serialize(route) + "," + _playJson.Serialize(idea) + ")";
            if (await _webView.CoreWebView2.ExecuteScriptAsync(code)!="true" || !Here())return Miss();
            // This one known work has an immutable edition. The prefix
            // reopens exactly the page *before* the last decision.
            if (idea.Length>0)_lastGameAnswer=(move,idea,null,route,null);
            else if (route.Length>0 && move.Length>0)_lastGameAnswer=(move,"",null,route.Substring(0,route.Length-1),null);
            else _lastGameAnswer=null;
            return new { status="at_track" };
        }
        catch { return Miss(); }
    }
}
