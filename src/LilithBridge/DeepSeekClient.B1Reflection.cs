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
    IdleImpulsePlan? OptionalIdleImpulse = null);

internal sealed partial class DeepSeekClient
{
    internal async Task<B1ReflectionAccepted?> RunB1ReflectionAsync(BridgeConfig config,
        string material, CancellationToken cancellation, ReflectionDispatch dispatch, MemoryStore? selectionStore = null)
    {
        var envelope = new ApiResult();
        CaptureSelection(config, envelope, selectionStore);
        bool experienceAnchored = material.Contains("\"work_kind\":\"experience_anchored_b1_retrospective\"", StringComparison.Ordinal);
        string systemPrompt = experienceAnchored
            ? MemoryStore.B1ReconsiderationOwner.ExperienceAnchoredContract
            : MemoryStore.B1ReconsiderationOwner.Contract +
                " This is a B1-only reflection, not MAIN, dialogue, note, lesson, relationship, or day_task. " +
                "Use only the supplied prior judgment. Its original sources are NOT supplied. " +
                "Return exactly JSON {\"b1\":null} or {\"b1\":{\"v\":3,\"text\":\"...\",\"scope\":\"...\",\"conditions\":\"...\",\"nature\":\"hypothesis\",\"about\":[],\"sources\":[\"source_ref\"],\"relation\":\"revises\",\"target\":\"source_ref\"}}. " +
                "Maintaining the prior judgment without a new entry is a complete answer, not failure.";
        string? raw = await SendTextAsync(config, config.ReflectionModel,
            systemPrompt,
            material, config.ReflectionMaxTokens, experienceAnchored ? 0.45 : 0.25, false, cancellation,
            "reflection", reflectionDispatch: dispatch, envelopeOverride: envelope, jsonObject: true).ConfigureAwait(false);
        if (cancellation.IsCancellationRequested || raw == null || raw.Length > 32768
            || envelope.Response.Outcome != "accepted" || envelope.IsLocalFallback
            || envelope.Response.HttpSendStartedMs == null || envelope.Response.AttemptId.Length == 0) return null;
        // A single reflection SendCompletion attempt; auxiliary transport has no
        // MAIN transport retry. The attempt count is observed, not caller input.
        B1ReflectionAccepted Invalid() => new(envelope.RequestId, envelope.Response.AttemptId, 1,
            envelope.Response.Outcome, raw, null, false, envelope.SelectionSnapshot?.Generation ?? 0);
        if (!TryParseB1ReflectionPayload(raw, experienceAnchored, out B1Choice? choice,
            out string optionalPaper, out bool revisesUnread, out IdleImpulsePlan? optionalIdleImpulse))
            return Invalid();
        return new(envelope.RequestId, envelope.Response.AttemptId, 1, envelope.Response.Outcome, raw, choice, true,
            envelope.SelectionSnapshot?.Generation ?? 0, optionalPaper, revisesUnread, optionalIdleImpulse);
    }

    internal static bool TryParseB1ReflectionPayload(
        string raw,
        bool experienceAnchored,
        out B1Choice? choice,
        out string optionalPaper,
        out bool revisesUnread,
        out IdleImpulsePlan? optionalIdleImpulse)
    {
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
                if (rootNames.Any(n => n is not ("b1" or "optional_paper" or "revises_unread_paper" or "optional_idle_impulse")))
                    return false;
            }
            else if (rootNames.Length != 1)
            {
                return false;
            }
            if (b1.ValueKind == JsonValueKind.Object)
            {
                var allowed = new[] { "v", "text", "scope", "conditions", "nature", "about", "sources", "relation", "target", "kind" };
                var names = b1.EnumerateObject().Select(p => p.Name).ToArray();
                if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || names.Any(n => !allowed.Contains(n)))
                    return false;
            }
            choice = b1.ValueKind == JsonValueKind.Null ? null : b1.Deserialize<B1Choice>();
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
            if (experienceAnchored && root.TryGetProperty("optional_idle_impulse", out var impulseEl))
            {
                if (!IdleLifeDirector.TryParseImpulseElement(impulseEl, out optionalIdleImpulse))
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
