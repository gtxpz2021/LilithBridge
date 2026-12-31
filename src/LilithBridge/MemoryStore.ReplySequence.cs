using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace LilithBridge;

// The first two slots of each row remain an ordinary my_replies pair. Other
// full pages are attached once and go through the same budget and source proof.
internal sealed record ReplySequence(int? Prior, int? Next, int? Follow, bool Comparing, bool CanOpenTrail)
{
    internal bool AnotherMatch { get; init; }

    internal static string Render(LogicalMessageReadPacket packet, IReadOnlyList<ReplySetting> settings)
    {
        var pages = packet.Pages;
        object Speech(int index)
        {
            var page = pages[index];
            return new {
                时间 = page.Unit.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                来源 = UtteranceAttribution.ArchiveSpeaker(page.Unit), 原话 = page.Text,
                转述 = UtteranceAttribution.Reported(page.Unit.Role, page.Text),
                有过更正 = page.Unit.Members.Any(m => packet.SourceContexts.GetValueOrDefault(m.EventId)?.Length > 0)
                    ? true : (bool?)null
            };
        }
        return ReviewContext.Serialize(new {
            status = "ok",
            来回 = settings.Select((setting, i) => {
                var row = setting.Sequence!;
                bool reopen = row.Next is int k && pages[k].Unit.SessionId != pages[2*i].Unit.SessionId;
                return new {
                    此前 = row.Prior is int p ? new {
                        位置 = pages[p].Unit.SessionId != pages[2*i].Unit.SessionId ? "已换场，存档中上一场的结尾" : "同场紧接的前一回",
                        提交 = Speech(p), 我的答话 = Speech(p+1)
                    } : null,
                    收到 = Speech(2*i), 我的答话 = Speech(2*i+1),
                    显示情况 = setting.Display.Length > 0 ? setting.Display : null,
                    接下去 = row.Next is int n ? new {
                        位置 = reopen ? "已换场，存档中下一场的开头" : "同场紧接的一条",
                        提交 = Speech(n), 我的答话 = row.Follow is int after ? Speech(after) : null
                    } : null,
                    答话时附过另一处的来话 = setting.EarlierIndex.HasValue ? true : (bool?)null,
                    my_replies_ref = setting.ArchiveRef,
                    my_trail_ref = row.CanOpenTrail && setting.ArchiveRef != null ? "history:" + setting.ArchiveRef : null
                };
            }).ToArray(),
            范围 = "按存档位置并读。换场可能换题，没列出也不表示没有下文。"
                + (settings[0].Sequence!.AnotherMatch ? "本轮已经并读过更新的匹配，这里翻到另一处。" : "")
                + (settings.Count == 2 ? "两处开头来自不同场次，可能仍在谈同一件事。"
                    : settings[0].Sequence!.Comparing ? "这页没配到可并读的另一场。" : "")
                + (settings.Any(s => s.Before != null) ? "附过只说明当时请求带过那句话。" : "")
        });
    }
}

internal sealed partial class DialogueRequest
{
    // Only a fully registered side-by-side read counts. A question, a
    // reserved address, an excerpt and a neighbouring line do not.
    private HashSet<(string Key, string Version)>? _replyFocus;
    internal void RememberReplyFocus(LogicalMessageReadPacket packet, IReadOnlyList<ReplySetting> rows)
    {
        if (packet.Pages.Any(page => !page.BodyIncluded || page.Text != page.Unit.Text)) return;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Sequence == null) continue;
            var answer = packet.Pages[2*i+1].Unit;
            (_replyFocus ??= new()).Add((answer.Key, answer.VersionFingerprint));
        }
    }

    internal bool AlreadyReadReply(LogicalDialogueUnit answer) =>
        _replyFocus?.Contains((answer.Key, answer.VersionFingerprint)) == true;

    // A current-session miss grants no new lookup. Return only a pointer
    // already shown in this request, for an exact address or unambiguous quote.
    internal string WithRecentReadScope(string json, ReviewToolArgs args)
    {
        if (!RequestConfig.ReviewContextSlimSchema || args.Mode != "read"
            || !CanReadOwnReplies || BubbleTrial.For(this) != null) return json;
        string? alias = null;
        if (args.SourceRefs.Count > 0)
        {
            if (args.SourceRefs.Count != 1 || !args.SourceRefs[0].StartsWith("#v", StringComparison.Ordinal)) return json;
            alias = args.SourceRefs[0];
        }
        var page = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        page["查找范围"] = "recent_chat 只查本次交谈，未查别场。";
        if (alias == null && CanStartReviewRead)
        {
            var quotes = UtteranceAttribution.LiteralQuotes(args.Question + " " + args.Query);
            if (quotes.Length > 0)
            {
                var matches = _autoArchiveAliases.Where(a => _visibleArchive.TryGetValue(a, out var pointer)
                    && pointer.Unit.SessionId != ReviewSessionIdentity
                    && UtteranceAttribution.QuoteMatch(pointer.Unit.Text, quotes) > 0).Take(2).ToArray();
                if (matches.Length == 1) alias = matches[0];
            }
        }
        if (alias != null && CanStartReviewRead && TryGetVisibleArchiveUnit(alias, out var shown)
            && shown is { Origin: "user" or "model" } && shown.SessionId != ReviewSessionIdentity)
            page["并读这处原话"] = new System.Text.Json.Nodes.JsonObject
                { ["scope"] = "my_replies", ["ref"] = alias };
        return ReviewContext.Serialize(page);
    }
}

internal sealed partial class MemoryStore
{
    private static bool DisplayedPair(LogicalDialogueUnit input, LogicalDialogueUnit answer) =>
        answer is { IsMessage: true, HeadKnown: true, HasGaps: false, Role: "assistant", Origin: "model" }
        && input is { Role: "user", Origin: "user" } && answer.SourceEventId == input.AnchorEventId
        && answer.SessionId.Length > 0 && answer.SessionId == input.SessionId
        && answer.FirstSequence == input.LastSequence + 1;

    // Don't glue across a denied or missing bubble, or promote one attempt
    // when the recorded input and output no longer form this exact exchange.
    private bool ReadablePair(LogicalDialogueUnit input, LogicalDialogueUnit answer, HashSet<string> denied)
    {
        if (!DisplayedPair(input, answer) || !DialogueRequest.CanLocateVisibleArchiveUnit(input)
            || !DialogueRequest.CanLocateVisibleArchiveUnit(answer) || !TrailAnswerAllowed(answer)
            || !input.Members.Concat(answer.Members).All(t => IsConversationRecord(t)
                && IsRequestHistoryRecordAllowed(t, denied))) return false;
        var raw = GetExperienceValidationView();
        var index = raw.ReflectionArchive;
        if (!index.Positions.TryGetValue(input.AnchorEventId, out int at)
            || !raw.TryGetUnique(input.AnchorEventId, out _)
            || raw.GetOwnerReplyEvents(answer.SessionId, answer.SourceEventId, answer.Origin, answer.RequestId).Count
                != answer.SourceSpans.Count) return false;
        foreach (var span in answer.SourceSpans)
            if (++at >= index.Archive.Count || index.Archive[at].EventId != span.EventId
                || !raw.TryGetUnique(span.EventId, out _)) return false;
        return true;
    }

    // Use the original locator, not the winning phrase, at every subsequent
    // permission check. Re-resolve adjacency too, even when both texts survive.
    private bool ReplySequenceCurrent(LogicalMessageReadPacket packet, IReadOnlyList<ReplySetting> settings,
        LogicalDialogueCatalog catalog)
    {
        var denied = SuppressedExperienceIds();
        for (int i = 0; i < settings.Count; i++)
        {
            var answer = packet.Pages[2*i+1].Unit;
            if (settings[i].Sequence is not { } row || !ReadablePair(packet.Pages[2*i].Unit, answer, denied)) return false;
            if (row.Prior is int p && (!ReadablePair(packet.Pages[p].Unit, packet.Pages[p+1].Unit, denied)
                || NextStoredInput(catalog, packet.Pages[p+1].Unit, true)?.VersionFingerprint
                    != packet.Pages[2*i].Unit.VersionFingerprint)) return false;
            if (row.Next is not int n) continue;
            var next = packet.Pages[n].Unit;
            if (NextStoredInput(catalog, answer, true)?.VersionFingerprint != next.VersionFingerprint
                || !IsRequestHistoryRecordAllowed(next.Members[0], denied)
                || row.Follow is int a && !ReadablePair(next, packet.Pages[a].Unit, denied)) return false;
        }
        return true;
    }

    internal LogicalMessageReadPacket? ReadReplySequence(DialogueRequest owner, BridgeConfig cfg,
        string place, string phrase, CancellationToken token)
    {
        string query = owner.ReviewCurrentText;
        bool alone = owner.IsAutonomousImpulse;
        int budget = Math.Min(owner.RequestConfig.ReviewMaxRecords, cfg.ReviewMaxRecords);
        if (budget < 2 || !cfg.ReviewContextSlimSchema || !owner.CanReadOwnReplies
            || !cfg.InterventionInquiryEnabled || BubbleTrial.For(owner) != null
            || !ExchangeReadAllowed(query, cfg, alone)) return null;
        ReviewCandidateHandle? handle = null;
        if (place != "both" && (!owner.TryResolveReviewHandle(place, out handle)
            || handle is not { Mode: "discover", VersionFingerprint.Length: > 0 })) return null;
        lock (_experienceLock)
        {
            using var mention = BeginMentionRequest(query, !alone);
            using var native = BeginNativeDialogueRequest(query, !alone, cfg);
            var catalog = CurrentLogicalMessageCatalog();
            var list = catalog.Units;
            var denied = SuppressedExperienceIds();
            bool Visible(LogicalDialogueUnit next) => next.AnchorEventId != owner.UserEventId
                && DialogueRequest.CanLocateVisibleArchiveUnit(next) && IsConversationRecord(next.Members[0])
                && IsRequestHistoryRecordAllowed(next.Members[0], denied);
            // Several literal clues typed together often straddle both
            // speakers. They must all occur in this pair, never in neighbours.
            var words = phrase.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            bool IsFocus(LogicalDialogueUnit u) => u.Key == handle?.HistoryRef && u.VersionFingerprint == handle.VersionFingerprint;

            // One explicitly picked exchange. Only a second requested literal
            // may add another scene. No sentiment, date or intent classifier.
            var chosen = new List<(LogicalDialogueUnit Input, LogicalDialogueUnit Reply, LogicalDialogueUnit? Next)>();
            bool compare = handle != null && phrase.Length > 0;
            bool another = false;
            void Pick(bool other)
            {
                for (int i = list.Count-1; i >= 1; --i)
                {
                    token.ThrowIfCancellationRequested();
                    var answer = list[i];
                    var input = list[i-1];
                    if (!DisplayedPair(input, answer) || input.AnchorEventId == owner.UserEventId) continue;
                    if (!other && handle != null)
                    {
                        if (!IsFocus(input) && !IsFocus(answer)) continue;
                    }
                    else if (!words.All(word => input.Text.Contains(word, StringComparison.OrdinalIgnoreCase)
                        || answer.Text.Contains(word, StringComparison.OrdinalIgnoreCase))) continue;
                    if (other && (input.SessionId == chosen[0].Input.SessionId || input.Key == chosen[0].Next?.Key)) continue;
                    if (!ReadablePair(input, answer, denied)) continue;
                    var next = NextStoredInput(catalog, answer, true);
                    if (next != null && !Visible(next)) next = null;
                    if (other && next?.Key == chosen[0].Input.Key) continue;
                    if (handle == null && phrase.Length == 0 && next == null) continue;
                    // Reworded literal searches may still hit the very same
                    // page. Keep it as fallback if no other full pair fits.
                    // Exact addresses and explicit comparisons stay pinned.
                    if (handle == null && words.Length > 0 && owner.AlreadyReadReply(answer))
                    {
                        if (chosen.Count == 0) chosen.Add((input, answer, next));
                        continue;
                    }
                    if (!other && chosen.Count > 0)
                    {
                        chosen.Clear();
                        another = true;
                    }
                    chosen.Add((input, answer, next));
                    return;
                }
            }
            Pick(false);
            if (chosen.Count == 0) return null;
            // Never sacrifice a known next submission to fit another example.
            if (compare && budget >= 4)
            {
                Pick(true);
                if (chosen.Count == 2 && 4 + chosen.Count(x => x.Next != null) > budget)
                    chosen.RemoveAt(1);
            }
            var pages = chosen.SelectMany(x => new[] { x.Input, x.Reply }).ToList();
            var settings = new List<ReplySetting>();
            var generated = GetQualifiedGeneratedReplies(query, cfg);
            foreach (var x in chosen)
            {
                int? prior = null, later = null, follow = null;
                if (x.Next != null && pages.Count < budget)
                {
                    later = pages.Count;
                    pages.Add(x.Next);
                    if (chosen.Count == 1 && pages.Count < budget)
                    {
                        var index = GetExperienceValidationView().ReflectionArchive;
                        int next = index.Positions[x.Next.AnchorEventId] + 1;
                        if (next < index.Archive.Count && catalog.FindByEvent(index.Archive[next].EventId) is { } reply
                            && ReadablePair(x.Next, reply, denied))
                        {
                            follow = pages.Count;
                            pages.Add(reply);
                        }
                    }
                }
                // An echo often leads back to the turn just *before* the
                // located input. Only include it whole, after reserving the
                // following submission and answer. Never bridge a lost line.
                if (chosen.Count == 1 && pages.Count + 2 <= budget)
                {
                    var index = GetExperienceValidationView().ReflectionArchive;
                    int at = index.Positions[x.Input.AnchorEventId];
                    if (at > 0 && catalog.FindByEvent(index.Archive[at - 1].EventId) is { Role: "assistant" } prev
                        && catalog.FindByEvent(prev.SourceEventId) is { } before && before.AnchorEventId != owner.UserEventId
                        && ReadablePair(before, prev, denied)
                        && NextStoredInput(catalog, prev, true)?.Key == x.Input.Key)
                    {
                        prior = pages.Count;
                        pages.Add(before);
                        pages.Add(prev);
                    }
                }
                var found = MatchReplyUnit(x.Reply, generated);
                var setting = new ReplySetting(found?.Key, found?.VersionFingerprint, null, null, HeardThen.DisplayStatus(found))
                {
                    Sequence = new(prior, later, follow, compare, owner.CanReadTrail) { AnotherMatch = another },
                    ArchiveRef = owner.CanStartReviewRead ? owner.ReserveVisibleArchiveAlias() : null
                };
                if (chosen.Count == 2 && !alone)
                {
                    int other = settings.Count == 0 ? 2 : 0;
                    var line = WordsBeforeAnswer(x.Reply, found, catalog).FirstOrDefault(t => t.Unit.Key == pages[other].Key);
                    if (line.Receipt != null) setting = setting with { EarlierIndex = other, Before = line.Receipt };
                }
                settings.Add(setting);
            }
            return LogicalMessagePacket(pages, true, false) with
            {
                ReplySettings = settings, ProgramRead = alone, Reason = "displayed_reply_sequence"
            };
        }
    }
}
