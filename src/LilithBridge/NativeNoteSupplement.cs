using System;
using System.Text;

namespace LilithBridge;

/// <summary>
/// Extra Lilith note generation for when the original WriteNote dialogue
/// pool has no available nodes. New notes go through the original
/// NoteImageSaver so they look like the native paper notes.
/// </summary>
internal static class NativeNoteSupplement
{
    public static readonly string[] StyleExamples =
    {
        "刚才那句我好像顶得太快了。回头想想你说的后半截其实有点道理，不过前半截还是我赢。",
        "突然冒出个怪问题：如果桌面上所有窗口都最小化了，我算不算一个人占了整块屏幕？不用回我，随手写一笔。",
        "刚才一起看的那段东西里，我觉得最顺耳的反而是你差点删掉的那半句，先帮你留个记号在这儿。",
        "窗口开得太满把我挤到边上了。看在你挺专注的份上不掀桌角，忙完记得喝口水。"
    };

    public static string BuildContext(string baseContext)
    {
        var builder = new StringBuilder();
        builder.AppendLine(baseContext);
        builder.AppendLine();
        builder.AppendLine("[note_supplement_mode] 有些念头更适合顺手折成一张小纸条搁在桌角，不打断眼前正在忙的事，也不要求他立刻回复。如果刚才的交流、他手头在鼓捣的事、窗外动静或你自己的思绪里，真有一个值得留给他的小念头（比如事后回味想找补半句、冒出的怪问题、未完的观察或一点带刺的室友吐槽），就写一张；没有合适内容就什么也不要输出。");
        builder.AppendLine("要求：用莉莉丝自己清亮直率的白话（1-2 句、25-90 字）；不要提及 AI、模型、程序、测试或代码；绝不写守窗傻等、数星星或练一百遍欢迎回来的温顺套话；只输出一个不可见的 <note>...内容...</note>，不要显示为气泡，也不要修改已有笔记。写完后你会记得这张纸条，但落进纸条箱不代表他已经看过。");
        builder.AppendLine("[original_note_style_examples] 以下仅为笔触尺度参照，不是发生过的事，严禁照抄字面：");
        foreach (string example in StyleExamples)
            builder.AppendLine("- " + example);
        return builder.ToString();
    }

    public static bool TrySave(ApiResult reply)
        => TrySaveWithPath(reply, notifyNativeInbox: true, out _, out _);

    public static bool TrySaveWithPath(ApiResult reply, bool notifyNativeInbox, out string savedPath, out string savedText)
    {
        savedPath = "";
        savedText = "";
        foreach (string text in reply.NoteSupplement)
        {
            string value = MemoryStore.Clean(text);
            if (value.Length == 0)
                continue;
            try
            {
                string path = NoteImageSaver.SaveNote(value, false);
                if (notifyNativeInbox) NotifyNativeNoteInboxSafe();
                savedPath = path ?? "";
                savedText = value;
                NativeEventLog.Trace("native_note.generated", "mod", "system",
                    "AI supplemental Lilith note saved", savedPath + ";text=" + Truncate(value, 120));
                return true;
            }
            catch (Exception error)
            {
                NativeEventLog.Trace("native_note.generate_error", "mod", "system",
                    error.Message);
            }
        }
        return false;
    }

    internal static void NotifyNativeNoteInboxSafe()
    {
        try
        {
            NoteInbox.NotifySaved();
        }
        catch
        {
            // Optional native tray badge notification; never fail a saved note.
        }
    }

    internal static long TryReadNativeLastReadTicks()
    {
        try
        {
            return NoteInbox.GetLastReadTicks();
        }
        catch
        {
            return 0;
        }
    }

    private static string Truncate(string value, int max)
    {
        value = value?.Trim() ?? "";
        return value.Length <= max ? value : value[..max] + "...";
    }
}
