using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed record TrailScene(LogicalDialogueUnit Input, LogicalDialogueUnit Reply, MemoryTurn[] Records);

// A request-local bookmark. Do not search by words or time, and do not
// assume that two neighbours in a permission-filtered list were adjacent.
internal sealed record TrailAnchor(string Ref, string Owner, string Input, string InputVersion,
    string ReplyVersion, int Position)
{
    private static int PositionOf(LogicalDialogueCatalog catalog, LogicalDialogueUnit unit, int hint)
    {
        var items = catalog.Units;
        if (hint >= 0 && hint < items.Count && items[hint] == unit) return hint;
        for (int i = items.Count - 1; i >= 0; --i)
            if (items[i] == unit) return i;
        return -1;
    }

    // Separate sessions can interleave in the timestamp-sorted catalogue.
    // Never skip a record of the selected session, even an unreadable one.
    private static int Previous(IReadOnlyList<LogicalDialogueUnit> items, int index, string session)
    {
        for (int j = index - 1; j >= 0; --j)
            if (items[j].SessionId == session) return j;
        return -1;
    }

    internal static TrailAnchor? Capture(DialogueRequest request, LogicalDialogueCatalog catalog, B1Material player)
    {
        if (catalog.FindByEvent(player.Ref.Version) is not { Role: "user", Origin: "user" } input
            || input.AnchorEventId == request.UserEventId || input.SessionId.Length == 0
            || input.Coverage != "single_user_record" || input.Text != player.Text) return null;
        int i = PositionOf(catalog, input, -1);
        int prior = Previous(catalog.Units, i, input.SessionId);
        if (prior < 1) return null;
        var previous = catalog.Units[prior];
        if (previous is not { Role: "assistant", Origin: "model", IsMessage: true }
            || previous.LastSequence + 1 != input.FirstSequence
            || previous.SourceEventId.Length == 0) return null;
        return new("#prev-" + Guid.NewGuid().ToString("N").Substring(0, 12), request.Id,
            input.AnchorEventId, input.VersionFingerprint, previous.VersionFingerprint, i);
    }

    // Validate the whole uninterrupted run, including retry siblings and
    // their parent. Only the last displayed answer is returned to the reader.
    internal TrailScene? Resolve(LogicalDialogueCatalog catalog)
    {
        if (catalog.FindByEvent(Input) is not { } input || input.VersionFingerprint != InputVersion) return null;
        int i = PositionOf(catalog, input, Position);
        var list = catalog.Units;
        int prior = Previous(list, i, input.SessionId);
        if (prior < 1) return null;
        var reply = list[prior];
        if (reply.VersionFingerprint != ReplyVersion) return null;
        var records = new List<MemoryTurn>(input.Members);
        long nextSequence = input.FirstSequence;
        for (int j = prior; j >= 0; j = Previous(list, j, input.SessionId))
        {
            var unit = list[j];
            if (unit.FirstSequence <= 0 || unit.LastSequence + 1 != nextSequence) return null;
            nextSequence = unit.FirstSequence;
            var members = unit.Members;
            records.AddRange(members);
            if (unit.Role == "user")
            {
                if (unit.AnchorEventId != reply.SourceEventId || unit.Origin != "user"
                    || unit.Coverage != "single_user_record" || members[0].DeliveryState != "received") return null;
                return new(input, reply, records.ToArray());
            }
            if (unit is not { Role: "assistant", Origin: "model", IsMessage: true, HeadKnown: true, HasGaps: false }
                || unit.SourceEventId != reply.SourceEventId || members.Any(t => t.DeliveryState != "delivered")) return null;
        }
        return null;
    }
}

internal sealed partial class DialogueRequest
{
    internal ThoughtTrail? SuppliedTrail { get; set; }
    internal TrailAnchor? FindTrailAnchor(string reference) =>
        SuppliedTrail?.Anchors.FirstOrDefault(a => a.Owner == Id && a.Ref == reference);
}

internal sealed partial class MemoryStore
{
    // A restricted phrase can span two individually permissible bubbles.
    private bool TrailAnswerAllowed(LogicalDialogueUnit answer) =>
        IsMentionTextAllowed(answer.Text) && !SuppressedTextMatches(answer.Text);

    private bool TrailSpanAllowed(TrailScene scene)
    {
        if (!TrailAnswerAllowed(scene.Reply)) return false;
        // Permission filters may remove one side of a duplicate sequence.
        // Use the unfiltered index only to reject ambiguous spans.
        var view = GetExperienceValidationView();
        long first = scene.Records[^1].Sequence, last = scene.Input.FirstSequence;
        if (last - first != scene.Records.Length - 1
            || scene.Records.Any(r => !view.TryGetUnique(r.EventId, out _))) return false;
        int count = 0;
        foreach (var row in view.Turns)
            if (row.Sequence >= first && row.Sequence <= last && row.SessionId == scene.Input.SessionId)
                count++;
        return count == scene.Records.Length;
    }

    private PrivateLineDependency? TrailRecord(B1Document doc, MemoryTurn row, HashSet<string> denied)
    {
        if (!IsConversationRecord(row) || !IsRequestHistoryRecordAllowed(row, denied)
            || TrailMaterial(doc, "utterance", row.EventId) is not { } source
            || source.VersionFingerprint != SourceVersion("utterance", row).Fingerprint) return null;
        return new("utterance", row.EventId, source.VersionFingerprint);
    }

    internal ThoughtTrail? ReadBeforeTrailInput(DialogueRequest owner, string reference)
    {
        var cfg = owner.RequestConfig;
        string query = owner.ReviewCurrentText;
        bool alone = owner.IsAutonomousImpulse;
        if (!owner.CanReadTrail || !owner.CanHearAgain || owner.SuppliedTrail is not { } original
            || original.PersonalTime != alone || owner.FindTrailAnchor(reference) is not { } anchor
            || !ExchangeReadAllowed(query, cfg, alone)) return null;
        ThoughtTrail? result = null;
        // TryUseThoughtTrail holds the experience lock and the same scoped
        // mention, native-dialogue and B1 read sessions as the original page.
        TryUseThoughtTrail(original, query, cfg, () =>
        {
            if (anchor.Resolve(CurrentLogicalMessageCatalog()) is not { } found
                || !TrailSpanAllowed(found) || LoadB1(true) is not { } doc)
                return false;
            var denied = SuppressedExperienceIds();
            var evidence = original.Evidence.ToList();
            foreach (var row in found.Records)
            {
                if (row.EventId == owner.UserEventId || TrailRecord(doc, row, denied) is not { } dep) return false;
                evidence.Add(dep);
            }
            // A partial or ambiguous quotation is not a confirmed correction.
            // Do not disclose even the link if its source cannot be read.
            string? correction = null;
            if (_readSourceCorrections.TryGetValue(anchor.Input, out var later))
            {
                foreach (string id in later)
                {
                    if (id == owner.UserEventId || B1Turn("utterance", id) is not { } turn
                        || TrailRecord(doc, turn, denied) is not { } dep) continue;
                    evidence.Add(dep);
                    correction = id;
                    break;
                }
            }
            object Excerpt(LogicalDialogueUnit unit, int max)
            {
                // Show the two ends that actually met. Keep the question at
                // the end of a long answer, without splitting a surrogate pair.
                int start = unit == found.Reply ? Math.Max(0, unit.Text.Length - max) : 0;
                if (start > 0 && char.IsLowSurrogate(unit.Text[start])) start++;
                string text = start == 0 ? ChatHistoryPrefix(unit.Text, max) : unit.Text[start..];
                return new
                {
                    时间 = unit.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    来源 = UtteranceAttribution.ArchiveSpeaker(unit),
                    文字 = start > 0 ? "〔前略〕" + text : text + (text.Length < unit.Text.Length ? "〔以下略〕" : ""),
                    后来 = (unit == found.Input && correction != null)
                        || unit.Members.Any(m => NaturalMemoryContext(m).Length > 0) ? "有过更正" : null
                };
            }
            string json = ReviewContext.Serialize(new
            {
                status = "ok", scope = "my_trail", @ref = reference,
                紧邻在前的气泡 = Excerpt(found.Reply, 600),
                当次提交 = Excerpt(found.Input, 400)
            });
            result = new ThoughtTrail(json, evidence.Distinct().ToArray(), alone)
                { OpenedBefore = anchor, CorrectionId = correction };
            return true;
        });
        return result;
    }
}
