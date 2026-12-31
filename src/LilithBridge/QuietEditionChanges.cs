using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    // A second view of the same request window. No search, topic inference,
    // or implied relationship between an input and the chosen manuscript.
    private SessionState.PrivateLine? _quietOrigin;
    private MemoryTurn[] _quietLater = Array.Empty<MemoryTurn>();
    private bool _quietLaterShown;

    private bool HasQuietOrigin => OwnDraftTurn && CanReadDraftConversation && CanReviewEdition
        && Future == null && ReferenceEquals(LineAtStart?.Value, _quietOrigin)
        && _quietOrigin?.ChosenDraft is { } selected && selected == KeptEdition
        && EncounterWorkspace!.InRoot(ReviewDataRoot) && PrivateLinePermission?.Invoke() == true;

    internal void BindQuietChanges(IReadOnlyList<ProjectedHistoryTurn> window)
    {
        if (_quietLaterShown) return;
        _quietLater = Array.Empty<MemoryTurn>();
        _quietOrigin = LineAtStart?.Value;
        if (_quietOrigin == null || !HasQuietOrigin) return;
        _quietLater = window.Where(e => e is { Role: "user", Records.Count: 1 }
                && e.Records[0] is { Role: "user", Kind: "chat", Origin: "user", DeliveryState: "received" } t
                && e.Text == t.Text && t.Timestamp > _quietOrigin.WrittenAt)
            .OrderBy(e => e.Records[0].Timestamp).TakeLast(3)
            .Where(e => e.Text.Length > 0)
            .Select(e => e.Records[0].Copy()).ToArray();
    }

    private bool QuietInputsCurrent()
    {
        if (!HasQuietOrigin) return false;
        using var access = ReviewStore!.ForWorkIn(this);
        return _quietLater.All(ReviewStore.IsCurrentRequestUserSource);
    }

    internal bool QuietChangesPermitted() => !_quietLaterShown || QuietInputsCurrent();

    internal bool OffersContinuation => OwnDraftTurn && Future == null && KeptEdition != null;

    // When the occasion changed, separate a new work from moving the
    // default version of the chosen one. Never classify the player's words.
    internal string? CheckContinuation(EncounterTextToolArgs args, out EncounterDraftVersionMeta? expected)
    {
        expected = null;
        if (!args.ContinueFrom.HasValue && _quietLater.Length == 0) return null;
        if (!OffersContinuation || KeptEdition is not { } kept
            || EncounterWorkspace!.ResolveDraftSource(kept) is not { } chosen
            || _quietLater.Length > 0 && !QuietInputsCurrent()) return "source_unavailable";
        if (!string.Equals(chosen.Meta.Name, args.Target.Trim(), StringComparison.OrdinalIgnoreCase))
            return args.ContinueFrom.HasValue ? "different_title" : null;
        if (args.ContinueFrom is not int revision
            || !_lastEdition.TryGetValue(chosen.Meta.Name, out var seen) || seen.Revision != revision
            || !DraftsInHand.TryGetValue(seen.SourceKey, out var hash) || hash != seen.Sha256)
            return "edition_choice_required";
        if (EncounterWorkspace.ReadDraft(args.Target, revision) is not { } page
            || page.Meta.SourceKey != seen.SourceKey || page.Meta.Sha256 != hash
            || !ReviewStore!.AllowsOwnDraft(seen.Name, page.Text, seen.SavedAtUtc)) return "source_unavailable";
        expected = seen;
        return null;
    }

    internal object? QuietChangesFor(EncounterDraftVersionMeta meta)
    {
        if (_quietLater.Length == 0 || _quietOrigin?.ChosenDraft is not { } page
            || page.Id != meta.SourceKey || page.Fingerprint != meta.Sha256 || !QuietInputsCurrent()) return null;
        _quietLaterShown = true;
        return new
        {
            note_at = _quietOrigin.WrittenAt,
            edition = "另起一稿用新题名。同题名会改变以后默认打开的正文，续写需读到最新版并在 write_draft 的 continue_from 填所接版号。",
            scope = "留给自己的那行是当时的打算。以下是留话后本轮可见的部分玩家输入，按时间排列，可能另有话题。",
            longer_inputs_omitted = _quietLater.Count(t => t.Text.Length > 512),
            messages = _quietLater.Where(t => t.Text.Length <= 512).Select(t => new { at = t.Timestamp,
                source = UtteranceAttribution.InputEvidence(t) ?? "玩家当时的输入",
                text = t.Text, reported_speech = UtteranceAttribution.Reported(t.Role, t.Text) }).ToArray()
        };
    }
}
