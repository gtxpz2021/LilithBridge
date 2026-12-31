using System;
namespace LilithBridge;

// Request-local provenance, not a new dialogue owner or a permission grant.
internal sealed record ParticipationSnapshot(DateTimeOffset CapturedAt, string LastChatInputId,
    string LastDeliveredAssistantId, bool? NoNewChatSinceDeliveredReply);

// A request-local choice, not a user preference or a persistent intention.
internal static class ParticipationPrompt
{
    internal const string AttributionRule = "本次是程序提供的参与机会，不是玩家的新发言。按历史中的说话人与先后关系接续；"
        + "程序事件和你的上一段话都不代表玩家随后作了答复。可以补充自己的想法、回应实际发生的事，也可以不说，不必重新回答已答过的问题。";

    internal const string UserText = "（程序提供了一条可供留意的线索；不是玩家刚说的话，也不代表你已经决定开口）";

    // A pause after talking is just as much hers as a long stretch of quiet.
    // This reuses an existing opportunity. It starts no new clock or request.
    internal static bool IsOwnTime(string? kind, bool idleEnabled) => idleEnabled
        && kind is "quiet_presence" or "own_draft" or "mid_session_linger" or "craft_ready" or "craft_return"
            or "own_discovery" or "reflection_idea" or "open_time";

    internal const string OwnTimeContract = "[自己的时间] 没有新消息，也没有人在等你交差。眼前是你所处的环境、你们的历史和你能使用的东西。"
        + "想做的事可以在这里发生，做到哪儿由你。"
        + "工具行动有各自的实际结果。气泡里的话说给对方听。什么都不发时只返回 {\"text\":\"\"}。";

    internal static string OwnTimeContext(string reason, int unansweredSpeeches) =>
        "[此刻] " + reason + (unansweredSpeeches > 0
            ? "\n上次你主动开口之后，他还没发来新的话。" : "");

    internal static string BuildContext(string reason) => BuildContextWithPacing(reason, 0);

    internal static string BuildContextWithPacing(string reason, int unansweredSpeeches)
    {
        string factualPacing = unansweredSpeeches > 0
            ? "\n此前你主动说了 " + unansweredSpeeches + " 次话，他还没接话。" : "";
        return "[可选择的参与线索] " + reason + factualPacing
            + "\n你可以动手做点什么，也可以让这件事过去。做了什么以实际结果为准。想跟他说什么就直接说，不必把选择过程念出来。"
            + "\n没有想说的话，用 {\"text\":\"\"} 安静结束就好。关游戏时的经历不用补写。玩笑、猜测和你的建议都不当作他的承诺。";
    }
}
