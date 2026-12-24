using System;
using System.Web.Script.Serialization;

namespace LilithStageHost;

internal sealed partial class StageForm
{
    private static readonly Lazy<string> SunEdition=new(()=>EditionOf("SunWindow"));
    private bool IsSunWindow=>_lastPresentedBytesSha256.Length==64
        && string.Equals(_lastPresentedBytesSha256,SunEdition.Value,StringComparison.OrdinalIgnoreCase);
    private bool _sunlight;
    private string _sunMove="";
    private int _sunSeq;
    private void ReceiveShade(string raw)
    {
        if(!_sunlight || !IsSunWindow || !_windowVisiblyShown || _renderInFlight || _session.Length!=32)return;
        string prefix="!sun:"+_playKey+":";
        if(!raw.StartsWith(prefix,StringComparison.Ordinal))return;
        _sunMove=raw.Substring(prefix.Length);
        _sunSeq++;
    }

    // Only this edition gets a paper frame. The host has no access to the
    // workbench, stencil program, clock, future masks, or earlier prints.
    public object LightFrame(string session,string sheet,int ack)
    {
        if(session.Length!=32 || session!=_session || !_windowVisiblyShown || _renderInFlight
            || !IsSunWindow || sheet.Length is <100 or >32000)return new{status="away"};
        try
        {
            if(ack>=_sunSeq) _sunMove="";
            if(_sunMove.Length>0)return new{status="sun_busy"};
            var json=new JavaScriptSerializer{MaxJsonLength=65536,RecursionLimit=5};
            var packet=json.Serialize(new {kind="sunlight",frame=json.DeserializeObject(sheet)});
            _webView.CoreWebView2.PostWebMessageAsJson(packet);
            _sunlight=true;
            return new{status="sunlit"};
        }
        catch{return new{status="away"};}
    }
}
