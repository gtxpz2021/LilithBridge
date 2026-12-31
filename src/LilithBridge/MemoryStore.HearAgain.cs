using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    internal bool CanHearAgain => !IsCancelled && SharedTurn == null
        && RequestConfig.ReviewMaxRecords >= 2 && CanReadPreviousConversation
        && (!IsAutonomousImpulse || PersonalTime && ScopedParticipationRead && SupportsPrivateLine);
    internal bool CanTakeAgain => !IsAutonomousImpulse && CanHearAgain;
    internal bool CanTakePlain => CanTakeAgain && CanInspectInterventions && !string.IsNullOrWhiteSpace(RequestConfig.PersonaPrompt);

    // The archive sometimes gives a full locator as well as a short one.
    // They must point at the same previously shown candidate.
    internal string ExchangeAlias(string reference)
    {
        if (reference.Length == 0) return "";
        return _reviewHandlesByAlias.FirstOrDefault(p => p.Value.Mode == "discover"
            && (p.Key == reference || p.Value.HistoryRef == reference)).Key ?? "";
    }
}

// A different way to open an exchange, on request only. All supplied text
// comes from the same qualified logical dialogue as previous_session. The
// generated item is used only for the delivery receipt, never as speech.
internal sealed record HeardThen(string SourceKey = "", string SourceVersion = "", string Delivery = "", ModelReceipt? Model = null,
    string? RequestedNow = null, string? NewTake = null, bool Tried = false)
{
    internal int MainChars { get; init; }
    internal string? Conditions { get; init; }
    internal SuppliedLine? Before { get; init; }
    internal bool WithoutPersona { get; init; }
    internal bool LaterReply { get; init; }
    internal static bool Gesture(LogicalDialogueUnit unit) =>
        unit.Members.Any(turn => UtteranceAttribution.GestureKind(turn) != null);
    internal static bool Picked(LogicalDialogueUnit unit) =>
        unit.Members.Any(turn => turn.RequestKind == "choice:clicked");
    internal ModelReceipt? TrialModel { get; init; }
    internal string? SelfQuestion { get; init; }
    internal string? Handling { get; init; }
    internal bool HasSpeech { get; init; } = true;
    internal int InputIndex { get; init; }
    internal bool LiveFollows { get; init; }
    internal string? EarlierAlias { get; init; }
    internal string? LaterAlias { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal UnspokenTurn[] Receipts { get; init; } = Array.Empty<UnspokenTurn>();
    [System.Text.Json.Serialization.JsonIgnore]
    internal Func<string, bool>? QuestionPermitted { get; init; }

    internal static string DisplayStatus(GeneratedReplySnapshot? source)
    {
        if (source == null || GeneratedReplyProjection.PartialDisplay(source) is not {} display) return "";
        return display.Cancelled ? "说到这里中断了，后段气泡取消。" : "另有后文，没法确定有没有显示。";
    }

    internal string Render(LogicalMessageReadPacket packet)
    {
        void AddInput(Dictionary<string,object> body, LogicalMessagePage page, string when)
        {
            string label = Gesture(page.Unit) ? "的动作" : Picked(page.Unit) ? "点选的选项" : "说";
            body[when + "对方" + label] = Line(page);
        }
        object Line(LogicalMessagePage page)
        {
            var result = new Dictionary<string,object>
            {
                ["时间"] = page.Unit.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), [Gesture(page.Unit) ? "程序代记" : Picked(page.Unit) ? "选项文字" : "原话"] = page.Text
            };
            if (page.Unit.Role == "user") result["来源"] = UtteranceAttribution.ArchiveSpeaker(page.Unit);
            var report = page.Unit.Members.Select(m => UtteranceAttribution.Reported(m.Role,m.Text)).FirstOrDefault(r => r != null);
            if (report != null) result["转述"] = report;
            if (page.Unit.Members.Any(u => packet.SourceContexts.GetValueOrDefault(u.EventId)?.Length > 0))
                result["后来"] = "有过更正";
            return result;
        }
        var body = new Dictionary<string,object> { ["status"] = "ok" };
        string? HandlingAt(LogicalMessagePage p) => Receipts.FirstOrDefault(t => t.Input == p.Unit.AnchorEventId)?.Handling;
        if (InputIndex > 0)
        {
            AddInput(body, packet.Pages[0], "前一回");
            if (InputIndex == 2) body["前一回你在气泡里说"] = Line(packet.Pages[1]);
            else if (HandlingAt(packet.Pages[0]) is { } prior) body["前一回程序处理"] = prior;
        }
        AddInput(body, packet.Pages[InputIndex], "那时");
        if (Tried)
        {
            if (string.IsNullOrEmpty(NewTake)) body["试写"] = "这回没有拿到另写的一句。";
            else body[WithoutPersona ? "未附人格底稿的试写" : "今天的一种接法"] = new { 私下试写 = NewTake,
                来处 = (WithoutPersona ? "只给了上面那句和简短的试写说明。" : "给了现在的人格底稿、上面那句和简短的试写说明。")
                    + "没给旧答、历史或后文，也没发给对方。旧答当时还有别的材料，单看一次不能判断原因。",
                模型记录 = TrialModel?.Description("这次试写") };
        }
        if (!Tried && Conditions != null) body["那次答话前的记录"] = Conditions;
        if (!Tried && Before != null)
            body["旧话线索"] = "生成这句答话时，程序附过措辞相近的旧话。my_replies 的 query 可填这句气泡里的原字。";
        if (!Tried && SelfQuestion != null) body["你留给自己的问题"] = SelfQuestion;
        if (!Tried && Handling != null) body["程序处理"] = Handling;
        if (LaterReply) body["次序"] = "同一条输入下还有更早的答话。这里列的是查到的这一条。";
        if (packet.ExchangeReply is { } reply)
        {
            body["你当时在气泡里说"] = Line(reply);
            if (MainChars > 0 && reply.Text == reply.Unit.Text && MainChars < reply.Text.Length)
                body["其中稍后显示的补句"] = reply.Text.Substring(MainChars);
        }
        if (Delivery.Length > 0) body["显示情况"] = Delivery;
        int start = InputIndex + (HasSpeech ? 2 : 1);
        for (int n = start; n < packet.Pages.Count; n++)
        {
            var p = packet.Pages[n];
            if (p.Unit.Role == "assistant") body["随后你在气泡里说"] = Line(p);
            else
            {
                AddInput(body, p, n == start ? "紧接着" : "再后来");
                if (HandlingAt(p) is { } later) body["随后程序处理"] = later;
            }
        }
        if (LiveFollows) body["接下去"] = "下一条是眼前的本轮输入。";
        if (!Tried && (InputIndex > 0 || LiveFollows || start < packet.Pages.Count))
            body["范围"] = "只按先后列出，不能据此断定哪句在回应哪件事。";
        if (EarlierAlias != null) body["再往前翻"] = "archive_search ref=before:" + EarlierAlias;
        if (LaterAlias != null) body["再往后翻"] = "archive_search ref=after:" + LaterAlias;
        if (Model != null || RequestedNow != null)
        {
            string past = Model?.Description() ?? "这次旧答没有对上模型记录。";
            string now = RequestedNow == null ? "" : $"现在的交谈选了 {RequestedNow}。";
            body["模型记录"] = past + now;
        }
        return ReviewContext.Serialize(body);
    }
}

internal sealed partial class MemoryStore
{
    internal LogicalMessageReadPacket? HearAgain(DialogueRequest owner, BridgeConfig cfg,
        ContextDiscoverySnapshot? search, ReviewCandidateHandle? handle, CancellationToken token, bool direct = true) =>
        OpenExchange(owner, cfg, search, handle, token, direct, false);

    internal LogicalMessageReadPacket? ReadObservedTurn(DialogueRequest owner, BridgeConfig cfg, CancellationToken token) =>
        OpenExchange(owner, cfg, null, null, token, true, true);

    private LogicalMessageReadPacket? OpenExchange(DialogueRequest owner, BridgeConfig cfg,
        ContextDiscoverySnapshot? search, ReviewCandidateHandle? handle, CancellationToken token, bool direct, bool observedOnly)
    {
        bool programRead = owner.IsAutonomousImpulse;
        string query = owner.ReviewCurrentText;
        if (cfg.ReviewMaxRecords < 2 || !owner.CanHearAgain || !direct && !owner.CanTakeAgain
            || !ExchangeReadAllowed(query, cfg, programRead)) return null;
        GeneratedReplySnapshot? generation = null;
        LogicalMessageReadPacket? packet = null;
        lock (_experienceLock)
        {
            using var mention = BeginMentionRequest(query, !programRead);
            using var native = BeginNativeDialogueRequest(query, !programRead, cfg);
            var catalog = CurrentLogicalMessageCatalog();
            var observation = direct && search == null && handle == null && cfg.InterventionInquiryEnabled && ThreadsEnabled(cfg)
                ? owner.ReadableObservation() : null;
            if (observedOnly && observation == null) return null;
            var denied = SuppressedExperienceIds();
            var list = catalog.Units;
            bool Visible(LogicalDialogueUnit unit) =>
                unit.Members.All(t => IsConversationRecord(t) && IsRequestHistoryRecordAllowed(t, denied));
            var positions = new Dictionary<string,int>(StringComparer.Ordinal);
            if (handle != null || search != null)
                for (int index=0; index<list.Count; ++index) positions[list[index].Key] = index;
            // A reference to an answer must survive the trip through its
            // question. Two attempts can have the same parent and even the
            // same text. A generated attempt needs an exact display receipt.
            IEnumerable<(int Question, int Answer, GeneratedReplySnapshot? Draft, bool PlayerHit)> Candidates()
            {
                if (handle == null && search == null)
                {
                    for (int i = list.Count - 1; i >= 0; --i)
                    {
                        if (list[i] is not { Role: "user", Origin: "user" } input || input.AnchorEventId == owner.UserEventId) continue;
                        yield return (i, i + 1, null, false);
                        // "Latest" must not replace an unanswered or unavailable
                        // turn with a more distant utterance. Private ids are exact.
                        if (!observedOnly) yield break;
                    }
                    yield break;
                }
                string? clue = search is { SearchQuery.Length: > 0 } page
                    && page.Items.Any(item => item.Body.IndexOf(page.SearchQuery, StringComparison.OrdinalIgnoreCase) >= 0)
                    ? page.SearchQuery : null;
                var selected = handle != null
                    ? new[] { (Reference: handle.HistoryRef, Version: handle.VersionFingerprint) }.AsEnumerable()
                    : search!.Items.Select(hit => (hit.Reference, hit.Version));
                foreach (var hit in selected)
                {
                    token.ThrowIfCancellationRequested();
                    GeneratedReplySnapshot? draft = null;
                    LogicalDialogueUnit? chosen;
                    if (hit.Reference.StartsWith("generated/", StringComparison.Ordinal))
                    {
                        draft = GetExactGeneratedReply(hit.Reference.Substring(10), query, cfg);
                        if (draft == null || draft.VersionFingerprint != hit.Version) continue;
                        chosen = catalog.FindByKey(draft.LogicalOwnerKey);
                    }
                    else
                    {
                        chosen = catalog.FindByKey(hit.Reference);
                        if (chosen == null || chosen.VersionFingerprint != hit.Version) continue;
                    }
                    if (chosen == null || !positions.TryGetValue(chosen.Key, out int at)) continue;
                    // Generated text can extend beyond the last displayed bubble.
                    if (clue != null && chosen.Text.IndexOf(clue, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (chosen.Role == "user" && draft == null) yield return (at, at + 1, null, true);
                    else if (chosen.Role == "assistant" && catalog.FindByEvent(chosen.SourceEventId) is {} q
                        && positions.TryGetValue(q.Key, out int start)) yield return (start, at, draft, false);
                }
            }
            foreach (var (i, at, draft, playerHit) in Candidates())
            {
                token.ThrowIfCancellationRequested();
                var q = list[i];
                if (q is not { Role: "user", Origin: "user" } || q.AnchorEventId == owner.UserEventId
                    || q.SessionId.Length == 0 || at <= i) continue;
                bool matched = observation != null && q.SessionId == _sessionId
                    && observation.Input == q.AnchorEventId && observation.InputVersion == q.VersionFingerprint;
                if (observedOnly && !matched) continue;
                if (!Visible(q)) continue;
                // A question remains private. The disposition of a silent turn
                // is independently discoverable, without requiring a question.
                bool privateRead = matched && observation is { HasSpeech: false } && (observedOnly
                    || observation.End == ObservationEnd.Submitted && (at == list.Count || list[at].AnchorEventId == owner.UserEventId));
                var receipt = at == i + 1 && draft == null && (at == list.Count || list[at].Role == "user")
                    ? ReadUnspoken(q, owner, cfg) : null;
                if (privateRead || receipt != null && !observedOnly)
                {
                    if (!direct) return null;
                    var focus = new HeardThen
                    {
                        HasSpeech = false, Handling = privateRead ? observation!.Handling : receipt!.Handling,
                        Conditions = privateRead ? observation!.Conditions?.Brief() : null,
                        SelfQuestion = privateRead ? observation!.Note.Text : null,
                        QuestionPermitted = privateRead ? owner.SelfQuestionStillValid : null
                    };
                    return SequenceAround(owner, cfg, list, i, i, focus, playerHit, Visible, privateRead ? null : receipt);
                }
                if (at >= list.Count) continue;
                // A later answer may be read by name only within the same
                // uninterrupted run of visible answers to this exact input.
                bool paired = true;
                for (int j = i + 1; j <= at; j++)
                {
                    var part = list[j];
                    if (part is not { IsMessage: true, HeadKnown: true, HasGaps: false, Role: "assistant", Origin: "model" }
                        || part.SourceEventId != q.AnchorEventId || part.SessionId != q.SessionId
                        || part.FirstSequence != list[j - 1].LastSequence + 1 || !Visible(part))
                    { paired = false; break; }
                }
                if (!paired) continue;
                var reply = list[at];
                if (observedOnly && reply.RequestId != observation!.Request) return null;
                generation = MatchedDisplay(reply, query, cfg);
                if (draft != null && (generation?.Key != draft.Key || generation.VersionFingerprint != draft.VersionFingerprint)) continue;
                // Keep gestures visible in the archive. Do not submit the
                // program's own gesture label to a model as a player's words.
                if (!direct && HeardThen.Gesture(q)) return null;
                var primary = new HeardThen(generation?.Key ?? "", generation?.VersionFingerprint ?? "",
                    HeardThen.DisplayStatus(generation)) { LaterReply = at > i + 1 };
                if (direct)
                {
                    // Keep the consecutive exchange intact. A distant line
                    // never becomes a preceding or following turn on this page.
                    if (at == i+1 && reply.FirstSequence == q.LastSequence+1 && owner.CanReadOwnReplies
                        && cfg.InterventionInquiryEnabled && Math.Min(cfg.ReviewMaxRecords,owner.RequestConfig.ReviewMaxRecords) >= 3
                        && BubbleTrial.For(owner) == null && !MemorySemantics.SkipAutomaticRecall(query))
                        primary = primary with { Before = WordsBeforeAnswer(reply,generation,catalog)
                            .Where(x => x.Score > 0).OrderByDescending(x => x.Score).FirstOrDefault().Receipt };
                    packet = SequenceAround(owner, cfg, list, i, at, primary, playerHit, Visible);
                    break;
                }
                // Independent retakes keep the old isolation boundary and shape.
                var scene = new List<LogicalDialogueUnit> {q, reply};
                if (at + 1 < list.Count && cfg.ReviewMaxRecords >= 3 && list[at + 1] is { Role:"user", Origin:"user" } next
                    && next.AnchorEventId != owner.UserEventId && next.SessionId == q.SessionId && next.FirstSequence == reply.LastSequence+1 && Visible(next))
                    scene.Add(next);

                packet = LogicalMessagePacket(scene, true, false) with
                {
                    Then = primary,
                    ProgramRead = programRead, Reason = "displayed_exchange"
                };
                break;
            }
        }
        if (packet == null || !cfg.InterventionInquiryEnabled || !owner.RequestConfig.InterventionInquiryEnabled) return packet;
        var sceneRead = packet.Then!;
        // A quiet reading can see the old answer's conditions, not inspect
        // transport logs or start a new generation.
        if (owner.CanInspectInterventions)
        {
            var model = generation == null ? null : ModelReceipt.ForReply(generation,_root,cfg,token);
            sceneRead = sceneRead with { Model = model, RequestedNow = ModelReceipt.Selected(cfg) };
        }
        if (direct)
        {
            var question = ThreadsEnabled(cfg) ? owner.SelfQuestionFor(packet.Pages[sceneRead.InputIndex].Unit, packet.ExchangeReply!.Unit) : null;
            if (observedOnly && question == null) return null;
            sceneRead = sceneRead with
            {
                Conditions = (generation?.ReadMetadata.Conditions ?? question?.Conditions)?.Describe() ?? "这次旧答没有对上当时的引导和翻页记录。",
                SelfQuestion = question?.Note.Text, Handling = question?.Handling,
                QuestionPermitted = question == null ? null : owner.SelfQuestionStillValid
            };
        }
        if (packet.ExchangeReply?.Unit is { } full && RecordedAppend(full) is { } append
            && VerifiedMain(full, append) is { } main)
            sceneRead = sceneRead with { Delivery = "主答共 " + append.MainCount + " 个气泡，随后另有补句显示。"
                + "留问观察和生成记录如有，仅对应主答。无法确定对方是否读过。",
                MainChars = main.Text.Length };
        return packet with { Then = sceneRead };
    }
}
