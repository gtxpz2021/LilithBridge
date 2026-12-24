using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

// This envelope is created only by the real auxiliary transport adapter. The
// public content is preserved unchanged before the optional choice is applied.
internal sealed record B1ReflectionAccepted(string RequestId, string AttemptId, int HttpAttempts,
    string Outcome, string RawContent, B1Choice? Choice, bool ParsedChoice = true, long SelectionGeneration = 0,
    string OptionalPaper = "", bool RevisesUnreadPaper = false,
    IdleImpulsePlan? OptionalIdleImpulse = null)
{
    // An unfinished observation does not need to become a judgment or an act.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ForLater { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OnOccasion { get; init; }
}

internal sealed partial class DeepSeekClient
{
    internal async Task<B1ReflectionAccepted?> RunB1ReflectionAsync(BridgeConfig config,
        string material, CancellationToken cancellation, ReflectionDispatch dispatch, MemoryStore? selectionStore = null)
    {
        var envelope = new ApiResult();
        CaptureSelection(config, envelope, selectionStore);
        bool experienceAnchored = material.Contains("\"work_kind\":\"experience_anchored_b1_retrospective\"", StringComparison.Ordinal);
        bool originalWordsOnly=experienceAnchored && material.StartsWith(
            "{\"work_kind\":\"experience_anchored_b1_retrospective\",\"original_words_only\":true,",StringComparison.Ordinal);
        string systemPrompt = originalWordsOnly ? MemoryStore.AnotherReadingPrompt : experienceAnchored
            ? MemoryStore.B1ReconsiderationOwner.ExperienceAnchoredContract
            : MemoryStore.B1ReconsiderationOwner.Contract +
                " This is a B1-only reflection, not MAIN, dialogue, note, lesson, relationship, or day_task. " +
                "Use only the supplied prior judgment. Its original sources are NOT supplied. " +
                "Return exactly JSON {\"b1\":null} or {\"b1\":{\"v\":3,\"text\":\"...\",\"scope\":\"...\",\"conditions\":\"...\",\"nature\":\"hypothesis\",\"about\":[],\"sources\":[\"source_ref\"],\"relation\":\"revises\",\"target\":\"source_ref\"}}. " +
                "Maintaining the prior judgment without a new entry is a complete answer, not failure.";
        bool think = experienceAnchored && !config.IsOpenAI && config.B1ReflectionThinkingMode is "low" or "high"
            && DeepSeekModels.SelectionId(config.ReflectionModel) is DeepSeekModels.Flash or DeepSeekModels.Pro;
        string? raw = await SendTextAsync(config, config.ReflectionModel,
            systemPrompt, material, think ? Math.Max(config.ReflectionMaxTokens, config.DialogueThinkingMaxTokens)
                : config.ReflectionMaxTokens, experienceAnchored ? 0.45 : 0.25, think, cancellation,
            "reflection", reflectionDispatch: dispatch, envelopeOverride: envelope, jsonObject: true,
            effort: think ? config.B1ReflectionThinkingMode : null).ConfigureAwait(false);
        if (cancellation.IsCancellationRequested || raw == null || raw.Length > 32768
            || envelope.Response.Outcome != "accepted" || envelope.IsLocalFallback
            || envelope.Response.HttpSendStartedMs == null || envelope.Response.AttemptId.Length == 0) return null;
        // A single reflection SendCompletion attempt; auxiliary transport has no
        // MAIN transport retry. The attempt count is observed, not caller input.
        B1ReflectionAccepted Invalid() => new(envelope.RequestId, envelope.Response.AttemptId, 1,
            envelope.Response.Outcome, raw, null, false, envelope.SelectionSnapshot?.Generation ?? 0);
        if(originalWordsOnly)
        {
            if(!ReadOriginalWords(raw,material,out var thought))return Invalid();
            return new(envelope.RequestId,envelope.Response.AttemptId,1,envelope.Response.Outcome,raw,
                thought,true,envelope.SelectionSnapshot?.Generation ?? 0);
        }
        if (!TryParseB1ReflectionPayload(raw, experienceAnchored, out B1Choice? choice,
            out string optionalPaper, out bool revisesUnread, out IdleImpulsePlan? optionalIdleImpulse, out string? later))
            return Invalid();
        return new(envelope.RequestId, envelope.Response.AttemptId, 1, envelope.Response.Outcome, raw, choice, true,
            envelope.SelectionSnapshot?.Generation ?? 0, optionalPaper, revisesUnread, optionalIdleImpulse)
            { ForLater = later, OnOccasion = later == null ? null : ReadOccasion(raw) };
    }

    // The invitation is to keep one impression beside the two excerpts.
    // Its scope and all references are bound here, never model-supplied.
    internal static bool ReadOriginalWords(string raw,string material,out B1Choice? choice)
    {
        choice=null;
        try
        {
            using var result=JsonDocument.Parse(StripJsonFences(raw).Trim());
            var obj=result.RootElement;
            if(obj.ValueKind!=JsonValueKind.Object || obj.EnumerateObject().Count()!=1
                || !obj.TryGetProperty("b1",out var note))return false;
            if(note.ValueKind==JsonValueKind.Null)return true;
            if(note.ValueKind!=JsonValueKind.String || note.GetString()?.Trim() is not
                { Length:>0 and <=B1Continuity.MaxResultChars } text)return false;
            using var page=JsonDocument.Parse(material);
            var body=page.RootElement;
            if(!body.TryGetProperty("original_words_only",out var only)||only.ValueKind!=JsonValueKind.True
                || !body.TryGetProperty("prior_source_anchor",out var old)
                || !body.TryGetProperty("recent_utterances",out var now) || now.ValueKind!=JsonValueKind.Array
                || now.GetArrayLength()!=1)return false;
            var refs=new System.Collections.Generic.List<string>();
            foreach(var row in new[]{old}.Concat(now.EnumerateArray()))
            {
                if(row.ValueKind!=JsonValueKind.Object || !row.TryGetProperty("speaker",out var who)
                    || who.ValueKind!=JsonValueKind.String || who.GetString()!="user"
                    || !row.TryGetProperty("source_ref",out var key) || key.ValueKind!=JsonValueKind.String
                    || key.GetString() is not { Length:>0 } label || refs.Contains(label))return false;
                refs.Add(label);
            }
            choice=new B1Choice {ProtocolVersion=3,Text=text,Scope="再读这两回原话时的想法",
                Nature="hypothesis",Sources=refs.ToArray(),About=Array.Empty<string>()};
            return true;
        }
        catch(JsonException){return false;}
    }

    internal static string? ReadOccasion(string raw)
    {
        using var parsed = JsonDocument.Parse(StripJsonFences(raw).Trim());
        return parsed.RootElement.TryGetProperty("for_later", out var line)
            && line.ValueKind == JsonValueKind.Object && line.TryGetProperty("when", out var when)
            && when.ValueKind == JsonValueKind.String ? when.GetString()?.Trim() : null;
    }

    // A short private observation explicitly means an unbound reading of
    // this occasion. Keep the old v3 path intact, including its distinction
    // between a missing about and a deliberately empty about. Both forms
    // go through the same reference, CAS and withdrawal checks at commit.
    private static B1Choice? ShortReading(JsonElement obj)
    {
        var names = obj.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length) return null;
        string? Read(string key) => obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() : null;
        if (names.Length == 2 && Read("settles") is { Length: > 0 } id && Read("why") is { Length: > 0 } reason)
            return new B1Choice { ProtocolVersion = 3, About = Array.Empty<string>(), Relation = "settles", Target = id, Text = reason };
        if (names.Length is < 2 or > 5 || !obj.TryGetProperty("from", out var refs) || refs.ValueKind != JsonValueKind.Array
            || refs.GetArrayLength() is < 1 or > B1Continuity.MaxSourceReferences
            || refs.EnumerateArray().Any(r => r.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(r.GetString()))) return null;
        string key = obj.TryGetProperty("maybe", out _) ? "maybe" : obj.TryGetProperty("inference", out _) ? "inference" : "question";
        if (Read(key) is not { Length: > 0 } text || names.Any(n => (n is "scope" or "conditions") && Read(n) == null)) return null;
        var links = names.Where(n => n != key && n is not ("from" or "scope" or "conditions")).ToArray();
        string relation = links.FirstOrDefault() ?? "";
        if (links.Length > 1 || links.Length == 1 && (relation is not ("compare" or "qualify" or "revises")
            || Read(relation) is not { Length: > 0 })) return null;
        return new B1Choice
        {
            ProtocolVersion = 3, Text = text, Scope = Read("scope") ?? "这一次所引的材料",
            Conditions = Read("conditions") ?? "", Nature = key == "maybe" ? "hypothesis" : key,
            About = Array.Empty<string>(), Sources = refs.EnumerateArray().Select(r => r.GetString()!).ToArray(),
            Relation = relation, Target = relation.Length == 0 ? "" : Read(relation)!
        };
    }

    internal static bool TryParseB1ReflectionPayload(
        string raw,
        bool experienceAnchored,
        out B1Choice? choice,
        out string optionalPaper,
        out bool revisesUnread,
        out IdleImpulsePlan? optionalIdleImpulse,
        out string? later)
    {
        later = null;
        choice = null;
        optionalPaper = "";
        revisesUnread = false;
        optionalIdleImpulse = null;
        try
        {
            using var document = JsonDocument.Parse(StripJsonFences(raw).Trim());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("b1", out var b1)
                || b1.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
                return false;
            var rootNames = root.EnumerateObject().Select(p => p.Name).ToArray();
            if (experienceAnchored)
            {
                if (rootNames.Distinct(StringComparer.Ordinal).Count() != rootNames.Length
                    || rootNames.Any(n => n is not ("b1" or "optional_paper" or "revises_unread_paper" or "optional_idle_impulse" or "for_later")))
                    return false;
            }
            else if (rootNames.Length != 1)
            {
                return false;
            }
            if (experienceAnchored && b1.ValueKind == JsonValueKind.Object &&
                (b1.TryGetProperty("maybe", out _) || b1.TryGetProperty("inference", out _) || b1.TryGetProperty("question", out _) || b1.TryGetProperty("settles", out _)))
            {
                choice = ShortReading(b1);
                if (choice == null) return false;
            }
            else if (b1.ValueKind == JsonValueKind.Object)
            {
                var allowed = new[] { "v", "text", "scope", "conditions", "nature", "about", "sources", "relation", "target", "kind" };
                var names = b1.EnumerateObject().Select(p => p.Name).ToArray();
                if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || names.Any(n => !allowed.Contains(n)))
                    return false;
                choice = b1.Deserialize<B1Choice>();
            }
            else choice = null;
            if (experienceAnchored && root.TryGetProperty("optional_paper", out var paperEl)
                && paperEl.ValueKind == JsonValueKind.String)
            {
                string candidate = MemoryStore.Clean(paperEl.GetString());
                if (candidate.Length >= 6 && candidate.Length <= 160
                    && !candidate.Contains('<') && !candidate.Contains('>'))
                {
                    optionalPaper = candidate;
                }
            }
            if (experienceAnchored && root.TryGetProperty("revises_unread_paper", out var revEl)
                && revEl.ValueKind == JsonValueKind.True)
            {
                revisesUnread = true;
            }
            if (experienceAnchored && root.TryGetProperty("for_later", out var line)
                && line.ValueKind != JsonValueKind.Null)
            {
                if (line.ValueKind == JsonValueKind.Object)
                {
                    if (!StrictFields(line, "when", "text") || !MemoryStore.IsOccasion(ReadOccasion(raw))
                        || !line.TryGetProperty("text", out line)) return false;
                }
                if (line.ValueKind != JsonValueKind.String) return false;
                string pending = (line.GetString() ?? "").Trim();
                if (pending.Length > 240) return false;
                if (pending.Length != 0) later = pending;
            }
            if (experienceAnchored && root.TryGetProperty("optional_idle_impulse", out var impulseEl))
            {
                if (!IdleLifeDirector.TryParseImpulseElement(impulseEl, out optionalIdleImpulse)
                    || optionalIdleImpulse != null && later != null)
                    return false;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
