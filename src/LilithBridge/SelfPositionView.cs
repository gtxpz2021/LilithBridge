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
    IReadOnlyList<MemoryTurn> VersionChain);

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
        var chain = SelectEvolutionChain(memory, activeQuery);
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
            chain);
    }

    private static List<MemoryTurn> SelectEvolutionChain(MemoryStore memory, string query)
    {
        var activeNotes = memory.FilterMentionSupply(memory.GetReflectionNotes(32))
            .Where(t => !string.IsNullOrWhiteSpace(t.Text))
            .ToList();
        var retiredNotes = memory.FilterMentionSupply(memory.GetSettledNotes(32).Concat(memory.GetSupersededNotes(32)))
            .Where(t => !string.IsNullOrWhiteSpace(t.Text))
            .ToList();

        // 1. Prefer a genuine same-lineage reflection revision pair (same RecallId, higher revision).
        (MemoryTurn Old, MemoryTurn New, double Score)? bestReflection = null;
        foreach (MemoryTurn current in activeNotes)
        {
            if (current.RecallId.Length == 0) continue;
            MemoryTurn? prior = retiredNotes
                .Where(r => r.RecallId == current.RecallId && r.EventId != current.EventId
                    && !string.Equals(Flatten(r.Text), Flatten(current.Text), StringComparison.Ordinal))
                .OrderByDescending(r => r.Revision)
                .ThenByDescending(r => r.SettledAt ?? r.Timestamp)
                .FirstOrDefault();
            if (prior == null) continue;
            double score = string.IsNullOrWhiteSpace(query)
                ? 0.1
                : Math.Max(MemorySemantics.Similarity(current.Text, query), MemorySemantics.Similarity(prior.Text, query));
            if (bestReflection == null || score > bestReflection.Value.Score + 0.01
                || (Math.Abs(score - bestReflection.Value.Score) <= 0.01 && current.Timestamp > bestReflection.Value.New.Timestamp))
            {
                bestReflection = (prior, current, score);
            }
        }

        // 2. Also inspect visible B1 cross-turn evolution links (revises / qualify / compare).
        (MemoryTurn Old, MemoryTurn New, double Score)? bestB1 = SelectB1EvolutionPair(memory, query);

        if (bestReflection != null && (bestB1 == null || bestReflection.Value.Score >= bestB1.Value.Score))
            return new List<MemoryTurn> { bestReflection.Value.Old, bestReflection.Value.New };
        if (bestB1 != null)
            return new List<MemoryTurn> { bestB1.Value.Old, bestB1.Value.New };

        // 3. Fallback: latest retired + latest active note (only if distinct non-empty texts).
        var fallback = new List<MemoryTurn>();
        MemoryTurn? latestActive = activeNotes.LastOrDefault();
        MemoryTurn? latestRetired = retiredNotes
            .OrderByDescending(t => t.SettledAt ?? t.Timestamp)
            .FirstOrDefault();
        if (latestRetired != null) fallback.Add(latestRetired);
        if (latestActive != null && (latestRetired == null || latestActive.EventId != latestRetired.EventId))
            fallback.Add(latestActive);
        return fallback;
    }

    private static (MemoryTurn Old, MemoryTurn New, double Score)? SelectB1EvolutionPair(MemoryStore memory, string query)
    {
        try
        {
            B1Document? doc = memory.ReadB1Snapshot();
            if (doc == null || doc.Entries.Count < 2) return null;
            var deleted = new HashSet<string>(doc.DeletedVersions, StringComparer.Ordinal);
            bool Usable(B1Entry e, bool allowSettled)
            {
                if (e == null || string.IsNullOrWhiteSpace(e.Text) || deleted.Contains(e.Version))
                    return false;
                string mgmt = doc.Management.GetValueOrDefault(e.Version, "");
                if (mgmt is "suppressed" or "withdrawn" or "deleting" or "deleted")
                    return false;
                if (!allowSettled && MemoryStore.IsB1SettledState(mgmt))
                    return false;
                if (!memory.IsMentionTextAllowed(e.Text))
                    return false;
                if (e.Sources.Any(s => s.Kind == "utterance" && memory.IsExperienceSuppressed(s.Version)))
                    return false;
                return true;
            }
            var byVersion = new Dictionary<string, B1Entry>(StringComparer.Ordinal);
            foreach (B1Entry entry in doc.Entries)
                if (Usable(entry, allowSettled: true)) byVersion[entry.Version] = entry;
            if (byVersion.Count < 2) return null;

            (B1Entry Old, B1Entry New, double Score)? best = null;
            foreach (B1Entry entry in byVersion.Values)
            {
                if (!Usable(entry, allowSettled: false)) continue;
                if (entry.Relation is not ("revises" or "qualify" or "compare") || string.IsNullOrWhiteSpace(entry.Target))
                    continue;
                string targetVer = entry.Target.StartsWith("b1:", StringComparison.Ordinal)
                    ? entry.Target[3..]
                    : entry.Target;
                if (!byVersion.TryGetValue(targetVer, out B1Entry? prior) || prior.Version == entry.Version)
                    continue;
                if (string.Equals(Flatten(prior.Text), Flatten(entry.Text), StringComparison.Ordinal))
                    continue;
                double score = string.IsNullOrWhiteSpace(query)
                    ? 0.08
                    : Math.Max(MemorySemantics.Similarity(entry.Text, query), MemorySemantics.Similarity(prior.Text, query));
                if (best == null || score > best.Value.Score + 0.01
                    || (Math.Abs(score - best.Value.Score) <= 0.01 && entry.At > best.Value.New.At))
                {
                    best = (prior, entry, score);
                }
            }
            if (best == null) return null;
            MemoryTurn AsTurn(B1Entry e, string lifecycle) => new()
            {
                EventId = "b1:" + e.Version,
                Revision = Math.Max(1, e.Revision),
                LifecycleState = lifecycle,
                Timestamp = e.At,
                Text = e.Text
            };
            string oldState = best.Value.New.Relation == "revises" ? "superseded" : "settled";
            return (AsTurn(best.Value.Old, oldState), AsTurn(best.Value.New, "active"), best.Value.Score);
        }
        catch
        {
            return null;
        }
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
            + Truncate(Flatten(reading.Text), 160),
            sources);
    }

    private static SelfPositionField Continuity(SelfPositionInputs inputs)
    {
        var populated = inputs.VersionChain
            .Where(t => t != null && Flatten(t.Text).Length > 0)
            .ToList();
        if (populated.Count == 0)
            return Absent("continuity");

        MemoryTurn? retired = populated
            .Where(t => State(t) is "settled" or "superseded")
            .OrderByDescending(t => t.SettledAt ?? t.Timestamp)
            .FirstOrDefault();
        MemoryTurn? current = populated
            .Where(t => State(t) == "active" && (retired == null || t.EventId != retired.EventId))
            .OrderByDescending(t => t.Timestamp)
            .FirstOrDefault();

        if (retired == null && current == null)
            current = populated[^1];
        else if (retired == null && populated.Count >= 2)
        {
            var ordered = populated.OrderBy(t => t.Timestamp).ToList();
            retired = ordered[0];
            current = ordered[^1];
            if (retired.EventId == current.EventId) retired = null;
        }

        string text;
        var sources = new List<string>();
        if (retired != null && current != null)
        {
            string oldText = Truncate(Flatten(retired.Text), 120);
            string newText = Truncate(Flatten(current.Text), 120);
            if (!string.Equals(oldText, newText, StringComparison.Ordinal))
            {
                string oldDate = FormatShortDate(retired.Timestamp);
                string newDate = FormatShortDate(current.Timestamp);
                text = $"早先{oldDate}曾觉得「{oldText}」，后来{newDate}改看作「{newText}」（旧看法仅作来时路对照，不代表现在仍认同）";
                sources.Add("note:" + retired.EventId);
                sources.Add("note:" + current.EventId);
                return new SelfPositionField("continuity", SelfPositionStatus.Recorded, text, sources);
            }
        }

        MemoryTurn single = current ?? retired!;
        string singleDate = FormatShortDate(single.Timestamp);
        string singleLabel = State(single) is "settled" or "superseded" ? "早先收起过的旧看法" : "近期留存看法";
        text = $"{singleLabel}{singleDate}：「{Truncate(Flatten(single.Text), 120)}」";
        sources.Add("note:" + single.EventId);
        return new SelfPositionField("continuity", SelfPositionStatus.Recorded, text, sources);
    }

    private static string FormatShortDate(DateTimeOffset at) =>
        at == default ? "" : "（" + at.ToLocalTime().ToString("MM-dd") + "）";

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
                "continuity" => "想法变化轨迹",
                _ => field.Name
            };
            builder.Append("- ").Append(label).Append("：").AppendLine(field.Text);
        }
        return builder.ToString();
    }
}
