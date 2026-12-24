using System;

namespace LilithBridge;

/// <summary>
/// A small, honest world-model layer. It records what the program actually
/// observed, with source and certainty, so the model can reason about the
/// desktop scene without treating inferred details as memory.
/// </summary>
internal sealed class WorldBelief
{
    internal WorldBelief ForReading() => (WorldBelief)MemberwiseClone();
    public string Scene { get; set; } = "";
    public string Window { get; set; } = "";
    public string Interaction { get; set; } = "";
    public string Source { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.MinValue;

    public DateTimeOffset WindowAt { get; private set; } = DateTimeOffset.MinValue;
    public DateTimeOffset NativeAt { get; private set; } = DateTimeOffset.MinValue;
    public void ObserveForeground(ForegroundAppInfo? app)
    {
        if (app == null)
        {
            Window = "";
            WindowAt = DateTimeOffset.MinValue;
            return;
        }
        Window = app.DescribeRedacted();
        Scene = app.Category;
        Source = "foreground_window";
        UpdatedAt = WindowAt = DateTimeOffset.UtcNow;
    }

    public void ObserveNative(string nativeState)
    {
        if (string.IsNullOrWhiteSpace(nativeState))
            return;
        Scene = "lilith_desktop";
        Interaction = nativeState;
        Source = "native_state";
        UpdatedAt = NativeAt = DateTimeOffset.UtcNow;
    }

    public string Describe()
    {
        return DescribeAt(DateTimeOffset.UtcNow);
    }

    internal string DescribeAt(DateTimeOffset now)
    {
        bool Fresh(DateTimeOffset at) => at <= now && (now - at).TotalSeconds <= 6;
        var facts = new System.Collections.Generic.List<string>(2);
        if (Window.Length > 0 && Fresh(WindowAt))
            facts.Add("前台窗口（" + WindowAt.LocalDateTime.ToString("HH:mm:ss") + " 采样）" + Window);
        if (Interaction.Length > 0 && Fresh(NativeAt))
            facts.Add("原生状态（" + NativeAt.LocalDateTime.ToString("HH:mm:ss") + " 采样）" + Interaction);
        return string.Join("，", facts);
    }
}
