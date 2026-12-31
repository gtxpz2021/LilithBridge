using System;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // The marker is a chance to try an idea, never proof that she did it.
    // Read the actual neighbouring turns. In particular, don't swap in a
    // later reaction when a reply is missing, hidden, or in a new session.
    private LogicalDialogueUnit[]? NearTry(SessionState.PrivateLine line)
    {
        var catalog = CurrentLogicalMessageCatalog();
        var denied = SuppressedExperienceIds();
        bool Eligible(LogicalDialogueUnit u) => u.SessionId == line.OriginSession
            && u.Members.All(t => IsConversationRecord(t) && IsRequestHistoryRecordAllowed(t, denied));
        var start = catalog.FindByEvent(line.Origin);
        var answer = catalog.FindByEvent(line.OriginRequest + ":0");
        if (start is not { Role: "user" } || !Eligible(start)
            || answer is not { IsMessage: true, HeadKnown: true, HasGaps: false }
            || answer.SourceEventId != line.Origin || answer.RequestId != line.OriginRequest
            || answer.FirstSequence != start.LastSequence + 1 || !Eligible(answer)) return null;
        var units = catalog.Units;
        for (int i = units.Count - 2; i >= 0; --i)
        {
            if (!ReferenceEquals(units[i], answer)) continue;
            var next = units[i + 1];
            if (next.Role == "user" && next.FirstSequence == answer.LastSequence + 1 && Eligible(next))
                return new[] { start, answer, next };
            break;
        }
        return new[] { start, answer };
    }

    private FutureView? LookAtTry(FutureThread t, DialogueRequest owner, FutureMeeting met, bool prev, bool explicitlyOpened)
    {
        lock (_experienceLock)
        {
            var cfg = owner.RequestConfig;
            string query = owner.ReviewCurrentText;
            if (!owner.CanReadPreviousConversation || !ConversationReadAllowed(query, cfg, owner.IsAutonomousImpulse))
                return null;
            using var mention = ForWorkIn(owner);
            using var native = BeginNativeDialogueRequest(query, !owner.IsAutonomousImpulse, cfg);
            var line = t.Head.Line with
            {
                When = owner.IsAutonomousImpulse ? "quiet" : "next_exchange",
                Origin = met.Input, OriginRequest = met.Request, OriginSession = met.Session, WrittenAt = met.At
            };
            var scene = NearTry(line);
            if (scene == null || !explicitlyOpened && scene.Length < 3) return null;
            string next = scene.Length == 3 ? scene[2].AnchorEventId : "";
            object? later = null;
            if (explicitlyOpened)
            {
                // Carry the same source dependencies as draft_context, but
                // only if she actually requested the excerpt on this turn.
                var visible = scene.Where(u => u.AnchorEventId != owner.UserEventId).ToArray();
                var sources = LogicalMessagePacket(visible, true, false).MemberVersions;
                var read = sources.Select(kv => new PrivateLineDependency("utterance", kv.Key, kv.Value));
                line = line with { Dependencies = t.Head.Dependencies.Concat(read).Distinct().ToArray() };
                static object Show(LogicalDialogueUnit u)
                {
                    int end = Math.Min(u.Text.Length, 420);
                    if (end > 0 && char.IsHighSurrogate(u.Text[end - 1])) --end;
                    return new { 时间 = u.Timestamp.ToLocalTime(), 来源 = UtteranceAttribution.ArchiveSpeaker(u),
                        内容 = u.Text.Substring(0, end), 后文省略 = end < u.Text.Length };
                }
                later = new
                {
                    当时的输入 = Show(scene[0]), 你当时发出 = Show(scene[1]),
                    紧接着的输入 = next.Length == 0 ? "这里没有连着的下一条输入"
                        : next == owner.UserEventId ? "就是眼前这次输入" : Show(scene[2])
                };
            }
            return new FutureView(t, line, "try_back", met, prev) { Later = later, NextWord = next };
        }
    }

    private LogicalMessageReadPacket? ReadNearTry(DraftConversationRead read, BridgeConfig config, bool programRead)
    {
        var scene = NearTry(read.Line);
        if (scene == null) return null;
        int n = Math.Clamp(config.ReviewMaxRecords, 1, ReviewContext.MaxRecordsLimit);
        var visible = scene.Where(u => u.AnchorEventId != read.CurrentPlayerId && u.Timestamp <= read.ReadAt
            && (u.SessionId != _sessionId || u.LastSequence <= read.SessionWatermark)).Skip(n * read.Page).ToArray();
        if (visible.Length == 0) return null;
        return LogicalMessagePacket(visible.Take(n).ToArray(), true, false) with
        {
            DraftRead = read, ProgramRead = programRead, IncludeOpportunities = config.InterventionInquiryEnabled,
            DraftMaterialOmitted = visible.Length > n, Reason = "actual_exchange_at_private_occasion"
        };
    }
}
