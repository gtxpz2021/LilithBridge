using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Chinese topic + aspect + predicate. This only locates a possible
    // return to an activity, never its result or a claim that it happened.
    private static readonly Regex ActivityReport = new(
        @"(?:^|[，,。！？!?；;\r\n])\s*(?<topic>[\p{L}\d]{2,10}?)(?:还没(?:有)?|总算|终于|已经|才刚|一直没)(?<verb>[\p{L}])(?:完|好|成|到|起来|下去|上|过|了)");
    private static readonly Regex Invitation = new(@"[?？]|要不要|能不能|会不会|肯不肯|不如|要不|试试|试着|想知道|好奇|看看");
    private static readonly Regex Explanation = new(@"原来|其实|才知道|后来发现|说反了|弄错了|我说的是|不是.{0,28}(?:而是|是)|倒不是");
    private static readonly Regex Conjecture = new(@"以为|我猜|我想|猜错|误会|想错|弄错|说错|会不会|该不会|难道|没想到|[?？]");

    // Mere co-occurrence in a clause can put the verb on the wrong
    // object. Accept a local predicate/object pair in either order, or a
    // topic followed by an A-not-A question governing the predicate.
    private static Regex ActivityPhrase(string topic, string verb)
    {
        string noun = Regex.Escape(topic), act = Regex.Escape(verb);
        return new Regex(act + @"(?:[这那一几]\p{L}?)?" + noun + "|" + noun
            + @"(?:\p{L}{0,9}(?<modal>\p{L})[不没]\k<modal>)?" + act);
    }

    // A distinctive topic is only an index. A second possible owner
    // defeats this entry, irrespective of recency.
    private static LogicalDialogueUnit? ActivityOwner(LogicalDialogueCatalog catalog, MatchCollection reports)
    {
        LogicalDialogueUnit? found = null;
        foreach (Match report in reports)
        {
            string topic = report.Groups["topic"].Value, verb = report.Groups["verb"].Value;
            if ("有是会在能想要让给说把".Contains(verb) || topic.Contains(verb)
                || B1LateContent(topic).Tokens.Count == 0
                || !catalog.TokenIndex.TryGetValue(topic[..2], out var rows)) continue;
            var phrase = ActivityPhrase(topic, verb);
            foreach (int i in rows)
            {
                var candidate = catalog.Units[i];
                if (candidate is not { IsMessage: true, Origin: "model", Text.Length: <= 512 }
                    || !candidate.Text.Contains(topic, StringComparison.Ordinal) || !Invitation.IsMatch(candidate.Text)) continue;
                if (!phrase.IsMatch(candidate.Text)) continue;
                if (found != null && found != candidate) return null;
                found = candidate;
            }
        }
        return found;
    }

    // Read in the unfiltered order. Never jump over a missing display,
    // a boundary, a different owner or a different visit.
    private LogicalDialogueUnit? ImmediateReply(LogicalDialogueCatalog catalog, LogicalDialogueUnit input)
    {
        var index = GetExperienceValidationView().ReflectionArchive;
        if (!index.Positions.TryGetValue(input.AnchorEventId, out int at) || at + 1 >= index.Archive.Count
            || catalog.FindByEvent(index.Archive[at + 1].EventId) is not { } reply
            || !IsPassageReply(input, reply) || reply.SessionId != input.SessionId) return null;
        return reply;
    }

    private static bool ExplanationInExchange(LogicalDialogueUnit answer, LogicalDialogueUnit next,
        LogicalDialogueUnit? reaction) =>
        Conjecture.IsMatch(answer.Text) && Explanation.IsMatch(next.Text)
        || reaction != null && Regex.IsMatch(reaction.Text, @"(?:我|是我|那我).{0,6}(?:猜错|想错|弄错|误会|说错|瞎猜)")
            && (Explanation.IsMatch(next.Text) || B1LateContent(answer.Text).Tokens.Overlaps(B1LateContent(next.Text).Tokens));

    // Missing in the readable view does not mean that nobody answered.
    // Do not add an earlier exchange across an opaque next turn. Only
    // check its existence in the same visit, never consult hidden text.
    private bool OpaqueContinuation(LogicalDialogueUnit answer, LogicalDialogueUnit? next, string current)
    {
        if (next != null) return next.AnchorEventId != current
            && (!IsPassagePlayer(next) || MemorySemantics.SkipAutomaticRecall(next.Text));
        var index = GetExperienceValidationView().ReflectionArchive;
        return index.Positions.TryGetValue(answer.AnchorEventId, out int at)
            && at + answer.Members.Count < index.Archive.Count
            && index.Archive[at + answer.Members.Count].SessionId == answer.SessionId;
    }

    private static bool CanContinueWith(LogicalDialogueUnit next, string current) =>
        next.AnchorEventId != current && IsPassagePlayer(next) && !BreaksCue(next.Text)
        && !MemorySemantics.SkipAutomaticRecall(next.Text);

    private static readonly Regex Uptake = new(
        @"^(?:(?:好|行|嗯|可以)(?:[呀的啊啦，。！, !]|$)|试[过了]|我[去试问]了|那就|那我|(?:他|她|对方).{0,5}(?:答应|同意|愿意|点头|摇头|拒绝|不肯|说好|说行))");

    // One in-session receipt for the optional passage. Reading suggestions
    // and cancelled requests are not receipts. Direct matches and answers
    // already on screen still qualify for the other speaker's explanation.
    private string _lastOfferedReply = "";

    // A line already selected by the normal archive reader may even be a
    // tangential association. Do not promote it to a hit or expand a topic
    // on its own. A conjecture and the other speaker's immediate explanation
    // are a reason to show the exchange together, never to declare a revision.
    private LogicalDialogueUnit? ExplainedAnswer(LogicalDialogueCatalog catalog, B1RecalledQuote[] visible,
        string current)
    {
        LogicalDialogueUnit? found = null;
        foreach (var (body, hit) in visible)
        {
            if (body.Role != "user" || catalog.FindByEvent(body.EventId) is not { } input || input.Text != body.Text
                || ImmediateReply(catalog, input) is not { } answer || NextTrailInput(catalog, answer) is not { } next
                || !CanContinueWith(next, current) || !Conjecture.IsMatch(answer.Text) || !Explanation.IsMatch(next.Text)) continue;
            if (!hit && _b1DiscoveryShownSession == _sessionId && answer.AnchorEventId == _lastOfferedReply
                && !visible.Any(q => answer.SourceSpans.Any(part => part.EventId == q.Body.EventId))) continue;
            if (found != null && found != answer) return null;
            found = answer;
        }
        return found;
    }
}
