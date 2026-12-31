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
    internal AnswerThought[]? Thoughts { get; init; }
    internal AnswerSource[]? AnswerSources { get; init; }
    internal ReplySequence? Sequence { get; init; }
    internal string? ArchiveRef { get; init; }
    internal int? EarlierIndex { get; init; }
    internal SuppliedLine? Before { get; init; }
    internal bool ShowCuts { get; init; }
    internal bool Scripted { get; init; }
    internal GeneratedReplyMetadata? PlanEvidence { get; init; }
    internal string? Now { get; init; }
    internal const string Description = "my_replies 查自己的答话和当时的引导，query 可填气泡原字。ref=both 并读双方原话和前后一回（可跨场），query 可填同一来回里的原词，用空格隔开。ref 填原话短号可指定一回，另填 query 可并读另一场。";

    internal static string Render(LogicalMessageReadPacket packet, IReadOnlyList<ReplySetting> settings)
    {
        if (settings.Count > 0 && settings[0].Sequence != null) return ReplySequence.Render(packet, settings);
        var rows = settings.Select<ReplySetting,object>((item, i) =>
        {
            var input = packet.Pages[2 * i];
            var answer = packet.Pages[2 * i + 1];
            var old = item.EarlierIndex is int index ? packet.Pages[index] : null;
            var row = new {
                时间 = answer.Unit.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                输入来源 = item.Scripted ? "隔离试演的输入（研究者代写）" : UtteranceAttribution.ArchiveSpeaker(input.Unit),
                收到 = input.Text,
                转述 = UtteranceAttribution.Reported("user", input.Text),
                气泡 = item.ShowCuts ? BubbleTrial.Compare(answer, item) ?? answer.Text : answer.Text,
                显示情况 = item.Display.Length > 0 ? item.Display : null,
                后来有更正 = new[]{input, answer}.Any(p => p.Unit.Members.Any(m =>
                    packet.SourceContexts.GetValueOrDefault(m.EventId)?.Length > 0)) ? true : (bool?)null,
                当时的记录 = item.Conditions, 模型记录 = item.Model
            };
            var alias = answer.BodyIncluded && answer.Text == answer.Unit.Text ? item.ArchiveRef : null;
            if (old == null && item.Thoughts == null && item.AnswerSources == null && alias == null) return row;
            var linked = System.Text.Json.JsonSerializer.SerializeToNode(row, ReviewContext.Json)!.AsObject();
            if (alias != null)
            {
                linked["并读前后"] = new System.Text.Json.Nodes.JsonObject { ["scope"] = "my_replies", ["ref"] = alias };
                linked["my_trail_ref"] = "history:" + alias;
                linked["archive_search_ref"] = alias;
            }
            if (item.Thoughts is {} notes) AnswerThought.Render(linked,notes);
            if (item.AnswerSources is {} sent) AnswerSource.Render(linked,packet,sent);
            if (old == null) return linked;
            var note = System.Text.Json.JsonSerializer.SerializeToNode(new {
                原话时间 = old.Unit.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                说话人 = UtteranceAttribution.ArchiveSpeaker(old.Unit),
                原话 = old.Text,
                转述 = UtteranceAttribution.Reported("user",old.Text),
                说明 = SuppliedLine.Note
            }, ReviewContext.Json)!.AsObject();
            if (item.Before?.LabelDay is {} day) note["当时长期记录上的日期"] = day;
            linked["随答话请求附过的旧话"] = note;
            return linked;
        });
        return ReviewContext.Serialize(new {status = "ok", 答话 = rows,
            范围 = settings.Any(s => s.Before != null || s.AnswerSources != null)
                ? "各组按答话时间排列。附过的旧话另有日期。没有记录的条件未知。"
                : "只列可核对的相邻输入与已显示答话，按时间先后。没有记录的条件未知。"});
    }
}

internal sealed partial class MemoryStore
{
    internal LogicalMessageReadPacket? ReadOwnReplies(DialogueRequest owner, BridgeConfig config, string phrase,
        CancellationToken token) => ReadOwnRepliesRegarding(owner,config,phrase,"",token);

    internal LogicalMessageReadPacket? ReadOwnRepliesRegarding(DialogueRequest owner, BridgeConfig config,
        string phrase, string question, CancellationToken token)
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
            var catalog = CurrentLogicalMessageCatalog();
            var units = catalog.Units;
            var denied = SuppressedExperienceIds();
            var pairs = new List<LogicalDialogueUnit>();
            var trial=BubbleTrial.For(owner);
            bool edition=trial!=null && phrase.StartsWith(BubbleTrial.Prefix,StringComparison.Ordinal);
            // Narrow the already qualified catalog; always recheck the unique
            // owner and all displayed spans in MatchReplyUnit below.
            var available=edition ? GetQualifiedGeneratedReplies(permission,config) : null;
            var keys=available?.Where(s=>BubbleTrial.Matches(phrase,s.ReadMetadata))
                .Select(s=>s.LogicalOwnerKey).ToHashSet(StringComparer.Ordinal);
            for (int i = units.Count - 1; i > 0 && pairs.Count < limit * 2; i--)
            {
                token.ThrowIfCancellationRequested();
                var reply = units[i];
                var input = units[i - 1];
                if (!DisplayedPair(input, reply) || input.AnchorEventId == owner.UserEventId
                    || (keys!=null ? !keys.Contains(reply.Key) : phrase.Length != 0 && reply.Text.IndexOf(phrase, StringComparison.Ordinal) < 0)
                    || !input.Members.Concat(reply.Members).All(t => IsConversationRecord(t) && IsRequestHistoryRecordAllowed(t, denied)))
                    continue;
                if (available!=null && !BubbleTrial.Matches(phrase,MatchReplyUnit(reply,available)?.ReadMetadata)) continue;
                pairs.Add(reply);
                pairs.Add(input);
            }
            if (pairs.Count == 0) return null;
            pairs.Reverse();
            var generated = available ?? GetQualifiedGeneratedReplies(permission, config);
            var settings = new List<ReplySetting>();
            string? now=trial?.Now();
            for (int i = 1; i < pairs.Count; i += 2)
            {
                var found = MatchReplyUnit(pairs[i], generated);
                var meta = found?.ReadMetadata;
                var model = meta?.Model is {} m ? ModelReceipt.Make(m.Requested, m.Returned)?.Description() : null;
                settings.Add(new(found?.Key, found?.VersionFingerprint, meta?.Conditions?.Brief(), model, HeardThen.DisplayStatus(found)) {ShowCuts=trial!=null, Scripted=trial?.Scripted==true, PlanEvidence=trial==null?null:meta, Now=now});
            }
            // A real page: ordinary read limits, source permissions, version
            // checks and receipt accounting include it, even on a later call.
            int budget = Math.Min(config.ReviewMaxRecords,owner.RequestConfig.ReviewMaxRecords);
            if (trial == null && budget >= 3)
                for (int n = settings.Count-1; n >= 0; n--)
                {
                    var answer = pairs[2*n+1];
                    var old = WordsBeforeAnswer(answer, MatchReplyUnit(answer,generated), catalog)
                        .Where(x => x.Score > 0 && !pairs.Any(p => p.Key == x.Unit.Key))
                        .OrderByDescending(x => x.Score).FirstOrDefault();
                    if (old.Unit == null) continue;
                    if (pairs.Count == budget)
                    {
                        // Keep the newest exchanges whole. With a full page,
                        // only trade the oldest pair for a link to a newer one.
                        if (n == 0) break;
                        pairs.RemoveRange(0,2);
                        settings.RemoveAt(0);
                        n--;
                    }
                    settings[n] = settings[n] with { EarlierIndex = pairs.Count, Before = old.Receipt };
                    pairs.Add(old.Unit);
                    break;
                }
            if (trial == null) AttachAnswerThoughts(owner,config,pairs,settings,generated,budget);
            if (trial == null && !alone && phrase.Length > 0)
                AttachAnswerSources(question,pairs,settings,generated,catalog,budget);
            // Offer the displayed run itself. Older evidence supplied with the
            // reply and the unpublished generation are not this locator.
            if (trial == null && config.ReviewContextSlimSchema && owner.CanReadTrail && owner.CanStartReviewRead)
                for (int i = 0; i < settings.Count; i++)
                    if (DialogueRequest.CanLocateVisibleArchiveUnit(pairs[2*i+1]))
                        settings[i] = settings[i] with { ArchiveRef = owner.ReserveVisibleArchiveAlias() };
            return LogicalMessagePacket(pairs, true, false) with
            {
                ReplySettings = settings, ProgramRead = alone, Reason = "recent_displayed_replies"
            };
        }
    }
}
