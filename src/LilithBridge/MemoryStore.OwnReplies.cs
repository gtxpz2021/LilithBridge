using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    internal bool CanReadOwnReplies => CanHearAgain && RequestConfig.InterventionInquiryEnabled;
}

// Read only the actual exchange. No borrowed motive, aggregate preference,
// private question or hidden part of the original generation.
internal sealed record ReplySetting(string? Key, string? Version, string? Conditions, string? Model, string Display)
{
    internal const string Description = "my_replies 并排看近几次答话和当时的引导。query 可填气泡原字。";

    internal static string Render(LogicalMessageReadPacket packet, IReadOnlyList<ReplySetting> settings)
    {
        var rows = settings.Select((item, i) =>
        {
            var input = packet.Pages[2 * i];
            var answer = packet.Pages[2 * i + 1];
            return new {
                时间 = answer.Unit.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                输入来源 = UtteranceAttribution.ArchiveSpeaker(input.Unit),
                收到 = input.Text,
                转述 = UtteranceAttribution.Reported("user", input.Text),
                气泡 = answer.Text,
                显示情况 = item.Display.Length > 0 ? item.Display : null,
                后来有更正 = new[]{input, answer}.Any(p => p.Unit.Members.Any(m =>
                    packet.SourceContexts.GetValueOrDefault(m.EventId)?.Length > 0)) ? true : (bool?)null,
                当时的记录 = item.Conditions, 模型记录 = item.Model
            };
        });
        return ReviewContext.Serialize(new {status = "ok", 答话 = rows,
            范围 = "只列可核对的相邻输入与已显示答话，按时间先后。没有记录的条件未知。"});
    }
}

internal sealed partial class MemoryStore
{
    internal LogicalMessageReadPacket? ReadOwnReplies(DialogueRequest owner, BridgeConfig config, string phrase,
        CancellationToken token)
    {
        bool alone = owner.IsAutonomousImpulse;
        string permission = owner.ReviewCurrentText;
        if (!owner.CanReadOwnReplies || !config.InterventionInquiryEnabled || !ExchangeReadAllowed(permission, config, alone))
            return null;
        int limit = Math.Min(3, Math.Min(config.ReviewMaxRecords, owner.RequestConfig.ReviewMaxRecords) / 2);
        lock (_experienceLock)
        {
            using var mention = BeginMentionRequest(permission, !alone);
            using var native = BeginNativeDialogueRequest(permission, !alone, config);
            var units = CurrentLogicalMessageCatalog().Units;
            var denied = SuppressedExperienceIds();
            var pairs = new List<LogicalDialogueUnit>();
            for (int i = units.Count - 1; i > 0 && pairs.Count < limit * 2; i--)
            {
                token.ThrowIfCancellationRequested();
                var reply = units[i];
                var input = units[i - 1];
                if (reply is not { IsMessage: true, HeadKnown: true, HasGaps: false, Role: "assistant", Origin: "model" }
                    || input is not { Role: "user", Origin: "user" } || input.AnchorEventId == owner.UserEventId
                    || reply.SourceEventId != input.AnchorEventId || reply.SessionId.Length == 0
                    || reply.SessionId != input.SessionId || reply.FirstSequence != input.LastSequence + 1
                    || phrase.Length != 0 && reply.Text.IndexOf(phrase, StringComparison.Ordinal) < 0
                    || !input.Members.Concat(reply.Members).All(t => IsConversationRecord(t) && IsRequestHistoryRecordAllowed(t, denied)))
                    continue;
                pairs.Add(reply);
                pairs.Add(input);
            }
            if (pairs.Count == 0) return null;
            pairs.Reverse();
            var generated = GetQualifiedGeneratedReplies(permission, config);
            var settings = new List<ReplySetting>();
            for (int i = 1; i < pairs.Count; i += 2)
            {
                var found = MatchReplyUnit(pairs[i], generated);
                var meta = found?.ReadMetadata;
                var model = meta?.Model is {} m ? ModelReceipt.Make(m.Requested, m.Returned)?.Description() : null;
                settings.Add(new(found?.Key, found?.VersionFingerprint, meta?.Conditions?.Brief(), model, HeardThen.DisplayStatus(found)));
            }
            return LogicalMessagePacket(pairs, true, false) with
            {
                ReplySettings = settings, ProgramRead = alone, Reason = "recent_displayed_replies"
            };
        }
    }
}
