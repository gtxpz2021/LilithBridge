using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// A bookmark in her own code library. The trial's arguments, the earlier
// player's words and the model's result never become inputs to the next run.
// The edition itself is separately bound and verified by the private page.
internal sealed record KeptReading(string Command, string Program, string[] Inputs)
{
    internal const string Alias = "#reading";
    internal const string Page = "#kept";

    internal bool UsesEdition => Inputs?.Contains(Page) == true;
    internal bool NeedsReading => Inputs?.Any(IsReview) == true;
    internal static bool IsReview(string k) => k is "#review.note" or "#review.lesson" or "#review.reading"
        or "#review.answer" or "#review.exchange" or "#review.messages" or "#review.receipt";

    internal static string Describe(string k) => k switch
    {
        Page => "所选原稿",
        "#input" => "眼前新一句",
        "#turn" => "本轮情况",
        "#review.note" => "#seen 反思笔记 records[0].text",
        "#review.lesson" => "#seen 教训 records[0].text",
        "#review.reading" => "#seen 关系理解 records[0].text",
        "#review.answer" => "#seen 编号加 .answer 的已显示答话原文",
        "#review.exchange" => "#seen 当时的一问一答（back_then 回执）",
        "#review.messages" => "#seen 对话页",
        "#review.receipt" => "#seen 回看回执",
        _ => "另选输入"
    };

    // Rebind by explicit selection in this request. Never guess from ordinal,
    // even if the new turn happens to have exactly one receipt of that kind.
    internal string[]? WithReadings(DialogueRequest owner, string[] selected)
    {
        if (selected.Length != Inputs.Count(IsReview)) return null;
        var current = Inputs.ToArray();
        int n = 0;
        for (int i = 0; i < current.Length; i++)
        {
            if (!IsReview(current[i])) continue;
            var key = selected[n++];
            if (owner.ReviewInputType(key) != current[i]) return null;
            current[i] = key;
        }
        return current;
    }

    internal CellOrigin? Resolve(DialogueRequest owner)
    {
        try
        {
            if (!owner.CanCompute || owner.ReviewStore is not { } memory || owner.ReviewDataRoot != DataPaths.Root()
                || owner.ReviewSessionIdentity != memory.ReviewSessionIdentity
                || string.IsNullOrEmpty(Command) || !CellFiles.IsLabel(Command) || !memory.IsMentionTextAllowed(Command)
                || Inputs is not { Length: <= 3 }
                || Inputs.Any(k => k is not (Page or "#input" or "#turn") && !IsReview(k))
                || Inputs.Where(k => !IsReview(k)).GroupBy(k => k).Any(g => g.Count() > 1)) return null;
            var found = new CellFiles(owner.ReviewDataRoot, memory.IsMentionTextAllowed).Command(Command);
            return found != null && CellSession.ProgramHash(found) == Program ? found : null;
        }
        catch { return null; } // A missing tool never prevents opening the manuscript.
    }

    internal object? Offer(DialogueRequest owner)
    {
        if (!owner.CanCompute) return null;
        if (Resolve(owner) == null) return new { status = "unavailable", meaning = "当时那版程序已取不到。" };
        bool missing = Inputs.Contains("#input") && !owner.HasCurrentWords
            || Inputs.Contains("#turn") && (!owner.CanObserveTurn || owner.OfferedPresentation == null);
        return new
        {
            command = Alias, name = Command,
            inputs = Inputs.Select(Describe),
            meaning = "你当时试过的程序。可用 lilith_code 的 read 看源码。"
                + (missing ? "本轮缺少原先那种输入，不能按原样试跑。"
                    : NeedsReading ? "用 run 加 command=#reading，inputs 只填本轮重新选的 #seen 材料编号，按上面的顺序。"
                    : "用 run 只填 command 可按原来的输入顺序试跑。")
                + (owner.Future?.Via == "try_once" && Inputs.Any(k => k is "#review.note" or "#review.lesson" or "#review.reading")
                    && Inputs.Any(k => k is "#review.answer" or "#review.messages" or "#review.exchange")
                    ? "合读时可先定位旧话和想法目录，再从目录选一条展开。" : "")
                + (UsesEdition ? "试读结果可能省略、改写或包含全文。" : "不会传入存稿。")
                + "写进源码的文字会保留。单独试跑不会递出结果。"
        };
    }
}

internal sealed partial class DialogueRequest
{
    internal Dictionary<string, (PrivateLineDependency? Draft, KeptReading Reading)> TrialReadings { get; } = new(StringComparer.Ordinal);
    // Keep the form of a reading, not the old request's handle or contents.
    internal string? ReviewInputType(string key)
    {
        if (!_readings.TryGetValue(key, out var read)) return null;
        if (read.Answer != null) return "#review.answer";
        if (read.Proof.ThoughtRead is { Items.Count: 1 } thought)
            return "#review." + thought.Items[0].Material.Ref.Kind;
        return read.Proof.LogicalMessage switch
        {
            { ExchangeReply: not null } => "#review.exchange",
            { } => "#review.messages",
            _ => "#review.receipt"
        };
    }

    internal KeptReading? ReadingAtHand => CanCompute
        && Future is { Via: "unfold_now" or "after_talk" or "try_once" or "try_back" or "try_open", Thread.Head.Reading: { } method }
        && (!method.UsesEdition || KeptEdition != null) && FuturePermission?.Invoke() == true ? method : null;

    // Running a program on the private edition is not the same as reading
    // the full text. It cannot mint a general-purpose draft or sharing handle.
    internal (EncounterDraftVersionMeta Meta, string Text)? ProgramPage()
    {
        if (ReadingAtHand == null || KeptEdition is not { } selected
            || EncounterWorkspace == null || ReviewStore == null) return null;
        return new CraftManuscript(EncounterWorkspace, ReviewStore, selected).Read();
    }

    // A one-time invitation carries neither a manuscript nor a review receipt.
    // It only makes the verified program available at her chosen occasion.
    internal bool CanAttachReading => CanAttachToTalk || CanWriteFuture && SharedTurn == null && CanMoveTry;
    internal bool CanTryReading(KeptReading method) => CanAttachReading && !CanDeferQuiet
        && (Future == null || CanMoveTry) && method.NeedsReading && !method.UsesEdition;
    internal bool IsReadingChoice(string when, string after, KeptReading method) => IsTalkChoice(when, after)
        || CanTryReading(method) && (Future == null ? after == "try" && MemoryStore.IsOccasion(when)
            : after == "" && (when == "revise" || MemoryStore.IsOccasion(when)));

    internal bool CanKeepTrial(PrivateLineDependency? chosen, KeptReading method)
    {
        if (!CanAttachReading || !CanCompute || method.UsesEdition && chosen == null
            || !TrialReadings.Values.Contains((method.UsesEdition ? chosen : null, method))) return false;
        try
        {
            using var scope = ReviewStore!.ForWorkIn(this);
            return method.Resolve(this) != null && (chosen == null || StillHoldsDraft(chosen)
                || method.UsesEdition && chosen == KeptEdition && ProgramPage() != null);
        }
        catch { return false; }
    }
}

internal sealed partial class CellSession
{
    // Remember a successful run, not a guess based on words in the note.
    // A self-contained program can stand on its own. If it used a manuscript,
    // the trial and the edition are a pair, never a search by title.
    private string? OfferTrial(Run run, string? command)
    {
        if (string.IsNullOrEmpty(command) || !_owner.CanAttachReading || !_runs.ContainsKey(run.Id)
            || run.Origin.ArgumentsDigest.Length > 0 || run.Origin.Sources.Length > 3) return null;
        if (command == KeptReading.Alias) command = _owner.ReadingAtHand?.Command;
        if (string.IsNullOrEmpty(command) || command![0] == '#') return null;
        var inputs = run.Origin.Sources.Select(s => s.Input).ToArray();
        PrivateLineDependency? draft = null;
        for (int i = 0; i < inputs.Length; i++)
        {
            if (inputs[i] is "#input" or "#turn" || KeptReading.IsReview(inputs[i])) continue;
            if (draft != null) return null;
            draft = inputs[i] == KeptReading.Page ? _owner.KeptEdition : _owner.ResolveChosenDraft(inputs[i]);
            if (draft == null || run.Origin.Sources[i].Digest != draft.Fingerprint) return null;
            inputs[i] = KeptReading.Page;
        }
        var method = new KeptReading(command!, ProgramHash(run.Origin), inputs);
        if (!_owner.CanAttachToTalk && !_owner.CanTryReading(method) || method.Resolve(_owner) == null) return null;
        string key = "#read" + Guid.NewGuid().ToString("N").Substring(0,10);
        _owner.TrialReadings.Add(key, (draft, method));
        return key;
    }
}
