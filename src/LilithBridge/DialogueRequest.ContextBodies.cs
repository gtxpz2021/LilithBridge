using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

// Counts and carrier kinds only. No prompts, bodies, search terms, archive
// handles, hidden reasoning or inferred effects. A prepared base is not proof
// of delivery. Only the native tool call returned for that base can use it.
internal sealed record DialoguePresentation(bool LegacyShaping, bool EverydayStyle, bool DepthAnchor,
    bool Arranged, object History, string? RecallBoundary, object[] Recall, object Continuity, bool EncounterNotice)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal WordingSources? Words { get; init; }

    // Separate from the lexical/semantic render. Null = no block, zero =
    // the block was included without a matching historical utterance.
    internal int? ClaimRecords { get; init; }
}


internal sealed partial class DialogueRequest
{
    internal DialoguePresentation? PreparedPresentation { get; set; }
    private string _recallBase = "";
    private string _recallBoundary = "";

    internal void BindRecallBoundary(string context, string decision)
    {
        lock (_b1Ownership)
        {
            if (_disposed || !CanObserveTurn) return;
            _recallBase = context;
            _recallBoundary = decision;
        }
    }

    internal string? RecallBoundaryFor(string nativeContext)
    {
        lock (_b1Ownership)
            return _recallBase.Length > 0 && nativeContext.StartsWith(_recallBase, StringComparison.Ordinal)
                ? _recallBoundary : null;
    }

    // Only the program's renderer can install this transient view. No model
    // response, user text, stored free text or parser can grant a body alias.
    private readonly List<ExperienceBodyView> _contextBodyViews = new();
    internal void BindContextSourceBodies(ExperienceBodyView view)
    {
        if (view.MappedCopies != null) { BindMappedCopies(view); return; }
        if (view.Block.Length == 0 || view.ProgramBlockId.Length == 0 || view.Units.Count == 0 || view.Bodies.Count == 0) return;
        lock (_b1Ownership)
            if (!_contextBodyViews.Any(v => v.Block == view.Block && v.ProgramBlockId == view.ProgramBlockId))
                _contextBodyViews.Add(view with { Bodies = view.Bodies.ToArray(), Units = view.Units.ToArray(), DirectEventIds = view.DirectEventIds.ToArray(), AnchorEventIds = view.AnchorEventIds.ToArray(), SparkEventIds = view.SparkEventIds.ToArray(), ProbeEventIds = view.ProbeEventIds.ToArray() });
    }

    // Under _b1Ownership. The three consumers must agree about which render
    // survived a refresh. Never infer an association from quoted heading text.
    private IEnumerable<ExperienceBodyView> PresentViews(string context)
    {
        foreach (var view in _contextBodyViews)
        {
            int start = context.IndexOf(view.Block, StringComparison.Ordinal);
            if (start < 0 || start != context.LastIndexOf(view.Block, StringComparison.Ordinal)
                || _contextBodyViews.Any(other => other.ProgramBlockId == view.ProgramBlockId && other.Block != view.Block
                    && context.Contains(other.Block, StringComparison.Ordinal))) continue;
            yield return view;
        }
    }

    // A stale view may still occur in a pasted older turn. It must belong to
    // the current context and survive uniquely in the outgoing envelope.
    internal bool HasComparisonCues(string context, string material, string prior, string current)
    {
        LogicalDialogueUnit[] supplied;
        lock (_b1Ownership)
            supplied = PresentViews(context).Intersect(PresentViews(material))
                .Where(v => v.ProgramBlockId is "lexical" or "semantic")
                .SelectMany(v => v.Units).ToArray();
        return MemoryStore.HasComparisonCues(prior, current, supplied);
    }

    // These are the supplied logical messages, not the number of retrieval
    // candidates or the number of bodies qualified to be B1 aliases.
    internal object[] PresentedRecall(string context)
    {
        lock (_b1Ownership)
            return PresentViews(context).Where(v => v.ProgramBlockId is "lexical" or "semantic")
                .Select(v => (object)new
                {
                    path = v.ProgramBlockId,
                    messages = v.Units.Count,
                    source_records = v.Units.Sum(u => u.Members.Count),
                    spark_messages = v.Units.Count(u => u.Members.Any(m => v.SparkEventIds.Contains(m.EventId, StringComparer.Ordinal))),
                    comparison_messages = v.Units.Count(u => u.Members.Any(m => v.ProbeEventIds.Contains(m.EventId, StringComparer.Ordinal))
                        && !u.Members.Any(m => v.SparkEventIds.Contains(m.EventId, StringComparer.Ordinal)))
                }).ToArray();
    }

    internal IReadOnlyList<RequestSourceBody> ContextSourceBodiesFor(string actualContext)
    {
        lock (_b1Ownership)
        {
            var result = new List<RequestSourceBody>();
            foreach (var view in PresentViews(actualContext))
            {
                string blockId = view.ProgramBlockId;
                var units = view.Units;
                var verified = new List<RequestSourceBody>();
                foreach (var body in view.Bodies)
                {
                    if (!body.Qualified) continue;
                    int index = -1;
                    for (int i = 0; i < units.Count; i++)
                    {
                        if (units[i].SourceSpans.Any(span => span.EventId == body.EventId))
                        { index = i; break; }
                    }
                    if (index < 0 || body.Location != "runtime_context.experience_blocks[" + blockId + "].messages[" + index + "].text")
                        continue;
                    var unit = units[index];
                    if (body.TextStart > unit.Text.Length || body.Chars > unit.Text.Length - body.TextStart
                        || unit.Text.Substring(body.TextStart, body.Chars) != body.Text) continue;
                    var spans = unit.SourceSpans.Where(span =>
                        span.EventId == body.EventId
                        && string.Equals(span.TextHash, body.Sha256, StringComparison.OrdinalIgnoreCase)
                        && span.OffsetInUnit == body.TextStart
                        && span.SourceOffset == 0
                        && span.Chars == body.Chars).ToArray();
                    var members = unit.Members.Where(member =>
                        member.EventId == body.EventId
                        && RequestSourceBody.Hash(member.Text) == body.Sha256
                        && member.Role == body.Role
                        && member.Origin == body.Origin
                        && member.DeliveryState == body.DeliveryState).ToArray();
                    bool host = B1HostFootprint.Any(t => t.EventId == body.EventId && t.Text == body.Text
                        && t.Role == body.Role && t.Origin == body.Origin && t.DeliveryState == body.DeliveryState);
                    if (spans.Length == 1 && members.Length == 1 && host) verified.Add(body);
                }
                result.AddRange(verified);
            }
            return result.Distinct().ToArray();
        }
    }
}
