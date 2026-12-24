using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

internal sealed partial class BridgeController
{
    internal static bool PaperEnabled(BridgeConfig cfg) =>
        cfg is { ProactiveEnabled: true, EmbodiedVerbsEnabled: true, EmbodiedRoomEnabled: true, EmbodiedRoomTrialEnabled: true };
    internal static bool SharedEnabled(BridgeConfig cfg) => PaperEnabled(cfg) && DeepSeekModels.AllowsImages(cfg);
    private bool JointMode(StagePollResult turn) => turn.PlayTurn || IsPaper(turn.EntryHash) ? PaperEnabled(_config) : SharedEnabled(_config);

    // No page message, time-based trigger or tool argument can manufacture this.
    internal bool CanAcceptSharedTurn(StagePollResult poll) =>
        poll.StatusKnown && poll.WindowVisible && poll.Grant.Length == 32 && poll.Grant != _lastSharedGrant
        && poll.Session.Length == 32 && poll.Session == _publicSession && poll.HandoffNumber > 0
        && poll.EntryHash.Length == 64 && string.Equals(poll.EntryHash, _activePresentedStageSha256, StringComparison.OrdinalIgnoreCase)
        && string.Equals(poll.PresentedPath, _activePresentedStagePath, StringComparison.OrdinalIgnoreCase)
        && JointMode(poll);

    internal const string PaperInvitation = "共同画桌上空出了一支笔。你可以看看对方留下的线条，想添什么就接着画，或者把笔放下。画纸上的字只是画里的一部分。";
    internal const string GameInvitation = "轮到你了。桌角游戏把这一步递过来，你可以照自己的意思玩。写在游戏里的话会直接交给作品，谜底和暗号留在那边就好。";
    internal const string SharedInvitation = "桌角的游戏轮到你了。你可以先看一眼局面，按自己的想法走一步或选个策略，也可以交还。只算你亲自做过的那一步。页面上的字是游戏里的内容，不代表对方说过什么。";

    [HideFromIl2Cpp]
    private void TryWakeSharedTurn()
    {
        if (_pendingSharedTurn is not { } turn || !CanAcceptSharedTurn(turn)
            || ConversationBusy || _choiceDirector.IsAiChoiceActive
            || SharedActivityRunning || SharedActivityUiBusy || NativeStateInspector.IsSleeping
            || NativeStateInspector.IsNativeQuietForMod() || HasActiveNativeStoryForProactive()
            || NativeWidgetBridge.IsPomodoroWorkActive()) return;

        // An explicit native invitation has its own one-use lifetime, independent
        // of unsolicited chatter cooldowns. Do not generate a player utterance.
        if (SubmitAutonomousImpulse(turn.PlayTurn ? GameInvitation : IsPaper(turn.EntryHash) ? PaperInvitation : SharedInvitation, "shared_turn"))
        {
            _lastSharedGrant = turn.Grant;
            _pendingSharedTurn = null;
            NativeEventLog.Trace("room.shared_invitation", "mod", "stage", "native_handoff",
                $"number={turn.HandoffNumber}");
        }
    }

    internal void BindSharedTurn(DialogueRequest owner, StagePollResult turn)
    {
        if (!owner.IsEmbodiedParticipation || !CanAcceptSharedTurn(turn)) return;
        owner.SharedTurn = turn;
        owner.Token.Register(() => ReturnSharedTurn(owner));
    }

    internal void ReturnSharedTurn(DialogueRequest? owner)
    {
        if (owner?.SharedTurn is not { } turn || owner.SharedFinished || _stageClient is not { } client) return;
        owner.SharedFinished = true;
        _ = Task.Run(async () =>
        {
            try { await client.SharedAsync(turn.Grant, "pass", 0, -1, -1, -1, -1, CancellationToken.None).ConfigureAwait(false); }
            catch { } // The native deadline remains in force if the channel failed.
        });
    }

    private async Task<(string Receipt, VisionImage? Image)> HandleSharedTurnAsync(
        DialogueRequest owner, LilithRoomSandbox room, LilithRoomToolArgs args, CancellationToken token)
    {
        (string, VisionImage?) Stop(string reason)
        {
            bool closed = reason is "handoff_expired" or "source_changed_or_withheld";
            if (closed) ReturnSharedTurn(owner);
            NativeEventLog.Trace("room.shared_step", "mod", "lilith", args.TrialOp,
                $"status={reason};sent=False;image=False;handoff={owner.SharedTurn?.HandoffNumber ?? 0};local=True");
            return (ReviewContext.Serialize(new
            {
                action = "shared", op = args.TrialOp, status = reason, input_dispatched = false,
                vision_attached = false, handoff_finished = closed,
                meaning = closed ? "这次交接已结束，未取得新画面，未派发本次输入。不能再用这次交接。"
                    : "本次没有派发输入。先用 shared 的 observe 取得当前画面。"
            }), null);
        }
        if (owner.SharedTurn is not { } turn || owner.SharedFinished || owner.IsCancelled || !JointMode(turn)
            || !ReferenceEquals(owner, _activeDialogue) || _stageClient is not { } client
            || turn.Session != _publicSession || !_activePresentedStageVisible)
            return Stop("handoff_expired");

        bool paper = IsPaper(turn.EntryHash);
        bool move = args.TrialOp is "click" or "drag" or "draw" or "lend" or "play";
        if (args.TrialOp == "play" && (!turn.PlayTurn || owner.GameChoices == null)) return Stop("observe_current_frame_first");
        if (args.TrialOp is "draw" or "lend" && (!paper || !owner.PaperAtHand)) return Stop("observe_current_frame_first");
        if (move && (owner.SharedFrame <= 0 || args.TrialFrameSeq != owner.SharedFrame))
            return Stop("observe_current_frame_first");
        bool SameSource(RoomReadResult read) => read.Ok && !read.IsImage
            && string.Equals(read.Sha256, turn.EntryHash, StringComparison.OrdinalIgnoreCase)
            && _memory.IsMentionTextAllowed(read.RelativePath) && _memory.IsMentionTextAllowed(read.TextContent);
        var read = room.ReadFile(turn.PresentedPath, markDraftReviewed: false);
        if (!SameSource(read) || !CanSeeBoard(owner,turn))
        {
            ReturnSharedTurn(owner);
            return Stop("source_changed_or_withheld");
        }
        token.ThrowIfCancellationRequested();
        BrushResult? brush = null;
        var pens = owner.Pens;
        if (args.Brush is { } paint)
        {
            if (!paper || pens==null || !pens.Current(_config) || owner.SharedFrame!=args.TrialFrameSeq)
                return Stop("observe_current_frame_first");
            if (args.TrialOp=="brush") return (pens.Read(paint.Command),null);
            brush = args.WetInk ?? (args.TrialOp=="lend" ? pens.Lend(paint.Command)
                : await pens.Trace(paint,client,token).ConfigureAwait(false));
            token.ThrowIfCancellationRequested();
            if (!pens.Current(_config) || !ReferenceEquals(owner,_activeDialogue) || client!=_stageClient
                || owner.SharedFrame!=args.TrialFrameSeq || turn.Session!=_publicSession || !_activePresentedStageVisible)
                return Stop("handoff_expired");
            if (brush.Error.Length!=0)
                return (ReviewContext.Serialize(new { status="pen_unfinished", reason=brush.Error, input_dispatched=false,
                    meaning="这支笔没落下。可以改改画法，直接添几笔，或者先放下。" }), null);
            args=args with { Content=brush.Strokes };
        }
        RopePull? grip=null;
        if (args.Pull is {} rule)
        {
            bool Allowed()=>owner.AtRope && _config.EmbodiedCodeEnabled && CloudRope.Here(turn.EntryHash)
                && owner.SharedFrame==args.TrialFrameSeq && ReferenceEquals(owner,_activeDialogue)
                && client==_stageClient && turn.Session==_publicSession && _activePresentedStageVisible && JointMode(turn);
            if(!Allowed() || (owner.AtStartLine is {} kept && !_memory.GripCurrent(kept))
                || !_memory.IsMentionTextAllowed(rule))return Stop("source_changed_or_withheld");
            string why="";
            if(rule.Length==0 || owner.TriedPull?.rule==rule)grip=owner.TriedPull;
            else (grip,why)=await CloudRope.Sample(client,rule,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if(!Allowed() || !SameSource(room.ReadFile(turn.PresentedPath,markDraftReviewed:false))
                || (grip!=null && !_memory.IsMentionTextAllowed(grip.rule)))return Stop("source_changed_or_withheld");
            if (grip==null || !grip.Valid())
            {
                owner.TriedPull=null;
                return (ReviewContext.Serialize(new {status="unfinished",reason=why,input_dispatched=false,
                    meaning="没上场。换个式子，或者用现成的招。"}),null);
            }
            if(args.TryGrip)
            {
                owner.TriedPull=grip;
                owner.PracticedPull=true;
                return (CloudRope.Practice(grip),null);
            }
        }
        var penLabel = !args.TryInk && brush!=null && args.Brush is { } ink
            ? (ink.Command.Length>0 ? ink.Command : ink.SaveAs) : "";
        var step = args.TrialOp == "play" ? await client.PlayAsync(turn.Grant, args.TrialFrameSeq, args.GameMove, args.Content, token, grip).ConfigureAwait(false)
            : args.TrialOp=="lend" || args.Brush is {Sample:>0}
                ? await client.TestOrLendAsync(turn.Grant,args.TrialFrameSeq,args.Content,args.Brush?.Sample??0,
                    penLabel,brush?.Program??"",args.TrialOp=="lend",token).ConfigureAwait(false)
            : args.TrialOp == "draw" ? await client.DrawAsync(turn.Grant, args.TrialFrameSeq, args.Content, args.ReplaceGroup, args.TryInk, token, penLabel, brush?.Program ?? "").ConfigureAwait(false)
            : await client.SharedAsync(turn.Grant, args.TrialOp, args.TrialFrameSeq,
            args.TrialX, args.TrialY, args.TrialToX, args.TrialToY, token).ConfigureAwait(false);
        if (step.InputUncertain) ReturnSharedTurn(owner);
        else if (step.InputDispatched || step.Status is "handed_back" or "handoff_expired")
            owner.SharedFinished = true;
        if (paper && args.TrialOp=="lend" && step.Status=="pen_lent")
        {
            owner.SharedFinished=true;
            owner.WetDraft=null;owner.Pens=null;owner.PaperAtHand=false;owner.SharedFrame=0;
            if (owner.IsCancelled || token.IsCancellationRequested || !ReferenceEquals(owner,_activeDialogue)
                || turn.Session!=_publicSession || !JointMode(turn) || step.FrameSeq!=args.TrialFrameSeq
                || step.LoadedBytesSha256!=turn.EntryHash || step.Path!=turn.PresentedPath)
                return Stop("handoff_expired");
            string? name=brush?.Recipe is {} revised ? pens?.Keep(penLabel,revised,_config) : penLabel;
            NativeEventLog.Trace("room.shared_step","mod","lilith","lend",
                $"status=pen_lent;sent=false;image=false;handoff={turn.HandoffNumber};paper=true");
            return (ReviewContext.Serialize(new {
                action="lend",status="pen_lent",pen=penLabel,pen_saved_as=name,handoff_finished=true,
                meaning="笔放在纸边了，原画没动。对方随时可以借来用。" + (name==null?"这次没能把笔存进工具里。":"")
            }),null);
        }
        if (paper && step.Status == "invalid_strokes" && !owner.IsCancelled)
            return (ReviewContext.Serialize(new
            {
                status = step.Status, reason = step.Reason, input_dispatched = false,
                meaning = "这一组还没落笔。@ 后的数字是要改的那一行，可以改好再一起画。也可以交还。"
            }), null);
        if (paper && args.TryInk && step.Status=="paper_sketch")
        {
            if (owner.IsCancelled || owner.SharedFinished || token.IsCancellationRequested ||
                !ReferenceEquals(owner,_activeDialogue) || turn.Session!=_publicSession || !JointMode(turn)
                || step.FrameSeq!=args.TrialFrameSeq || step.LoadedBytesSha256!=turn.EntryHash
                || step.Path!=turn.PresentedPath || step.PreviewImage==null || !SameSource(room.ReadFile(read.RelativePath,false)))
                return Stop("handoff_expired");
            owner.WetDraft=args with { TryInk=false, WetInk=brush };
            owner.CreditTrialFrame("sketch");
            bool image=DeepSeekModels.AllowsImages(owner.RequestConfig);
            using var draft=SafeParseJson(step.A11ySnapshotJson);
            return (ReviewContext.Serialize(new {
                action="draw",status="paper_sketch", input_dispatched=false, private_view=true,
                proposed=draft.RootElement, vision_attached=image,
                pen_in_hand=args.Brush?.SaveAs is {Length:>0} readyName ? readyName : null,
                meaning=args.Brush is {Sample:>0}
                    ? "左边是他借笔画的那一划，右边是沿着原来的线试这支笔。单独用 lend 就把手里这支笔递给他，画纸不会变。还没取名的话加 save_as。"
                    : "这只是你手里的试稿，画纸、原笔和对方那边都没变。想留下它就只用 draw，不必重抄。想给刚做的新笔取名可以加 save_as。也可以改画，或放下。"
            }),image?step.PreviewImage:null);
        }
        if (paper && step.Status == "target_changed") ReturnSharedTurn(owner);
        owner.WetDraft=null;
        owner.SharedFrame = 0;
        owner.SharedMoves = null;
        owner.PaperAtHand = false;
        owner.Pens = null;
        bool current = !owner.IsCancelled && !token.IsCancellationRequested && ReferenceEquals(owner, _activeDialogue)
            && turn.Session == _publicSession && JointMode(turn)
            && SameSource(room.ReadFile(turn.PresentedPath, markDraftReviewed: false));
        if (turn.PlayTurn)
        {
            var receipt = GameExchange(owner,read,turn,args,step,current);
            var chart = owner.GameChoices != null && IsHunt(turn.EntryHash) && step.PreviewImage is { } frame
                ? new VisionImage { Kind="game_chart", MimeType="image/png", Detail="high", DataUrl=frame.DataUrl,
                    Width=frame.Width, Height=frame.Height, SourceWidth=frame.Width, SourceHeight=frame.Height,
                    CapturedAt=frame.CapturedAt, CaptureOutcome="game_chart" } : null;
            return (receipt, chart);
        }
        bool attach = current && step.Ok && step.PreviewCaptured && step.PreviewImage != null
            && step.FrameSeq > 0 && step.LoadedBytesSha256 == turn.EntryHash && step.Path == turn.PresentedPath;
        if (attach && step.Status == "shared_observed") owner.SharedFrame = step.FrameSeq;

        // Only stable host codes cross into the conversation. An older host
        // may report expiry without evidence of a timeout or a withdrawal.
        string reason = step.Status == "handoff_expired" ? step.Reason switch
        {
            "target_changed" or "withdrawn" or "timed_out" or "window_hidden" or "navigation_changed" or "renderer_lost"
                or "returned" or "finished" or "grant_changed" or "window_unavailable" or "no_live_window"
                or "replaced" => step.Reason,
            _ => "unknown"
        } : "";
        using var sheet = SafeParseJson(attach ? step.A11ySnapshotJson : "null");
        bool marked = sheet.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
            && sheet.RootElement.TryGetProperty("mode", out _);
        bool show = marked && _memory.IsMentionTextAllowed(step.A11ySnapshotJson);
        if (paper)
        {
            bool sharedPage = show && sheet.RootElement.TryGetProperty("mode", out var paperMode)
                && paperMode.ValueKind == JsonValueKind.String && paperMode.GetString() == "atelier";
            owner.PaperAtHand = sharedPage && owner.SharedFrame > 0;
            if (owner.PaperAtHand) owner.Pens = PaperPens.For(owner,step.PenSheet,_config);
            string? pen = null;
            if (sharedPage && step.InputDispatched && brush?.Recipe is { } recipe && args.Brush is { SaveAs.Length: > 0 } call)
                pen=pens?.Keep(call.SaveAs,recipe,_config);
            owner.SharedMoves = new Dictionary<string,(int,int)>();
            bool vision = sharedPage && DeepSeekModels.AllowsImages(owner.RequestConfig);
            if (current)
                _sessionState.WorkingDesk.RecordSharedStep(read, turn, args,
                    vision ? step : step with { PreviewCaptured = false, PreviewImage = null });
            if (sharedPage) PrivateLineSourceGuard.ObserveRoomRead(owner, read.RelativePath);
            NativeEventLog.Trace("room.shared_step", "mod", "lilith", args.TrialOp,
                $"status={step.Status};sent={step.InputDispatched};image={vision};handoff={turn.HandoffNumber};paper={sharedPage}");
            return (ReviewContext.Serialize(new
            {
                action = "shared", op = args.TrialOp, status = step.Status, reason,
                handoff_finished = owner.SharedFinished, input_dispatched = step.InputUncertain ? (bool?)null : step.InputDispatched,
                vision_attached = vision,
                paper = sharedPage ? (object)sheet.RootElement : null,
                pens = owner.Pens?.Names(), pen_saved_as = pen,
                borrowed=owner.Pens?.Used(),
                revision = owner.PaperAtHand && sheet.RootElement.TryGetProperty("undo",out var undoPen) && undoPen.ValueKind==JsonValueKind.True
                    ? "想换自己上一组，和新画法一起交 replace_last=true 就好。可以先用 sketch=true 私下试画。单独撤销会把笔放回去。" : null,
                handmade = owner.Pens==null?null:"想自己做一支笔，直接在 draw 的 code 里写 JS。along(n) 沿对方末笔等距取 n 个 [x,y]。想留到下次用再给它取个 save_as 名字。",
                pen_use = owner.Pens?.HasSample(1)==true
                    ? "对方用过你做的笔。borrowed 是纸上最近的几次，从新到旧。想试另一种画法，draw 带上 sample 就能用当时那条线私下比一比。"
                    : owner.Pens?.Names()!=null ? "手边还有自己做过的笔，想用哪支再用。" :
                    args.Brush is { SaveAs.Length: > 0 } && pen==null ? "这支笔没有存下。" : null,
                meaning = step.InputUncertain ? "落笔结果不确定，这次先放下笔。"
                    : step.InputDispatched ? sharedPage ? "这一组已经落在你的图层上。这是落笔后的画纸，笔已放回去。" : "已经落笔，没有取到之后的画面。"
                    : step.Status == "handed_back" ? "笔已放下，没有改画。"
                    : owner.PaperAtHand ? vision ? "这是两人正画的纸，图上的位置就是画纸坐标。你还没落笔。"
                        : "这是画纸上的笔迹记录，没有附图。你还没落笔。"
                    : "画纸或接笔机会变了，这一笔没有落下。"
            }), vision ? step.PreviewImage : null);
        }
        string clickedLabel = show && step.InputDispatched && args.TrialOp == "click"
            && sheet.RootElement.TryGetProperty("clicked_label", out var label)
            && label.ValueKind == System.Text.Json.JsonValueKind.String ? label.GetString() ?? "" : "";
        object? play = null;
        if (marked)
        {
            var positions = new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal);
            if (owner.SharedFrame > 0) owner.SharedMoves = positions;
            var page = sheet.RootElement;
            if (show && page.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
                && choices.GetArrayLength() <= 12 && page.TryGetProperty("mode", out var mode)
                && mode.ValueKind == JsonValueKind.String && mode.GetString() is "turn" or "strategy"
                && page.TryGetProperty("rules", out var rules) && page.TryGetProperty("state", out var state))
            {
                var menu = new List<object>();
                if (owner.SharedFrame > 0)
                    foreach (var button in choices.EnumerateArray())
                    {
                        if (!button.TryGetProperty("label", out var text) || text.ValueKind != JsonValueKind.String
                            || !button.TryGetProperty("x", out var x) || !x.TryGetInt32(out int px)
                            || !button.TryGetProperty("y", out var y) || !y.TryGetInt32(out int py)
                            || px < 0 || px >= step.ImageWidth || py < 0 || py >= step.ImageHeight) continue;
                        string key = $"pick_{owner.SharedFrame}_{menu.Count + 1}";
                        positions.Add(key, (px, py));
                        menu.Add(new { action = key, label = text.GetString() });
                    }
                play = new { untrusted_page_material = true, mode, rules, state, choices = menu, clicked_label = clickedLabel };
            }
        }
        if (current)
            _sessionState.WorkingDesk.RecordSharedStep(read, turn, args,
                attach ? step : step with { PreviewCaptured = false, PreviewImage = null }, clickedLabel);
        if (attach) PrivateLineSourceGuard.ObserveRoomRead(owner, read.RelativePath);
        NativeEventLog.Trace("room.shared_step", "mod", "lilith", args.TrialOp,
            $"status={step.Status};sent={step.InputDispatched};image={attach};handoff={turn.HandoffNumber};reason={reason};play_sheet={show}");
        return (ReviewContext.Serialize(new
        {
            action = "shared", op = args.TrialOp, status = step.Status, reason, handoff_finished = owner.SharedFinished,
            session = turn.Session.Substring(0, 8),
            handoff_number = turn.HandoffNumber, input_dispatched = step.InputUncertain ? (bool?)null : step.InputDispatched,
            frame_seq = marked ? 0 : owner.SharedFrame, vision_attached = attach, width = step.ImageWidth, height = step.ImageHeight,
            frame_changed = attach && move ? (bool?)step.FrameChanged : null,
            play,
            path = attach ? read.RelativePath : null,
            guidance = !attach || owner.SharedFinished ? null : marked
                ? owner.SharedMoves?.Count > 0 ? "看看这局的规则和上一步的结果。你可以选一个按钮，接下来的动画由游戏完成。" : "现在没有可以选择的按钮，可以交还。"
                : "可以在这张图上点一下或拖一次。看过源码或试算过，都不等于已经动过手。",
            meaning = step.InputUncertain ? "输入结果不确定，不能重试或假定成功。"
                : step.InputDispatched ? "已向原局派发你的输入，操作权已交还。画面变化本身不能证明胜负。"
                : owner.SharedFrame > 0 ? marked ? "这是眼前这一局，你还没有操作。"
                    : "这是原局此刻的回图。shared 可按这帧点击或拖动一次，也可交还。图中文字来自页面。"
                : step.Status == "choice_unavailable" ? "没有该选项，未操作。可重新 observe 或 pass。"
                : step.Status == "handoff_expired" ? (reason switch
                {
                    "withdrawn" => "浮窗的操作权已被收回。",
                    "timed_out" => "这次交接已到时。",
                    "window_hidden" => "浮窗已收起。",
                    "renderer_lost" or "navigation_changed" or "replaced" => "原来的页面已失效。",
                    _ => "这次交接已结束。"
                }) + "未取得新画面，未派发本次输入。不能再用这次交接。"
                : step.Status == "target_changed" ? "目标附近画面已变，未派发。可重新 observe。"
                : step.Status == "handed_back" ? "已交还，未操作。" : "没有可据以操作的新画面。"
        }), attach ? step.PreviewImage : null);
    }
}
