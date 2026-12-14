using System.Text;

namespace LilithBridge;

/// <summary>
/// One capability-format contract owned by Runtime. Main requests include it
/// once in the system prompt; scene/state facts remain in ContextBuilder.
/// Build keeps the old migration-switch behavior for standalone callers.
/// </summary>
internal static class RuntimeProtocol
{
    public static string Build(BridgeConfig config, SessionState? state)
    {
        if (!config.RuntimeProtocolEnabled)
            return "";

        return BuildContract(config, state, allowStoryRecall: true, allowMemoryCommands: true);
    }

    public static string BuildSystemContract(BridgeConfig config, bool allowStoryRecall = true, bool allowMemoryCommands = true,
        bool nativeMemoryRecall = false, bool nativeStoryRecall = false)
    {
        // The old static system instructions stayed active with the migration
        // switch off. Keep that behavior while centralizing their formats here.
        return BuildContract(config, null, allowStoryRecall, allowMemoryCommands, nativeMemoryRecall, nativeStoryRecall, allowLegacyRecall: true);
    }

    internal static string BuildSystemContractScoped(BridgeConfig config, bool allowStoryRecall, bool allowMemoryCommands,
        bool nativeMemoryRecall, bool nativeStoryRecall, bool allowLegacyRecall) =>
        BuildContract(config, null, allowStoryRecall, allowMemoryCommands, nativeMemoryRecall, nativeStoryRecall, allowLegacyRecall);

    private static string BuildContract(BridgeConfig config, SessionState? state, bool allowStoryRecall, bool allowMemoryCommands,
        bool nativeMemoryRecall = false, bool nativeStoryRecall = false, bool allowLegacyRecall = true)
    {
        var builder = new StringBuilder();
        builder.AppendLine("[Runtime Protocol]");
        builder.AppendLine("这是程序的能力契约，不是莉莉丝的想法，也不要向玩家解释它。");
        builder.AppendLine("权限默认：上下文没有明确提供的能力默认不可用；`[当前可用动作]`、`[desktop_arrange_state]`、`[native_memo]` 都是程序判断，不是玩家说的话。");
        if (state != null)
            builder.AppendLine("当前姿态=" + ActionCapability.DescribePose(state) + "；动作合法性以 [当前可用动作] 为准。");

        if (config.ActionCapabilityEnabled)
        {
            builder.AppendLine("Action：<action:名称>；名称只能来自 [当前可用动作]，姿态不适用时不生成。");
        }

        if (config.ActionSequencesEnabled)
        {
            builder.AppendLine("Action Sequence：<actions>名称:延迟毫秒:时长毫秒,...</actions>；名称必须来自 [当前可用动作]，一次最多 " + config.ActionSequenceMaxSteps + " 步。");
        }

        builder.AppendLine("Emotion：<emotion:名称>；一次选一个：emoji_smile_1/emoji_smile_2/emoji_smile_3/emoji_smile_4/emoji_surprise_1/emoji_surprise_2/emoji_sad_1/emoji_sad_2/emoji_wronged_1/emoji_wronged_2/emoji_angry_1/emoji_calm_1/emoji_daze_1/emoji_sleepy_1/emoji_sleepy_2/emoji_sleepy_3/emoji_sleepy_4。");

        if (config.DesktopArrangeEnabled)
        {
            builder.AppendLine("Desktop：只有 [desktop_arrange_state] 允许时才输出 <desktop_arrange:propose/confirm/cancel/execute/undo>。");
        }

        if (nativeMemoryRecall)
            builder.AppendLine("聊天经历需要补查时使用本轮 review_context 原生工具；先读记录再自然回答，不另发 <memory_recall> 标签启动第二条补查链。可以改写查询、继续读取或联想扩查，已有材料够用时直接回答。");
        else if (allowMemoryCommands && allowLegacyRecall && config.MemoryHonestRecallEnabled)
        {
            builder.AppendLine("Memory Recall：玩家明确询问过去而现有记录不足时，可输出 <memory_recall>关键词</memory_recall> 请求查找；记录足够时直接回答。");
        }

        if (nativeStoryRecall)
        {
            builder.AppendLine("作品剧情可使用本轮 recall_work_reference 原生工具查询选定的第一作资料，按对话线索改写或扩查。作品档案与本机聊天历史来自不同数据源。本轮使用原生工具，不另发 <story:recall> 标签启动第二条查询链。");
        }
        else if (allowMemoryCommands && allowLegacyRecall && config.PreviousStoryEnabled && allowStoryRecall
            && PreviousStoryArchive.CanSupply(config) && PreviousStoryArchive.IsAvailable(config))
        {
            builder.AppendLine("Story Recall：需要第一作资料时可输出 <story:recall>关键词或章节</story:recall> 查询；可按线索改写或扩查。");
        }

        if (allowMemoryCommands && config.MemoWriteEnabled)
        {
            builder.AppendLine("Memo：玩家明确要求记下时可输出 <memo>待办内容</memo> 或 <scratch>随手记内容</scratch>；正文不预先宣称写入成功，确认文字放 <memo_confirmation>确认</memo_confirmation>（无需确认则输出空槽，动作标签不入确认槽）。");
        }

        if (allowMemoryCommands && config.MemoWriteEnabled && config.MemoAnnotationEnabled)
        {
            builder.AppendLine("Annotation：看到 [native_memo] 中真实提供原文的未批注笔记时，可主动输出 <annotation>简短回应</annotation>；保留原文。专门批注任务按 [annotation_mode] 要求安静完成。");
        }

        if (allowMemoryCommands && config.NoteSupplementEnabled)
        {
            builder.AppendLine("Note：想在桌角留一张不打扰的小纸条时可输出 <note>内容</note>；写完后你会记得这张纸条，但落箱不代表玩家已看过。");
        }

        if (allowMemoryCommands && config.ReflectionEnabled)
        {
            builder.AppendLine("Reflect：想安静回看时可输出 <reflect>简短原因</reflect>；若针对特定原话可用 {\"reason\":\"原因\",\"target_event_ids\":[...]}，不显示给玩家，也不必每轮使用。");
        }

        if (allowMemoryCommands && config.AfterbeatEnabled)
        {
            builder.AppendLine("Afterbeat：仅当主回复说完后隔几秒才冒出补一句的后话（如突然回过味来拆自己台、或补个没说完的小念头）时，可在末尾附 <afterbeat delay=\"3\" action=\"可选动作\" emotion=\"可选表情\">简短后话</afterbeat>；主气泡播完且安静片刻后弹出，玩家先开口则自动收起，平时无需使用。");
        }

        if (allowMemoryCommands)
        {
            builder.AppendLine("Widgets：玩家让你开/停原生番茄钟、定倒计时或切原版播放器曲目时，可附 <pomodoro:start|stop>、<timer:秒数或分钟|cancel> 或 <music:toggle|next|prev>。");
        }

        if (!config.TtsEnabled)
            builder.AppendLine("Voice：只有程序提供语音 ID 时才输出 <voice:数字ID>。");
        builder.AppendLine("Output：控制标签不会显示在气泡里，玩家看到的只有莉莉丝的话。");
        return builder.ToString().TrimEnd();
    }
}
