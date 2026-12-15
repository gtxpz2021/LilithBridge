using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using UnityEngine;

namespace LilithBridge;

/// <summary>
/// Read-only awareness and safe player-requested control of the original game's
/// built-in desktop companion widgets (PomodoroSystem, TimerSystem, MusicPlayerController).
/// Emits 0 chars when nothing is active, and fails closed safely in offline tests.
/// </summary>
internal static class NativeWidgetBridge
{
    private static readonly Regex TimerDurationPattern = new(
        @"^\s*(\d+(?:\.\d+)?)\s*(s|sec|secs|second|seconds|秒|m|min|mins|minute|minutes|分|分钟|h|hr|hrs|hour|hours|小时|时)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsPomodoroWorkActive()
    {
        try
        {
            PomodoroSystem? pomo = PomodoroSystem.Instance;
            if (pomo == null || !pomo.IsRunning) return false;
            string phase = pomo.CurrentPhase.ToString();
            return phase.Contains("Work", StringComparison.OrdinalIgnoreCase)
                || phase.Contains("Focus", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static string BuildActiveWidgetSummary()
    {
        var parts = new List<string>();
        try
        {
            PomodoroSystem? pomo = PomodoroSystem.Instance;
            if (pomo != null && pomo.IsRunning)
            {
                string phase = pomo.CurrentPhase.ToString();
                string rem = FormatDuration(pomo.Remaining);
                int completed = pomo.CompletedWorkSessions;
                parts.Add($"番茄钟运行中（阶段={phase}，剩余 {rem}，已完成 {completed} 轮）");
            }
        }
        catch (TypeInitializationException) { return ""; }
        catch { /* Offline or native singleton not ready. */ }

        try
        {
            TimerSystem? timer = TimerSystem.Instance;
            if (timer != null && (timer.IsUiTimerRunning || timer.IsRunning))
            {
                float remSec = timer.IsUiTimerRunning ? timer.UiRemaining : timer.Remaining;
                parts.Add($"倒计时运行中（剩余 {FormatDuration(remSec)}）");
            }
        }
        catch { /* Offline or native singleton not ready. */ }

        try
        {
            MusicPlayerController? music = UnityEngine.Object.FindObjectOfType<MusicPlayerController>(false);
#if MONO
            // _shown / _trackNameText stay private at runtime; read via reflection.
            if (music != null && music.gameObject.activeInHierarchy && MonoPrivateFields.Get<bool>(music, MonoPrivateFields.Shown))
            {
                string track = MonoPrivateFields.Get<TMPro.TMP_Text?>(music, MonoPrivateFields.TrackNameText)?.text?.Trim() ?? "";
#else
            if (music != null && music.gameObject.activeInHierarchy && music._shown)
            {
                string track = music._trackNameText?.text?.Trim() ?? "";
#endif
                if (track.Length > 0)
                    parts.Add($"原版音乐播放器已打开（当前显示：{track}）");
            }
        }
        catch { /* Optional native player readout. */ }

        if (parts.Count == 0) return "";
        return "[原生桌面小插件] " + string.Join("；", parts);
    }

    /// <summary>
    /// Parses timer command argument into seconds (clamped 10..14400), or -1 for cancel/stop, or 0 for invalid.
    /// Accepts "900", "15m", "15分钟", "1.5h", "cancel", "stop".
    /// </summary>
    public static int ParseTimerCommand(string? raw)
    {
        string value = (raw ?? "").Trim().ToLowerInvariant();
        if (value.Length == 0) return 0;
        if (value is "cancel" or "stop" or "off" or "取消" or "停止") return -1;
        Match m = TimerDurationPattern.Match(value);
        if (!m.Success) return 0;
        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount)
            || !double.IsFinite(amount) || amount <= 0)
            return 0;
        string unit = m.Groups[2].Value.ToLowerInvariant();
        double seconds = unit switch
        {
            "m" or "min" or "mins" or "minute" or "minutes" or "分" or "分钟" => amount * 60d,
            "h" or "hr" or "hrs" or "hour" or "hours" or "小时" or "时" => amount * 3600d,
            _ => amount
        };
        if (seconds < 10d) seconds = 10d;
        if (seconds > 14400d) seconds = 14400d;
        return (int)Math.Round(seconds);
    }

    public static void ExecuteWidgetCommands(ApiResult result)
    {
        if (result == null) return;
        if (!string.IsNullOrWhiteSpace(result.PomodoroCommand))
            ExecutePomodoro(result.PomodoroCommand);
        if (!string.IsNullOrWhiteSpace(result.TimerCommand))
            ExecuteTimer(result.TimerCommand);
        if (!string.IsNullOrWhiteSpace(result.MusicCommand))
            ExecuteMusic(result.MusicCommand);
    }

    private static void ExecutePomodoro(string rawCommand)
    {
        string cmd = rawCommand.Trim().ToLowerInvariant();
        try
        {
            PomodoroSystem? pomo = PomodoroSystem.Instance;
            if (pomo == null)
            {
                NativeEventLog.Trace("widget.pomodoro.unavailable", "mod", "system", cmd);
                return;
            }
            if (cmd is "start" or "begin" or "on" or "开始")
            {
                pomo.StartPomodoro();
                NativeEventLog.Trace("widget.pomodoro.start", "mod", "lilith", "started native PomodoroSystem");
            }
            else if (cmd is "stop" or "cancel" or "off" or "停止" or "结束")
            {
                pomo.Stop();
                NativeEventLog.Trace("widget.pomodoro.stop", "mod", "lilith", "stopped native PomodoroSystem");
            }
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("widget.pomodoro.error", "mod", "system", error.Message, cmd);
        }
    }

    private static void ExecuteTimer(string rawCommand)
    {
        int parsed = ParseTimerCommand(rawCommand);
        if (parsed == 0) return;
        try
        {
            TimerSystem? timer = TimerSystem.Instance;
            if (timer == null)
            {
                NativeEventLog.Trace("widget.timer.unavailable", "mod", "system", rawCommand);
                return;
            }
            if (parsed < 0)
            {
                timer.CancelUiCountdown();
                NativeEventLog.Trace("widget.timer.cancel", "mod", "lilith", "cancelled native TimerSystem countdown");
            }
            else
            {
                timer.StartUiCountdown(parsed, false);
                NativeEventLog.Trace("widget.timer.start", "mod", "lilith",
                    "started native TimerSystem countdown", "seconds=" + parsed);
            }
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("widget.timer.error", "mod", "system", error.Message, rawCommand);
        }
    }

    private static void ExecuteMusic(string rawCommand)
    {
        string cmd = rawCommand.Trim().ToLowerInvariant();
        try
        {
            MusicPlayerController? music = UnityEngine.Object.FindObjectOfType<MusicPlayerController>(true);
            if (music == null)
            {
                NativeEventLog.Trace("widget.music.unavailable", "mod", "system", cmd);
                return;
            }
            if (cmd is "toggle" or "play" or "pause" or "playpause")
            {
                music.OnPlayPause();
                NativeEventLog.Trace("widget.music.toggle", "mod", "lilith", "toggled native MusicPlayerController");
            }
            else if (cmd is "next" or "skip")
            {
                music.OnNext();
                NativeEventLog.Trace("widget.music.next", "mod", "lilith", "switched to next track");
            }
            else if (cmd is "prev" or "previous")
            {
                music.OnPrev();
                NativeEventLog.Trace("widget.music.prev", "mod", "lilith", "switched to previous track");
            }
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("widget.music.error", "mod", "system", error.Message, cmd);
        }
    }

    internal static string FormatDuration(float seconds)
    {
        int total = Math.Max(0, (int)Math.Round(seconds));
        int hrs = total / 3600;
        int mins = (total % 3600) / 60;
        int secs = total % 60;
        if (hrs > 0) return $"{hrs}小时{mins:00}分";
        if (mins > 0) return $"{mins}分{secs:00}秒";
        return $"{secs}秒";
    }
}
