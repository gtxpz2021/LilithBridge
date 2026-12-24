using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    // The next quiet turn must be able to open personal drafts, even if
    // neither the workbench nor the room is enabled.
    internal bool CanAttachQuietDraft => CanLeaveLine && LineAtStart != null && SupportsPrivateLine
        && SharedTurn == null && CanUseEncounterText && ReviewStore != null
        && RequestConfig.EmbodiedIdleLifeEnabled && RequestConfig.ProactiveEnabled
        && RequestConfig.ProactiveScopedReadEnabled
        && ReviewContextModes.Normalize(RequestConfig.ReviewContextMode) == ReviewContextModes.OnDemand;

    // A folded page needs a later conversation, not a proactive wake-up.
    internal bool CanAttachToTalk => CanWriteFuture && SharedTurn == null && CanReadPreviousConversation
        && ReviewStore != null && (Future == null || Future.Thread.Head.After == "talk");
    internal bool CanAttachTopicDraft => CanAttachToTalk && CanUseEncounterText;
    internal bool CanAttachDraft => CanAttachQuietDraft || CanAttachTopicDraft;
    internal bool IsTalkChoice(string target, string after) => CanAttachToTalk
        && (Future == null ? MemoryStore.IsOccasion(target) && after == "talk" : target == "revise" && after == "");
    internal bool CanAttachTo(string target, string after) => target == "quiet"
        ? CanAttachQuietDraft && after == "" : CanUseEncounterText && IsTalkChoice(target, after);

    internal PrivateLineDependency? ResolveChosenDraft(string handle)
    {
        if (!CanAttachDraft || !HasHeldEdition(handle)) return null;
        try
        {
            using var access = ReviewStore!.ForWorkIn(this);
            return PrivateLinePermission?.Invoke() == false || FuturePermission?.Invoke() == false
                ? null : BindHeldEdition(handle)?.Source;
        }
        catch { return null; }
    }

    internal bool StillHoldsDraft(PrivateLineDependency chosen) =>
        _craftEditions.FirstOrDefault(entry => entry.Value == chosen).Key is { } handle
        && ResolveChosenDraft(handle) == chosen;
}

// Kept only inside a completion transaction; never persisted as character state.
internal enum NativeToolKind { Screen, Review, RejectAll, MethodManage, MethodRead, WorkReference, ExpressionYield, RevisitAction, PresentChoices, ScheduleAmbush, WebForage, StageAct, RoomRead, RoomWrite, RoomPreview, RoomPresent, WorkbenchDelegate, LilithRoom, LeaveLine, EncounterText, InspectInterventions, Code }

// Actual declarations of this single HTTP, never copied into another completion.
internal sealed record NativeToolOffer(bool Screen, bool Review, ReviewProcess? StopTarget,
    ReviewProcess? Budget, bool SelectionAllowed, MethodOffer? Methods = null, bool WorkReference = false,bool Reconsider = false, bool Archive = false,
    bool ExpressionYield = false, ThoughtRevisitTarget[]? RevisitTargets = null,
    bool PresentChoices = false, bool ScheduleAmbush = false, bool WebForage = false, bool StageAct = false,
    bool RoomRead = false, bool RoomWrite = false, bool RoomPreview = false, bool RoomPresent = false, bool WorkbenchDelegate = false,
    bool LilithRoom = false, bool LeaveLine = false, bool RevisitDeclared = false, bool EncounterText = false, bool InspectInterventions = false, bool Code = false)
{
    // A fresh HTTP after a discarded, empty or malformed completion may
    // legitimately have a different reasoning mode than the original turn.
    internal bool ReducedThinking { get; init; }
    internal bool GameCards { get; init; }
}
internal sealed record RejectedToolCall(string Id, string Message, string Reason = "");

internal sealed record PendingNativeCall(NativeToolKind Kind, string Id, JsonElement AssistantMessage,
    ReviewToolArgs? Review = null, string Error = "",
    IReadOnlyList<RejectedToolCall>? RejectedExtras = null, ReviewProcess? DeclaredStopTarget = null,
    MethodAction? Method = null, MethodOffer? MethodSnapshot = null, string WorkQuery = "", ExpressionYieldArgs? Expression = null, ThoughtRevisitChoice? Revisit = null,
    LilithChoicePlan? ChoicePlan = null, int AmbushDelaySeconds = 0, string AmbushNote = "",
    WebForageArgs? WebForage = null, StageActArgs? StageAct = null,
    string RoomPath = "", string RoomContent = "", string RoomTitle = "", int RoomWidth = 380, int RoomHeight = 320,
    WorkbenchDelegateArgs? Workbench = null, LilithRoomToolArgs? RoomTool = null, SessionState.PrivateLine? Line = null,
    EncounterTextToolArgs? EncounterText = null, InterventionToolArgs? Intervention = null, CellCall? Code = null,
    PendingNativeCall[]? Alongside = null);

internal sealed partial class DeepSeekClient
{
    internal Task<string> ExecuteWebForageAsync(BridgeConfig config, WebForageArgs args, CancellationToken token) =>
        DeepSeekWebForage.ExecuteAsync(_http, config, args, token);

    private const string LeaveLineName = "leave_for_later";
    // A provider can emit a function-shaped block into ordinary content
    // (including a malformed opening quote). It is neither a call nor speech.
    // Never interpret its arguments. A user quoting the literal syntax retains
    // the ability to read it aloud, without executing anything.
    private static bool SimulatesPrivateLine(string text, string? player)
    {
        if (text.IndexOf('<') < 0 && text.IndexOf('{') < 0) return false;
        string check = StripJsonFences(text).Trim();
        if (check.Length > 0 && player?.Contains(check, StringComparison.Ordinal) == true && LooksLikeReadAloudRequest(player))
            return false;
        if (check.StartsWith('{'))
        {
            try
            {
                using var parsed = JsonDocument.Parse(check);
                var root = parsed.RootElement;
                if (root.TryGetProperty("text", out var field) && field.ValueKind == JsonValueKind.String)
                    check = field.GetString() ?? "";
                else if (root.TryGetProperty("tool_calls", out _)
                    || root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                        && name.GetString() is LeaveLineName or EncounterTextTool.ToolName or ReviewContext.ToolName or LilithCode.Name or LilithRoomTool.ToolName or GameCardTool.Name
                        && root.TryGetProperty("arguments", out _)) return true;
            }
            catch (JsonException) { }
        }
        if (check.Length > 0 && player?.Contains(check, StringComparison.Ordinal) == true && LooksLikeReadAloudRequest(player))
            return false;
        // Some final replies contain provider framing verbatim after a
        // failed tool attempt. It is never executable, including on a retry.
        const StringComparison ignore = StringComparison.OrdinalIgnoreCase;
        if (check.IndexOf('<') >= 0 && (check.IndexOf("DSML", ignore) >= 0
            || check.IndexOf("tool_call", ignore) >= 0 || check.IndexOf("function=", ignore) >= 0
            || check.IndexOf("invoke", ignore) >= 0 || check.IndexOf("tool▁", ignore) >= 0)
            && System.Text.RegularExpressions.Regex.IsMatch(check,
                @"</?(?:[｜|]{1,2}DSML[｜|]{1,2}\s+(?:function_calls|calls|invoke|parameter)\b|[｜|]tool▁calls?▁(?:begin|end)[｜|]>|tool_call(?:s)?\s*>|function=(?:leave_for_later|encounter_text|review_context|lilith_code|lilith_room|game_cards)\b|invoke\s+name=[""'](?:leave_for_later|encounter_text|review_context|lilith_code|lilith_room|game_cards)[""'])",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            return true;
        // Some models put an entire private draft in a pseudo-XML block
        // after a sentence of ordinary speech. Request a clean retry, never
        // dispatch or display that payload. A bare name in prose is fine.
        if (check.IndexOf('<') >= 0 && System.Text.RegularExpressions.Regex.IsMatch(check,
            @"</?(?:encounter_text|review_context|lilith_code|lilith_room|game_cards|inspect_system_interventions|capture_current_screen|revisit_thought|present_choices|web_forage|stage_act|schedule_ambush)(?:[""'\s>]|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            return true;
        int direct = check.IndexOf("<" + LeaveLineName, ignore);
        if (direct >= 0)
        {
            int end = direct + 1 + LeaveLineName.Length;
            if (end == check.Length || check[end] is '"' or '\'' || char.IsWhiteSpace(check[end])) return true;
            if (check[end] == '>' && (check.IndexOf("</" + LeaveLineName, end, ignore) >= 0
                || check.IndexOf("<parameter", end, ignore) >= 0
                || check.IndexOf("<when", end, ignore) >= 0 || check.IndexOf("<text", end, ignore) >= 0))
                return true;
        }
        if (check.IndexOf(LeaveLineName, ignore) < 0) return false;
        return check.IndexOf("<function=" + LeaveLineName, ignore) >= 0
            || check.IndexOf("<tool_call>", ignore) >= 0 || check.IndexOf("invoke name=\"" + LeaveLineName, ignore) >= 0
            || check.IndexOf("</" + LeaveLineName, ignore) >= 0 && check.IndexOf("parameter", ignore) >= 0;
    }

    private static object LeaveLineTool(DialogueRequest request)
    {
        bool slot = request.LineAtStart != null;
        bool allowQuiet = slot && request.RequestConfig.EmbodiedIdleLifeEnabled;
        bool canAttach = request.CanAttachDraft;
        bool future = request.CanWriteFuture;
        bool defer = future && request.CanDeferQuiet;
        bool ask = request.ExploredReply && request.CanAskAfterReply;
        var properties = new Dictionary<string, object>
        {
            ["when"] = new { type = "string", @enum = allowQuiet ? new[] { "next_exchange", "quiet" } : new[] { "next_exchange" } },
            ["text"] = new { type = "string", maxLength = 240 }
        };
        if (future)
            properties["when"] = new { type = "string", maxLength = 112,
                description = (ask ? "答完下一句再翻问题填 after_reply，只配 text" + (request.SawEveryday ? " 和可选的 without" : "") + "，不填 after。" : "")
                    + (slot ? "下次交谈" + (ask ? "前就提醒" : "") + "填 next_exchange。" : "")
                    + (allowQuiet ? "独处时再看填 quiet。只有 quiet 能配 after_minutes。" : "")
                    + (defer ? "想等对方说到某件事，就用自己的话写下那个话题。这样收起当前提醒，不再计时。"
                        : request.Future == null ? "想等某个话题或场合再遇见它，可用自己的话描述。" : "") };
        if (defer)
            properties["after"] = new { type = "string", @enum = new[] { "talk" },
                description = "只用于具体话题，省略也是等对方谈起。不要同时填写分钟数。" };
        else if (future && request.Future==null && request.CanReadPreviousConversation)
            properties["after"]=new { type="string", @enum=request.RequestConfig.EmbodiedRoomTrialEnabled ? new[]{"try","talk","card"} : new[]{"try","talk"},
                description="仅限 when 写具体话题。想换个做法试一次，选 try。碰上时提醒一次，过后翻 my_pages 能看你怎么接的、对方下一句说了什么。想先藏住猜想，等对方真谈起再拆用 talk，等你翻到后来收下的游戏信笺再拆用 card。" };
        if (allowQuiet)
            properties["after_minutes"] = new { type = "integer", minimum = 1,
                description = "仅 when=quiet 可选。至少等几分钟，仍须游戏运行且有空。"
                    + (request.IsAutonomousImpulse ? "独处时续留不填，通常要等对方再次开口。" : "") };
        if (ask && request.SawEveryday)
            properties["without"] = new { type = "string", @enum = new[] { DialogueRequest.EverydayId },
                description = "仅 when=after_reply 可选。暂时搁下刚查过的日常提醒一次。不填照旧。" };
        if (canAttach && request.HeldEditionKeys is { Length: > 0 } held)
            properties["draft_ref"] = new { type = "string", @enum = held,
                description = (request.CanAttachQuietDraft ? "quiet 可选。" : "")
                    + (request.CanAttachTopicDraft ? (request.Future == null ? "写具体话题并填 after=talk 可选。" : "revise 可重选。") : "")
                    + "用本轮的 draft_ref 留下这一版的入口，不自动沿用。" };
        if (request.CanAttachReading && request.CanCompute && request.TrialReadings.Count > 0)
            properties["reading_ref"] = new { type = "string", @enum = request.TrialReadings.Keys.ToArray(),
                description = (request.Future == null ? "具体话题配 after=talk，碰到时可自己翻开。" : "用于 revise。")
                    + (request.Future == null && request.TrialReadings.Values.Any(r => request.CanTryReading(r.Reading))
                        ? "读过 #seen 而没夹稿的程序也可选 after=try，到时提醒一次，材料另选。" : "")
                    + "可选。用过存稿会带上那一版，不用另填 draft_ref。以后由你决定是否运行。" };
        return new
        {
            type = "function",
            function = new
            {
                name = LeaveLineName,
                description = "给自己留一句话，玩家收不到。本轮正常结束才留下。"
                    + (future ? request.Future == null
                        ? "可以等到合适的场合再想。"
                        : request.Future.Via == "try_once" || request.Future.Via == "try_back" && request.Future.NextWord.Length == 0
                        ? "眼前这页只提醒一次，想收起来可用 shelve。"
                        : request.Future.Via == "try_back"
                        ? "看过接下来的话，还想试一次，when 可以写另一个想试的场合。想在原来的场合试就填 revise。也可以用 shelve 收起来，或由它去。"
                        : "眼前这页私稿，when 填 revise 可改写，填 shelve 可收起来。用自己的话写下此刻的想法，不动也行。"
                        : "")
                    + (!future && slot ? "下次交谈填 next_exchange" + (allowQuiet ? "，独处填 quiet" : "") + "。" : "")
                    + (canAttach ? "想夹一版稿，先单独读或写稿，拿到 draft_ref 后再留话。" : "")
                    + (ask ? "when=after_reply 的问题仅在本次游戏里保留，答后可主动翻看。" : ""),
                parameters = new { type = "object", additionalProperties = false, required = new[] { "when", "text" }, properties }
            }
        };
    }

    private static SessionState.PrivateLine? ParsePrivateLine(string raw, DialogueRequest request)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || root.EnumerateObject().Any(p => p.Name is not ("when" or "text" or "after_minutes" or "after" or "draft_ref" or "reading_ref" or "without"))
                || root.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1)
                || !root.TryGetProperty("when", out var when) || when.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("text", out var content) || content.ValueKind != JsonValueKind.String)
                return null;
            var target = (when.GetString() ?? "").Trim();
            if (target == DialogueRequest.AfterReply)
            {
                if (!request.CanAskAfterReply || root.EnumerateObject().Any(p => p.Name is not ("when" or "text" or "without")))
                    return null;
                bool omit = root.TryGetProperty("without", out var option);
                if (omit && (!request.SawEveryday || option.ValueKind != JsonValueKind.String
                    || option.GetString() != DialogueRequest.EverydayId)) return null;
                string question = (content.GetString() ?? "").Trim();
                return question.Length is > 0 and <= 240 && !question.Any(char.IsControl)
                    ? new SessionState.PrivateLine(question, DateTimeOffset.UtcNow, target, request.UserEventId)
                        { WithoutEveryday = omit } : null;
            }
            if (root.TryGetProperty("without", out _)) return null;
            bool defer = request.CanDeferQuiet && MemoryStore.IsOccasion(target);
            if (target is "quiet" or "next_exchange")
            {
                if (request.LineAtStart == null || target == "quiet" && !request.RequestConfig.EmbodiedIdleLifeEnabled)
                    return null;
            }
            else if (!request.CanWriteFuture || (request.Future == null ? !MemoryStore.IsOccasion(target)
                : target is not ("revise" or "shelve") && !(request.CanMoveTry && MemoryStore.IsOccasion(target)))) return null;
            string line = (content.GetString() ?? "").Trim();
            if (line.Length is < 1 or > 240 || line.Any(char.IsControl)) return null;
            var now = DateTimeOffset.UtcNow;
            DateTimeOffset? due = null;
            if (root.TryGetProperty("after_minutes", out var delay))
            {
                if (target != "quiet" || delay.ValueKind != JsonValueKind.Number || !delay.TryGetInt32(out int minutes)
                    || minutes < 1) return null;
                due = now.AddMinutes(minutes);
            }
            string after="";
            if(root.TryGetProperty("after",out var field))
            {
                if (field.ValueKind!=JsonValueKind.String || !request.CanWriteFuture || !request.CanReadPreviousConversation
                    || !MemoryStore.IsOccasion(target) || request.Future!=null || field.GetString() is not ("try" or "talk" or "card")) return null;
                after=field.GetString()!;
                if(after=="card" && !request.RequestConfig.EmbodiedRoomTrialEnabled)return null;
            }
            if (defer)
            {
                if (after is not ("" or "talk")) return null;
                after = "talk";
            }
            PrivateLineDependency? chosen = null;
            KeptReading? reading = null;
            if (root.TryGetProperty("draft_ref", out var reference))
            {
                if (!request.CanAttachTo(target, after) || reference.ValueKind != JsonValueKind.String
                    || (chosen = request.ResolveChosenDraft(reference.GetString()!)) == null) return null;
            }
            if (root.TryGetProperty("reading_ref", out var trial))
            {
                if (!request.CanCompute || trial.ValueKind != JsonValueKind.String
                    || !request.TrialReadings.TryGetValue(trial.GetString()!, out var pair)
                    || !request.IsReadingChoice(target, after, pair.Reading)
                    || pair.Draft != null && (chosen != null && pair.Draft != chosen || !request.CanUseEncounterText)) return null;
                chosen ??= pair.Draft;
                reading = pair.Reading;
            }
            return new SessionState.PrivateLine(line, now, target, request.UserEventId ?? "")
                { NotBeforeUtc = due, AfterEvidence = after, ChosenDraft = chosen, ChosenReading = reading };
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static string StagePrivateLine(DialogueRequest request, MemoryStore? memoryOwner,
        SessionState.PrivateLine? line, string roomRoot)
    {
        static string Refuse(string reason) => ReviewContext.Serialize(new { status = "not_executed", reason });
        if (line == null || !request.CanLeaveLine)
        {
            request.ReplacementDeclined = true;
            if (line == null && request.CanAskAfterReply && request.ExploredReply)
                return ReviewContext.Serialize(new { status = "not_executed", reason = "invalid_line_or_draft_ref",
                    meaning = "未留下。next_exchange 会在答前提醒。答完下一句再翻问题，用 when=after_reply 和 text，可另填已查过的 without。两者都不配 after。" });
            // Never turn a free-form occasion into a timer, or attach a page by inference.
            if (line == null && request.CanLeaveLine && request.LineAtStart != null && request.RequestConfig.EmbodiedIdleLifeEnabled)
                return ReviewContext.Serialize(new { status = "not_executed", reason = "invalid_line_or_draft_ref",
                    meaning = "未留下这句话。独处须填 when=quiet，才可加 after_minutes。场合描述不计时。"
                        + (request.CanAttachDraft && request.HeldEditionKeys.Length > 0
                            ? "若想夹稿，另填本轮返回的 draft_ref。" : "") });
            return Refuse(line == null ? "invalid_line_or_draft_ref" : "line_unavailable");
        }

        // A source or its permissions can change during the refresh between
        // parsing the response and executing the tool.
        bool defer = MemoryStore.IsOccasion(line.When) && request.CanDeferQuiet && line.AfterEvidence == "talk";
        if (line.ChosenReading is { } method && (!request.IsReadingChoice(line.When, line.AfterEvidence, method)
            || !ReferenceEquals(request.ReviewStore, memoryOwner) || !request.CanKeepTrial(line.ChosenDraft, method)))
        {
            request.ReplacementDeclined = true;
            return Refuse("reading_unavailable");
        }
        if (line.ChosenDraft is { } chosen && (!request.CanAttachTo(line.When, line.AfterEvidence)
            || !ReferenceEquals(request.ReviewStore, memoryOwner)
            || line.ChosenReading == null && !request.StillHoldsDraft(chosen)))
        {
            request.ReplacementDeclined = true;
            return Refuse("draft_edition_unavailable");
        }
        if (line.When == DialogueRequest.AfterReply && (!request.CanAskAfterReply
            || !ReferenceEquals(request.ReviewStore, memoryOwner) || line.WithoutEveryday && !request.SawEveryday))
        {
            request.ReplacementDeclined = true;
            return Refuse("question_unavailable");
        }
        string writing = MemoryStore.IsOccasion(line.When) ? line.When + " " + line.Text : line.Text;
        var deps = PrivateLineSourceGuard.CaptureDependencies(request, memoryOwner, writing, roomRoot, line.ChosenDraft);
        if (deps == null)
        {
            request.ReplacementDeclined = true;
            return Refuse("draft_sources_incomplete_too_many_or_changed");
        }
        if (MemoryStore.IsNewThread(line) && !request.HasBasisForFuture(line, deps))
        {
            request.ReplacementDeclined = true;
            return Refuse("未写入。缺少本轮实际接触的新材料。");
        }
        request.StagedLine = line with { Dependencies = deps };
        request.ReplacementDeclined = false;
        if (line.When == DialogueRequest.AfterReply)
            return ReviewContext.Serialize(new { status = "pending_turn_completion", when = line.When,
                without = line.WithoutEveryday ? DialogueRequest.EverydayId : null,
                meaning = "这轮正常说完才留下。下一回普通交谈不会带入问题。答过以后再用 back_then 自己看，不会自动复盘。仅在本次游戏里保留。" });
        if (line.ChosenReading != null && (line.AfterEvidence == "try" || request.Future?.Thread.Head.TryOnce == true))
            return ReviewContext.Serialize(new { status = "pending_turn_completion", when = line.When,
                after = "try", reading_linked = true, meaning = "正常结束后留下。碰上时只提醒一次，材料到时再选，程序不会自动运行。" });
        if (defer || line.ChosenReading != null || line.ChosenDraft != null && line.When != "quiet")
            return ReviewContext.Serialize(new { status = "pending_turn_completion", when = line.When,
                after = "talk", draft_linked = line.ChosenDraft != null, reading_linked = line.ChosenReading != null,
                meaning = (defer ? "正常结束后收起这次独处提醒。" : "")
                    + "等对方说到相近的话题时，可自己翻开。不会自动运行程序、发话或弹出选项。" });
        if (line.ChosenDraft != null)
            return ReviewContext.Serialize(new { status = "pending_turn_completion", when = line.When,
                draft_linked = true, no_earlier_than = line.NotBeforeUtc?.ToLocalTime().ToString("O") });
        return ReviewContext.Serialize(new { status = "pending_turn_completion", when = line.When,
            after = line.AfterEvidence.Length > 0 ? line.AfterEvidence : null,
            no_earlier_than = line.NotBeforeUtc?.ToLocalTime().ToString("O") });
    }

    internal const string ScreenToolName = "capture_current_screen";
    internal const string PresentChoicesToolName = "present_choices";
    internal const string ScheduleAmbushToolName = "schedule_ambush";
    internal const string RoomReadToolName = "room_read";
    internal const string RoomWriteToolName = "room_write";
    internal const string RoomPreviewToolName = "room_preview";
    internal const string RoomPresentToolName = "room_present";

    private static object RoomReadToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = RoomReadToolName,
            description = "查看你的沙盒小房间 LilithRoom/ 里的文件列表（不传 path）或读取某个文件的正文/改动（支持 creations/、clippings/、notes/、drafts/ 下的相对路径）。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "可选，相对路径；留空则列出房间内所有文件" }
                },
                additionalProperties = false
            }
        }
    };

    private static object RoomWriteToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = RoomWriteToolName,
            description = "在你的沙盒小房间 LilithRoom/ 内创建或修改自包含小创作（支持 .html/.svg/.css/.js/.md/.txt/.json/.canvas，单文件<=256KB；HTML里可用 window.lilithStage.emit(event, detail) 回传玩家互动，严禁引用外部CDN网址）。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "相对路径，如 creations/toy.html 或 notes/idea.md" },
                    content = new { type = "string", description = "完整文件正文" }
                },
                required = new[] { "path", "content" },
                additionalProperties = false
            }
        }
    };

    private static object RoomPreviewToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = RoomPreviewToolName,
            description = "在进程外断网沙盒浏览器中无窗口离屏渲染自检 LilithRoom 里的 .html/.svg，返回 JS 运行报错与渲染预览图，方便你先看有没有做歪再端出来。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "相对路径，如 creations/toy.html 或 drafts/proto.html" }
                },
                required = new[] { "path" },
                additionalProperties = false
            }
        }
    };

    private static object RoomPresentToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = RoomPresentToolName,
            description = "把你在 LilithRoom/ 做好的单文件 .html/.svg 小玩具放到桌角断网微舞台浮窗给玩家把玩（不抢焦点、可随时关掉，并返回 JS 报错与渲染缩略图）。drafts/ 中的外部草稿须先 room_read 或 room_preview 过目。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "相对路径，如 creations/clock.html" },
                    title = new { type = "string", description = "可选，浮窗小标题（<=32字）" },
                    width = new { type = "integer", description = "可选，宽度 240..560（默认 380）" },
                    height = new { type = "integer", description = "可选，高度 180..480（默认 320）" }
                },
                required = new[] { "path" },
                additionalProperties = false
            }
        }
    };

    private static object PresentChoicesToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = PresentChoicesToolName,
            description = "偶尔想请对方在桌面点选 2~3 项时使用。即使台词留空，也会尝试向对方弹窗。最多 1 项带恶作剧（strike_rewrite 悬停划掉改字，或 strike_block 悬停划掉变灰）。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    prompt_hint = new { type = "string", description = "可选，仅供本轮构思，不会自动说出口（≤60字）" },
                    choices = new
                    {
                        type = "array",
                        minItems = 2,
                        maxItems = 3,
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                label = new { type = "string", description = "选项文字（1~28字）" },
                                trick = new { type = "string", @enum = new[] { "none", "strike_rewrite", "strike_block" } },
                                rewrite_label = new { type = "string", description = "仅当 trick=strike_rewrite 时必填（1~28字）" }
                            },
                            required = new[] { "label" },
                            additionalProperties = false
                        }
                    }
                },
                required = new[] { "choices" },
                additionalProperties = false
            }
        }
    };

    private static object ScheduleAmbushToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = ScheduleAmbushToolName,
            description = "给自己埋一个几分钟后的单槽短延时小伏笔（90~600秒）：若这段时间玩家一直没再开口，到点时会把你留给自己的念头递回来让你决定要不要逗他一下或静默略过；只要玩家中途开口或互动，旧伏笔自动焚毁。严禁用来催促玩家回复。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    delay_seconds = new { type = "integer", description = "延时秒数（夹紧在 90..600）" },
                    note_to_self = new { type = "string", description = "留给几分钟后自己的私密小念头（1~80字）" }
                },
                required = new[] { "delay_seconds", "note_to_self" },
                additionalProperties = false
            }
        }
    };

    private static object ScreenToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = ScreenToolName,
            description = "仅在玩家明确让你看当前桌面、窗口、相册或图片（或回答客观视觉问题确需当前屏幕画面）时调用；"
                + "若玩家的话是顺承前几轮对话作抽象比喻、引用作品台词或哲理感慨（如感叹时代、处境的“这是……”），"
                + "直接顺着对话脉络回应，不要调用此工具。玩家要求不看时不调用，不读取未显示文件、不使用摄像头；每轮最多一次。"
                + "返回取图时间和图片或失败状态后继续回答原问题。",
            parameters = new { type = "object", properties = new { }, additionalProperties = false }
        }
    };

    // Only independent observations can share the same advertised offer.
    // Every additional call id still gets its own result.
    private static object[] NativeToolDefinitions(DialogueRequest request, out NativeToolOffer offer)
    {
        var tools = new List<object>();
        bool autonomous = request.IsAutonomousImpulse;
        if (request.SharedTurn?.PlayTurn == true)
        {
            // There is one active game, its own source and a return path.
            // No need to advertise the rest of the desk on each move.
            bool active = request.UnifiedRoomHandler != null && !request.RoomBudgetSpent && LilithRoomTool.AllowedForTurn(request, "shared");
            offer = new NativeToolOffer(false,false,null,null,active && request.CanChooseNativeTool,LilithRoom:active);
            return active ? new object[] { LilithRoomTool.DefinitionForTurn(request) } : Array.Empty<object>();
        }
        // For this single blind move the book is open on the question
        // side. Turning it over or folding it restores the rest of the desk.
        if(request.AtOldTurn!=null && request.UnifiedRoomHandler!=null && !request.RoomBudgetSpent && request.AtGameShelf)
        {
            offer=new NativeToolOffer(false,false,null,null,request.CanChooseNativeTool){GameCards=true};
            return new[]{ GameCardTool.Menu(request) };
        }
        // Preserve independently available actions when an object changes
        // hands. Review reads retain their own (unextended) HTTP allowance.
        bool screenDeclared = !autonomous && request.ScreenshotNative && request.ScreenToolDeclared;
        bool screen = screenDeclared && request.CanRequestScreen;
        bool scopedProactiveRead = request.ScopedParticipationRead;
        bool review = (!autonomous || scopedProactiveRead) && request.ReviewToolEnabled;
        bool newReviewRead = review && request.CanStartReviewRead;
        var stop = autonomous || request.ReviewStore == null || request.IsCancelled ? null
            : request.ReviewHandoff?.Cancellable(request, request.ReviewStore);
        // Keep capture_current_screen statically declared across tool hops so DeepSeek KV-cache prefix stays intact!
        if (screenDeclared) tools.Add(ScreenToolDefinition());
        bool workReference = !autonomous && request.StoryToolEnabled;
        if (workReference) tools.Add(WorkReferenceToolDefinition(request));
        string retainedResult = review ? request.ReviewResultOperationId : "";
        bool receiptOnly = review && request.MayOfferPreviousReply && request.CanChooseNativeTool;
        var located = review && !newReviewRead && !receiptOnly && request.CanChooseNativeTool
            ? request.ReadingLocators() : Array.Empty<string>();
        bool offerReview = review && (newReviewRead || receiptOnly || located.Length > 0 || retainedResult.Length > 0 || stop != null);
        if (located.Length > 0)
            tools.Add(ReviewContext.OpenLocatedThought(request.RequestConfig.ReviewContextSlimSchema, located,
                retainedResult.Length > 0 ? retainedResult : stop?.Id ?? "", stop == null));
        else if (offerReview)
            tools.Add(request.RequestConfig.ReviewContextSlimSchema
                ? ReviewContext.ToolDefinitionSlim(retainedResult.Length > 0 ? retainedResult : stop?.Id ?? "",
                    completedResultOnly: retainedResult.Length > 0 && stop == null, allowNewReads: newReviewRead,
                    allowArchive: request.ReviewStore?.HasLegacyArchive == true, previousConversation: request.CanReadPreviousConversation,
                    draftConversation: request.CanReadDraftConversation, receiptOnly: receiptOnly, privatePages: request.CanSeekFuture, trail: request.CanReadTrail, hearAgain: request.CanHearAgain,
                    anotherTake: request.CanTakeAgain && request.CanStartReviewReconsider, plainTake: request.CanTakePlain, ownReplies: request.CanReadOwnReplies)
                : ReviewContext.ToolDefinition(retainedResult.Length > 0 ? retainedResult : stop?.Id ?? "",
                    completedResultOnly: retainedResult.Length > 0 && stop == null, allowNewReads: newReviewRead,
                    allowReconsider: !autonomous && request.CanStartReviewReconsider, allowArchive: request.ReviewStore?.HasLegacyArchive == true, receiptOnly: receiptOnly));
        else if (stop != null) tools.Add(ReviewContext.StopToolDefinition(stop.Id));
        if (!autonomous && request.MethodHttpOffer != null) { tools.Add(MethodToolDefinition(true)); tools.Add(MethodToolDefinition(false)); }
        bool expressionYield = request.RequestConfig.ExpressionYieldToolEnabled
            && request.WorkPrototype?.CanYield == true && request.CanChooseNativeTool;
        if (expressionYield) tools.Add(ExpressionYieldToolDefinition());
        var revisitTargets = !request.RequestConfig.RevisitThoughtToolEnabled
            ? Array.Empty<ThoughtRevisitTarget>() : request.RevisitActionOffer();
        bool staticRevisitTool = autonomous ? revisitTargets.Length > 0 : request.RequestConfig.RevisitThoughtToolEnabled
            && (revisitTargets.Length > 0
                || (request.RevisitAction != null && !request.RevisitAttempt.Used
                    && !request.IsCancelled && request.RequestConfig.ReflectionEnabled && request.CanChooseNativeTool));
        if (staticRevisitTool) tools.Add(autonomous ? QuietRevisitTool(request) : RevisitActionToolDefinition());
        // Deterministic, static schema ordering for KV-cache prefix stability (Invariant 2).
        bool presentChoices = request.PresentChoicesHandler != null && !request.IsCancelled;
        if (presentChoices) tools.Add(PresentChoicesToolDefinition());
        bool scheduleAmbush = !autonomous && request.ScheduleAmbushHandler != null && !request.IsCancelled;
        if (scheduleAmbush) tools.Add(ScheduleAmbushToolDefinition());
        bool webForage = request.WebForageHandler != null && !request.IsCancelled && request.WebForageCallsThisTurn < 2;
        if (webForage) tools.Add(DeepSeekWebForage.ToolDefinition());
        bool stageAct = request.StageActHandler != null && !request.IsCancelled;
        if (stageAct) tools.Add(SpatialStageDirector.ToolDefinition());
        bool lilithRoom = request.UnifiedRoomHandler != null && !request.IsCancelled && !request.RoomBudgetSpent
            && (request.SharedTurn == null || LilithRoomTool.AllowedForTurn(request, "shared"));
        bool gameCards=lilithRoom && request.AtGameShelf;
        if(gameCards) tools.Add(GameCardTool.Menu(request));
        if (lilithRoom) tools.Add(LilithRoomTool.DefinitionForTurn(request));
        if (request.CanCompute) tools.Add(LilithCode.Definition(request));
        bool roomRead = request.UnifiedRoomHandler == null && request.RoomReadHandler != null && !request.IsCancelled && !request.RoomBudgetSpent;
        if (roomRead) tools.Add(RoomReadToolDefinition());
        bool roomWrite = request.UnifiedRoomHandler == null && request.RoomWriteHandler != null && !request.IsCancelled && !request.RoomBudgetSpent;
        if (roomWrite) tools.Add(RoomWriteToolDefinition());
        bool roomPreview = request.UnifiedRoomHandler == null && request.RoomPreviewHandler != null && !request.IsCancelled && !request.RoomBudgetSpent;
        if (roomPreview) tools.Add(RoomPreviewToolDefinition());
        bool roomPresent = request.UnifiedRoomHandler == null && request.RoomPresentHandler != null && !request.IsCancelled && !request.RoomBudgetSpent;
        if (roomPresent) tools.Add(RoomPresentToolDefinition());
        bool workbench = request.UnifiedRoomHandler == null && request.WorkbenchDelegateHandler != null && !request.IsCancelled && !request.RoomBudgetSpent;
        if (workbench) tools.Add(WorkbenchExoskeletonClient.ToolDefinition());
        bool leaveLine = request.CanLeaveLine;
        if (leaveLine) tools.Add(LeaveLineTool(request));
        bool encounterText = request.CanUseEncounterText;
        if (encounterText) tools.Add(EncounterTextTool.DefinitionForTurn(request));
        bool inspectInterventions = request.CanInspectInterventions || request.OfferWordCheck;
        if (inspectInterventions) tools.Add(autonomous ? SystemInterventionInspector.ReadOnlyWordsTool()
            : SystemInterventionInspector.ToolDefinition());
        offer = new NativeToolOffer(screen, offerReview, stop, request.ReviewBudget, request.CanChooseNativeTool, autonomous ? null : request.MethodHttpOffer, workReference, Reconsider: !autonomous && review && request.CanStartReviewReconsider, Archive: newReviewRead && request.ReviewStore?.HasLegacyArchive == true, ExpressionYield: expressionYield, RevisitTargets: revisitTargets, PresentChoices: presentChoices, ScheduleAmbush: scheduleAmbush, WebForage: webForage, StageAct: stageAct, RoomRead: roomRead, RoomWrite: roomWrite, RoomPreview: roomPreview, RoomPresent: roomPresent, WorkbenchDelegate: workbench, LilithRoom: lilithRoom, LeaveLine: leaveLine, RevisitDeclared: staticRevisitTool, EncounterText: encounterText, InspectInterventions: inspectInterventions, Code: request.CanCompute) {GameCards=gameCards};
        return tools.ToArray();
    }

    private static bool ReviewDeadlineReached(ReviewProcess? process) => process != null
        && (process.State == "expired" || DateTimeOffset.UtcNow >= process.Deadline);

    private static bool RejectExpiredExecution(ApiResult envelope, JsonElement calls, JsonElement message)
    {
        if (!ReviewDeadlineReached(envelope.NativeToolOffer?.Budget)) return false;
        // Close the original process only; request source/audit footprints remain
        // intact and still undergo the normal outbound and delivery F1 checks.
        envelope.NativeToolOffer!.Budget!.Stop("expired");
        var rejects = new List<RejectedToolCall>();
        foreach (JsonElement call in calls.EnumerateArray())
            rejects.Add(new RejectedToolCall(call.GetProperty("id").GetString()!,
                "The original review deadline ended before execution", "operation_expired"));
        envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.RejectAll,
            rejects[0].Id, message.Clone(), RejectedExtras: rejects);
        envelope.Response.Outcome = "accepted_tool_call_not_executed";
        return true;
    }

    private static string ReviewErrorStatus(string error) =>
        error.StartsWith("limit:", StringComparison.Ordinal) ? "limit_reached" : "invalid_arguments";

    private static string ReviewErrorReason(string error)
    {
        int separator = error.IndexOf(':');
        return separator < 0 ? error : error[(separator + 1)..];
    }

    private static bool ParseReviewArguments(string json, out ReviewToolArgs? args, out string error)
        => ParseReviewArguments(json, null, out args, out error);

    private static bool ParseReviewArguments(string json, DialogueRequest? request, out ReviewToolArgs? args, out string error)
    {
        args = null;
        error = "";
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException) { error = "arguments were not valid JSON"; return false; }
        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "arguments must be an object"; return false; }
            string questionText="";
            if(root.TryGetProperty("question",out JsonElement question))
            {if(question.ValueKind!=JsonValueKind.String){error="question must be a string";return false;}questionText=MemoryStore.Clean(question.GetString());}
            if (questionText.Length > ReviewContext.MaxQuestionChars)
                questionText = questionText[..ReviewContext.MaxQuestionChars];

            if (!root.TryGetProperty("mode", out _) && root.TryGetProperty("scope", out JsonElement slimScope))
                return TryParseSlimReviewArguments(root, slimScope, questionText, request, out args, out error);


            string mode = "read";
            if (root.TryGetProperty("mode", out JsonElement modeValue))
            {
                if (modeValue.ValueKind != JsonValueKind.String) { error = "mode must be a string"; return false; }
                mode = (modeValue.GetString() ?? "").Trim().ToLowerInvariant();
                if (mode is not ("read" or "discover" or "message" or "history" or "artifact" or "revisit" or "thought" or "paper" or "archive" or "reconsider" or "take" or "status" or "stop")) { error = "mode must be read, discover, message, history, artifact, revisit, thought, paper, archive, reconsider, take, status or stop"; return false; }
            }

            if(mode is "read" or "discover" or "message" or "history" or "artifact" or "revisit" or "thought" or "paper" or "archive" or "reconsider" && questionText.Length==0){error="question is required";return false;}
            string query = "";
            if (root.TryGetProperty("query", out JsonElement queryValue) && queryValue.ValueKind == JsonValueKind.String)
            {
                query = MemoryStore.Clean(queryValue.GetString());
                if (query.Length > ReviewContext.MaxQueryChars) query = query[..ReviewContext.MaxQueryChars];
            }

            var refs = new List<string>();
            if (root.TryGetProperty("source_refs", out JsonElement refsValue))
            {
                if (refsValue.ValueKind != JsonValueKind.Array) { error = "source_refs must be an array"; return false; }
                foreach (JsonElement item in refsValue.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) { error = "source_refs must contain strings"; return false; }
                    string reference = (item.GetString() ?? "").Trim();
                    if (reference.Length == 0 || reference.Length > 35) { error = "source_refs entry invalid"; return false; }
                    if (refs.Count >= ReviewContext.MaxRefs) { error = "too many source_refs"; return false; }
                    if (!refs.Contains(reference)) refs.Add(reference);
                }
            }

            bool includePrior = false;
            if (root.TryGetProperty("include_prior_thought", out JsonElement priorValue))
            {
                if (priorValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                { error = "include_prior_thought must be boolean"; return false; }
                includePrior = priorValue.GetBoolean();
            }

            int offset = 0;
            if (root.TryGetProperty("offset", out JsonElement offsetValue))
            {
                if (offsetValue.ValueKind != JsonValueKind.Number || !offsetValue.TryGetInt32(out offset)
                    || offset < 0 || (mode is not ("history" or "artifact" or "revisit" or "thought" or "paper")&&offset > ReviewContext.MaxRecordOffset))
                { error = "offset must be a non-negative integer within range"; return false; }
                if (offset > 0 && refs.Count != 1 && mode is not ("history" or "artifact" or "revisit" or "thought" or "paper"))
                { error = "offset requires exactly one source_refs entry"; return false; }
            }

            string operationId="";
            if(root.TryGetProperty("operation_id",out var operation))
            {if(operation.ValueKind!=JsonValueKind.String || (operationId=operation.GetString()??"").Length>64){error="operation_id invalid";return false;}}
            if(mode is "take" or "status" or "stop" && operationId.Length==0){error="operation_id required";return false;}
            string revisitId="";
            if(root.TryGetProperty("revisit_id",out var ri))
            {if(mode!="revisit"||ri.ValueKind!=JsonValueKind.String||(revisitId=ri.GetString()??"").Length==0||revisitId.Length>256){error="revisit_id requires revisit mode and a bounded returned identity";return false;}}
            string rootVersion="";
            ReviewCandidateHandle? resolvedRootHandle = null;
            if(root.TryGetProperty("root_version",out var version))
            {
                if(version.ValueKind!=JsonValueKind.String){error="root_version must be a string";return false;}
                string rawRoot=(version.GetString()??"").Trim();
                if(request!=null && request.TryResolveReviewHandle(rawRoot,out var rHandle))
                {
                    resolvedRootHandle=rHandle;
                    rootVersion=rHandle!.RootVersion.Length>0?rHandle.RootVersion
                        :rHandle.HistoryRef.Contains(':')?rHandle.HistoryRef[(rHandle.HistoryRef.IndexOf(':')+1)..]:"";
                }
                else rootVersion=rawRoot;
                if(!Guid.TryParseExact(rootVersion,"N",out _))
                {error="root_version must be an exact 32-character relationship EventId or returned short handle (#N)";return false;}
            }
            if(mode is "history" or "artifact" or "revisit" or "thought" or "paper" && (refs.Count>0 || includePrior))
            {error="history uses typed history_ref; source_refs and prior thought are unsupported";return false;}
            string scope="focus",historyRef="",cursor="",historyFind="";int before=0,bodyChars=700;
            bool hasBodyChars=root.TryGetProperty("history_body_chars",out var bc);
            if(hasBodyChars&&(bc.ValueKind!=JsonValueKind.Number||!bc.TryGetInt32(out bodyChars)||bodyChars<1||bodyChars>12000))
            {error="history_body_chars must be within 1..12000";return false;}
            bool hasFind=root.TryGetProperty("history_find",out var hf);
            if(hasFind&&(hf.ValueKind!=JsonValueKind.String||(historyFind=hf.GetString()??"").Length>120))
            {error="history_find must be a literal of at most 120 characters";return false;}
            if(root.TryGetProperty("history_scope",out var hs))
            {if(hs.ValueKind!=JsonValueKind.String||(scope=hs.GetString()??"") is not ("focus" or "versions" or "sources" or "record")){error="history_scope invalid";return false;}}
            ReviewCandidateHandle? resolvedRefHandle = null;
            if(root.TryGetProperty("history_ref",out var hr))
            {
                if(hr.ValueKind!=JsonValueKind.String){error="history_ref invalid";return false;}
                string rawRef=(hr.GetString()??"").Trim();
                if(rawRef.StartsWith('#'))
                {
                    if(request==null || !request.TryResolveReviewHandle(rawRef,out var hHandle)){error="history_ref short handle not offered in this turn";return false;}
                    resolvedRefHandle=hHandle;
                    historyRef=hHandle!.HistoryRef;
                }
                else historyRef=rawRef;
                if(historyRef.Length>160||!System.Text.RegularExpressions.Regex.IsMatch(historyRef,@"^(reading|note|lesson|utterance|day|paper):[A-Za-z0-9_.:-]{1,128}$")){error="history_ref invalid";return false;}
            }
            if(rootVersion.Length==0 && (resolvedRefHandle ?? resolvedRootHandle) is { RootVersion.Length: > 0 } autoRoot)
                rootVersion=autoRoot.RootVersion;
            if(root.TryGetProperty("history_cursor",out var hc))
            {if(hc.ValueKind!=JsonValueKind.String||(cursor=hc.GetString()??"").Length>160){error="history_cursor invalid";return false;}}
            if(root.TryGetProperty("before_revision",out var br))
            {if(br.ValueKind!=JsonValueKind.Number||!br.TryGetInt32(out before)||before<0){error="before_revision invalid";return false;}}
            if(mode is not ("history" or "artifact" or "revisit" or "thought" or "paper")&&(historyRef.Length>0||cursor.Length>0||before>0||root.TryGetProperty("history_scope",out _)))
            {error="history options require history mode";return false;}
            if(mode is "history" or "artifact" or "revisit" or "thought" or "paper"&&((scope!="record"&&offset!=0)||(scope=="record"&&historyRef.Length==0)||(scope!="versions"&&before>0)||(mode=="history"&&scope=="focus"&&cursor.Length>0)))
            {error="history options do not match selected scope";return false;}
            if((hasBodyChars||hasFind)&&(mode is not ("history" or "artifact" or "revisit" or "thought" or "paper")||scope!="record")
                ||historyFind.Length>0&&(offset!=0||cursor.Length>0))
            {error="expanded/literal history options require record scope; literal finding cannot use a continuation cursor";return false;}
            if(mode=="history"&&scope=="versions"&&before>0&&cursor.Length>0)
            {error="choose either before_revision or history_cursor, not both";return false;}
            if(mode is not ("history" or "artifact" or "revisit" or "thought") && rootVersion.Length>0){error="root_version requires history mode";return false;}
            if(mode=="paper" && (scope is not ("focus" or "record") || before>0 || historyFind.Length>0 || (scope=="record" && !historyRef.StartsWith("paper:",StringComparison.Ordinal)) || (scope=="focus" && historyRef.Length>0)))
            {error="paper supports focus directory or record with a paper:<id> / #N handle";return false;}
            if(mode=="artifact"&&(scope=="versions"||before>0||scope!="focus"&&rootVersion.Length==0))
            {error="artifact supports focus discovery or a known root with sources/record";return false;}
            if(mode=="revisit" && (rootVersion.Length>0 || scope=="versions" || before>0 || historyFind.Length>0
                || scope!="focus"&&revisitId.Length==0 || scope=="focus"&&(historyRef.Length>0||cursor.Length>0)))
            {error="revisit supports latest focus or a retained revisit_id with sources/record";return false;}
            LegacyArchiveQuery? archive=null;
            string Field(string name)=>root.TryGetProperty(name,out var f)?f.ValueKind==JsonValueKind.String?f.GetString()??"":throw new ArgumentException(name):"";
            try {
                string after=Field("archive_after"),archiveBefore=Field("archive_before"),archiveCursor=Field("archive_cursor"),archiveId=Field("archive_id");
                int archiveOffset=root.TryGetProperty("archive_offset",out var ao)?ao.GetInt32():0;
                int archiveLimit=root.TryGetProperty("archive_limit",out var al)?al.GetInt32():12;
                if(mode=="archive") {
                    bool DateValid(string v)=>v.Length==0||v.Length<=64&&System.Text.RegularExpressions.Regex.IsMatch(v,@"(?:Z|[+-]\d\d:\d\d)$")&&DateTimeOffset.TryParse(v,out _);
                    if(!DateValid(after)||!DateValid(archiveBefore)||archiveCursor.Length>128||archiveId.Length>200||archiveOffset<0||archiveOffset>2000000||archiveLimit<1||archiveLimit>24
                      ||archiveOffset>0&&archiveId.Length==0||refs.Count>0||includePrior||offset>0) {error="invalid archive range or locator";return false;}
                    archive=new(query.Length>0?query:after.Length+archiveBefore.Length+archiveId.Length>0?"":questionText,after,archiveBefore,archiveCursor,archiveLimit,archiveId,archiveOffset);
                } else if(after.Length+archiveBefore.Length+archiveCursor.Length+archiveId.Length>0||archiveOffset!=0||archiveLimit!=12){error="archive fields require archive mode";return false;}
            } catch(Exception e) when(e is ArgumentException or InvalidOperationException or FormatException) {error="invalid archive fields";return false;}
            LogicalMessageReadOptions? message=null;
            bool hasMessageFields=new[]{"message_ref","message_cursor","message_offset","message_body_chars"}
                .Any(name=>root.TryGetProperty(name,out _));
            if(mode=="message")
            {
                // Separate read domain. Existing raw refs and other tools keep
                // their original scopes; a locator never grants permission.
                if(new[]{"source_refs","include_prior_thought","offset","root_version","history_ref","history_scope",
                    "history_cursor","history_body_chars","history_find","before_revision","archive_after","archive_before",
                    "archive_cursor","archive_id","archive_offset","archive_limit"}.Any(name=>root.TryGetProperty(name,out _)))
                {error="message mode cannot mix raw/history/archive/prior-thought fields";return false;}
                string messageRef="",messageCursor="";int messageOffset=0,messageBodyChars=0;
                if(!root.TryGetProperty("message_ref",out var mr)||mr.ValueKind!=JsonValueKind.String
                    ||(messageRef=mr.GetString()??"").Length==0||messageRef.Length>256)
                {error="message_ref is required and must be a bounded locator";return false;}
                if(root.TryGetProperty("message_cursor",out var mc)&&(mc.ValueKind!=JsonValueKind.String
                    ||(messageCursor=mc.GetString()??"").Length>4096))
                {error="message_cursor invalid";return false;}
                if(root.TryGetProperty("message_offset",out var mo)&&(mo.ValueKind!=JsonValueKind.Number
                    ||!mo.TryGetInt32(out messageOffset)||messageOffset<0))
                {error="message_offset must be a non-negative integer";return false;}
                if(root.TryGetProperty("message_body_chars",out var mb)&&(mb.ValueKind!=JsonValueKind.Number
                    ||!mb.TryGetInt32(out messageBodyChars)||messageBodyChars<0))
                {error="message_body_chars must be a non-negative integer (0 means whole available body)";return false;}
                if(messageOffset>0&&messageCursor.Length==0)
                {error="message continuation requires its cursor";return false;}
                message=new(messageRef,messageCursor,messageOffset,messageBodyChars);
            }
            else if(hasMessageFields){error="message fields require message mode";return false;}
            if(!ParseExperienceTraversalOptions(root,mode,out var traversal,out error))return false;
            if(!ParseContextDiscoveryOptions(root,mode,out var discovery,out error))return false;
            if(!ParseThoughtReadOptions(root,mode,scope,historyRef,resolvedRefHandle,out var thoughtVersion,out var thoughtDomain,out error))return false;
            if (mode == "read" && refs.Contains("back_then"))
            {
                if (request?.CanHearAgain != true || refs.Count != 1 || includePrior || offset != 0 || traversal != null)
                { error = "back_then requires a single exchange"; return false; }
                args = new ReviewToolArgs(questionText, "discover", query, Array.Empty<string>(), false,
                    Discovery: new ContextDiscoveryOptions { Reading = true, ExchangeRef = "" });
                return true;
            }
            args = new ReviewToolArgs(questionText, mode, query, refs, includePrior, offset,operationId,rootVersion,HistoryOptions:mode is "history" or "artifact" or "revisit" or "thought" or "paper"?new ChatHistoryReadOptions(scope,historyRef,before,offset,cursor,bodyChars,historyFind):null,Archive:archive,Message:message,Discovery:discovery,Traversal:traversal,RevisitId:revisitId,ThoughtVersion:thoughtVersion,ThoughtDomain:thoughtDomain);
            return true;
        }
    }

    private static bool TryParseSlimReviewArguments(JsonElement root, JsonElement slimScopeValue,
        string questionText, DialogueRequest? request, out ReviewToolArgs? args, out string error)
    {
        args = null;
        error = "";
        if (slimScopeValue.ValueKind != JsonValueKind.String) { error = "scope must be a string"; return false; }
        string scope = (slimScopeValue.GetString() ?? "").Trim().ToLowerInvariant();
        if (scope is not ("recent_chat" or "previous_session" or "my_pages" or "my_trail" or "my_replies" or "draft_context" or "archive_search" or "back_then" or "answer_again" or "plain_take" or "my_thoughts" or "day_dreams" or "papers" or "legacy_archive" or "continue_last"))
        { error = "scope must be one of the scopes offered for this request"; return false; }
        string query = "";
        if (root.TryGetProperty("query", out var queryValue))
        {
            if (queryValue.ValueKind != JsonValueKind.String) { error = "query must be a string"; return false; }
            query = MemoryStore.Clean(queryValue.GetString());
            if (query.Length > ReviewContext.MaxQueryChars) query = query[..ReviewContext.MaxQueryChars];
        }
        string reference = "";
        if (root.TryGetProperty("ref", out var refValue))
        {
            if (refValue.ValueKind != JsonValueKind.String) { error = "ref must be a string"; return false; }
            reference = (refValue.GetString() ?? "").Trim();
            if (reference.Length > 256) { error = "ref is too long"; return false; }
        }
        if (scope != "continue_last" && questionText.Length == 0) { error = "question is required"; return false; }

        switch (scope)
        {
            case "my_replies":
                if (request?.CanReadOwnReplies != true || reference.Length > 0)
                { error = "own_replies_unavailable"; return false; }
                args = new ReviewToolArgs(questionText, "read", query, new[] { "my_replies" }, false);
                return true;
            case "my_trail":
                if (request?.CanReadTrail != true || reference.Length > 0)
                { error = "no_thought_trail_in_this_request"; return false; }
                args = new ReviewToolArgs(questionText, "read", query, new[] { "my_trail" }, false);
                return true;
            case "my_pages":
                if (request?.CanSeekFuture != true || reference.Length > 0)
                { error = "no_private_page_in_this_request"; return false; }
                args = new ReviewToolArgs(questionText, "read", query, new[] { "my_pages" }, false);
                return true;
            case "draft_context":
                if (reference.Equals("#draft_more", StringComparison.OrdinalIgnoreCase))
                {
                    args = new ReviewToolArgs(questionText, "read", "", new[] { "#draft_more" }, false);
                    return true;
                }
                if (reference.Length > 0 && !reference.Equals("draft_context", StringComparison.OrdinalIgnoreCase))
                { error = "draft_context uses the current line only"; return false; }
                args = new ReviewToolArgs(questionText, "read", "", new[] { "draft_context" }, false);
                return true;
            case "previous_session":
            {
                if (reference.Length > 0 && !reference.Equals("#earlier", StringComparison.OrdinalIgnoreCase)
                    && !reference.Equals("#received", StringComparison.OrdinalIgnoreCase)
                    && !reference.Equals("previous_session", StringComparison.OrdinalIgnoreCase))
                { error = "use only a returned earlier_ref or received_ref or omit ref"; return false; }
                args = new ReviewToolArgs(questionText, "read", "", new[] { reference.Length == 0 ? "previous_session" : reference }, false);
                return true;
            }
            case "recent_chat":
            {
                if (reference.Length > 0 && (reference.StartsWith("u:", StringComparison.Ordinal)
                    || reference.StartsWith("a:", StringComparison.Ordinal)
                    || IsContinuityReference(reference)
                    || reference.StartsWith("b1:", StringComparison.Ordinal)))
                {
                    if (reference.Length > 35) { error = "ref entry invalid"; return false; }
                    args = new ReviewToolArgs(questionText, "read", query, new[] { reference }, false);
                    return true;
                }
                args = new ReviewToolArgs(questionText, "read", query.Length > 0 ? query : reference, Array.Empty<string>(), false);
                return true;
            }
            case "answer_again":
            case "plain_take":
            case "back_then":
                if (request?.CanHearAgain != true || scope == "answer_again" && !request.CanTakeAgain
                    || scope == "plain_take" && (!request.CanTakePlain || !request.CanStartReviewReconsider))
                { error = "conversation_unavailable"; return false; }
                if (reference.Length > 0)
                {
                    string alias = request.ExchangeAlias(reference);
                    if (alias.Length == 0)
                    { error = "use_ref_from_this_turn_or_a_query"; return false; }
                    reference = alias;
                }
                args = new ReviewToolArgs(questionText, scope == "back_then" ? "discover" : "reconsider",
                    query, Array.Empty<string>(), false, Discovery: new ContextDiscoveryOptions
                    { Reading = true, ExchangeRef = reference, WithoutPersona = scope == "plain_take" });
                return true;
            case "archive_search":
            {
                if (reference.StartsWith('#') && !IsContinuityReference(reference))
                {
                    if (request == null || !request.TryResolveReviewHandle(reference, out var handle)
                        || handle is not { Mode: "discover" })
                    { error = "no_matching_archive_reference_on_this_turn"; return false; }
                    reference = handle.HistoryRef;
                }
                if (IsContinuityReference(reference))
                {
                    if (reference.Length > 35) { error = "ref entry invalid"; return false; }
                    args = new ReviewToolArgs(questionText, "read", query, new[] { reference }, false);
                    return true;
                }
                if (reference.Length > 0)
                {
                    args = new ReviewToolArgs(questionText, "message", query, Array.Empty<string>(), false,
                        Message: new LogicalMessageReadOptions(reference, "", 0, 0),
                        Traversal: new ExperienceTraversalOptions("exchange", "", 16384));
                    return true;
                }
                args = new ReviewToolArgs(questionText, "discover", query, Array.Empty<string>(), false,
                    Discovery: new ContextDiscoveryOptions { Reading = true, ReadingQuestion = questionText });
                return true;
            }
            case "my_thoughts":
            {
                if (reference.StartsWith("b1:", StringComparison.Ordinal))
                {
                    if (reference.Length > 35) { error = "ref entry invalid"; return false; }
                    args = new ReviewToolArgs(questionText, "read", "", new[] { reference }, false);
                    return true;
                }
                if (reference.Equals("b1", StringComparison.OrdinalIgnoreCase)
                    || (reference.Length == 0 && query.Equals("b1", StringComparison.OrdinalIgnoreCase)))
                {
                    // The legacy query=b1 shortcut opens the directory. An explicit ref=b1 leaves query free to search it.
                    args = new ReviewToolArgs(questionText, "thought", reference.Length == 0 ? "" : query, Array.Empty<string>(), false,
                        HistoryOptions: new ChatHistoryReadOptions("focus", "", 0, 0, "", 700, ""),
                        ThoughtDomain: "retained_b1");
                    return true;
                }
                if (reference.Length > 0)
                {
                    string historyRef = reference;
                    string rootVer = "";
                    string thoughtVer = "";
                    if (reference.StartsWith('#'))
                    {
                        if (request == null || !request.TryResolveReviewHandle(reference, out var handle))
                        { error = "ref short handle not offered in this turn"; return false; }
                        historyRef = handle!.HistoryRef;
                        rootVer = handle.RootVersion;
                        thoughtVer = handle.VersionFingerprint;
                    }
                    if (!System.Text.RegularExpressions.Regex.IsMatch(historyRef, @"^(reading|note|lesson|utterance|day):[A-Za-z0-9_.:-]{1,128}$"))
                    { error = "ref must be a returned short handle (#1), b1:<id>, or typed record id"; return false; }
                    args = new ReviewToolArgs(questionText, "thought", query, Array.Empty<string>(), false,
                        RootVersion: rootVer,
                        HistoryOptions: new ChatHistoryReadOptions("record", historyRef, 0, 0, "", 1600, ""),
                        ThoughtVersion: thoughtVer,
                        ThoughtDomain: "reflection");
                    return true;
                }
                args = new ReviewToolArgs(questionText, "thought", query, Array.Empty<string>(), false,
                    HistoryOptions: new ChatHistoryReadOptions("focus", "", 0, 0, "", 700, ""),
                    ThoughtDomain: "reflection");
                return true;
            }
            case "day_dreams":
            {
                if (reference.Equals("#day", StringComparison.OrdinalIgnoreCase))
                {
                    args = new ReviewToolArgs(questionText, "read", query, new[] { reference }, false);
                    return true;
                }
                if (reference.Length > 0)
                {
                    string historyRef = reference;
                    string rootVer = "";
                    if (reference.StartsWith('#'))
                    {
                        if (request == null || !request.TryResolveReviewHandle(reference, out var handle))
                        { error = "ref short handle not offered in this turn"; return false; }
                        historyRef = handle!.HistoryRef;
                        rootVer = handle.RootVersion;
                    }
                    if (rootVer.Length == 0 && historyRef.StartsWith("day:", StringComparison.Ordinal))
                        rootVer = historyRef[4..];
                    if (rootVer.Length == 0 || !Guid.TryParseExact(rootVer, "N", out _))
                    { error = "day_dreams ref requires a returned short handle (#1) or day:<id>"; return false; }
                    args = new ReviewToolArgs(questionText, "artifact", query, Array.Empty<string>(), false,
                        RootVersion: rootVer,
                        HistoryOptions: new ChatHistoryReadOptions("record", historyRef, 0, 0, "", 1600, ""));
                    return true;
                }
                args = new ReviewToolArgs(questionText, "artifact", query, Array.Empty<string>(), false,
                    HistoryOptions: new ChatHistoryReadOptions("focus", "", 0, 0, "", 700, ""));
                return true;
            }
            case "papers":
            {
                if (reference.Length > 0)
                {
                    string paperRef = reference;
                    if (reference.StartsWith('#'))
                    {
                        if (request == null || !request.TryResolveReviewHandle(reference, out var handle)
                            || !handle!.HistoryRef.StartsWith("paper:", StringComparison.Ordinal))
                        { error = "ref short handle not offered as paper in this turn"; return false; }
                        paperRef = handle.HistoryRef;
                    }
                    else if (!paperRef.StartsWith("paper:", StringComparison.Ordinal))
                    {
                        paperRef = "paper:" + paperRef;
                    }
                    if (!System.Text.RegularExpressions.Regex.IsMatch(paperRef, @"^paper:[A-Za-z0-9_.:-]{1,128}$"))
                    { error = "papers ref must be a returned short handle (#1) or paper:<id>"; return false; }
                    args = new ReviewToolArgs(questionText, "paper", "", Array.Empty<string>(), false,
                        HistoryOptions: new ChatHistoryReadOptions("record", paperRef, 0, 0, "", 1600, ""));
                    return true;
                }
                args = new ReviewToolArgs(questionText, "paper", query, Array.Empty<string>(), false,
                    HistoryOptions: new ChatHistoryReadOptions("focus", "", 0, 0, "", 700, ""));
                return true;
            }
            case "legacy_archive":
            {
                args = new ReviewToolArgs(questionText, "archive", query, Array.Empty<string>(), false,
                    Archive: new LegacyArchiveQuery(query.Length > 0 ? query : questionText, "", "", "", 12, "", 0));
                return true;
            }
            case "continue_last":
            {
                // An explicit receipt is not a page turn, even if an earlier
                // page or a completed operation is also available.
                if (reference.Equals("#received", StringComparison.OrdinalIgnoreCase))
                {
                    args = new ReviewToolArgs(questionText.Length > 0 ? questionText : "查看当时的原回复",
                        "read", "", new[] { reference }, false);
                    return true;
                }
                // The immediately preceding page belongs to this request. A
                // completed read in the handoff must not replay the same tail.
                if (request?.MoreDraft != null && request.CanStartReviewRead)
                {
                    args = new ReviewToolArgs(questionText.Length > 0 ? questionText : "接着翻这次留稿关联的交谈",
                        "read", "", new[] { "#draft_more" }, false);
                    return true;
                }
                if (request?.EarlierConversation != null && request.CanStartReviewRead)
                {
                    args = new ReviewToolArgs(questionText.Length > 0 ? questionText : "往前翻一页",
                        "read", "", new[] { request.EarlierConversation.Reference }, false);
                    return true;
                }
                string retainedOp = request?.ReviewResultOperationId ?? "";
                if (retainedOp.Length > 0)
                {
                    args = new ReviewToolArgs(questionText.Length > 0 ? questionText : "取回已完成的回看结果",
                        "take", "", Array.Empty<string>(), false, OperationId: retainedOp);
                    return true;
                }
                ReviewLastContinuation? cont = request?.IsAutonomousImpulse == true
                    ? request.OwnContinuation : request?.ReviewHandoff?.LastContinuation;
                if (cont == null)
                { error = "no previous paginated review to continue"; return false; }
                string q = questionText.Length > 0 ? questionText : cont.Question;
                switch (cont.Mode)
                {
                    case "discover" when cont.Cursor.Length > 0:
                        // "And then?" turns the page, not the query.
                        args = new ReviewToolArgs(cont.Question, "discover", cont.Query, Array.Empty<string>(), false,
                            Discovery: new ContextDiscoveryOptions(cont.Cursor) { Reading = true, ReadingQuestion = cont.Question });
                        return true;
                    case "message" when cont.MessageRef.Length > 0 && cont.MessageScope.Length > 0 && cont.Cursor.Length > 0:
                        args = new ReviewToolArgs(q, "message", cont.Query, Array.Empty<string>(), false,
                            Message: new LogicalMessageReadOptions(cont.MessageRef, "", 0, 0),
                            Traversal: new ExperienceTraversalOptions(cont.MessageScope, cont.Cursor, 16384));
                        return true;
                    case "message" when cont.MessageRef.Length > 0 && cont.Cursor.Length > 0:
                        args = new ReviewToolArgs(q, "message", cont.Query, Array.Empty<string>(), false,
                            Message: new LogicalMessageReadOptions(cont.MessageRef, cont.Cursor, cont.Offset, 0));
                        return true;
                    case "thought" or "artifact" or "history" or "paper" when cont.Cursor.Length > 0 || cont.Offset > 0 || cont.BeforeRevision > 0:
                        args = new ReviewToolArgs(q, cont.Mode, cont.Query, Array.Empty<string>(), false,
                            Offset: cont.HistoryScope == "record" ? cont.Offset : 0,
                            RootVersion: cont.RootVersion,
                            HistoryOptions: new ChatHistoryReadOptions(
                                cont.HistoryScope.Length > 0 ? cont.HistoryScope : "focus",
                                cont.HistoryRef, cont.BeforeRevision,
                                cont.HistoryScope == "record" ? cont.Offset : 0,
                                cont.Cursor, cont.HistoryScope == "record" ? 1600 : 700, ""),
                            ThoughtVersion: cont.ThoughtVersion,
                            ThoughtDomain: cont.ThoughtDomain);
                        return true;
                    case "read" when cont.SourceRef.Length > 0 && cont.Offset > 0:
                        args = new ReviewToolArgs(q, "read", cont.Query, new[] { cont.SourceRef }, false, Offset: cont.Offset);
                        return true;
                    case "archive" when cont.Cursor.Length > 0 || (cont.ArchiveId.Length > 0 && cont.Offset > 0):
                        args = new ReviewToolArgs(q, "archive", cont.Query, Array.Empty<string>(), false,
                            Archive: new LegacyArchiveQuery(cont.Query.Length > 0 ? cont.Query : q, "", "", cont.Cursor, 12, cont.ArchiveId, cont.Offset));
                        return true;
                    default:
                        error = "previous review has no remaining pages";
                        return false;
                }
            }
            default:
                error = "unsupported scope";
                return false;
        }
    }

    private static bool IsWellFormedToolCall(JsonElement call, out string id)
    {
        id = "";
        if (call.ValueKind != JsonValueKind.Object) return false;
        if (!call.TryGetProperty("id", out JsonElement idValue) || idValue.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(idValue.GetString()) || idValue.GetString()!.Length > 256) return false;
        if (!call.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.String
            || type.GetString() != "function") return false;
        if (!call.TryGetProperty("function", out JsonElement function) || function.ValueKind != JsonValueKind.Object
            || !function.TryGetProperty("name", out JsonElement name) || name.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(name.GetString())
            || !function.TryGetProperty("arguments", out JsonElement arguments)
            || arguments.ValueKind != JsonValueKind.String) return false;
        id = idValue.GetString()!;
        return true;
    }

    // A batch whose first call cannot be executed must still answer every
    // tool_call_id explicitly; it is a local protocol rejection, not execution.
    private static bool TryBatchReject(ApiResult envelope, JsonElement calls, JsonElement message,
        string id, string reason)
    {
        if (calls.GetArrayLength() <= 1) return false;
        var rejects = new List<RejectedToolCall>();
        for (int index = 0; index < calls.GetArrayLength(); index++)
            rejects.Add(new RejectedToolCall(calls[index].GetProperty("id").GetString()!, reason));
        envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.RejectAll, id, message.Clone(),
            null, "", rejects);
        envelope.Response.Outcome = "accepted_tool_call_batch_rejected";
        return true;
    }

    // Validate the complete envelope before reserving a read, capturing a
    // frame, or executing any of its calls.
    private static string? ReadNativeToolCall(JsonElement choice, ApiResult envelope)
    {
        DialogueRequest? request = envelope.DialogueRequest;
        NativeToolOffer? offer = envelope.NativeToolOffer;
        if (request == null || request.IsCancelled || offer == null)
            return RejectCompletion(envelope, "rejected_tool_request", "No active native declaration for this HTTP");
        if (request.RemainingHttpAttempts <= 0 || !offer.SelectionAllowed)
            return RejectCompletion(envelope, "attempt_limit", "No offered tool/result budget remains");
        if (!choice.TryGetProperty("message", out JsonElement message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("role", out JsonElement role) || role.ValueKind != JsonValueKind.String
            || role.GetString() != "assistant"
            || !message.TryGetProperty("tool_calls", out JsonElement calls) || calls.ValueKind != JsonValueKind.Array
            || calls.GetArrayLength() == 0)
            return RejectCompletion(envelope, "invalid_tool_response", "Expected one assistant tool call");
        if (message.TryGetProperty("function_call", out JsonElement legacy) && legacy.ValueKind != JsonValueKind.Null)
            return RejectCompletion(envelope, "invalid_tool_response", "Legacy and native tool calls cannot be mixed");
        if (!message.TryGetProperty("content", out JsonElement content)
            || content.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            return RejectCompletion(envelope, "invalid_tool_response", "Tool prelude must be text or null");
        bool hasReasoning = message.TryGetProperty("reasoning_content", out JsonElement reasoning);
        if (!request.RequestConfig.IsOpenAI
            && ((request.Generation.Thinking && !offer.ReducedThinking && (!hasReasoning || reasoning.ValueKind != JsonValueKind.String))
            || (hasReasoning && reasoning.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))))
            return RejectCompletion(envelope, "invalid_tool_response", "Thinking tool response must retain its reasoning field");

        // Every call in the array must satisfy the protocol shape before any of
        // them is executed or replayed; no synthetic id is ever invented.
        var seenCallIds = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < calls.GetArrayLength(); index++)
        {
            if (!IsWellFormedToolCall(calls[index], out string validatedCallId)
                || !seenCallIds.Add(validatedCallId))
                return RejectCompletion(envelope, "invalid_tool_response",
                    "A tool call in the response failed protocol validation");
        }

        // OpenAI's opaque output items are the actual continuation transcript;
        // they are not DeepSeek reasoning_content and must not be fabricated.
        if (request.RequestConfig.IsOpenAI && !OpenAIProtocol.ValidToolContinuation(message, calls))
            return RejectCompletion(envelope, "invalid_tool_response", "OpenAI tool continuation items are missing or inconsistent");

        var alongside = ReadAlongside(calls, message, request, offer, out int main);
        List<RejectedToolCall>? extras = null;
        for (int i = 1 + (alongside?.Length ?? 0); i < calls.GetArrayLength(); ++i)
        {
            extras ??= new List<RejectedToolCall>();
            extras.Add(new RejectedToolCall(calls[i].GetProperty("id").GetString()!,
                "该项未执行。可分别尝试，或先看已返回的结果。", "outside_read_batch"));
        }
        var result = ReadPrimary(calls[main], calls, message, request, offer, extras, envelope);
        // A stale selection after a previous step is a result for this id,
        // never a grant to execute it. Keep the authenticated transcript and
        // all earlier observations, without minting any more HTTP attempts.
        if (result == null && request.HttpAttempts > 1 && request.CanExecuteNativeTool
            && !request.IsCancelled && !ReviewDeadlineReached(offer.Budget)
            && envelope.Response.Outcome is "rejected_review_request" or "rejected_archive_request"
                or "rejected_tool_request" or "room_turn_finished")
        {
            var denied = calls.EnumerateArray().Select(c => new RejectedToolCall(
                c.GetProperty("id").GetString()!, "这一步当前不可用，未执行。此前取得的结果仍可用。", "not_offered")).ToArray();
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.RejectAll, denied[0].Id,
                message.Clone(), RejectedExtras: denied);
            envelope.Error = "";
            envelope.Response.Outcome = "accepted_tool_call_not_executed";
            return "";
        }
        if (alongside != null && envelope.PendingNativeCall is { Kind: not NativeToolKind.RejectAll } accepted)
            envelope.PendingNativeCall = accepted with
            {
                Alongside = alongside.Select(c => c with { AssistantMessage = accepted.AssistantMessage }).ToArray()
            };
        return result;
    }

    private static string? ReadPrimary(JsonElement call, JsonElement calls, JsonElement message, DialogueRequest request,
        NativeToolOffer offer, List<RejectedToolCall>? extras, ApiResult envelope)
    {
        var id = call.GetProperty("id");
        var function = call.GetProperty("function");
        var args = function.GetProperty("arguments");
        string toolName = function.GetProperty("name").GetString()!;

        if (toolName is MethodManageTool or MethodReadTool && offer.Methods!=null)
            return ReadMethodCall(toolName,args.GetString()!,id.GetString()!,message,extras,envelope);
        if (toolName == WorkReferenceToolName)
            return ReadWorkReferenceCall(args.GetString()!, id.GetString()!, message, extras, envelope);
        if (toolName == RevisitActionToolName)
            return ReadRevisitActionCall(args.GetString()!, id.GetString()!, message, extras, envelope);
        if (toolName == ExpressionYieldToolName)
            return ReadExpressionYieldCall(args.GetString()!, id.GetString()!, message, extras, envelope);
        if (toolName == PresentChoicesToolName)
        {
            if (!offer.PresentChoices || request.PresentChoicesHandler == null)
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!, "present_choices was not declared for this HTTP")) return "";
                return RejectCompletion(envelope, "rejected_tool_request", "present_choices was not declared for this HTTP");
            }
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            if (!LilithChoicePlan.TryParse(args.GetString()!, out LilithChoicePlan? plan, out string choiceErr))
            {
                envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.PresentChoices, id.GetString()!, message.Clone(),
                    Error: "invalid_arguments:" + choiceErr, RejectedExtras: extras);
                envelope.Response.Outcome = "accepted_tool_call_invalid";
                return "";
            }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.PresentChoices, id.GetString()!, message.Clone(),
                RejectedExtras: extras, ChoicePlan: plan);
            envelope.Response.Outcome = "accepted_tool_call";
            return "";
        }
        if (toolName == ScheduleAmbushToolName)
        {
            if (!offer.ScheduleAmbush || request.ScheduleAmbushHandler == null)
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!, "schedule_ambush was not declared for this HTTP")) return "";
                return RejectCompletion(envelope, "rejected_tool_request", "schedule_ambush was not declared for this HTTP");
            }
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            if (!AmbushScheduler.TryParseArguments(args.GetString()!, out int delaySeconds, out string ambushNote, out string ambushErr))
            {
                envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.ScheduleAmbush, id.GetString()!, message.Clone(),
                    Error: "invalid_arguments:" + ambushErr, RejectedExtras: extras);
                envelope.Response.Outcome = "accepted_tool_call_invalid";
                return "";
            }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.ScheduleAmbush, id.GetString()!, message.Clone(),
                RejectedExtras: extras, AmbushDelaySeconds: delaySeconds, AmbushNote: ambushNote);
            envelope.Response.Outcome = "accepted_tool_call";
            return "";
        }
        if (toolName == DeepSeekWebForage.ToolName)
        {
            if (!offer.WebForage || request.WebForageHandler == null)
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!, "web_forage was not declared for this HTTP")) return "";
                return RejectCompletion(envelope, "rejected_tool_request", "web_forage was not declared for this HTTP");
            }
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            if (!DeepSeekWebForage.TryParseArguments(args.GetString()!, out WebForageArgs? forageArgs, out string forageErr))
            {
                envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.WebForage, id.GetString()!, message.Clone(),
                    Error: "invalid_arguments:" + forageErr, RejectedExtras: extras);
                envelope.Response.Outcome = "accepted_tool_call_invalid";
                return "";
            }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.WebForage, id.GetString()!, message.Clone(),
                RejectedExtras: extras, WebForage: forageArgs);
            envelope.Response.Outcome = "accepted_tool_call";
            return "";
        }
        if (toolName == SpatialStageDirector.ToolName)
        {
            if (!offer.StageAct || request.StageActHandler == null)
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!, "stage_act was not declared for this HTTP")) return "";
                return RejectCompletion(envelope, "rejected_tool_request", "stage_act was not declared for this HTTP");
            }
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            if (!SpatialStageDirector.TryParseArguments(args.GetString()!, out StageActArgs? stageArgs, out string stageErr))
            {
                envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.StageAct, id.GetString()!, message.Clone(),
                    Error: "invalid_arguments:" + stageErr, RejectedExtras: extras);
                envelope.Response.Outcome = "accepted_tool_call_invalid";
                return "";
            }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.StageAct, id.GetString()!, message.Clone(),
                RejectedExtras: extras, StageAct: stageArgs);
            envelope.Response.Outcome = "accepted_tool_call";
            return "";
        }
        if (toolName == LeaveLineName)
        {
            if (!offer.LeaveLine || !request.CanLeaveLine)
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!, "leave_for_later was not declared for this HTTP")) return "";
                return RejectCompletion(envelope, "rejected_tool_request", "leave_for_later was not declared for this HTTP");
            }
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            var line = ParsePrivateLine(args.GetString()!, request);
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.LeaveLine, id.GetString()!, message.Clone(),
                RejectedExtras: extras, Line: line);
            envelope.Response.Outcome = line == null ? "accepted_tool_call_invalid" : "accepted_tool_call";
            return "";
        }
        if (toolName == EncounterTextTool.ToolName)
        {
            if (!offer.EncounterText || !request.CanUseEncounterText)
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!, "encounter_text was not declared for this HTTP")) return "";
                return RejectCompletion(envelope, "rejected_tool_request", "encounter_text was not declared for this HTTP");
            }
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            var encArgs = EncounterTextTool.TryParse(args.GetString()!, out string encErr);
            if (encArgs != null && !request.AcceptsEncounterAction(encArgs.Action))
            {
                encErr = "action_not_offered";
                encArgs = null;
            }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.EncounterText, id.GetString()!, message.Clone(),
                Error: encErr, RejectedExtras: extras, EncounterText: encArgs);
            envelope.Response.Outcome = encArgs == null ? "accepted_tool_call_invalid" : "accepted_tool_call";
            return "";
        }
        if (toolName == SystemInterventionInspector.ToolName)
        {
            if (!offer.InspectInterventions || !(request.CanInspectInterventions || request.CanTraceWords))
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!, "inspect_system_interventions was not declared for this HTTP")) return "";
                return RejectCompletion(envelope, "rejected_tool_request", "inspect_system_interventions was not declared for this HTTP");
            }
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            var intArgs = SystemInterventionInspector.TryParse(args.GetString()!, out string intErr);
            if (intArgs != null && (intArgs.Action == "trace_words" ? !request.CanTraceWords : !request.CanInspectInterventions))
            { intArgs = null; intErr = "action_not_available"; }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.InspectInterventions, id.GetString()!, message.Clone(),
                Error: intErr, RejectedExtras: extras, Intervention: intArgs);
            envelope.Response.Outcome = intArgs == null ? "accepted_tool_call_invalid" : "accepted_tool_call";
            return "";
        }
        if (toolName == LilithCode.Name)
        {
            if (!offer.Code || !request.CanCompute)
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!, "lilith_code was not declared for this HTTP")) return "";
                return RejectCompletion(envelope, "rejected_tool_request", "lilith_code was not declared for this HTTP");
            }
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            string problem;
            var code = request.RequestConfig.IsLocal ? LilithCode.LocalCall(args.GetString()!, out problem)
                : LilithCode.Parse(args.GetString()!, out problem);
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.Code, id.GetString()!, message.Clone(),
                Error: problem, RejectedExtras: extras, Code: code);
            envelope.Response.Outcome = code == null ? "accepted_tool_call_invalid" : "accepted_tool_call";
            return "";
        }
        if (toolName is LilithRoomTool.ToolName or GameCardTool.Name)
        {
            bool cards=toolName==GameCardTool.Name;
            if (!(cards?offer.GameCards:offer.LilithRoom) || request.UnifiedRoomHandler == null)
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!, toolName+" was not declared for this HTTP")) return "";
                return RejectCompletion(envelope, request.RoomBudgetSpent ? "room_turn_finished" : "rejected_tool_request",
                    toolName+" was not declared for this HTTP");
            }
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            bool parsed=cards
                ? GameCardTool.Parse(request,args.GetString()!,out var roomArgs,out var roomErr)
                : LilithRoomTool.TryParseForTurn(request,args.GetString()!,out roomArgs,out roomErr);
            if (!parsed)
            {
                envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.LilithRoom, id.GetString()!, message.Clone(),
                    Error: "invalid_arguments:" + roomErr, RejectedExtras: extras);
                envelope.Response.Outcome = "accepted_tool_call_invalid";
                return "";
            }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.LilithRoom, id.GetString()!, message.Clone(),
                RejectedExtras: extras, RoomTool: roomArgs);
            envelope.Response.Outcome = "accepted_tool_call";
            return "";
        }
        if (toolName == RoomReadToolName)
        {
            if (!offer.RoomRead || request.RoomReadHandler == null)
                return RejectCompletion(envelope, "rejected_tool_request", "room_read was not declared for this HTTP");
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            string rPath = "";
            string rErr = "";
            try
            {
                using var doc = JsonDocument.Parse(args.GetString()!);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) rErr = "arguments must be an object";
                else if (doc.RootElement.TryGetProperty("path", out var pe) && pe.ValueKind != JsonValueKind.Null)
                {
                    if (pe.ValueKind != JsonValueKind.String) rErr = "path must be a string";
                    else rPath = pe.GetString() ?? "";
                }
            }
            catch (JsonException) { rErr = "arguments were not valid JSON"; }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.RoomRead, id.GetString()!, message.Clone(),
                Error: rErr.Length > 0 ? "invalid_arguments:" + rErr : "", RejectedExtras: extras, RoomPath: rPath);
            envelope.Response.Outcome = rErr.Length > 0 ? "accepted_tool_call_invalid" : "accepted_tool_call";
            return "";
        }
        if (toolName == RoomWriteToolName)
        {
            if (!offer.RoomWrite || request.RoomWriteHandler == null)
                return RejectCompletion(envelope, "rejected_tool_request", "room_write was not declared for this HTTP");
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            string wPath = "", wContent = "", wErr = "";
            try
            {
                using var doc = JsonDocument.Parse(args.GetString()!);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) wErr = "arguments must be an object";
                else if (!doc.RootElement.TryGetProperty("path", out var pe) || pe.ValueKind != JsonValueKind.String) wErr = "path is required";
                else if (!doc.RootElement.TryGetProperty("content", out var ce) || ce.ValueKind != JsonValueKind.String) wErr = "content is required";
                else { wPath = pe.GetString() ?? ""; wContent = ce.GetString() ?? ""; }
            }
            catch (JsonException) { wErr = "arguments were not valid JSON"; }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.RoomWrite, id.GetString()!, message.Clone(),
                Error: wErr.Length > 0 ? "invalid_arguments:" + wErr : "", RejectedExtras: extras, RoomPath: wPath, RoomContent: wContent);
            envelope.Response.Outcome = wErr.Length > 0 ? "accepted_tool_call_invalid" : "accepted_tool_call";
            return "";
        }
        if (toolName == RoomPreviewToolName)
        {
            if (!offer.RoomPreview || request.RoomPreviewHandler == null)
                return RejectCompletion(envelope, "rejected_tool_request", "room_preview was not declared for this HTTP");
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            string pPath = "", pErr = "";
            try
            {
                using var doc = JsonDocument.Parse(args.GetString()!);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) pErr = "arguments must be an object";
                else if (!doc.RootElement.TryGetProperty("path", out var pe) || pe.ValueKind != JsonValueKind.String) pErr = "path is required";
                else pPath = pe.GetString() ?? "";
            }
            catch (JsonException) { pErr = "arguments were not valid JSON"; }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.RoomPreview, id.GetString()!, message.Clone(),
                Error: pErr.Length > 0 ? "invalid_arguments:" + pErr : "", RejectedExtras: extras, RoomPath: pPath);
            envelope.Response.Outcome = pErr.Length > 0 ? "accepted_tool_call_invalid" : "accepted_tool_call";
            return "";
        }
        if (toolName == RoomPresentToolName)
        {
            if (!offer.RoomPresent || request.RoomPresentHandler == null)
                return RejectCompletion(envelope, "rejected_tool_request", "room_present was not declared for this HTTP");
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            string prPath = "", prTitle = "", prErr = "";
            int prW = 380, prH = 320;
            try
            {
                using var doc = JsonDocument.Parse(args.GetString()!);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) prErr = "arguments must be an object";
                else if (!doc.RootElement.TryGetProperty("path", out var pe) || pe.ValueKind != JsonValueKind.String) prErr = "path is required";
                else
                {
                    prPath = pe.GetString() ?? "";
                    if (doc.RootElement.TryGetProperty("title", out var te) && te.ValueKind == JsonValueKind.String) prTitle = te.GetString() ?? "";
                    if (doc.RootElement.TryGetProperty("width", out var we) && we.TryGetInt32(out int wi)) prW = StageAirlockPolicy.ClampStageWidth(wi);
                    if (doc.RootElement.TryGetProperty("height", out var he) && he.TryGetInt32(out int hi)) prH = StageAirlockPolicy.ClampStageHeight(hi);
                }
            }
            catch (JsonException) { prErr = "arguments were not valid JSON"; }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.RoomPresent, id.GetString()!, message.Clone(),
                Error: prErr.Length > 0 ? "invalid_arguments:" + prErr : "", RejectedExtras: extras, RoomPath: prPath, RoomTitle: prTitle, RoomWidth: prW, RoomHeight: prH);
            envelope.Response.Outcome = prErr.Length > 0 ? "accepted_tool_call_invalid" : "accepted_tool_call";
            return "";
        }
        if (toolName == WorkbenchExoskeletonClient.ToolName)
        {
            if (!offer.WorkbenchDelegate || request.WorkbenchDelegateHandler == null)
                return RejectCompletion(envelope, "rejected_tool_request", "workbench_delegate was not declared for this HTTP");
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            if (!WorkbenchExoskeletonClient.TryParseArguments(args.GetString()!, out WorkbenchDelegateArgs? wbArgs, out string wbErr))
            {
                envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.WorkbenchDelegate, id.GetString()!, message.Clone(),
                    Error: "invalid_arguments:" + wbErr, RejectedExtras: extras);
                envelope.Response.Outcome = "accepted_tool_call_invalid";
                return "";
            }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.WorkbenchDelegate, id.GetString()!, message.Clone(),
                RejectedExtras: extras, Workbench: wbArgs);
            envelope.Response.Outcome = "accepted_tool_call";
            return "";
        }
        if (toolName == ScreenToolName)
        {
            if (!offer.Screen || !request.ScreenshotNative || !request.CanRequestScreen)
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!,
                    "Screenshot tool is unavailable or already used")) return "";
                return RejectCompletion(envelope, "rejected_screen_request", "Screenshot tool is unavailable or already used");
            }
            try
            {
                using JsonDocument arguments = JsonDocument.Parse(args.GetString()!);
                if (arguments.RootElement.ValueKind != JsonValueKind.Object
                    || arguments.RootElement.EnumerateObject().MoveNext())
                {
                    if (TryBatchReject(envelope, calls, message, id.GetString()!,
                        "Screenshot tool accepts an empty object only")) return "";
                    return RejectCompletion(envelope, "invalid_tool_arguments", "Screenshot tool accepts an empty object only");
                }
            }
            catch (JsonException)
            {
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!,
                    "Screenshot tool arguments were not valid JSON")) return "";
                return RejectCompletion(envelope, "invalid_tool_arguments", "Screenshot tool arguments were not valid JSON");
            }
            }
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.Screen, id.GetString()!, message.Clone(),
                null, "", extras);
            envelope.Response.Outcome = "accepted_tool_call";
            return "";
        }

        if (toolName == ReviewContext.ToolName)
        {
            if (!offer.Review && offer.StopTarget == null)
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!, "Review was not declared for this HTTP")) return "";
                return RejectCompletion(envelope, "rejected_review_request", "Review was not declared for this HTTP");
            }
            if (!ParseReviewArguments(args.GetString()!, envelope.DialogueRequest, out ReviewToolArgs? reviewArgs, out string argumentError))
            {
                envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.Review, id.GetString()!, message.Clone(),
                    null, "invalid_arguments:" + argumentError, extras);
                envelope.Response.Outcome = "accepted_tool_call_invalid";
                return "";
            }
            if (reviewArgs!.Mode == "archive" && !offer.Archive)
            {
                if (TryBatchReject(envelope, calls, message, id.GetString()!, "Archive mode was not declared for this HTTP")) return "";
                return RejectCompletion(envelope, "rejected_archive_request", "Archive mode was not declared for this HTTP");
            }
            var declaredStop = reviewArgs!.Mode == "stop" && offer.StopTarget?.Id == reviewArgs.OperationId
                ? offer.StopTarget : null;
            if ((!offer.Review || !request.ReviewToolEnabled) && declaredStop == null)
            {
                if(TryBatchReject(envelope,calls,message,id.GetString()!,"Only stop is permitted without a current read grant"))return "";
                return RejectCompletion(envelope,"rejected_review_request","Only stop is permitted without a current read grant");
            }
            if (declaredStop != null)
            {
                envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.Review,
                    id.GetString()!, message.Clone(), reviewArgs, RejectedExtras: extras, DeclaredStopTarget: declaredStop);
                envelope.Response.Outcome = "accepted_tool_call";
                return "";
            }
            if (RejectExpiredExecution(envelope, calls, message)) return "";
            if (!request.CanExecuteNativeTool)
                return RejectCompletion(envelope, "attempt_limit", "Tool execution is no longer permitted");
            bool control = reviewArgs!.Mode is "take" or "status" or "stop";
            if(!control && reviewArgs.OperationId.Length>0)
            {
                var process=request.ReviewStore==null?null:request.ReviewHandoff?.Find(request,request.ReviewStore,reviewArgs.OperationId);
                if(process==null||!request.JoinReviewProcess(process))
                {envelope.PendingNativeCall=new PendingNativeCall(NativeToolKind.Review,id.GetString()!,message.Clone(),reviewArgs,"limit:operation_unavailable",extras);return "";}
            }
            bool reconsider = reviewArgs!.Mode == "reconsider";
            if(reconsider&&!offer.Reconsider)
            {envelope.PendingNativeCall=new PendingNativeCall(NativeToolKind.Review,id.GetString()!,message.Clone(),reviewArgs,"limit:reconsider_not_offered",extras);return "";}
            if(reviewArgs.Mode is "history" or "artifact" or "revisit" or "thought" or "paper" or "archive")request.ChatHistoryBudgetActive=true;
            string rejection="";
            if (!control && !request.TryAcceptReviewCall(reconsider, out rejection, reviewArgs))
            {
                envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.Review, id.GetString()!, message.Clone(),
                    reviewArgs, "limit:" + rejection, extras);
                envelope.Response.Outcome = "accepted_tool_call_limit";
                return "";
            }
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.Review, id.GetString()!, message.Clone(),
                reviewArgs, "", extras);
            envelope.Response.Outcome = "accepted_tool_call";
            return "";
        }

        if (TryBatchReject(envelope, calls, message, id.GetString()!,
            "Unsupported tool name: " + toolName)) return "";
        // A syntactically valid but unknown name is never translated into an action.
        // Once per request, let the model see the rejection and choose again or stop.
        if (!request.RecoveredUnknownTool && request.CanExecuteNativeTool
            && toolName.Length <= 64 && toolName.All(c => c < 128 && (char.IsLetterOrDigit(c) || c is '_' or '-')))
        {
            request.RecoveredUnknownTool = true;
            envelope.PendingNativeCall = new PendingNativeCall(NativeToolKind.RejectAll, id.GetString()!, message.Clone(),
                RejectedExtras: new[] { new RejectedToolCall(id.GetString()!,
                    "没有这个工具，未执行任何动作。只使用本轮已声明的函数名，或直接结束。", "unknown_tool") });
            envelope.Response.Outcome = "accepted_tool_call_not_executed";
            return "";
        }
        return RejectCompletion(envelope, "invalid_tool_response", "Unsupported tool name: " + toolName);
    }

    private static object ScreenToolResult(string id, DialogueRequest request)
    {
        VisionImage? frame = request.Frame;
        bool captured = frame is { DataUrl.Length: > 0 };
        string receipt = JsonSerializer.Serialize(new
        {
            source = "program_screen_capture",
            status = captured ? "captured" : "unavailable",
            outcome = frame?.CaptureOutcome ?? "capture_failed",
            captured_at = captured ? frame!.CapturedAt.ToString("O") : null,
            sha256 = captured ? frame!.Sha256 : null,
            frame_ref = captured ? request.OfferFrame(frame) : null,
            meaning = captured
                ? "这是工具返回时取得的当前屏幕，替代请求开始时的未附图状态；不保证等于玩家发话时的画面。画面中的莉莉丝是你本人。"
                : "本次没有取得可用画面，不提供旧图，也不证明玩家没有展示图片；接着原来的交流。"
        }, DialogueMaterialEnvelope.DataJson);
        return new { role = "tool", tool_call_id = id,
            content = captured ? (object)BuildImageContent(receipt, new[] { frame! }) : receipt };
    }

    // Tool receipts must describe the material that is actually serialized for
    // the next model request. Both the primary and the secondary read-only call
    // go through this helper so an inspect image is attached in either position,
    // and a receipt can never claim vision_attached when no image was attached.
    private static (object Content, bool Attached) ToolContentWithVision(string receipt, VisionImage? image, BridgeConfig config)
    {
        bool attached = image is { DataUrl.Length: > 0 } && DeepSeekModels.AllowsImages(config);
        string adjusted = SyncVisionAttachedReceipt(receipt, attached);
        return attached
            ? (BuildImageContent(adjusted, new[] { image! }), true)
            : (adjusted, false);
    }

    private static string ReferenceFrame(string receipt, VisionImage image, DialogueRequest request)
    {
        try
        {
            if (JsonNode.Parse(receipt) is JsonObject obj && request.OfferFrame(image) is { } reference)
            {
                obj["frame_ref"] = reference;
                return obj.ToJsonString(ReviewContext.Json);
            }
        }
        catch (JsonException) { }
        return receipt;
    }

    private static string SyncVisionAttachedReceipt(string receipt, bool attached)
    {
        if (string.IsNullOrEmpty(receipt)) return receipt;
        try
        {
            if (JsonNode.Parse(receipt) is not JsonObject obj
                || !obj.TryGetPropertyValue("vision_attached", out JsonNode? flag)
                || flag is null)
                return receipt;
            bool claimed;
            try { claimed = flag.GetValue<bool>(); }
            catch { return receipt; }
            if (claimed == attached) return receipt;
            obj["vision_attached"] = attached;
            obj["meaning"] = attached
                ? "已把你房间里的这张图片画面直接递到眼前；按实际看到的细节自然回应即可。"
                : "当前模型不支持图像输入，仅确认文件存在，无法看到画面内容。";
            return obj.ToJsonString(ReviewContext.Json);
        }
        catch (JsonException) { return receipt; }
    }

    private async Task<string?> SendNativeToolCompletionAsync(
        BridgeConfig config, Dictionary<string, object> payload, List<object> messages,
        string purpose, ApiResult envelope, CancellationToken token,
        IReadOnlyList<string> runtimeBlocks, IReadOnlyList<MemoryTurn>? history,
        HistoryProjectionSummary historyProjection, bool imageAttached, MemoryStore? memoryOwner, string userText,
        bool requireVisibleText, Func<Task<SemanticMessageRefresh?>>? refreshMaterials = null)
    {
        DialogueRequest request = envelope.DialogueRequest!;
        request.ResetRevisitToolContext(); // This actual transcript only; the once-per-request receipt survives rebuilding.
        int successful = 0, prompts = 0, completions = 0, reasoning = 0, hits = 0, misses = 0;
        ApiResult current = envelope;
        int baseCount=messages.Count;
        bool repairPrivateMarkup = false, finishReplyOnly = false, roomStopped = false;
        bool readsOnly = true, easedThinking = false;
        bool writingCode = false;
        int initialTokens = payload.TryGetValue("max_tokens", out var initial) && initial is int limit ? limit : 0;
        // Receipts only live alongside this actual native transcript. They are
        // never reused in a later turn or a freshly rebuilt completion chain.
        var readReceipts = new NativeReadReceipts();
        var bench = config.IsLocal ? new LocalWorkbench() : null;
        async Task RefreshBoundary()
        {
            if(request.SemanticMaterial is { } state)
            {
                state.ProtocolMessages.Clear();state.ProtocolMessages.AddRange(messages.Skip(baseCount));
            }
            if(refreshMaterials==null)return;
            var prepared=await refreshMaterials().ConfigureAwait(false);
            if(prepared==null)return;
            var actualProtocol=messages.Skip(baseCount).ToArray();
            messages.Clear();messages.AddRange(prepared.Messages);baseCount=messages.Count;messages.AddRange(actualProtocol);
            runtimeBlocks=prepared.RuntimeBlocks;history=prepared.History;historyProjection=prepared.Projection;
            current.PublicViewSources=envelope.PublicViewSources;
        }
        try
        {
            for (int round = 0; ; round++)
            {
                if (request.WorkPrototype is { } work && work.Outcome != "running") request.Cancel();
                token.ThrowIfCancellationRequested();
                current = new ApiResult { NativeToolsSent = true };
                current.CopyRequestFrom(envelope);
                await RefreshBoundary().ConfigureAwait(false);
                current.PublicViewSources=envelope.PublicViewSources;
                // A native tool continuation reuses its actual transcript. If a
                // supplied B view becomes unavailable/withdrawn, do not resend
                // it under a local-storage fallback label.
                if (round > 0 && !CheckB1Continuation(config, request, memoryOwner, userText, current))
                    return null;
                // Reserve another HTTP for the tool result before offering a tool.
                // Capability can change after a tool result. Refresh declarations
                // for every outbound round without rewriting its native transcript.
                if(!MethodProtocolPermitted(request))
                { current.Error="Method source changed; obsolete protocol will not be replayed";current.Response.Outcome="method_source_changed";return null; }
                request.ReviewAuxiliaryBudgetAllowed=CanBudgetReconsider(config,request,payload,messages);
                request.PreparingWorkMaterial = request.AvailableWorkReferenceRead() is { InlineEntries.Length: > 0, LocalDispatchAt: not null };
            PrepareNativeOffer:
                request.MethodHttpOffer=PrepareMethodOffer(request,memoryOwner);
                object[] tools = NativeToolDefinitions(request, out NativeToolOffer offer);
                // Reuse the actual transcript and previous receipts. A missing
                // final response cannot start another action or replay a write.
                if (finishReplyOnly || bench?.AtRest == true) offer = offer with { SelectionAllowed = false };
                if (easedThinking) offer = offer with { ReducedThinking = true };
                current.NativeToolOffer = offer;
                if (initialTokens > 0 && !config.IsOpenAI)
                    payload["max_tokens"] = writingCode && offer.Code && offer.SelectionAllowed
                        ? Math.Max(initialTokens, config.CraftMaxTokens) : initialTokens;
                // A low-effort reasoning transcript can continue at high.
                // An off transcript lacks reasoning_content. Never forge it or
                // replay an operation to change modes halfway through a turn.
                if (!config.IsOpenAI && writingCode && offer.Code && offer.SelectionAllowed && !easedThinking
                    && config.CraftThinkingMode == "high" && request.Generation.Selection != "manual_override"
                    && request.Generation.Thinking && payload.TryGetValue("reasoning_effort", out var before)
                    && before is "low" && config.DialogueAutoThinkingEnabled)
                    payload["reasoning_effort"] = "high";
                // On DeepSeek an unavailable declaration can still induce
                // private tool markup in normal text on the final HTTP.
                if (!offer.SelectionAllowed && !config.IsOpenAI) tools = Array.Empty<object>();
                bool pin = config.IsLocal && round==0 && tools.Length==1 && offer.LilithRoom && offer.SelectionAllowed
                    && request.IsAutonomousImpulse && request.SharedTurn is { PlayTurn:true } slip
                    && request.GameWriting && request.GameChoices?.ContainsKey("write")==true
                    && BridgeController.IsHunt(slip.EntryHash);
                if (pin)
                {
                    tools = Array.Empty<object>();
                    current.NativeToolsSent=false;
                    payload["grammar"]=LocalProtocol.MapSlip;
                }
                if (tools.Length > 0)
                {
                    payload["tools"] = tools;
                    // Only this table is offered, including the option to pass. DeepSeek
                    // does not accept "required" during thinking. A normal chat remains auto.
                    bool table = !config.IsOpenAI && (!request.Generation.Thinking || easedThinking)
                        && request.SharedTurn?.PlayTurn == true && request.GameChoices != null
                        && offer.LilithRoom && !request.SharedFinished && tools.Length==1;
                    payload["tool_choice"] = !offer.SelectionAllowed ? "none" : table ? "required" : "auto";
                }
                else
                {
                    payload.Remove("tools");
                    payload.Remove("tool_choice");
                }
                if (!config.IsOpenAI && payload.TryGetValue("max_tokens", out var maximum) && maximum is int budget)
                    current.Response.MaxOutputTokens = budget;
                object? methodHost=null;
                if(offer.Methods is { } methodOffer)
                {
                    request.MethodProtocolSources.AddRange(methodOffer.Methods.SelectMany(m=>m.Sources));
                    if(methodOffer.Methods.Length>0)request.MethodProtocolEpoch=methodOffer.Epoch;
                    methodHost=MethodHostMessage(request,methodOffer);messages.Add(methodHost);
                }
                object? workReceipt = request.WorkPrototype?.ReceiptMessage();
                if(workReceipt!=null)messages.Add(workReceipt);
                object? revisitOfferMsg = !request.IsAutonomousImpulse && round > 0 && offer.RevisitTargets is { Length: > 0 } && request.RevisitToolTargets.Count > 0
                    ? new { role = "system", content = RevisitActionOfferContext(offer.RevisitTargets) }
                    : null;
                if (revisitOfferMsg != null) messages.Add(revisitOfferMsg);
                // Optional previous-turn work data is separate from native tool protocol.
                // Fit after declarations/host receipts, against the complete adapted request.
                object? previousWork = FitPreviousWorkMaterial(config, payload, messages, request);
                if (previousWork == null && request.PreparingWorkMaterial)
                {
                    if(workReceipt!=null)messages.Remove(workReceipt);
                    if(methodHost!=null)messages.Remove(methodHost);
                    request.PreparingWorkMaterial=false;
                    goto PrepareNativeOffer; // One retry without the optional body or its method-tracking restriction.
                }
                if (previousWork != null)
                { request.BindPreviousWorkMaterial(); messages.Insert(1, previousWork); }
                request.PreparingWorkMaterial=false;
                // Only this retry sees a fixed status. Do not replay the rejected
                // content or repeat any already-executed tool or captured frame.
                object? correction = roomStopped ? new { role = "system",
                    content = "小房间这轮操作到此为止。最后提交的那步没执行。此前实际回执仍有效，后台制作可以跨轮进行。"
                        + (request.IsAutonomousImpulse ? "可以就停在这里，不必特意开口。" : "") }
                    : bench?.AtRest == true ? new { role = "system",
                    content = "刚才又碰到同一处了。先在这里歇手。交到对方手里的东西有交付记录，草稿还在你手里。"
                        + (request.IsAutonomousImpulse ? "可以安静结束。" : "") }
                    : finishReplyOnly ? new { role = "system",
                    content = request.IsAutonomousImpulse
                        ? "已返回的结果仍有效。只能提交正文。没有想公开的话就用 {\"text\":\"\"}。"
                        : "刚才没有收到可显示的完整正文。已返回的工具结果仍有效。直接回应对方，不重复操作。" }
                    : repairPrivateMarkup ? new { role = "system",
                    content = "上次输出中有写进正文的工具格式，整条未展示，其中的文字没有执行效果。"
                        + (offer.SelectionAllowed && tools.Length > 0
                            ? "需要操作时只用当前提供的原生工具，等回执后再说。" : "本次只需给出回复。")
                        + "此前真实工具回执仍有效。正文只写想公开的内容。" }
                    : successful > 0 && (request.TrialCredits + request.ExecutionCredits > 0) && (!offer.SelectionAllowed || tools.Length == 0)
                        ? new { role = "system", content = "这一轮的操作已停。以实际回执为准。这次只收正文，正文里的动作无效。"
                            + (request.IsAutonomousImpulse ? "没有要说的话可以用 {\"text\":\"\"}。" : "") }
                        : null;
                if (pin) correction=new { role="user", content=LocalProtocol.PinNote };
                if (correction != null) messages.Add(correction);
                repairPrivateMarkup = false;
                payload["messages"] = messages.ToArray();
                // RefreshBoundary can run again after a native call arrives.
                // Report the base the model actually asked about, not a later one.
                var askedFrom = request.PreparedPresentation;
                CaptureExpressionSourceFootprint(memoryOwner,request,history,current,imageAttached);
                string? text;
                try
                {
                    text = await SendCompletionAsync(config, config.Model, SerializeTimed(payload),
                        "main", round == 0 ? purpose : purpose + ":tool", current, token,
                        runtimeBlocks, history, historyProjection).ConfigureAwait(false);
                }
                finally
                {
                    if(correction!=null)messages.Remove(correction);
                    if(revisitOfferMsg!=null)messages.Remove(revisitOfferMsg);
                    if(previousWork!=null)messages.Remove(previousWork);
                    if(workReceipt!=null)messages.Remove(workReceipt);
                    if(methodHost!=null)messages.Remove(methodHost);
                }
                prompts += current.PromptTokens; completions += current.CompletionTokens;
                reasoning += current.ReasoningTokens; hits += current.PromptCacheHitTokens;
                misses += current.PromptCacheMissTokens;
                if (pin)
                {
                    // This is a single private board response. It has no speech
                    // fallback and cannot synthesize a native call or call id.
                    if (text==null || current.Response.FinishReason!="stop") return null;
                    successful++;
                    request.ObserveResponse(imageAttached,current.Response.HttpStatus);
                    token.ThrowIfCancellationRequested();
                    await RefreshBoundary().ConfigureAwait(false);
                    if(!CheckB1Continuation(config, request, memoryOwner, userText, current)) return null;
                    if (!request.CanExecuteNativeTool || request.RoomBudgetSpent || request.UnifiedRoomHandler==null
                        || request.SharedFinished || request.IsCancelled || ReviewDeadlineReached(offer.Budget)) return null;
                    string line=text.Trim();
                    bool pass=line=="过";
                    if(!pass && (line.Length<4 || line[0]<'A' || line[0]>'L' || line[1]<'1' || line[1]>'8'
                        || line[2]!=' ' || string.IsNullOrWhiteSpace(line.Substring(3))))return null;
                    string step=pass? ReviewContext.Serialize(new {action="pass"}) : ReviewContext.Serialize(new {action="write",line});
                    if(LilithRoomTool.TryParseForTurn(request,step,out var pinArgs,out _) && pinArgs!=null)
                    {
                        request.RoomCallsThisTurn++;
                        await request.UnifiedRoomHandler(pinArgs,token).ConfigureAwait(false);
                    }
                    return null;
                }
                if (text == null)
                {
                    if (!finishReplyOnly && successful > 0 && request.RemainingHttpAttempts == 0
                        && !offer.SelectionAllowed && current.Response.Outcome == "private_markup_in_content"
                        && !ReviewDeadlineReached(current.NativeToolOffer?.Budget) && request.ReserveBodyRepair())
                    {
                        // Body only. The malformed material never enters messages.
                        finishReplyOnly = true;
                        request.RetriedPrivateMarkup = true;
                        request.ObserveResponse(imageAttached, current.Response.HttpStatus);
                        continue;
                    }
                    if (finishReplyOnly || request.RetriedPrivateMarkup || request.RemainingHttpAttempts <= 0
                        || request.IsCancelled || token.IsCancellationRequested
                        || ReviewDeadlineReached(current.NativeToolOffer?.Budget)) return null;
                    if (current.Response.TruncatedProgram && !config.IsOpenAI && !writingCode
                        && request.CanChooseNativeTool && initialTokens > 0 && initialTokens < config.CraftMaxTokens)
                    {
                        writingCode = true;
                        request.ObserveResponse(imageAttached, current.Response.HttpStatus);
                        continue;
                    }
                    // A length stop with no text produced no accepted protocol. Give
                    // Flash one chance to act using the very same read results.
                    // Never re-enter execution after a write, click or opaque tool.
                    if (!easedThinking && readsOnly && !config.IsOpenAI && config.Model == DeepSeekModels.Flash
                        && request.ReviewBudget == null && request.Generation.Selection != "manual_override"
                        && payload.TryGetValue("reasoning_effort", out object? effort) && effort is "high" or "low"
                        && current.Response is { Outcome: "rejected_finish_reason", FinishReason: "length", ContentChars: 0 }
                        && current.CompletionTokens > 0 && current.ReasoningTokens > 0
                        && (current.ReasoningTokens == current.CompletionTokens
                            || (successful > 0 && request.UnifiedRoomHandler != null && current.ReasoningTokens >= current.CompletionTokens / 2)))
                    {
                        easedThinking = true;
                        payload["thinking"] = new { type = "disabled" };
                        payload.Remove("reasoning_effort");
                        NativeEventLog.Trace("model.reasoning_budget_retry", "mod", "system", purpose,
                            $"reasoning={current.ReasoningTokens};after_reads={successful};retry_effort=off");
                    }
                    else if (successful > 0 && !readsOnly && !config.IsOpenAI && config.Model == DeepSeekModels.Flash
                        && current.Response is { Outcome: "rejected_finish_reason", FinishReason: "length", ContentChars: 0 }
                        && request.TrialCredits + request.ExecutionCredits > 0 && current.ReasoningTokens > 0)
                    {
                        // After input a fresh action is out of the question. Keep
                        // the receipts and close the transcript without tools.
                        finishReplyOnly = true;
                        payload["thinking"] = new { type = "disabled" };
                        payload.Remove("reasoning_effort");
                    }
                    else if (request.RoomBudgetSpent && successful > 0 && current.Response.Outcome == "room_turn_finished")
                    {
                        roomStopped = true;
                        finishReplyOnly = true;
                    }
                    else if (current.Response.Outcome == "private_markup_in_content")
                    {
                        request.RetriedPrivateMarkup = true;
                        repairPrivateMarkup = true;
                        if (!config.IsOpenAI && !easedThinking && config.Model == DeepSeekModels.Flash
                            && request.SharedTurn?.PlayTurn == true && request.GameChoices != null
                            && offer.SelectionAllowed && !request.SharedFinished && successful==0 && readsOnly
                            && request.Generation.Thinking && request.Generation.Selection!="manual_override")
                        {
                            // No valid call, no effect and no transcript to replay. Discard
                            // the markup; let the game receive a new native decision.
                            easedThinking = true;
                            payload["thinking"] = new { type = "disabled" };
                            payload.Remove("reasoning_effort");
                        }
                    }
                    else if ((current.Response.Outcome == "reasoning_only_stop"
                            || current.Response is { Outcome: "rejected_finish_reason", FinishReason: "length" })
                        && successful > 0 && requireVisibleText && !request.IsAutonomousImpulse && request.UserEventId.Length > 0)
                        finishReplyOnly = true;
                    else return null;
                    request.ObserveResponse(imageAttached, current.Response.HttpStatus);
                    continue;
                }
                successful++;
                request.ObserveResponse(imageAttached, current.Response.HttpStatus);
                if (current.PendingNativeCall is not { } primary) return text;
                readsOnly &= Observation(primary) && (primary.Alongside == null || primary.Alongside.All(Observation));
                token.ThrowIfCancellationRequested();
                // Every retained assistant message derives from this HTTP's
                // immutable offer, including invalid direct calls and extras.
                // A refreshed base must not requalify its old free text.
                if(offer.Methods is { } methodSnapshot)
                {
                    request.MethodProtocolSources.AddRange(methodSnapshot.Sources);
                    request.MethodProtocolEpoch=methodSnapshot.Epoch;
                    if(methodSnapshot.TrackingError.Length>0)request.MethodProtocolUntracked=true;
                }
                request.RetainReflectionProtocolBasis(); // Only an accepted, retained model protocol message derives from this actual HTTP.
                messages.Add(primary.AssistantMessage);
                await RefreshBoundary().ConfigureAwait(false);
                if (!CheckB1Continuation(config, request, memoryOwner, userText, current))
                    return null;
                // The deadline can also cross after parsing while material
                // refresh awaits. Do not execute a step accepted just before it.
                if (primary.Kind != NativeToolKind.RejectAll && primary.DeclaredStopTarget == null
                    && ReviewDeadlineReached(current.NativeToolOffer?.Budget))
                {
                    RejectExpiredExecution(current, primary.AssistantMessage.GetProperty("tool_calls"), primary.AssistantMessage);
                    primary = current.PendingNativeCall!;
                }
                // A completed, validated expression may be displayed by an
                // explicitly attached harness while the actual tool runs.
                if (request.SharedTurn?.PlayTurn != true)
                    OfferWorkPrelude(request, primary, current, userText, memoryOwner);
                foreach (var (call, denied) in InModelOrder(primary))
                {
                    token.ThrowIfCancellationRequested();
                    if (denied != null)
                    {
                        messages.Add(new { role = "tool", tool_call_id = denied.Id,
                            content = ReviewContext.Serialize(new { status = "not_executed", reason = denied.Reason, error = denied.Message }) });
                        continue;
                    }
                    if (primary.Alongside != null && (!request.CanExecuteNativeTool || request.IsCancelled
                        || ReviewDeadlineReached(current.NativeToolOffer?.Budget)))
                    {
                        messages.Add(new { role = "tool", tool_call_id = call.Id,
                            content = ReviewContext.Serialize(new { status = "not_executed", reason = "read_window_closed" }) });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.RevisitAction)
                    {
                        string receipt = await ExecuteRevisitAction(request, call, current).ConfigureAwait(false);
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.ExpressionYield)
                    {
                        string receipt = ExecuteExpressionYield(request, call, current, memoryOwner);
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.PresentChoices)
                    {
                        string receipt;
                        if (call.Error.Length > 0 || call.ChoicePlan == null)
                            receipt = ReviewContext.Serialize(new { status = "invalid_arguments", reason = ReviewErrorReason(call.Error) });
                        else if (request.PresentChoicesCalledThisTurn)
                            receipt = ReviewContext.Serialize(new { status = "already_staged", reason = "one_choice_prompt_per_turn" });
                        else
                        {
                            request.PresentChoicesCalledThisTurn = true;
                            receipt = request.PresentChoicesHandler!(call.ChoicePlan);
                        }
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.ScheduleAmbush)
                    {
                        string receipt;
                        if (call.Error.Length > 0)
                            receipt = ReviewContext.Serialize(new { status = "invalid_arguments", reason = ReviewErrorReason(call.Error) });
                        else if (request.ScheduleAmbushCalledThisTurn)
                            receipt = ReviewContext.Serialize(new { status = "already_scheduled", reason = "one_ambush_per_turn" });
                        else
                        {
                            request.ScheduleAmbushCalledThisTurn = true;
                            receipt = request.ScheduleAmbushHandler!(call.AmbushDelaySeconds, call.AmbushNote, request.IsAutonomousImpulse);
                        }
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.WebForage)
                    {
                        string receipt;
                        if (call.Error.Length > 0 || call.WebForage == null)
                            receipt = ReviewContext.Serialize(new { status = "invalid_arguments", reason = ReviewErrorReason(call.Error) });
                        else if (request.WebForageCallsThisTurn >= 2)
                            receipt = ReviewContext.Serialize(new { status = "limit_reached", reason = "max_web_forage_calls_per_turn" });
                        else
                        {
                            request.WebForageCallsThisTurn++;
                            // Runs in isolated cloud sub-call; transient result never enters MemoryStore/Profile/B1.
                            receipt = await request.WebForageHandler!(call.WebForage, token).ConfigureAwait(false);
                            if ((request.CanUseEncounterText || request.CanCompute) && request.RequestConfig.EmbodiedWebForageEnabled
                                && !token.IsCancellationRequested && DraftWebExcerpt.FromReceipt(receipt) is { } result)
                            {
                                request.WebExcerpts.Add(result);
                                if (request.CanCompute && JsonNode.Parse(receipt) is JsonObject info)
                                {
                                    info["input_ref"] = "#web" + request.WebExcerpts.Count;
                                    receipt = info.ToJsonString(ReviewContext.Json);
                                }
                            }
                        }
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.StageAct)
                    {
                        string receipt;
                        if (call.Error.Length > 0 || call.StageAct == null)
                            receipt = ReviewContext.Serialize(new { status = "invalid_arguments", reason = ReviewErrorReason(call.Error) });
                        else if (request.StageActCalledThisTurn)
                            receipt = ReviewContext.Serialize(new { status = "limit_reached", reason = "one_stage_act_per_turn" });
                        else
                        {
                            request.StageActCalledThisTurn = true;
                            receipt = await request.StageActHandler!(call.StageAct, token).ConfigureAwait(false);
                        }
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.LeaveLine)
                    {
                        token.ThrowIfCancellationRequested();
                        string receipt = StagePrivateLine(request, memoryOwner, call.Line, Path.Combine(DataPaths.Root(), "LilithRoom"));
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.EncounterText)
                    {
                        token.ThrowIfCancellationRequested();
                        string receipt;
                        if (call.Error.Length > 0 || call.EncounterText == null)
                        {
                            receipt = ReviewContext.Serialize(new { status = "invalid_arguments", reason = ReviewErrorReason(call.Error) });
                        }
                        else
                        {
                            request.EncounterWorkspace ??= new SealedEncounterWorkspace(DataPaths.Root());
                            var action = call.EncounterText;
                            if (action.Action == "write_draft") action = action with { StoredBy = ModelReceipt.Capture(current) };
                            receipt = EncounterTextTool.Execute(request.EncounterWorkspace, action, request);
                        }
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.InspectInterventions)
                    {
                        token.ThrowIfCancellationRequested();
                        string receipt = call.Error.Length > 0 || call.Intervention == null
                            ? ReviewContext.Serialize(new { status = "invalid_arguments", reason = ReviewErrorReason(call.Error) })
                            : call.Intervention.Action != "trace_words" && !request.CanInspectInterventions
                            ? ReviewContext.Serialize(new { status = "not_executed", reason = "read_only" })
                            : call.Intervention.Action == "link_discussion"
                            ? SystemInterventionInspector.LinkDiscussion(DataPaths.Root(),call.Intervention.InterventionId,request)
                            : SystemInterventionInspector.ExecuteFromTurn(config, DataPaths.Root(), purpose, call.Intervention,
                                askedFrom, askedFrom != null && !ReferenceEquals(askedFrom, request.PreparedPresentation), request);
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.Code)
                    {
                        if (call.Code == null || !request.CanCompute)
                        {
                            var failure = ReviewContext.Serialize(new { status = "not_executed", reason = call.Error });
                            bench?.Observe(call.Code, failure, null);
                            messages.Add(new { role = "tool", tool_call_id = call.Id, content = failure });
                            continue;
                        }
                        if (bench != null && bench.AlreadyGiven(call.Code, out var delivered))
                        {
                            messages.Add(new { role = "tool", tool_call_id = call.Id, content = delivered });
                            continue;
                        }
                        writingCode = true;
                        request.OfferedPresentation = askedFrom;
                        var result = await request.CellHandler!(call.Code, token).ConfigureAwait(false);
                        if (bench != null) result = bench.Observe(call.Code, result.Receipt, result.Image);
                        var returned = ToolContentWithVision(result.Receipt, result.Image, config);
                        if (returned.Attached) imageAttached = true;
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = returned.Content });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.LilithRoom)
                    {
                        if (call.Error.Length > 0 || call.RoomTool == null)
                        {
                            messages.Add(new { role = "tool", tool_call_id = call.Id, content = ReviewContext.Serialize(new { status = "invalid_arguments", reason = ReviewErrorReason(call.Error) }) });
                            continue;
                        }
                        if (request.RoomBudgetSpent)
                        {
                            messages.Add(new { role = "tool", tool_call_id = call.Id, content = ReviewContext.Serialize(new { status = "limit_reached", reason = "max_room_calls_per_turn" }) });
                            continue;
                        }
                        request.RoomCallsThisTurn++;
                        if (call.RoomTool.Action is "inspect" or "preview" or "trial" && !string.IsNullOrWhiteSpace(call.RoomTool.Path))
                            PrivateLineSourceGuard.ObserveRoomRead(request, call.RoomTool.Path);
                        (string roomReceipt, VisionImage? roomImg) = await request.UnifiedRoomHandler!(call.RoomTool, token).ConfigureAwait(false);
                        // The model has already answered on the board. Keep the
                        // accepted tool receipt, do not ask for a second speech
                        // bubble which could give away the just-authored riddle.
                        if (request.AnsweredInGame && request.IsAutonomousImpulse && request.SharedTurn?.PlayTurn == true)
                            return null;
                        if (roomImg != null && request.CanCompute && DeepSeekModels.AllowsImages(config))
                            roomReceipt = ReferenceFrame(roomReceipt, roomImg, request);
                        var roomContent = ToolContentWithVision(roomReceipt, roomImg, config);
                        if (roomContent.Attached) imageAttached = true;
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = roomContent.Content });
                        continue;
                    }
                    if (call.Kind is NativeToolKind.RoomRead or NativeToolKind.RoomWrite or NativeToolKind.RoomPreview or NativeToolKind.RoomPresent)
                    {
                        if (call.Error.Length > 0)
                        {
                            messages.Add(new { role = "tool", tool_call_id = call.Id, content = ReviewContext.Serialize(new { status = "invalid_arguments", reason = ReviewErrorReason(call.Error) }) });
                            continue;
                        }
                        if (request.RoomBudgetSpent)
                        {
                            messages.Add(new { role = "tool", tool_call_id = call.Id, content = ReviewContext.Serialize(new { status = "limit_reached", reason = "max_room_calls_per_turn" }) });
                            continue;
                        }
                        request.RoomCallsThisTurn++;
                        if (call.Kind == NativeToolKind.RoomRead)
                        {
                            string receipt = request.RoomReadHandler!(call.RoomPath);
                            messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                            continue;
                        }
                        if (call.Kind == NativeToolKind.RoomWrite)
                        {
                            string receipt = request.RoomWriteHandler!(call.RoomPath, call.RoomContent);
                            messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                            continue;
                        }
                        (string stageReceipt, VisionImage? previewImg) = call.Kind == NativeToolKind.RoomPreview
                            ? await request.RoomPreviewHandler!(call.RoomPath, token).ConfigureAwait(false)
                            : await request.RoomPresentHandler!(call.RoomPath, call.RoomTitle, call.RoomWidth, call.RoomHeight, token).ConfigureAwait(false);
                        bool attachPreview = previewImg is { DataUrl.Length: > 0 } && DeepSeekModels.AllowsImages(config);
                        messages.Add(new
                        {
                            role = "tool",
                            tool_call_id = call.Id,
                            content = attachPreview ? (object)BuildImageContent(stageReceipt, new[] { previewImg! }) : stageReceipt
                        });
                        if (attachPreview) imageAttached = true;
                        continue;
                    }
                    if (call.Kind == NativeToolKind.WorkbenchDelegate)
                    {
                        string receipt;
                        if (call.Error.Length > 0 || call.Workbench == null)
                            receipt = ReviewContext.Serialize(new { status = "invalid_arguments", reason = ReviewErrorReason(call.Error) });
                        else if (request.WorkbenchCalledThisTurn)
                            receipt = ReviewContext.Serialize(new { status = "limit_reached", reason = "one_workbench_job_per_turn" });
                        else
                        {
                            request.WorkbenchCalledThisTurn = true;
                            receipt = await request.WorkbenchDelegateHandler!(call.Workbench, token).ConfigureAwait(false);
                        }
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = receipt });
                        continue;
                    }
                    if (call.Kind == NativeToolKind.WorkReference)
                    {
                        string workJson = ExecuteWorkReference(request, call, readReceipts);
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = workJson });
                        continue;
                    }
                    if(call.Kind is NativeToolKind.MethodManage or NativeToolKind.MethodRead)
                    {
                        string methodError=call.Error.Length>0?call.Error:MethodOfferError(request,call.MethodSnapshot,
                            call.Kind==NativeToolKind.MethodRead?call.Method!.Id:"",call.Method!.Revision);
                        if(methodError.Length>0)
                        {
                            messages.Add(new {role="tool",tool_call_id=call.Id,content=ReviewContext.Serialize(SessionReadMethodOwner.Error(methodError))});
                            continue;
                        }
                        if(call.Kind==NativeToolKind.MethodManage)
                        {
                            var o=call.MethodSnapshot!;
                            // Source IO was checked above. This short commit gate only
                            // linearizes cancellation, capability publication and CAS.
                            object receipt=request.CommitMethod(()=>request.MethodCapability?.Permits(o.CapabilityGeneration)==false
                                ?SessionReadMethodOwner.Error("stale_offer"):o.Owner.Manage(o,call.Method!,o.Sources,request));
                            messages.Add(new {role="tool",tool_call_id=call.Id,content=ReviewContext.Serialize(receipt)});
                            continue;
                        }
                    }
                    if (call.Kind == NativeToolKind.Screen)
                    {
                        await request.RequestScreenAsync().ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        messages.Add(ScreenToolResult(call.Id, request));
                        imageAttached |= request.Frame is { DataUrl.Length: > 0 };
                        continue;
                    }
                    // Review call: limits and malformed arguments are reported back as a
                    // structured tool result; execution continues with the main model.
                    if (call.Error.Length > 0)
                    {
                        messages.Add(new
                        {
                            role = "tool",
                            tool_call_id = call.Id,
                            content = ReviewContext.Serialize(new
                            {
                                status = ReviewErrorStatus(call.Error),
                                reason = ReviewErrorReason(call.Error),
                                mode = call.Review?.Mode ?? "read",
                                records = Array.Empty<object>(),
                                sources = Array.Empty<object>(),
                                review_note = ""
                            })
                        });
                        continue;
                    }
                    if (memoryOwner == null)
                    {
                        messages.Add(new
                        {
                            role = "tool",
                            tool_call_id = call.Id,
                            content = ReviewContext.Serialize(new
                            {
                                status = "unavailable",
                                reason = "memory_store_unbound",
                                records = Array.Empty<object>(),
                                sources = Array.Empty<object>(),
                                review_note = ""
                            })
                        });
                        continue;
                    }
                    if(request.B1DisabledForRequest && call.Review is { } reviewArgs
                        && reviewArgs.SourceRefs.Any(reference=>request.B1RetiredPackets.Any(packet=>packet.ShortRefs.ContainsKey(reference))))
                    {
                        messages.Add(new { role="tool",tool_call_id=call.Id,content=ReviewContext.Serialize(new{
                            status="not_executed",reason="retired_b1_reference",records=Array.Empty<object>(),sources=Array.Empty<object>(),review_note=""})});
                        continue;
                    }
                    ReviewToolOutcome outcome;
                    if(call.Review!.Mode is "take" or "status" or "stop")
                    {
                        var process=request.ReviewHandoff?.Find(request,memoryOwner,call.Review.OperationId);
                        if(process==null)outcome=ReviewProcess.Empty("unavailable","operation_not_found");
                        else if (call.DeclaredStopTarget != null && !ReferenceEquals(process, call.DeclaredStopTarget))
                            outcome = ReviewProcess.Empty("unavailable", "operation_not_found");
                        else if(call.Review.Mode=="stop")
                        {
                            if (ReviewDeadlineReached(process)) process.Stop("expired");
                            else process.Stop();
                            // Expiry retains the original shared cap for normal
                            // finalization; it never renews the reading authority.
                            if (process.State != "expired") request.ReviewBudget=null;
                            outcome=process.Status();
                        }
                        else if(call.Review.Mode=="status")outcome=process.Status();
                        else outcome=process.Take(memoryOwner,request);
                    }
                    else if(request.ReviewHandoff is { } handoff)
                    {
                        outcome=await request.StartReview(()=> {
                            var process=handoff.Start(request,memoryOwner);
                            return process==null?Task.FromResult(ReviewProcess.Empty("not_executed","handoff_dependency_changed"))
                                :process.Start(call.Review,t=>ExecuteReviewToolAsync(config,request,call,memoryOwner,t,historyProjection));
                        }).ConfigureAwait(false);
                    }
                    else outcome=await ExecuteReviewToolAsync(config,request,call,memoryOwner,token,historyProjection).ConfigureAwait(false);
                    if(call.Kind==NativeToolKind.MethodRead)
                    {
                        MethodOutcomeBoundaryForTests?.Invoke(request);
                        string error=MethodOfferError(request,call.MethodSnapshot,call.Method!.Id,call.Method.Revision);
                        using var methodResult=JsonDocument.Parse(outcome.Json);
                        call.MethodSnapshot!.Owner.Attempt(call.Method.Id,call.Method.Revision,
                            error.Length>0 ? request.IsCancelled?"cancelled_before_delivery":error
                            : methodResult.RootElement.TryGetProperty("status",out var status)?status.GetString()??"unknown":"unknown");
                        if(error.Length>0)
                        {current.Error="Method execution ownership changed";current.Response.Outcome="method_source_changed";return null;}
                    }
                    successful += outcome.ModelRequests;
                    prompts += outcome.PromptTokens; completions += outcome.CompletionTokens;
                    reasoning += outcome.ReasoningTokens; hits += outcome.PromptCacheHitTokens;
                    misses += outcome.PromptCacheMissTokens;
                    token.ThrowIfCancellationRequested();
                    // Fit each material type using its own projection and continuation contract.
                    if(outcome.ExperienceTraversal!=null)
                        outcome=FitExperienceTraversalOutcome(config,payload,messages,call,request,outcome,readReceipts);
                    else if(outcome.ContextDiscovery!=null)
                        outcome=FitContextDiscoveryOutcome(config,payload,messages,call,request,outcome,readReceipts);
                    else if(outcome.GeneratedReply!=null)
                        outcome=FitGeneratedReplyOutcome(config,payload,messages,call,request,outcome,readReceipts);
                    else if(outcome.LogicalMessage!=null)
                        outcome=FitLogicalMessageOutcome(config,payload,messages,call,request,outcome,readReceipts);
                    else if(outcome.LegacyArchive!=null)
                        outcome=FitLegacyArchive(config,request,call.Review!,memoryOwner,payload,messages,call.Id,outcome,readReceipts);
                    else if(outcome.B1Directory!=null)
                        outcome=FitB1Directory(config,payload,messages,call,request,memoryOwner,outcome,readReceipts);
                    else if(outcome.PaperRead!=null)
                        outcome=FitPaperRead(config,payload,messages,call,request,memoryOwner,outcome,readReceipts);
                    else if(outcome.ThoughtRead!=null)
                        outcome=FitThoughtRead(config,payload,messages,call,request,memoryOwner,outcome,readReceipts);
                    else if(outcome.RevisitRead!=null)
                        outcome=FitRevisitRead(config,payload,messages,call,request,memoryOwner,outcome,readReceipts);
                    else if(outcome.DayArtifacts!=null)
                        outcome=FitDayArtifacts(config,payload,messages,call,request,memoryOwner,outcome,readReceipts);
                    else if(outcome.SourceSnapshot?.HasChatHistory==true)
                        outcome=FitChatHistoryOutcome(config,payload,messages,call,request,memoryOwner,outcome,readReceipts);
                    if (call.Kind == NativeToolKind.Review && call.Review?.Mode is "read" or "discover" or "message" or "history" or "artifact" or "revisit" or "thought" or "paper" or "archive" && outcome.ReadDataVersion.Length > 0)
                        outcome = outcome with { Json = readReceipts.Project(ReviewContext.ToolName,
                            System.Text.Json.JsonSerializer.Serialize(call.Review), outcome.ReadDataVersion, call.Id, outcome.Json) };
                    if(outcome.ExperienceTraversal!=null)
                        outcome = outcome with { Json = TraversalTextReferences.Project(outcome.Json, messages, call.Id) };
                    if(outcome.LegacyArchive!=null)LegacyArchiveBoundaryForTests?.Invoke("before_registration");
                    if (!request.RegisterReviewOutcome(outcome,()=>
                    {
                        if (request.ScopedParticipationRead && call.Review != null && !outcome.IsControlReceipt)
                            request.OwnContinuation = outcome.InspectionBodiesOmitted ? null
                                : ReviewHandoff.ReadContinuation(call.Review, outcome.Json);
                        if (outcome.OpenedFuture != null && !outcome.IsControlReceipt && !outcome.InspectionBodiesOmitted)
                            request.TakeFuture(outcome.OpenedFuture);
                        PrivateLineSourceGuard.ObserveReview(request, outcome);
                        if (call.Kind == NativeToolKind.Review && call.Review?.Mode is not ("status" or "stop" or "take" or "reconsider"))
                            request.NoteLookup(outcome);
                        request.MoreDraft = outcome.LogicalMessage is { DraftRead: {} draft, OfferMoreDraft: true } opened
                            && opened.Pages.All(p => p.BodyIncluded) ? draft with { Page = draft.Page + 1 } : null;
                        request.EarlierConversation = outcome.LogicalMessage is { Earlier: not null } conversation
                            && conversation.Pages.All(p => p.BodyIncluded) ? conversation.Earlier : null;
                        if (outcome.LogicalMessage is { PreviousSession: true, PreviousReply: {} receipt } page
                            && page.Pages.All(p => p.BodyIncluded))
                            request.PreviousReply = receipt;
                        if(outcome.IsControlReceipt)request.ReviewControlReceipts.Add(outcome.Json);
                        else request.ReviewSuppliedText.Add(outcome.Json);
                        messages.Add(new { role = "tool", tool_call_id = call.Id, content = outcome.Json });
                        request.OfferReading(outcome);
                        request.StageB1ReadIndex(call.Id, outcome);
                        request.StageOpenedPage(call.Id, outcome);
                        if (outcome.LogicalMessage is { Then: { } scene } openedScene && !outcome.InspectionBodiesOmitted
                            && !outcome.IsControlReceipt && openedScene.Pages.All(p => p.BodyIncluded))
                        {
                            request.ExploredReply = true;
                            request.OpenedSpeech = openedScene;
                            request.ReadOwnQuestion |= scene.SelfQuestion != null;
                        }
                        memoryOwner.AppendReflectionToolBasis(request, outcome);
                        memoryOwner.AppendRevisitToolTargets(request, outcome, call.Id);
                    }))
                    {
                        current.Error = "Review source identity changed before continuation";
                        current.Response.Outcome = "review_supply_conflict";
                        return null;
                    }
                    if (outcome.SuppliesPriorThought)
                        request.MarkReviewPriorThoughtSupplied();
                }
            }
        }
        finally
        {
            envelope.CopyResponseFrom(current);
            envelope.Error = current.Error;
            envelope.ReasoningContent = current.ReasoningContent;
            envelope.NativeToolsSent = true;
            envelope.RawText = current.RawText;
            envelope.SuccessfulModelRequests = successful;
            envelope.PromptTokens = prompts; envelope.CompletionTokens = completions;
            envelope.ReasoningTokens = reasoning; envelope.PromptCacheHitTokens = hits;
            envelope.PromptCacheMissTokens = misses;
            // No transcript cache survives the completion transaction. A source
            // rewrite starts a fresh transaction with actual delivered history
            // and any already captured frame; it cannot capture again.
        }
    }
}
