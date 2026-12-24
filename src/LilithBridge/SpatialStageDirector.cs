using System;
using System.Runtime.InteropServices;
using System.Text.Json;
using UnityEngine;

namespace LilithBridge;

internal readonly record struct DesktopRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;
    public int Area => Width * Height;
    public bool IsValid => Width > 0 && Height > 0;

    public int OverlapArea(DesktopRect other)
    {
        int x1 = Math.Max(Left, other.Left);
        int y1 = Math.Max(Top, other.Top);
        int x2 = Math.Min(Right, other.Right);
        int y2 = Math.Min(Bottom, other.Bottom);
        return x2 > x1 && y2 > y1 ? (x2 - x1) * (y2 - y1) : 0;
    }

    public bool Intersects(DesktopRect other) => OverlapArea(other) > 0;
}

internal sealed record StageActArgs(string Move, string Reason);

/// <summary>
/// Deduplicates live desktop placement lines across stationary dialogue turns so Lilith
/// notices corner/adjacent-window transitions immediately and gets a gentle anchor refresh
/// every 8 stationary turns, without repeating the exact same corner line every single turn.
/// </summary>
internal sealed class ScreenPlacementThrottle
{
    public const int DefaultRefreshIntervalTurns = 8;

    private readonly int _refreshIntervalTurns;
    private string _lastSuppliedLine = "";
    private int _unchangedTurns;

    public ScreenPlacementThrottle(int refreshIntervalTurns = DefaultRefreshIntervalTurns)
    {
        _refreshIntervalTurns = Math.Clamp(refreshIntervalTurns, 2, 32);
    }

    public string LastSuppliedLine => _lastSuppliedLine;
    public int UnchangedTurns => _unchangedTurns;

    /// <summary>
    /// Non-mutating check for periodic tick sampling: returns the live line only when it has
    /// changed since the last supplied turn or when the 8-turn anchor refresh is due.
    /// </summary>
    public string PeekForTick(string? liveLine)
    {
        string clean = (liveLine ?? "").Trim();
        if (clean.Length == 0)
            return "";
        if (!string.Equals(clean, _lastSuppliedLine, StringComparison.Ordinal))
            return clean;
        return _unchangedTurns + 1 >= _refreshIntervalTurns ? clean : "";
    }

    /// <summary>
    /// Mutating per-dialogue-turn decision: supplies on first turn, whenever placement or
    /// adjacent window changes, or every N stationary turns; returns "" on intermediate quiet turns.
    /// </summary>
    public string ConsumeForDialogueTurn(string? liveLine)
    {
        string clean = (liveLine ?? "").Trim();
        if (clean.Length == 0)
            return "";
        if (!string.Equals(clean, _lastSuppliedLine, StringComparison.Ordinal))
        {
            _lastSuppliedLine = clean;
            _unchangedTurns = 0;
            return clean;
        }
        _unchangedTurns++;
        if (_unchangedTurns >= _refreshIntervalTurns)
        {
            _unchangedTurns = 0;
            return clean;
        }
        return "";
    }
}

/// <summary>
/// Spatial awareness helper + stage_act tool contract.
/// Synthesizes a <= 45-char natural relative placement line (injected ONLY into dynamic
/// context, never into messages[0]) and parses stage_act verbs.
/// </summary>
internal static class SpatialStageDirector
{
    public const string ToolName = "stage_act";
    public const int MaxPlacementLineChars = 45;
    public const float IconNudgeCooldownSeconds = 1800f;

    public static object ToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = ToolName,
            description = "在玩家桌面上做一个轻量物理越界小动作：peek_from_edge（躲到屏幕边缘探半个头偷看）、nudge_blocking_icon（仅当确有1~2个桌面图标挡住你身体时把它们轻拨到旁边空位，绝不全盘乱动）、restore_nudged_icons（把上次拨开的图标精确归位）。高专注期间会自动静默避让。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    move = new
                    {
                        type = "string",
                        @enum = new[] { "peek_from_edge", "nudge_blocking_icon", "restore_nudged_icons" }
                    },
                    reason = new { type = "string", description = "可选，一句话缘由（<=60字）" }
                },
                required = new[] { "move" },
                additionalProperties = false
            }
        }
    };

    public static bool TryParseArguments(string json, out StageActArgs? args, out string error)
    {
        args = null;
        error = "";
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException)
        {
            error = "arguments were not valid JSON";
            return false;
        }
        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "arguments must be an object";
                return false;
            }
            if (!root.TryGetProperty("move", out JsonElement moveEl) || moveEl.ValueKind != JsonValueKind.String)
            {
                error = "move string is required";
                return false;
            }
            string move = (moveEl.GetString() ?? "").Trim().ToLowerInvariant();
            if (move is not ("peek_from_edge" or "nudge_blocking_icon" or "restore_nudged_icons"))
            {
                error = "move must be peek_from_edge, nudge_blocking_icon or restore_nudged_icons";
                return false;
            }
            string reason = "";
            if (root.TryGetProperty("reason", out JsonElement reasonEl) && reasonEl.ValueKind != JsonValueKind.Null)
            {
                if (reasonEl.ValueKind != JsonValueKind.String)
                {
                    error = "reason must be a string";
                    return false;
                }
                reason = MemoryStore.Clean(reasonEl.GetString() ?? "").Trim();
                if (reason.Length > 60) reason = reason[..60].TrimEnd();
            }
            args = new StageActArgs(move, reason);
            return true;
        }
    }

    /// <summary>
    /// Formats a <= 45-char natural Chinese spatial placement fact for dynamic context.
    /// </summary>
    public static string FormatPlacementLine(
        DesktopRect monitor,
        DesktopRect character,
        DesktopRect? foregroundWindow,
        string? foregroundLabel)
    {
        if (!monitor.IsValid || !character.IsValid)
            return "";

        double rx = Math.Clamp((double)(character.CenterX - monitor.Left) / monitor.Width, 0.0, 1.0);
        double ry = Math.Clamp((double)(character.CenterY - monitor.Top) / monitor.Height, 0.0, 1.0);

        string hZone = rx < 0.34 ? "左" : rx > 0.66 ? "右" : "中";
        string vZone = ry < 0.34 ? "上" : ry > 0.66 ? "下" : "";
        string region = (hZone == "中" && vZone.Length == 0) ? "屏幕中央" : "屏幕" + hZone + vZone + "侧";

        string app = ShortAppLabel(foregroundLabel);
        string line;
        if (foregroundWindow is { IsValid: true } fg && app.Length > 0)
        {
            double overlapRatio = character.Area > 0 ? (double)character.OverlapArea(fg) / character.Area : 0.0;
            if (overlapRatio >= 0.45)
            {
                line = $"屏幕位置：你在{region}，位置和{app}大幅重叠，遮挡未确认";
            }
            else if (overlapRatio >= 0.15)
            {
                line = $"屏幕位置：你在{region}，位置和{app}部分重叠，遮挡未确认";
            }
            else
            {
                int dx = fg.CenterX - character.CenterX;
                int dy = fg.CenterY - character.CenterY;
                string dir = Math.Abs(dx) >= Math.Abs(dy)
                    ? (dx < 0 ? "左边" : "右边")
                    : (dy < 0 ? "上方" : "下方");
                line = $"屏幕位置：你在{region}，{dir}有{app}窗口";
            }
        }
        else
        {
            line = $"屏幕位置：你在{region}";
        }

        if (line.Length > MaxPlacementLineChars)
            line = line[..MaxPlacementLineChars];
        return line;
    }

    private static string ShortAppLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string s = raw.Trim();
        if (s.Equals("msedge", StringComparison.OrdinalIgnoreCase)) return "Edge";
        if (s.Equals("chrome", StringComparison.OrdinalIgnoreCase)) return "Chrome";
        if (s.Equals("firefox", StringComparison.OrdinalIgnoreCase)) return "Firefox";
        if (s.Equals("code", StringComparison.OrdinalIgnoreCase)) return "VS Code";
        if (s.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return "桌面";
        if (s.Equals("wechat", StringComparison.OrdinalIgnoreCase) || s.Equals("weixin", StringComparison.OrdinalIgnoreCase)) return "微信";
        if (s.Equals("qq", StringComparison.OrdinalIgnoreCase)) return "QQ";
        if (s.Contains("lilith", StringComparison.OrdinalIgnoreCase)) return "";
        if (s.Length > 10) s = s[..10];
        return s;
    }

    public static bool TryCaptureCharacterAndMonitorRects(out DesktopRect monitor, out DesktopRect character)
    {
        monitor = default;
        character = default;
        try
        {
            int sw = Math.Max(1, Display.main?.systemWidth ?? Screen.currentResolution.width);
#if MONO
            // Resolution.height was stripped from the Mono game's CoreModule.
            int sh = Math.Max(1, Display.main?.systemHeight ?? Screen.height);
#else
            int sh = Math.Max(1, Display.main?.systemHeight ?? Screen.currentResolution.height);
#endif
            monitor = new DesktopRect(0, 0, sw, sh);

            IntPtr hwnd = IntPtr.Zero;
            try { hwnd = TransparentWindowNew.Hwnd; } catch { }
            if (hwnd == IntPtr.Zero)
            {
                try { hwnd = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle; } catch { }
            }
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out WinRect wr))
            {
                int w = wr.Right - wr.Left;
                int h = wr.Bottom - wr.Top;
                // If LilithWindow is cropped tightly around the character, use it directly.
                if (w > 40 && h > 40 && (w < sw * 0.85 || h < sh * 0.85))
                {
                    character = new DesktopRect(wr.Left, wr.Top, wr.Right, wr.Bottom);
                    return true;
                }
            }

            // Otherwise project the character sprite/transform into screen pixels.
            CharacterController? cc = CharacterController.instance;
            Camera? cam = Camera.main;
            if (cc != null && cam != null)
            {
                Vector3 screenPos = cam.WorldToScreenPoint(cc.transform.position);
                int cx = (int)Math.Round(screenPos.x);
                int cy = Math.Clamp(sh - (int)Math.Round(screenPos.y), 0, sh);
                int halfW = Math.Clamp(sw / 14, 90, 190);
                int halfH = Math.Clamp(sh / 7, 130, 260);
                character = new DesktopRect(
                    Math.Clamp(cx - halfW, 0, sw),
                    Math.Clamp(cy - halfH, 0, sh),
                    Math.Clamp(cx + halfW, 0, sw),
                    Math.Clamp(cy + halfH, 0, sh));
                return character.IsValid;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static string CaptureLivePlacementLine(ForegroundAppInfo? fgApp)
    {
        try
        {
            if (!TryCaptureCharacterAndMonitorRects(out DesktopRect monitor, out DesktopRect character))
                return "";
            DesktopRect? fgRect = null;
            string? fgName = null;
            if (fgApp != null && !string.Equals(fgApp.Category, "desktop", StringComparison.OrdinalIgnoreCase))
            {
                IntPtr fgHwnd = GetForegroundWindow();
                if (fgHwnd != IntPtr.Zero && fgHwnd == fgApp.ObservedWindow
                    && GetWindowRect(fgHwnd, out WinRect fwr) && GetForegroundWindow() == fgHwnd)
                {
                    var candidate = new DesktopRect(fwr.Left, fwr.Top, fwr.Right, fwr.Bottom);
                    if (candidate.IsValid)
                    {
                        fgRect = candidate;
                        fgName = fgApp.ProcessName;
                    }
                }
            }
            return FormatPlacementLine(monitor, character, fgRect, fgName);
        }
        catch
        {
            return "";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out WinRect rect);
}
