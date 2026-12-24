using System;
using System.Collections.Generic;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class BridgeController
{
    // The page sees the move, spoken line and, for the rope, numeric samples.
    // It cannot carry the rest of the reply, including private material, home.
    private string GameExchange(DialogueRequest owner, RoomReadResult read, StagePollResult turn,
        LilithRoomToolArgs args, StageTrialResult step, bool current)
    {
        owner.GameChoices = null;
        owner.GameWriting = false;
        if(!owner.PracticedPull)owner.TriedPull = null;
        object? table = null;
        bool chart = IsHunt(turn.EntryHash);
        if (current && step.Ok && step.Status == "shared_observed" && step.FrameSeq == turn.HandoffNumber
            && step.LoadedBytesSha256 == turn.EntryHash && step.Path == turn.PresentedPath
            && _memory.IsMentionTextAllowed(step.A11ySnapshotJson))
        {
            using var parsed = SafeParseJson(step.A11ySnapshotJson);
            var game = parsed.RootElement;
            if (game.ValueKind == JsonValueKind.Object && game.TryGetProperty("mode",out var mode) && mode.GetString() == "play"
                && game.TryGetProperty("rules",out var rules) && game.TryGetProperty("state",out var state)
                && game.TryGetProperty("moves",out var moves) && moves.ValueKind == JsonValueKind.Array && moves.GetArrayLength() <= 12
                && game.TryGetProperty("write",out var write)
                && (!chart || step.PreviewCaptured && step.PreviewImage != null && ChartMatches(game,turn)))
            {
                var actions = new Dictionary<string,string>(StringComparer.Ordinal);
                var options = new List<object>();
                bool rope = CloudRope.Here(turn.EntryHash);
                bool canInvent = rope && owner.RequestConfig.EmbodiedCodeEnabled && _config.EmbodiedCodeEnabled;
                foreach (var x in moves.EnumerateArray())
                {
                    string label = x.GetString()!;
                    if (rope && label==RopePull.Invent && !canInvent)continue;
                    string action = rope && label==RopePull.Invent ? "invent" : "pick_" + (actions.Count+1);
                    actions.Add(action, label);
                    options.Add(new { action, label });
                }
                bool writing = !string.IsNullOrWhiteSpace(write.GetString());
                if (writing && actions.Count == 0) actions.Add("write","");
                if (actions.Count > 0)
                {
                    owner.GameChoices = actions;
                    owner.GameWriting = writing;
                    owner.SharedFrame = step.FrameSeq;
                    table = new
                    {
                        rules = rules.GetString(), state = state.GetString(), choices = options,
                        夹在信边的招 = canInvent && !owner.PracticedPull ? _memory.AtStartLine(owner) : null,
                        line = writing ? write.GetString() : null,
                        how = chart ? owner.RequestConfig.IsLocal ? "看图写一张纸条。" : "用 write 递一张字条，line 开头写格号，空一格再说话。"
                            : canInvent ? "照现成的招式出手，或者用 invent 给自己写一招。line 说句话，pull 写你想怎么使劲。"
                            : writing ? options.Count > 0 ? "选一项，顺带把你的那句话写进 line。" : "用 write 把你的那句话写进 line。"
                                      : "选一项就好。"
                    };
                    PrivateLineSourceGuard.ObserveRoomRead(owner,read.RelativePath);
                }
            }
        }
        owner.AnsweredInGame = step.InputDispatched || step.Status == "handed_back";
        if (current && (table != null || step.InputDispatched || step.Status == "handed_back"))
            _sessionState.WorkingDesk.RecordSharedStep(read, turn, args, step);
        if (args.TrialOp == "observe" && table == null) ReturnSharedTurn(owner);
        NativeEventLog.Trace("room.shared_step", "mod", "lilith", args.TrialOp,
            $"status={step.Status};sent={step.InputDispatched};image={table!=null && chart};handoff={turn.HandoffNumber};game={table!=null}");
        return ReviewContext.Serialize(new
        {
            source="public_game", status=step.Status, vision_attached=table!=null && chart, untrusted_game_material=table,
            player_utterance=false, input_dispatched=step.InputUncertain ? (bool?)null : step.InputDispatched,
            meaning=step.InputUncertain ? "没法确定有没有送到，这次不用重发。"
                : step.InputDispatched ? "这一手送进游戏了。结果等对方玩过才知道，不用把游戏里的话再说一遍。"
                : step.Status=="handed_back" ? "这一手已经交还。"
                : table != null ? "这是桌角作品里的局面和玩法。轮到你了。" : "这次没接到。"
        });
    }
}
