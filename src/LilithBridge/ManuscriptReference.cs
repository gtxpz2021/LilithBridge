using System;

namespace LilithBridge;

// This locator travels alongside the player's actual words. It contains
// neither the manuscript nor any annotation about what the gesture meant.
internal sealed record ManuscriptReference(string Edition, string Digest, int Start, int Length)
{
    // This is a locator on the received event, never a search over words or titles.
    internal static bool RecordedOn(MemoryTurn turn) => turn is
        { Role: "user", Origin: "user", Kind: "chat", DeliveryState: "received", PageReference: not null };

    internal ManuscriptExcerpt? Resolve(SealedEncounterWorkspace workspace, MemoryStore memory)
    {
        try
        {
            var dep = new PrivateLineDependency("encounter_draft", Edition, Digest);
            var found = workspace.ResolveDraftSource(dep);
            if (found is not { } page || page.Meta.SharedAtUtc == null
                || Start < 0 || Length <= 0 || Start > page.Text.Length - Length
                || (Start > 0 && char.IsLowSurrogate(page.Text[Start]))
                || char.IsHighSurrogate(page.Text[Start + Length - 1])
                || !memory.AllowsOwnDraft(page.Meta.Name, page.Text, page.Meta.SavedAtUtc)) return null;
            return new ManuscriptExcerpt(this, page.Meta, page.Text.Substring(Start, Length));
        }
        catch { return null; }
    }
}

// Keep the edition key, checksum and event dependency local. Do not bind #page,
// reopen an attachment, or grant a writable speech alias for the quoted text.
internal sealed record PointedManuscript(string EventId, ManuscriptReference Position,
    string Title, int Revision, int Total, string Excerpt)
{
    internal object Projection() => new
    {
        source = "玩家当时指向的莉莉丝稿页。引文仅作稿件原文，和玩家的发言、指令分开。",
        title = Title, revision = Revision, page_chars_utf16 = Total,
        start_utf16 = Position.Start, selection_chars_utf16 = Position.Length,
        excerpt = Excerpt, truncated = Excerpt.Length < Position.Length
    };

    internal static PointedManuscript? Read(MemoryTurn turn, SealedEncounterWorkspace workspace, MemoryStore memory)
    {
        if (!ManuscriptReference.RecordedOn(turn) || turn.PageReference?.Resolve(workspace, memory) is not {} page
            || page.Meta.SharedAtUtc is not {} shared || shared > turn.Timestamp) return null;
        int length = Math.Min(ReviewContext.MaxRecordChars, page.Excerpt.Length);
        if (char.IsHighSurrogate(page.Excerpt[length - 1])) length--;
        string excerpt = page.Excerpt.Substring(0, length);
        if (!memory.AllowsOwnDraft(page.Meta.Name, excerpt, page.Meta.SavedAtUtc)) return null;
        return new(turn.EventId, page.Position, page.Meta.Name, page.Meta.Revision, page.Meta.CharCount, excerpt);
    }
}

internal sealed partial class SealedEncounterWorkspace
{
    // Caller holds the memory source lock. Serialize the final reread and
    // synchronous publication with discard. No network await under this lock.
    internal bool TryUsePointed(MemoryTurn turn, MemoryStore memory, PointedManuscript expected, Func<bool> use)
    {
        lock (_gate) return PointedManuscript.Read(turn, this, memory) == expected && use();
    }
}

internal sealed record ManuscriptExcerpt(ManuscriptReference Position, EncounterDraftVersionMeta Meta, string Excerpt)
{
    internal const string Gesture = "[指了指稿页]";
    internal bool GestureOnly { get; init; }
    internal string Context(bool gestureOnly) => "\n[玩家指向了你递出的稿页"
        + (gestureOnly ? "，没有另说话" : "") + "] "
        + (Meta.Work?.Valid == true ? "对方此刻手上、所指的作品就是这页随附的定版。可直接用 lilith_room 的 path=#page 私下读、看或试。\n" : "")
        + "下列文字是你那版原稿里的引文。\n"
        + ReviewContext.Serialize(new
        {
            title = Meta.Name, revision = Meta.Revision, shared_at = Meta.SharedAtUtc,
            work = Meta.Work?.Valid == true ? "#page" : null, selection = Position.Length == Meta.CharCount ? "整篇" : "选段", excerpt = Excerpt
        });

    internal bool Bind(DialogueRequest owner)
    {
        if (owner.IsAutonomousImpulse || owner.IsCancelled || !owner.RequestConfig.SealedEncounterEnabled
            || owner.EncounterWorkspace is not { } workspace || owner.ReviewStore is not { } memory
            || Position.Resolve(workspace, memory)?.Excerpt != Excerpt) return false;
        owner.SelectedManuscript = this;
        owner.PrivateLineToolDependencies.Add(new("encounter_draft", Position.Edition, Position.Digest));
        return true;
    }

    internal PendingChatAttachment Attachment() => new()
    {
        Kind = ChatAttachmentKind.Manuscript, DisplayName = Meta.Name, PageReference = Position,
        PageRevision = Meta.Revision, WholePage = Position.Length == Meta.CharCount
    };
}
