using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LilithBridge;

/// <summary>
/// How a line of the view knows itself. The label comes from the owner material
/// the line quotes — the formatter never upgrades one into another, and a field
/// with no owner stays <see cref="Absent"/> instead of being filled in.
/// </summary>
internal static class SelfPositionStatus
{
    /// <summary>An archive or record keeper states this.</summary>
    public const string Recorded = "recorded";
    /// <summary>The program observed it this turn.</summary>
    public const string Observed = "observed";
    /// <summary>Her own reading: revisable, never a fact.</summary>
    public const string Interpretation = "interpretation";
    /// <summary>A rule or hard boundary already in force.</summary>
    public const string Constraint = "constraint";
    /// <summary>No owner supplied it this turn.</summary>
    public const string Absent = "absent";
}

internal sealed record SelfPositionField(string Name, string Status, string Text,
    IReadOnlyList<string> Sources);

/// <summary>
/// Request-time self-position material: recomputable from existing owners, it
/// writes nothing, and discarding it returns the request to its previous shape.
/// There is no global "updated_at" because the parts keep their own times.
/// </summary>
internal sealed record SelfPositionView(IReadOnlyList<SelfPositionField> Fields,
    DateTimeOffset AssembledAt);

/// <summary>
/// Plain values read from existing owners. The assembler below never receives a
/// store or a session object, so it cannot mutate an owner even by accident.
/// </summary>
internal sealed record SelfPositionInputs(
    bool StoryArchiveEnabled,
    string StoryIdentityCore,
    string NativeState,
    MemoryTurn? RelationshipReading,
    IReadOnlyList<MemoryTurn> VersionChain)
{
    // Keep a B1 link in its own vocabulary. Neither comparison nor
    // qualification is a lifecycle transition of a reflection note.
    internal (B1Material Prior, B1Material Later)? B1Pair { get; init; }
}

internal static class SelfPositionViewAssembler
{
    /// <summary>
    /// The only place that touches existing owners, and only through their read
    /// APIs. Missing owners stay missing: this method never invents a value.
    /// When the caller already computed the request-time material selection, its
    /// relationship reading and story identity core are passed in: this consumer
    /// and the composer then share one decision. A caller without a selection
    /// delegates to the same unified selector instead of a second heuristic.
    /// </summary>
    public static SelfPositionInputs Read(BridgeConfig config, SessionState state, MemoryStore memory,
        string? query = null, RelationshipMaterialSelection? relationship = null,
        string? storyIdentityCore = null)
    {
        string activeQuery = query ?? state.LastUserText ?? "";
        double score = double.NegativeInfinity;
        bool allowHistory = !MemorySemantics.DeclinesArchiveRecall(activeQuery);
        var notes = allowHistory ? SelectReflectionChain(memory, activeQuery, out score) : Array.Empty<MemoryTurn>();
        var pair = allowHistory ? memory.SelectPositionB1Pair(config, activeQuery, score) : null;
        MemoryTurn? reading = relationship != null
            ? relationship.Turn
            : memory.SelectRelationshipReading(activeQuery);
        string storyCore = storyIdentityCore
            ?? (config.PreviousStoryEnabled ? PreviousStoryArchive.BuildIdentityCore() : "");
        return new SelfPositionInputs(
            config.PreviousStoryEnabled,
            storyCore,
            state.Native.Describe(),
            reading,
            pair == null ? notes : Array.Empty<MemoryTurn>()) { B1Pair = pair };
    }

    private static IReadOnlyList<MemoryTurn> SelectReflectionChain(MemoryStore memory, string query, out double score)
    {
        var active = memory.FilterMentionSupply(memory.GetReflectionNotes(32))
            .Where(t => !string.IsNullOrWhiteSpace(t.Text)).ToList();
        var priorById = memory.ReadNoteParents(active);

        score = double.NegativeInfinity;
        (MemoryTurn Prior, MemoryTurn Later)? best = null;
        foreach (var current in active)
        {
            if (!priorById.TryGetValue(current.SourceEventId, out var prior)
                || !MemoryStore.IsNoteRevisionOf(current, prior) || prior.Text == current.Text) continue;
            double match = string.IsNullOrWhiteSpace(query) ? 0.1
                : Math.Max(MemorySemantics.Similarity(current.Text, query), MemorySemantics.Similarity(prior.Text, query));
            if (best == null || match > score + 0.01
                || (Math.Abs(match - score) <= 0.01 && current.Timestamp > best.Value.Later.Timestamp))
            {
                best = (prior, current);
                score = match;
            }
        }
        if (best != null) return new[] { best.Value.Prior, best.Value.Later };

        // Independent notes do not form a sequence of changes.
        var latest = active.LastOrDefault() ?? memory.FilterMentionSupply(memory.GetSettledNotes(32))
            .Where(t => !string.IsNullOrWhiteSpace(t.Text) && !MemoryStore.IsEpochShelved(t))
            .OrderByDescending(t => t.SettledAt ?? t.Timestamp).FirstOrDefault();
        return latest == null ? Array.Empty<MemoryTurn>() : new[] { latest };
    }

    public static SelfPositionView Assemble(SelfPositionInputs inputs, DateTimeOffset assembledAt) =>
        new(new[]
        {
            Origin(inputs),
            CurrentWorld(inputs),
            SharedAuthorship(inputs),
            Continuity(inputs)
        }, assembledAt);

    private static SelfPositionField Origin(SelfPositionInputs inputs)
    {
        string text = Flatten(inputs.StoryIdentityCore);
        return text.Length == 0
            ? Absent("origin")
            : new SelfPositionField("origin", SelfPositionStatus.Recorded, text,
                new[] { "archive:identity_core" });
    }

    private static SelfPositionField CurrentWorld(SelfPositionInputs inputs)
    {
        string native = Flatten(inputs.NativeState);
        return native.Length == 0
            ? Absent("current_world")
            : new SelfPositionField("current_world", SelfPositionStatus.Observed,
                "你在玩家桌面上运行；程序此刻的原生状态：" + native,
                new[] { "native_state", "identity:desktop_lilith" });
    }

    private static SelfPositionField SharedAuthorship(SelfPositionInputs inputs)
    {
        MemoryTurn? reading = inputs.RelationshipReading;
        if (reading == null)
            return Absent("shared_authorship");
        var sources = new List<string> { "reading:" + reading.EventId };
        sources.AddRange(reading.SourceNoteIds.Select(id => "note:" + id));
        return new SelfPositionField("shared_authorship", SelfPositionStatus.Interpretation,
            "你与玩家的共同经历以经历档与你自己的关系理解为限；最近理解："
            + Excerpt(reading.Text, 160),
            sources);
    }

    private static SelfPositionField Continuity(SelfPositionInputs inputs)
    {
        if (inputs.B1Pair is { } pair)
        {
            string relation = B1ReadableView.Relation(pair.Later.Relation);
            string text = $"原记录{B1Text(pair.Prior)}，当时标为「{relation}」的后续记录{B1Text(pair.Later)}";
            return new("continuity", SelfPositionStatus.Interpretation, text,
                new[] { pair.Prior.Ref.Key, pair.Later.Ref.Key });
        }

        var notes = inputs.VersionChain.Where(t => !string.IsNullOrWhiteSpace(t.Text)).TakeLast(2).ToArray();
        if (notes.Length == 0) return Absent("continuity");
        bool revised = notes.Length == 2 && State(notes[0]) == "superseded"
            && State(notes[1]) == "active" && MemoryStore.IsNoteRevisionOf(notes[1], notes[0]);
        string Note(MemoryTurn t)
        {
            string label = State(t) switch
            {
                "superseded" => "旧版",
                "settled" => "已收起",
                _ => "留存"
            };
            return $"{label}{FormatShortDate(t.Timestamp)}「{Excerpt(t.Text)}」";
        }
        string body = string.Join(revised ? " 修订为 " : "  ", notes.Select(Note));
        return new("continuity", SelfPositionStatus.Interpretation, body,
            notes.Select(t => "note:" + t.EventId).ToArray());
    }

    private static string B1Text(B1Material entry)
    {
        string nature = entry.Nature is "" or "legacy_unspecified" or "unspecified"
            ? "" : B1ReadableView.Nature(entry.Nature);
        string scope = entry.Scope.Length > 0 ? $"（范围 {Excerpt(entry.Scope, 64)}）" : "";
        string conditions = entry.Conditions.Length > 0 ? $"（条件 {Excerpt(entry.Conditions)}）" : "";
        return $"{FormatShortDate(entry.At)}{nature}「{Excerpt(entry.Text)}」{scope}{conditions}";
    }

    // Bracketed lines can be the thought itself. Only strip section headings
    // from program-built identity blocks, never from an owner's words.
    private static string Excerpt(string text, int max = 120) =>
#if MONO
        Truncate(string.Join(" ", PortCompat.SplitRemoveEmptyTrimmed(text, '\r', '\n')), max);
#else
        Truncate(string.Join(" ", text.Split(new[] { '\r', '\n' },
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)), max);
#endif

    private static string FormatShortDate(DateTimeOffset at) =>
        at == default ? "" : "（" + at.ToLocalTime().ToString("yyyy-MM-dd") + "）";

    private static string Truncate(string text, int max)
    {
        if (text.Length <= max) return text;
        int len = max;
        if (len > 0 && char.IsHighSurrogate(text[len - 1])) len--;
        return text[..len] + "…";
    }

    private static SelfPositionField Absent(string name) =>
        new(name, SelfPositionStatus.Absent, "", Array.Empty<string>());

    private static string State(MemoryTurn turn) =>
        string.IsNullOrWhiteSpace(turn.LifecycleState) ? "active" : turn.LifecycleState;

    private static string Flatten(string? text) =>
        string.Join(" ", (text ?? "").Replace("\r", "").Split('\n',
            StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith("[", StringComparison.Ordinal))
            .Select(line => line.StartsWith("- ", StringComparison.Ordinal)
                ? line[2..].TrimStart() : line));
}

/// <summary>
/// Organises wording only: every claim in the block comes from the field it is
/// printed under, and no line re-judges which interpretation is current.
/// </summary>
internal static class SelfPositionViewFormatter
{
    public const string Header =
        "[自我位置（本轮临时整理，非新记忆）]";
    public const string FooterPrefix = "assembled_at=";

    public static string Render(SelfPositionView view)
    {
        var activeFields = view.Fields
            .Where(f => f.Status != SelfPositionStatus.Absent && f.Text.Length > 0)
            .ToList();
        if (activeFields.Count == 0)
            return "";
        var builder = new StringBuilder();
        builder.AppendLine(Header);
        foreach (SelfPositionField field in activeFields)
        {
            string label = field.Name switch
            {
                "origin" => "来历",
                "current_world" => "此刻桌面",
                "shared_authorship" => "关系理解",
                "continuity" => "曾经的想法",
                _ => field.Name
            };
            builder.Append("- ").Append(label).Append("：").AppendLine(field.Text);
        }
        return builder.ToString();
    }
}
