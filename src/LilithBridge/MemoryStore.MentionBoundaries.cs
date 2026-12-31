using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    internal const string MentionBoundaryKind = "user.mention_boundary";
    // Request-only read policy. Never changes source availability or write eligibility.
    // Nested model recall keeps the original player's authority, not its search words.
    private readonly AsyncLocal<MentionReadPolicy?> _mentionReadPolicy = new();
    private sealed record MentionRule(string Topic, HashSet<string> Sources, bool RecallAllowed);
    private sealed record MentionReadPolicy(IReadOnlyList<MentionRule> Rules, bool PlayerDirected = true, string Query = "");

    public IDisposable BeginMentionRequest(string? userText, bool playerDirected = true)
        => MentionScopeFor(userText, playerDirected, refresh: false);

    // Invoked at the tool boundary, not with a model-supplied search string.
    // Transport and the worker may outlive the original dispatch scope.
    internal IDisposable ForWorkIn(DialogueRequest owner) =>
        MentionScopeFor(owner.ReviewCurrentText, !owner.IsAutonomousImpulse, refresh: true);

    private IDisposable MentionScopeFor(string? userText, bool playerDirected, bool refresh)
    {
        MentionReadPolicy? previous = _mentionReadPolicy.Value;
        if (!refresh && previous != null) return new MentionScope(() => { });
        lock (_experienceLock)
        {
            // Most playback guards have no mention boundary. Do not enumerate
            // an entire history to construct an empty rule set.
            var boundaries = _autonomous.Where(t => t.Kind == MentionBoundaryKind
                && IsActiveLifecycle(t) && t.MentionPolicy == "avoid_unsolicited").ToArray();
            if (boundaries.Length == 0)
            {
                _mentionReadPolicy.Value = new(Array.Empty<MentionRule>(), playerDirected, "");
                return new MentionScope(() => _mentionReadPolicy.Value = previous);
            }
            var raw = GetExperienceValidationTurns();
            var artifacts = raw.Concat(_autonomous).Concat(_reflectionNotes).Concat(_reflectionLessons)
                .Concat(_relationshipReadings).Concat(_dreams).Concat(_summaries).Concat(_profile).ToList();
            // Topic boundaries apply to speech, including words straddling
            // display fragments. Read the unscoped owners only to deny.
            // Never match invented text across missing parts of a reply.
            var splitReplies = GetExperienceLogicalCatalog(scoped: false).Units
                .Where(u => u.IsMessage && u.SourceSpans.Count > 1).ToArray();
            var rules = new List<MentionRule>();
            foreach (MemoryTurn boundary in boundaries)
            {
                var ids = new HashSet<string>(boundary.SourceEventIds, StringComparer.Ordinal);
                foreach (MemoryTurn t in artifacts.Where(t => MentionsTopic(t.Text, boundary.Text)
                             || MentionsTopic(t.Evidence, boundary.Text)))
                    if (t.EventId.Length > 0) ids.Add(t.EventId);
                foreach (var reply in splitReplies)
                    if (reply.Runs.Any(run => MentionsTopic(run.Text, boundary.Text)))
                        foreach (var span in reply.SourceSpans) ids.Add(span.EventId);
                bool changed;
                do
                {
                    changed = false;
                    foreach (MemoryTurn t in artifacts.Where(t => ReferencesMentionSources(t, ids)))
                        if (t.EventId.Length > 0) changed |= ids.Add(t.EventId);
                } while (changed);
                rules.Add(new(boundary.Text, ids, playerDirected && ExplicitTopicRequest(userText, boundary.Text)));
            }
            _mentionReadPolicy.Value = new(rules, playerDirected, Clean(userText));
        }
        return new MentionScope(() => _mentionReadPolicy.Value = previous);
    }

    private sealed class MentionScope : IDisposable
    {
        private Action? _dispose;
        public MentionScope(Action dispose) => _dispose = dispose;
        public void Dispose() { _dispose?.Invoke(); _dispose = null; }
    }

    private static bool MentionsTopic(string? text, string topic) =>
        NormalizeForCommandMatch(text ?? "").Contains(NormalizeForCommandMatch(topic), StringComparison.OrdinalIgnoreCase);

    // A question mark or a quotation cannot grant access. Only a direct
    // request for this exact topic can open it within the current turn.
    private bool ExplicitTopicRequest(string? text, string topic)
    {
        if (text == null || !SingleLine(text)) return false;
        string query = text.Trim();
        return (query == "本次回顾：" + topic || query == "本次回顾:" + topic)
            && _history.LastOrDefault(t => t.Role == "user") is { } input
            && IsManagementInput(input) && input.SessionId == _sessionId && input.Text.Trim() == query;
    }

    // Repeated for every artifact on each pass of the native/mention closure.
    // Keep the same edges and short-circuit order without per-row iterators.
    private static bool ReferencesMentionSources(MemoryTurn t, HashSet<string> ids, bool includeContextDependencies = true)
    {
        if (ids.Contains(t.EventId) || ids.Contains(t.SourceEventId)) return true;
        foreach (string id in t.SourceEventIds) if (ids.Contains(id)) return true;
        foreach (string id in t.SourceNoteIds) if (ids.Contains(id)) return true;
        foreach (string id in t.SourceDayIds) if (ids.Contains(id)) return true;
        foreach (var source in t.SourceDependencies) if (ids.Contains(source.EventId)) return true;
        if (includeContextDependencies)
            foreach (var source in t.ContextDependencies) if (ids.Contains(source.EventId)) return true;
        return false;
    }

    internal bool IsMentionAllowed(MemoryTurn turn)
    {
        if (turn.Kind == MentionBoundaryKind) return false; // Rules are never remembered facts.
        return _mentionReadPolicy.Value?.Rules.All(rule => rule.RecallAllowed
            || !ReferencesMentionSources(turn, rule.Sources)
                && !MentionsTopic(turn.Text, rule.Topic) && !MentionsTopic(turn.Evidence, rule.Topic)) ?? true;
    }

    internal bool IsMentionTextAllowed(string text) => _mentionReadPolicy.Value?.Rules
        .All(rule => rule.RecallAllowed || !MentionsTopic(text, rule.Topic)) ?? true;

    internal bool IsMentionSceneAllowed(LilithSceneEvent sceneEvent) =>
        IsMentionAllowed(new MemoryTurn { EventId = sceneEvent.EventId, Text = sceneEvent.Details });

    internal IReadOnlyList<MemoryTurn> FilterMentionSupply(IEnumerable<MemoryTurn> turns) =>
        turns.Where(t => IsMentionAllowed(t) && IsNativeSupplyAllowed(t)).ToList();

    // A scoped, explicit read keeps the topic restricted in other turns.
    private bool IsExplicitMentionRecall(MemoryTurn turn) => IsMentionAllowed(turn)
        && (_mentionReadPolicy.Value?.Rules.Any(rule => rule.RecallAllowed
            && ReferencesMentionSources(turn, rule.Sources)) ?? false);

    internal string BuildMentionBoundaryContext()
    {
        var rules = _mentionReadPolicy.Value?.Rules;
        if (rules == null || rules.Count == 0) return "";
        var builder = new StringBuilder();
        builder.AppendLine("[玩家的提及偏好]");
        builder.AppendLine("这是玩家的长期表达边界，经历仍保留。不要主动岔回这些话题，也不要自行检索来绕过边界；玩家补充新内容时可回应新内容。一次追问只允许本轮回顾，不解除长期偏好。");
        foreach (MentionRule rule in rules)
            builder.AppendLine("- topic=" + rule.Topic + "; " + (rule.RecallAllowed
                ? "玩家本轮明确追问，可按来源回顾；区分当时原话与后来版本。"
                : "本轮不要主动提起，也不补述此前经历。"));
        return builder.ToString();
    }

    internal void AppendMentionBoundaryContext(StringBuilder builder)
    {
        string context = BuildMentionBoundaryContext();
        if (context.Length > 0) builder.AppendLine(context);
    }

    private UserMemoryOperationResult ApplyMentionBoundary(MemoryTurn input, UserMemoryCommand parsed)
    {
        lock (_experienceLock)
        {
            UserMemoryCommand? verified = ParseUserMemoryCommand(input.Text);
            if (verified != parsed || parsed.Kind is not ("mention_limit" or "mention_allow"))
                return new(false, "not_explicit", "无法确定话题，未改动。");
            string topic = parsed.Target;
            if (NormalizeForCommandMatch(topic).Length < 2 || topic.Length > 80
                || Regex.IsMatch(topic, @"^(?:那件事|这件事|这|那|全部|所有|它|他们|那个|这个|了)$"))
                return new(false, "target_required", "还没有改变提及偏好。请说明是哪个人、事或话题。");
            if (!_longTermEnabled || !VerifyUserEvidence(input.EventId, input.Text))
                return new(false, "source_unavailable", "操作来源未保存，提及偏好未改动。");
            MemoryTurn? previous = _autonomous.LastOrDefault(t => t.Kind == MentionBoundaryKind
                && IsActiveLifecycle(t) && string.Equals(t.Text, topic, StringComparison.Ordinal));
            if (parsed.Kind == "mention_allow" && previous == null)
                return new(false, "target_not_found", "没有找到这个话题的提及限制，还没有改动。");
            var backup = _autonomous.Select(t => t.Copy()).ToList();
            string[] sources = ReadExperiences().Where(t => t.EventId != input.EventId
                    && MentionsTopic(t.Text, topic) && ParseUserMemoryCommand(t.Text) == null)
                .Select(t => t.EventId)
                .Concat(_autonomous.Where(t => t.Kind != MentionBoundaryKind && IsActiveLifecycle(t)
                    && MentionsTopic(t.Text, topic)).SelectMany(t => t.SourceEventIds))
                .Concat(previous?.SourceEventIds ?? Array.Empty<string>()).Append(input.EventId)
                .Distinct(StringComparer.Ordinal).ToArray();
            if (previous != null) previous.LifecycleState = "superseded";
            var boundary = new MemoryTurn
            {
                EventId = Guid.NewGuid().ToString("N"), RecallId = previous?.RecallId ?? Guid.NewGuid().ToString("N"),
                Revision = (previous?.Revision ?? 0) + 1, OperationId = input.EventId,
                SourceEventId = input.EventId, SourceEventIds = sources, Text = topic, Evidence = input.Text,
                Role = "user", Origin = "user", Source = "explicit_user", Kind = MentionBoundaryKind,
                Category = "boundary", Tier = "archival", Validity = "user_reported",
                RequestKind = parsed.Kind, MentionPolicy = parsed.Kind == "mention_limit" ? "avoid_unsolicited" : "allow",
                Importance = 1, Strength = 1, LastDecayAt = DateTimeOffset.UtcNow
            };
            _autonomous.Add(boundary);
            _b1ResolutionMemo.Clear();
            _b1FoundMemo.Clear();
            if (!SaveList("v4-native-autonomous-memory.json", _autonomous))
            {
                _autonomous.Clear(); _autonomous.AddRange(backup);
                return new(false, "persistence_failed", "这次没有保存成功，提及偏好还没有改变。");
            }
            return new(true, "applied", parsed.Kind == "mention_limit"
                ? "已限制主动提及。单次回顾可输入「本次回顾：主题」。"
                : "已解除该话题的主动提及限制。",
                boundary.RecallId, boundary.Revision, Match: "explicit_topic", Candidates: 1);
        }
    }
}
