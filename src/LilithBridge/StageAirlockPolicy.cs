using System;
using System.Collections.Generic;
using System.Text;
#if NETFRAMEWORK && !MONO
using System.Web.Script.Serialization;
#else
using System.Text.Json;
#endif

namespace LilithBridge;

/// <summary>
/// Single-source-of-truth 7-layer WebView2 micro-stage airlock policy compiled directly
/// into both LilithBridge.dll and out-of-process LilithStageHost.exe to eliminate drift.
/// </summary>
internal static class StageAirlockPolicy
{
    public const string VirtualHost = "lilith.room";
    public const int MaxWebMessageBytes = 1024;
    public const int MinStageWidth = 240;
    public const int MaxStageWidth = 960;
    public const int MinStageHeight = 180;
    public const int MaxStageHeight = 760;
    public const int DefaultStageWidth = 420;
    public const int DefaultStageHeight = 360;
    public const string StrictCsp =
        "default-src 'self' https://lilith.room 'unsafe-inline' data: blob:; " +
        "connect-src https://lilith.room; frame-src 'none'; object-src 'none';";

    public static int ClampStageWidth(int width, int fallback = DefaultStageWidth)
    {
        int raw = width > 0 ? width : fallback;
        if (raw < MinStageWidth) return MinStageWidth;
        if (raw > MaxStageWidth) return MaxStageWidth;
        return raw;
    }

    public static int ClampStageHeight(int height, int fallback = DefaultStageHeight)
    {
        int raw = height > 0 ? height : fallback;
        if (raw < MinStageHeight) return MinStageHeight;
        if (raw > MaxStageHeight) return MaxStageHeight;
        return raw;
    }

    /// <summary>
    /// Layer 2 Airlock: Strictly allows ONLY https://lilith.room/...
    /// Rejects external domains, 127.0.0.1 / localhost, LAN IPs, file://, ws://, wss://, http://, and spoofed hosts.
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

    public static bool TrySanitizeWebMessage(string? rawJson, out string eventName, out string detail)
    {
        eventName = "";
        detail = "";
        if (string.IsNullOrWhiteSpace(rawJson))
            return false;
        if (Encoding.UTF8.GetByteCount(rawJson) > MaxWebMessageBytes)
            return false;
        try
        {
#if NETFRAMEWORK && !MONO
            var ser = new JavaScriptSerializer { MaxJsonLength = MaxWebMessageBytes * 2 };
            var root = ser.DeserializeObject(rawJson) as Dictionary<string, object>;
            if (root == null) return false;
            if (!root.TryGetValue("event", out object evObj) || !(evObj is string evStr))
                return false;
            eventName = StripControlAndBrackets(evStr ?? "", 64);
            if (eventName.Length == 0) return false;
            if (root.TryGetValue("detail", out object detObj) && detObj is string detStr)
                detail = StripControlAndBrackets(detStr ?? "", 240);
            return true;
#else
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("event", out JsonElement evEl) || evEl.ValueKind != JsonValueKind.String)
                return false;
            eventName = StripControlAndBrackets(evEl.GetString() ?? "", 64);
            if (eventName.Length == 0) return false;
            if (root.TryGetProperty("detail", out JsonElement detEl) && detEl.ValueKind == JsonValueKind.String)
                detail = StripControlAndBrackets(detEl.GetString() ?? "", 240);
            return true;
#endif
        }
        catch
        {
            return false;
        }
    }

    public static bool TrySanitizeResizeMessage(string? rawJson, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(rawJson) || Encoding.UTF8.GetByteCount(rawJson) > MaxWebMessageBytes)
            return false;
        try
        {
#if NETFRAMEWORK && !MONO
            var ser = new JavaScriptSerializer { MaxJsonLength = MaxWebMessageBytes * 2 };
            var root = ser.DeserializeObject(rawJson) as Dictionary<string, object>;
            if (root == null) return false;
            if (!root.TryGetValue("width", out object wObj) || !root.TryGetValue("height", out object hObj))
                return false;
            int w = Convert.ToInt32(wObj);
            int h = Convert.ToInt32(hObj);
            if (w <= 0 || h <= 0) return false;
            width = ClampStageWidth(w);
            height = ClampStageHeight(h);
            return true;
#else
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("width", out JsonElement wEl) || !wEl.TryGetInt32(out int w))
                return false;
            if (!root.TryGetProperty("height", out JsonElement hEl) || !hEl.TryGetInt32(out int h))
                return false;
            if (w <= 0 || h <= 0) return false;
            width = ClampStageWidth(w);
            height = ClampStageHeight(h);
            return true;
#endif
        }
        catch
        {
            return false;
        }
    }

    public static string BuildInitBridgeScript() => InitScript(false);
    public static string BuildPublicBridgeScript() => InitScript(true);

    // A public single-file work can emit a generic event while revealing a random
    // result. Compare short rendered text around a real click in that document.
    // Never monitor the desktop, form edits, worker checks or private trial frames.
    private const string PublicChanges = @"
let clickSeq=0, emitSeq=0;
function stageText() {
  if (!document.body || document.querySelector('input:not([type=range]):not([type=button]),textarea,select,[contenteditable],[role=textbox]')) return null;
  const result = new Set(), w = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
  let n, budget=320;
  while ((n=w.nextNode()) && --budget>0) {
    const el=n.parentElement, t=n.nodeValue.trim().replace(/\s+/g,' ');
    if (!el || !t || t.length>120 || el.closest('script,style,noscript,template,[hidden],[aria-hidden=true]')) continue;
    let visible=true;
    for (let p=el; p; p=p.parentElement) {
      const s=getComputedStyle(p);
      if (s.display==='none'||s.visibility!=='visible'||Number(s.opacity)<0.1) {visible=false;break;}
    }
    if (!visible) continue;
    const range=document.createRange(); range.selectNodeContents(n);
    const b=range.getBoundingClientRect();
    if (b.height>0 && b.width>0 && b.right>0 && b.bottom>0 && b.left<innerWidth && b.top<innerHeight) result.add(t);
    if (result.size>48) return null;
  }
  return budget>0 ? result : null;
}
window.addEventListener('click',function(e){
  if (!e.isTrusted || window!==window.top || document.hidden) return;
  const turn=++clickSeq, mark=emitSeq;
  try {
    const prev=stageText();
    if(!prev) return;
    setTimeout(function(){
      if(turn!==clickSeq || emitSeq===mark || document.hidden) return;
      try {
        const now=stageText(); if(!now) return;
        const added=Array.from(now).filter(x=>!prev.has(x));
        if(added.length && added.length<=3) post({kind:'stage_event',event:'visible_text_change',detail:added.join(' / ').slice(0,120)});
      }catch(_){}
    },480);
  }catch(_){}
},true);";

    private static string InitScript(bool publicStage)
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
            (publicStage ? PublicChanges : "") +
            "var lastResizeAt = 0;" +
            "window.lilithStage = Object.freeze({" +
            "  emit: function(event, detail){" +
            (publicStage ? "emitSeq++;" : "") +
            "    post({ kind: 'stage_event', event: String(event || '').slice(0, 80), detail: detail == null ? '' : String(detail).slice(0, 600) });" +
            "  }," +
            "  resize: function(width, height){" +
            "    var now = Date.now();" +
            "    if (now - lastResizeAt < 250) return;" +
            "    lastResizeAt = now;" +
            "    var w = Math.round(Number(width) || 0);" +
            "    var h = Math.round(Number(height) || 0);" +
            "    if (w >= 240 && h >= 180) post({ kind: 'stage_resize', width: w, height: h });" +
            "  }," +
            "  getSize: function(){ return { width: window.innerWidth || 0, height: window.innerHeight || 0 }; }" +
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

    private static string StripControlAndBrackets(string raw, int maxLen)
    {
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        foreach (char c in raw)
        {
            if (c < 0x20 || c == 0x7F) continue;
            if (c == '<' || c == '>') continue;
            sb.Append(c);
            if (sb.Length >= maxLen) break;
        }
        return sb.ToString().Trim();
    }
}
