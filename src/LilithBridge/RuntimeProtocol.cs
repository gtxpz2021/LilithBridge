using System.Text;

namespace LilithBridge;

/// <summary>
/// One capability-format contract owned by Runtime. Main requests include it
/// once in the system prompt; scene/state facts remain in ContextBuilder.
/// Build keeps the old migration-switch behavior for standalone callers.
/// </summary>
internal static class RuntimeProtocol
{
    internal const string EmotionNames = "emoji_smile_1/emoji_smile_2/emoji_smile_3/emoji_smile_4/emoji_surprise_1/emoji_surprise_2/emoji_sad_1/emoji_sad_2/emoji_wronged_1/emoji_wronged_2/emoji_angry_1/emoji_calm_1/emoji_daze_1/emoji_sleepy_1/emoji_sleepy_2/emoji_sleepy_3/emoji_sleepy_4";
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
        bool nativeMemoryRecall, bool nativeStoryRecall, bool allowLegacyRecall, bool allowLegacyMemory = true, bool allowAfterbeat = true) =>
        BuildContract(config, null, allowStoryRecall, allowMemoryCommands, nativeMemoryRecall, nativeStoryRecall, allowLegacyRecall, allowLegacyMemory, allowAfterbeat);

    private static string BuildContract(BridgeConfig config, SessionState? state, bool allowStoryRecall, bool allowMemoryCommands,
        bool nativeMemoryRecall = false, bool nativeStoryRecall = false, bool allowLegacyRecall = true, bool allowLegacyMemory = true, bool allowAfterbeat = true)
    {
        var builder = new StringBuilder();
        builder.AppendLine("[想动手时]");
        builder.AppendLine("聊天用纯文本就好。下面这些只在你想做那件事时才用，没用到的都省略。");
        builder.AppendLine("动作、桌面和笔记的状态来自游戏。只用眼下可用的能力，控制标签放在话后面。");
        if (state != null)
            builder.AppendLine("当前姿态=" + ActionCapability.DescribePose(state) + "；动作合法性以 [当前可用动作] 为准。");

        if (config.ActionCapabilityEnabled)
        {
            builder.AppendLine("想动一下，从当前可用动作里选一个 <action:名称>，姿态合适才做。");
        }

        if (config.ActionSequencesEnabled)
        {
            builder.AppendLine("连做几个动作可用 <actions>名称:延迟毫秒:时长毫秒,...</actions>，只用当前动作，最多 " + config.ActionSequenceMaxSteps + " 步。");
        }

        builder.AppendLine("表情用 <emotion:名称>，一次一个，可选 " + EmotionNames + "。");

        if (config.DesktopArrangeEnabled)
        {
            builder.AppendLine("整理桌面要等 desktop_arrange_state 允许，才用 <desktop_arrange:propose/confirm/cancel/execute/undo>。");
        }

        if (nativeMemoryRecall)
            builder.AppendLine("想查聊天经历只用 review_context，手头的线索够了就直接聊。");
        else if (allowMemoryCommands && allowLegacyRecall && allowLegacyMemory && config.MemoryHonestRecallEnabled)
        {
            builder.AppendLine("对方问起过去，现有记录不足时可用 <memory_recall>关键词</memory_recall> 请求查找；记录足够时直接回答。");
        }

        if (nativeStoryRecall)
        {
            builder.AppendLine("第一作的剧情只用 recall_work_reference 翻查，与这里的聊天经历分开看。");
        }
        else if (allowMemoryCommands && allowLegacyRecall && config.PreviousStoryEnabled && allowStoryRecall
            && PreviousStoryArchive.CanSupply(config) && PreviousStoryArchive.IsAvailable(config))
        {
            builder.AppendLine("想翻第一作的资料可用 <story:recall>关键词或章节</story:recall> 查询；可按线索改写或扩查。");
        }

        if (allowMemoryCommands && config.MemoWriteEnabled)
        {
            builder.AppendLine("对方明确请你记下时，可用 <memo>待办内容</memo> 或 <scratch>随手记内容</scratch>；正文不预先宣称写入成功，确认文字放 <memo_confirmation>确认</memo_confirmation>（无需确认则输出空槽，动作标签不入确认槽）。");
        }

        if (allowMemoryCommands && config.MemoWriteEnabled && config.MemoAnnotationEnabled)
        {
            builder.AppendLine("看过 native_memo 中还没有批注的原文，可以写 <annotation>简短回应</annotation>；保留原文。专门批注任务按 [annotation_mode] 要求安静完成。");
        }

        if (allowMemoryCommands && config.NoteSupplementEnabled)
        {
            builder.AppendLine("<note>正文</note> 是写给玩家的桌角纸条，即使没有气泡，玩家也可以在投递后读到。是否投递看回执，落箱不代表已读。");
        }

        if (allowMemoryCommands && config.ReflectionEnabled)
        {
            builder.AppendLine("想安静回看时，可用 <reflect>简短原因</reflect>；若针对特定原话可用 {\"reason\":\"原因\",\"target_event_ids\":[...]}，不显示给玩家，也不必每轮使用。");
        }

        if (allowAfterbeat && allowMemoryCommands && config.AfterbeatEnabled)
        {
            builder.AppendLine("过几秒又想补一句，可以留 <afterbeat delay=\"3\">简短后话</afterbeat>，他先开口就会收起。");
        }

        if (allowMemoryCommands)
        {
            builder.AppendLine("对方想开停番茄钟、定时或切歌时可附 <pomodoro:start|stop>、<timer:秒数或分钟|cancel> 或 <music:toggle|next|prev>。");
        }

        if (!config.TtsEnabled)
            builder.AppendLine("有可用语音编号才用 <voice:数字ID>。");
        return builder.ToString().TrimEnd();
    }
}
