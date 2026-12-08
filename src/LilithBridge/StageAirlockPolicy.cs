using System;
using System.Text;
using System.Text.Json;

namespace LilithBridge;

/// <summary>
/// Single-source-of-truth 7-layer WebView2 micro-stage airlock policy compiled directly
/// into both LilithBridge.dll and out-of-process LilithStageHost.exe to eliminate drift.
/// </summary>
internal static class StageAirlockPolicy
{
    public const string VirtualHost = "lilith.room";
    public const int MaxWebMessageBytes = 1024;
    public const string StrictCsp =
        "default-src 'self' https://lilith.room 'unsafe-inline' data: blob:; " +
        "connect-src https://lilith.room; frame-src 'none'; object-src 'none';";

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
        }
        catch
        {
            return false;
        }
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
