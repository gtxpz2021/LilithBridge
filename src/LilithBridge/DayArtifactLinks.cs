using System.Globalization;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    internal string DreamVersion(MemoryTurn turn) => ArtifactVersion("day", turn);
}

internal sealed partial class DialogueRequest
{
    // The assembler has no ownership of the live transcript. A named link
    // is prepared without consuming a tool number or mutating the request.
    private string DreamAlias(string version) => "#dream-" + MemoryStore.B1Hash(Id + "|" + version)[..12];

    internal static string? LocalRecordTime(MemoryTurn turn) => turn.Timestamp == default ? null
        : turn.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture);

    internal static string DreamLabel(MemoryStore memory, MemoryTurn turn, DialogueRequest? reader)
    {
        string at = LocalRecordTime(turn) is { } local ? "记录于 " + local : "记录时间不详";
        string locator = "";
        if (reader != null && Guid.TryParseExact(turn.EventId, "N", out _))
            locator = "，本轮翻原文用 review_context " + (reader.RequestConfig.ReviewContextSlimSchema
                ? "scope=day_dreams ref=" : "mode=artifact history_scope=record history_ref=")
                + reader.DreamAlias(memory.DreamVersion(turn));
        return "[梦或遐想，" + at + locator + "]";
    }

    internal bool HasDreamLink(ReviewCandidateHandle link) =>
        _reviewHandlesByAlias.TryGetValue(DreamAlias(link.VersionFingerprint), out var current) && current == link;

    // Only a typed supplied turn with the matching marker in the actual
    // runtime block can bind. A refresh replaces, never reassigns, old links.
    internal void BindDreamLinks(IReadOnlyList<string> runtimeBlocks)
    {
        foreach (var key in _reviewHandlesByAlias.Keys.Where(k => k.StartsWith("#dream-", StringComparison.Ordinal)).ToArray())
            _reviewHandlesByAlias.Remove(key);
        if (ReviewStore is not { } store || !ReviewToolEnabled) return;
        foreach (var turn in B1HostFootprint.Where(t => t.Kind == MemoryStore.DayDreamKind))
        {
            if (!runtimeBlocks.Contains(DreamLabel(store, turn, this))) continue;
            var version = store.DreamVersion(turn);
            _reviewHandlesByAlias[DreamAlias(version)] = new("dream", "day:" + turn.EventId, turn.EventId, version);
        }
    }
}

internal sealed partial class DeepSeekClient
{
    private static bool ParseDayClues(JsonElement root, bool directory, out string[]? clues, out string error)
    {
        clues = null;
        error = "";
        if (!root.TryGetProperty("clues", out var list)) return true;
        if (!directory || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is < 1 or > 4
            || list.EnumerateArray().Any(i => i.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(i.GetString()) || i.GetString()!.Length > 120))
        {
            error = "clues needs 1-4 nonempty literals of up to 120 characters each, only for a fresh day_dreams/artifact search without query or ref";
            return false;
        }
        clues = list.EnumerateArray().Select(i => i.GetString()!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return true;
    }
}
