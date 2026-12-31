using System;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class LilithRoomSandbox
{
    // A size is a hint for a new instance, never evidence of public input or page approval.
    private sealed record TrialSize(string Sha256, int Width, int Height);

    internal static bool ValidViewport(int w, int h) =>
        w == StageAirlockPolicy.ClampStageWidth(w) && h == StageAirlockPolicy.ClampStageHeight(h);

    private static TrialSize? ReadTrialSize(RoomManifestEntry entry)
    {
        if (entry.TrialViewport is not { ValueKind: JsonValueKind.Object } value) return null;
        try
        {
            var size = JsonSerializer.Deserialize<TrialSize>(value.GetRawText());
            return size != null && ValidViewport(size.Width, size.Height)
                && string.Equals(size.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase) ? size : null;
        }
        catch (JsonException) { return null; }
    }

    internal void RememberTrialViewport(RoomReadResult read, StageTrialResult trial)
    {
        if (!read.Ok || !trial.Ok || trial.Status != "trial_started" || !trial.PreviewCaptured
            || !trial.StorageIsolated || trial.InputDispatched || trial.Reloaded || trial.JsErrors.Length != 0
            || !ValidViewport(trial.Width, trial.Height) || read.Sha256.Length != 64
            || !string.Equals(read.RelativePath, trial.Path, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(read.Sha256, trial.LoadedBytesSha256, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            using var doc = JsonDocument.Parse(trial.A11ySnapshotJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("viewport_clipped", out var clipped)
                || clipped.ValueKind != JsonValueKind.False) return;
        }
        catch (JsonException) { return; }

        lock (_lock)
        {
            // Do not register an unreported file, change its author, or mark a draft reviewed.
            var manifest = LoadManifestLocked();
            if (!manifest.Files.TryGetValue(read.RelativePath, out var entry) || entry == null
                || !string.Equals(entry.Sha256, read.Sha256, StringComparison.OrdinalIgnoreCase)) return;
            var size = new TrialSize(read.Sha256, trial.Width, trial.Height);
            if (ReadTrialSize(entry) == size) return;
            entry.TrialViewport = JsonSerializer.SerializeToElement(size);
            SaveManifestLocked(manifest);
        }
    }

    internal (int Width, int Height, string Source) PresentationSize(
        RoomReadResult read, int w, int h, SharedWork? edition)
    {
        bool explicitSize = w > 0 || h > 0;
        if (read.Ok && (w <= 0 || h <= 0) && TryParsePreferredStageSize(read.TextContent, out int pw, out int ph))
            return (w > 0 ? StageAirlockPolicy.ClampStageWidth(w) : pw,
                h > 0 ? StageAirlockPolicy.ClampStageHeight(h) : ph, explicitSize ? "specified" : "declared");
        // Preserve partial overrides. Never mix one axis of a trial with an explicit other axis.
        if (explicitSize || !read.Ok)
            return (StageAirlockPolicy.ClampStageWidth(w), StageAirlockPolicy.ClampStageHeight(h),
                explicitSize ? "specified" : "default");
        if (edition is { Valid: true } && ValidViewport(edition.Width, edition.Height)
            && string.Equals(edition.PathInRoom, read.RelativePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(edition.Sha256, read.Sha256, StringComparison.OrdinalIgnoreCase))
            return (edition.Width, edition.Height, "edition");
        lock (_lock)
        {
            if (LoadManifestLocked().Files.TryGetValue(read.RelativePath, out var entry) && entry != null
                && string.Equals(entry.Sha256, read.Sha256, StringComparison.OrdinalIgnoreCase)
                && ReadTrialSize(entry) is { } size)
                return (size.Width, size.Height, "trial");
        }
        return (StageAirlockPolicy.DefaultStageWidth, StageAirlockPolicy.DefaultStageHeight, "default");
    }
}
