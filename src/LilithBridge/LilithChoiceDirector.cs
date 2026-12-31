using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
#if !MONO
using Il2CppInterop.Runtime;
#endif
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace LilithBridge;

internal enum ChoiceTrickKind
{
    None,
    StrikeRewrite,
    StrikeBlock
}

internal enum ChoiceOutcomeKind
{
    None,
    Clicked,
    TableFlipped,
    TimedOut,
    Cancelled
}

internal sealed record LilithChoiceItem(string Label, ChoiceTrickKind Trick = ChoiceTrickKind.None, string RewriteLabel = "");

internal sealed class LilithChoicePlan
{
    public const int MinChoices = 2;
    public const int MaxChoices = 3;
    public const int MaxLabelChars = 28;
    public const int MaxPromptHintChars = 60;

    public string PromptHint { get; }
    public IReadOnlyList<LilithChoiceItem> Choices { get; }

    private LilithChoicePlan(string promptHint, IReadOnlyList<LilithChoiceItem> choices)
    {
        PromptHint = promptHint;
        Choices = choices;
    }

    public static string EscapeTmpText(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c < 0x20 || c == 0x7F)
                continue;
            if (c == '<')
                sb.Append('‹');
            else if (c == '>')
                sb.Append('›');
            else
                sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static string CleanBounded(string? raw, int maxChars)
    {
        string cleaned = MemoryStore.Clean(raw ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (cleaned.Length > maxChars)
            cleaned = cleaned[..maxChars].TrimEnd();
        return cleaned;
    }

    public static bool TryCreate(string? promptHint, IReadOnlyList<LilithChoiceItem>? rawItems,
        out LilithChoicePlan? plan, out string error)
    {
        plan = null;
        error = "";
        if (rawItems == null || rawItems.Count < MinChoices)
        {
            error = "choices must contain 2..3 items";
            return false;
        }
        if (rawItems.Count > MaxChoices)
        {
            error = "choices must contain at most 3 items";
            return false;
        }

        var normalized = new List<LilithChoiceItem>(rawItems.Count);
        bool trickUsed = false;
        for (int i = 0; i < rawItems.Count; i++)
        {
            LilithChoiceItem raw = rawItems[i];
            string label = CleanBounded(raw.Label, MaxLabelChars);
            if (label.Length == 0)
            {
                error = "choice label cannot be empty";
                return false;
            }
            ChoiceTrickKind trick = raw.Trick;
            string rewrite = CleanBounded(raw.RewriteLabel, MaxLabelChars);
            if (trick == ChoiceTrickKind.StrikeRewrite && rewrite.Length == 0)
            {
                error = "strike_rewrite requires a non-empty rewrite_label";
                return false;
            }
            if (trick != ChoiceTrickKind.None)
            {
                if (trickUsed)
                {
                    trick = ChoiceTrickKind.None;
                    rewrite = "";
                }
                else
                {
                    trickUsed = true;
                }
            }
            if (trick != ChoiceTrickKind.StrikeRewrite)
                rewrite = "";
            normalized.Add(new LilithChoiceItem(label, trick, rewrite));
        }

        // Safety fallback: never allow every option to be strike_block (always keep >= 1 clickable).
        if (normalized.All(c => c.Trick == ChoiceTrickKind.StrikeBlock))
            normalized[^1] = normalized[^1] with { Trick = ChoiceTrickKind.None, RewriteLabel = "" };

        string hint = CleanBounded(promptHint, MaxPromptHintChars);
        plan = new LilithChoicePlan(hint, normalized.ToArray());
        return true;
    }

    public static bool TryParse(string json, out LilithChoicePlan? plan, out string error)
    {
        plan = null;
        error = "";
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException)
        {
            error = "arguments were not valid JSON";
            return false;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "arguments must be an object";
                return false;
            }

            string promptHint = "";
            if (root.TryGetProperty("prompt_hint", out JsonElement hintEl))
            {
                if (hintEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    error = "prompt_hint must be a string";
                    return false;
                }
                promptHint = hintEl.ValueKind == JsonValueKind.String ? (hintEl.GetString() ?? "") : "";
            }

            if (!root.TryGetProperty("choices", out JsonElement choicesEl) || choicesEl.ValueKind != JsonValueKind.Array)
            {
                error = "choices array is required";
                return false;
            }

            int count = choicesEl.GetArrayLength();
            if (count < MinChoices || count > MaxChoices)
            {
                error = "choices must contain 2..3 items";
                return false;
            }

            var items = new List<LilithChoiceItem>(count);
            foreach (JsonElement itemEl in choicesEl.EnumerateArray())
            {
                if (itemEl.ValueKind == JsonValueKind.String)
                {
                    items.Add(new LilithChoiceItem(itemEl.GetString() ?? ""));
                    continue;
                }
                if (itemEl.ValueKind != JsonValueKind.Object)
                {
                    error = "each choice must be an object";
                    return false;
                }
                if (!itemEl.TryGetProperty("label", out JsonElement labelEl) || labelEl.ValueKind != JsonValueKind.String)
                {
                    error = "each choice requires a string label";
                    return false;
                }
                string label = labelEl.GetString() ?? "";
                ChoiceTrickKind trick = ChoiceTrickKind.None;
                if (itemEl.TryGetProperty("trick", out JsonElement trickEl) && trickEl.ValueKind != JsonValueKind.Null)
                {
                    if (trickEl.ValueKind != JsonValueKind.String)
                    {
                        error = "trick must be a string";
                        return false;
                    }
                    string rawTrick = (trickEl.GetString() ?? "").Trim().ToLowerInvariant();
                    trick = rawTrick switch
                    {
                        "" or "none" => ChoiceTrickKind.None,
                        "strike_rewrite" => ChoiceTrickKind.StrikeRewrite,
                        "strike_block" => ChoiceTrickKind.StrikeBlock,
                        _ => (ChoiceTrickKind)(-1)
                    };
                    if ((int)trick < 0)
                    {
                        error = "trick must be none, strike_rewrite or strike_block";
                        return false;
                    }
                }
                string rewrite = "";
                if (itemEl.TryGetProperty("rewrite_label", out JsonElement rewriteEl) && rewriteEl.ValueKind != JsonValueKind.Null)
                {
                    if (rewriteEl.ValueKind != JsonValueKind.String)
                    {
                        error = "rewrite_label must be a string";
                        return false;
                    }
                    rewrite = rewriteEl.GetString() ?? "";
                }
                items.Add(new LilithChoiceItem(label, trick, rewrite));
            }

            return TryCreate(promptHint, items, out plan, out error);
        }
    }

    public string FormatLabelsSummary() => string.Join(" | ", Choices.Select(c => c.Label));
}

internal sealed record LilithChoiceHoverResult(bool Changed, string FormattedTmpText, bool DisableButton);

internal sealed record LilithChoiceResolution(
    ChoiceOutcomeKind Outcome,
    int SelectedIndex,
    string OriginalLabel,
    string EffectiveLabel,
    bool WasRewrittenOnHover,
    string AllOriginalLabels,
    string StageContextNote,
    string PlayerSubmissionText)
{
    internal string? ChangedMenuNote { get; init; }
}

/// <summary>
/// Pure, Unity-independent state machine for an active choice prompt.
/// Tracks hover strikeout/rewrite/block transitions and produces honest
/// 5-layer stage feedback for click, table-flip, and silent timeout/cancel.
/// </summary>
internal sealed class LilithChoiceSession
{
    public LilithChoicePlan Plan { get; }
    public bool IsActive { get; private set; } = true;
    public ChoiceOutcomeKind Outcome { get; private set; } = ChoiceOutcomeKind.None;

    private readonly bool[] _hovered;
    private readonly bool[] _rewritten;
    private readonly bool[] _blocked;
    private readonly string[] _effectiveLabels;
    private readonly string[] _displayTexts;

    public LilithChoiceSession(LilithChoicePlan plan)
    {
        Plan = plan ?? throw new ArgumentNullException(nameof(plan));
        int count = plan.Choices.Count;
        _hovered = new bool[count];
        _rewritten = new bool[count];
        _blocked = new bool[count];
        _effectiveLabels = new string[count];
        _displayTexts = new string[count];
        for (int i = 0; i < count; i++)
        {
            _effectiveLabels[i] = plan.Choices[i].Label;
            _displayTexts[i] = LilithChoicePlan.EscapeTmpText(plan.Choices[i].Label);
        }
    }

    public bool IsBlocked(int index) => index >= 0 && index < _blocked.Length && _blocked[index];
    public bool WasRewritten(int index) => index >= 0 && index < _rewritten.Length && _rewritten[index];
    public string GetEffectiveLabel(int index) => index >= 0 && index < _effectiveLabels.Length ? _effectiveLabels[index] : "";
    public string GetDisplayText(int index) => index >= 0 && index < _displayTexts.Length ? _displayTexts[index] : "";

    public LilithChoiceHoverResult OnHover(int index)
    {
        if (!IsActive || index < 0 || index >= Plan.Choices.Count)
            return new LilithChoiceHoverResult(false, "", false);
        if (_hovered[index])
            return new LilithChoiceHoverResult(false, _displayTexts[index], _blocked[index]);

        LilithChoiceItem item = Plan.Choices[index];
        if (item.Trick == ChoiceTrickKind.None)
        {
            _hovered[index] = true;
            return new LilithChoiceHoverResult(false, _displayTexts[index], false);
        }

        if (item.Trick == ChoiceTrickKind.StrikeRewrite)
        {
            _hovered[index] = true;
            _rewritten[index] = true;
            _effectiveLabels[index] = item.RewriteLabel;
            string origEsc = LilithChoicePlan.EscapeTmpText(item.Label);
            string newEsc = LilithChoicePlan.EscapeTmpText(item.RewriteLabel);
            _displayTexts[index] = $"<color=#8FA3AD><s>{origEsc}</s></color>  {newEsc}";
            return new LilithChoiceHoverResult(true, _displayTexts[index], false);
        }

        if (item.Trick == ChoiceTrickKind.StrikeBlock)
        {
            int clickableOthers = 0;
            for (int i = 0; i < _blocked.Length; i++)
            {
                if (i != index && !_blocked[i])
                    clickableOthers++;
            }
            if (clickableOthers == 0)
            {
                // Never lock all options.
                _hovered[index] = true;
                return new LilithChoiceHoverResult(false, _displayTexts[index], false);
            }

            _hovered[index] = true;
            _blocked[index] = true;
            string origEsc = LilithChoicePlan.EscapeTmpText(item.Label);
            _displayTexts[index] = $"<color=#7A8890><s>{origEsc}</s></color>";
            return new LilithChoiceHoverResult(true, _displayTexts[index], true);
        }

        return new LilithChoiceHoverResult(false, _displayTexts[index], false);
    }

    // The controller checks the controls before resolving a click. Retain
    // the selected item's history without describing where the pointer went
    // or exposing an unused rewrite as something the player submitted.
    private string? ChangedMenuNote(int selected)
    {
        if (_rewritten[selected])
            return $"玩家点选了「{_effectiveLabels[selected]}」。这一项由「{Plan.Choices[selected].Label}」改写而来。";
        if (_blocked.Any(x => x))
            return $"玩家点选了「{_effectiveLabels[selected]}」。当时另有一项已禁用。";
        if (_rewritten.Any(x => x))
            return $"玩家点选了「{_effectiveLabels[selected]}」。当时另有一项已改写。";
        return null;
    }

    private bool MenuChanged => _blocked.Any(x => x) || _rewritten.Any(x => x);

    public LilithChoiceResolution? ResolveClick(int index)
    {
        if (!IsActive || index < 0 || index >= Plan.Choices.Count)
            return null;
        if (_blocked[index])
            return null;

        IsActive = false;
        Outcome = ChoiceOutcomeKind.Clicked;
        string allLabels = Plan.FormatLabelsSummary();
        string orig = Plan.Choices[index].Label;
        string eff = _effectiveLabels[index];
        bool rewritten = _rewritten[index];
        var changed = ChangedMenuNote(index);
        string stageNote = changed != null
            ? "[舞台选项回应] " + changed
            : $"[舞台选项回应] 玩家在你给出的选项「{allLabels}」中点选了：「{eff}」";
        // Clean natural player utterance without synthetic machine brackets.
        string submission = eff;
        return new LilithChoiceResolution(
            ChoiceOutcomeKind.Clicked, index, orig, eff, rewritten, allLabels, stageNote, submission)
            { ChangedMenuNote = changed };
    }

    public static LilithSceneEvent? BuildSceneEvent(LilithChoiceResolution? resolution)
    {
        if (resolution == null)
            return null;
        string? details = resolution.ChangedMenuNote ?? (resolution.Outcome switch
        {
            ChoiceOutcomeKind.Clicked =>
                $"在选项（{resolution.AllOriginalLabels}）里点了『{resolution.EffectiveLabel}』",
            ChoiceOutcomeKind.TableFlipped =>
                $"选项（{resolution.AllOriginalLabels}）已关闭，未点选",
            _ => null
        });
        if (string.IsNullOrEmpty(details))
            return null;
        return new LilithSceneEvent
        {
            Kind = SceneEventKind.StageChoiceInteraction,
            Actor = "player",
            Details = details
        };
    }

    public LilithChoiceResolution? ResolveTableFlip()
    {
        if (!IsActive)
            return null;
        IsActive = false;
        Outcome = ChoiceOutcomeKind.TableFlipped;
        string allLabels = Plan.FormatLabelsSummary();
        // This path also handles voice and direct input. No text need follow a dismissal.
        var changed = MenuChanged ? "选项已关闭，未点选。" : null;
        string stageNote = "[舞台反馈] " + (changed ?? $"选项（{allLabels}）已关闭，未点选。");
        return new LilithChoiceResolution(
            ChoiceOutcomeKind.TableFlipped, -1, "", "", false, allLabels, stageNote, "")
            { ChangedMenuNote = changed };
    }

    public LilithChoiceResolution? ResolveTimeoutOrCancel(bool timedOut)
    {
        if (!IsActive)
            return null;
        IsActive = false;
        Outcome = timedOut ? ChoiceOutcomeKind.TimedOut : ChoiceOutcomeKind.Cancelled;
        string allLabels = Plan.FormatLabelsSummary();
        string status = timedOut ? "超时关闭" : "已取消";
        string stageNote = MenuChanged ? $"选项{status}，未点选。"
            : $"选项（{allLabels}）{status}，未点选。";
        return new LilithChoiceResolution(
            Outcome, -1, "", "", false, allLabels, stageNote, "");
    }
}

/// <summary>
/// Adaptive token bucket preventing present_choices from turning chat into a quiz loop.
/// Initial 1 token; after an actual display, requires >= 4 player turns AND >= 240s cooldown
/// (doubled/extended to 600s if the previous choice timed out unanswered).
/// </summary>
internal sealed class LilithChoiceGateState
{
    public const int MinPlayerTurnGap = 4;
    public const float RespondedCooldownSeconds = 240f;
    public const float UnansweredTimeoutCooldownSeconds = 600f;

    private int _minPlayerTurnGap = MinPlayerTurnGap;
    private float _respondedCooldownSeconds = RespondedCooldownSeconds;
    private float _unansweredTimeoutCooldownSeconds = UnansweredTimeoutCooldownSeconds;
    private bool _hasToken = true;
    private int _turnsSinceConsumed;
    private float _lastConsumedAt = float.NegativeInfinity;
    private bool _lastTimedOutUnanswered;

    // While the carrier is waiting, reserve the slot without starting cooldown.
    private volatile bool _awaitingDisplay;
    internal bool AwaitingDisplay => _awaitingDisplay;
    internal void ReserveDisplay() => _awaitingDisplay = true;
    internal void ReleaseDisplay() => _awaitingDisplay = false;
    public bool HasToken => !_awaitingDisplay && _hasToken;
    public int TurnsSinceConsumed => _turnsSinceConsumed;
    public bool LastTimedOutUnanswered => _lastTimedOutUnanswered;
    public int ConfiguredMinTurnGap => _minPlayerTurnGap;
    public float ConfiguredCooldownSeconds => _respondedCooldownSeconds;
    public float ConfiguredTimeoutBackoffSeconds => _unansweredTimeoutCooldownSeconds;

    public void Configure(int minTurns, float cooldownSeconds, float timeoutBackoffSeconds)
    {
        _minPlayerTurnGap = Math.Clamp(minTurns, 1, 30);
        _respondedCooldownSeconds = Math.Clamp(cooldownSeconds, 30f, 3600f);
        _unansweredTimeoutCooldownSeconds = Math.Clamp(timeoutBackoffSeconds, _respondedCooldownSeconds, 7200f);
    }

    public void ApplyConfig(int minTurns, float cooldownSeconds, float timeoutBackoffSeconds)
        => Configure(minTurns, cooldownSeconds, timeoutBackoffSeconds);

    public bool CanPresent(float now)
    {
        TryRefill(now);
        return HasToken;
    }

    public int RemainingTurns => _hasToken ? 0 : Math.Max(0, _minPlayerTurnGap - _turnsSinceConsumed);

    public float RemainingCooldownSeconds(float now)
    {
        if (_hasToken) return 0f;
        float required = _lastTimedOutUnanswered ? _unansweredTimeoutCooldownSeconds : _respondedCooldownSeconds;
        return Math.Max(0f, required - (now - _lastConsumedAt));
    }

    public void ConsumeOnShown(float now)
    {
        _hasToken = false;
        _turnsSinceConsumed = 0;
        _lastConsumedAt = now;
        _lastTimedOutUnanswered = false;
        _awaitingDisplay = false;
    }

    public void ObserveResponded()
    {
        _lastTimedOutUnanswered = false;
    }

    public void ObserveUnansweredTimeout()
    {
        _lastTimedOutUnanswered = true;
    }

    public void ObservePlayerTurn(float now)
    {
        if (!_hasToken)
            _turnsSinceConsumed++;
        TryRefill(now);
    }

    public void TryRefill(float now)
    {
        if (_hasToken)
            return;
        if (_turnsSinceConsumed < _minPlayerTurnGap)
            return;
        float required = _lastTimedOutUnanswered ? _unansweredTimeoutCooldownSeconds : _respondedCooldownSeconds;
        if (now - _lastConsumedAt >= required)
            _hasToken = true;
    }
}

/// <summary>
/// Main-thread Unity director that hooks the native PlayerLineController.ShowOptions
/// (with IL2CPP delegate pinning, hover strikeout/rewrite/block tricks, Enter table-flip,
/// and _pendingCancelSpeak suppression) and falls back to a matching TMP floating bar
/// backed by NativeUiMonitorLease if PlayerLineController is unavailable.
/// </summary>
internal sealed class LilithChoiceDirector
{
    public const float DefaultTimeoutSeconds = 35f;

    private static LilithChoiceDirector? _activeInstance;

    // Landmine 1: pin BOTH managed delegates and converted IL2CPP delegates for active choices.
    private readonly List<object> _pinnedDelegates = new();
    private readonly NativeUiMonitorLease _fallbackLease = new();

    private LilithChoiceSession? _session;
    private PlayerLineController? _boundNativeController;
    private bool _usingFallbackUi;
    private bool _deferredWaitingForLineDone;
    private bool _waitingForNativeMount;
    private bool PresentationPending => _deferredWaitingForLineDone || _waitingForNativeMount;
    // The Mono controller waits up to 20s for its line. Bound a lost callback separately.
    private const float NativeWaitLimit = 21f;
    private Button? _disabledNativeButton;
#if MONO
    private Action<int>? _nativeSelection;
    // ShowOptions can still be waiting. Match the delegate supplied to that call,
    // not the label text or the presence of an unrelated active choice session.
    internal static bool IsAiSelection(PlayerLineController controller, Action<int>? onSelected) =>
        onSelected != null && _activeInstance is { } active
        && ReferenceEquals(active._boundNativeController, controller)
        && ReferenceEquals(active._nativeSelection, onSelected);

    private bool OwnsNativeButtons => _nativeSelection != null && ReferenceEquals(_nativeSelection,
        MonoPrivateFields.Get<Action<int>?>(_boundNativeController, "_customSelectCallback"));

    // A controller and even its labels can be reused by a different menu.
    // Hide clears the native callback before invoking the captured click, so
    // distinguish a visible replacement from a just-hidden selection.
    private bool OtherNativeMenu => _boundNativeController != null
        && MonoPrivateFields.Get<bool>(_boundNativeController, MonoPrivateFields.IsShowing)
        && !OwnsNativeButtons;
#else
    private bool OwnsNativeButtons => true;
    private bool OtherNativeMenu => false;
#endif
    private LilithChoiceGateState? _reservedGate;
    private Action<bool>? _onPendingDisplay;

    // A reply containing only choices has no bubble whose delivery can settle it.
    // Resolve that receipt once, at mount or at cleanup of the unshown session.
    internal bool WatchPendingDisplay(Action<bool> settle)
    {
        if (!PresentationPending || _reservedGate == null || _onPendingDisplay != null)
            return false;
        _onPendingDisplay = settle;
        return true;
    }

    private void SettlePendingDisplay(bool mounted)
    {
        var settle = _onPendingDisplay;
        _onPendingDisplay = null;
        try { settle?.Invoke(mounted); }
        catch (Exception error)
        {
            NativeEventLog.Trace("choices.receipt_error", "mod", "system",
                "choice display receipt unavailable", error.GetType().Name);
        }
    }

    private float _shownAt = -1f;
    private float _timeoutSeconds = DefaultTimeoutSeconds;
    private Action<LilithChoiceResolution>? _onResolved;
    private int _sessionGeneration;

    // Fallback TMP UI handles (matching NativeOptionsMenu styling)
    private GameObject? _fallbackRoot;
    private RectTransform? _fallbackPanel;
    private readonly List<RectTransform> _fallbackButtonRects = new();
    private readonly List<Button> _fallbackButtons = new();
    private readonly List<TextMeshProUGUI> _fallbackLabels = new();

    private static readonly PropertyInfo? PendingCancelSpeakProp =
        typeof(PlayerLineController).GetProperty("_pendingCancelSpeak", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? PendingCancelSpeakField =
        typeof(PlayerLineController).GetField("_pendingCancelSpeak", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly MethodInfo? ApplyOptionWidthCapMethod =
        typeof(PlayerLineController).GetMethod("ApplyOptionWidthCap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly MethodInfo? ApplyOptionHeightForWrapMethod =
        typeof(PlayerLineController).GetMethod("ApplyOptionHeightForWrap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    public static bool IsAiChoiceActiveStatic => _activeInstance?.IsAiChoiceActive == true;

    public bool IsAiChoiceActive => _session is { IsActive: true } && !OtherNativeMenu;
    public LilithChoiceSession? ActiveSession => _session;

    /// <summary>
    /// Landmine 2 pure gate helper: when native options are showing, Enter is normally blocked
    /// ("native_options_showing"), EXCEPT when our AI choice prompt owns the options (Enter = table-flip).
    /// </summary>
    public static bool AllowsEnterWhenOptionsShowing(bool playerOptionsShowing, bool isAiChoiceActive) =>
        !playerOptionsShowing || isAiChoiceActive;

    public bool BlocksPointer(Vector3 mousePos)
    {
        if (!IsAiChoiceActive || !_usingFallbackUi || _fallbackPanel == null)
            return false;
        try
        {
            return _fallbackRoot != null && _fallbackRoot.activeSelf
                && RectTransformUtility.RectangleContainsScreenPoint(_fallbackPanel, mousePos, null);
        }
        catch
        {
            return false;
        }
    }

    private void MarkMounted(float now)
    {
        _waitingForNativeMount = false;
        _shownAt = now;
        _reservedGate?.ConsumeOnShown(now);
        _reservedGate = null;
        SettlePendingDisplay(true);
        if (_session is { } current)
            NativeEventLog.Trace("choices.presented", "mod", "lilith",
                current.Plan.FormatLabelsSummary(),
                $"carrier={(_usingFallbackUi ? "fallback_tmp" : "native")};count={current.Plan.Choices.Count}");
    }

    private void ObserveNativeMount(float now)
    {
#if MONO
        if (_waitingForNativeMount && OwnsNativeButtons
            && MonoPrivateFields.Get<bool>(_boundNativeController, MonoPrivateFields.IsShowing))
            MarkMounted(now);
#endif
    }

    public bool Present(
        LilithChoicePlan plan,
        Transform fallbackHostParent,
        TMP_Text? styleFont,
        bool nativeStoryBusy,
        bool waitForLilithLineDone,
        float now,
        Action<LilithChoiceResolution> onResolved,
        float timeoutSeconds = DefaultTimeoutSeconds,
        LilithChoiceGateState? gate = null)
    {
        DismissSilently(timedOut: false, invokeCallback: false);

        var session = new LilithChoiceSession(plan);
        _session = session;
        _onResolved = onResolved;
        _shownAt = now;
        _timeoutSeconds = Math.Clamp(timeoutSeconds, 10f, 120f);
        _sessionGeneration++;
        int gen = _sessionGeneration;
        _activeInstance = this;
        _reservedGate = gate;
        gate?.ReserveDisplay();

        if (!nativeStoryBusy && TryPresentViaNativeController(session, waitForLilithLineDone, gen, () => TryFallback()))
        {
            if (PresentationPending)
                NativeEventLog.Trace("choices.queued", "mod", "lilith",
                    plan.FormatLabelsSummary(), $"carrier=native;deferred=true;count={plan.Choices.Count}");
            return true;
        }
        return TryFallback();

        bool TryFallback()
        {
            if (_sessionGeneration != gen || !session.IsActive || _session != session)
                return false;
            if (OtherNativeMenu)
            {
                CleanupState();
                return false;
            }
            if (_boundNativeController != null)
                HideCurrentCarrier(popAnim: false);
            _boundNativeController = null;
            _deferredWaitingForLineDone = _waitingForNativeMount = false;
            _pinnedDelegates.Clear();
            if (TryPresentViaFallbackUi(session, fallbackHostParent, styleFont, gen))
            {
                _usingFallbackUi = true;
                MarkMounted(Time.unscaledTime);
                return true;
            }
            CleanupState();
            return false;
        }
    }

    private bool TryPresentViaNativeController(LilithChoiceSession session, bool waitForLineDone, int gen, Action onDeferredFailure)
    {
        try
        {
            PlayerLineController? plc = UnityEngine.Object.FindObjectOfType<PlayerLineController>(true);
            if (plc == null || !plc.gameObject.activeInHierarchy)
                return false;
            if (plc.IsAwaitingDialogueResponse)
                return false;

#if MONO
            // Mono game: ShowOptions/DeferUntilLilithLineDone take managed
            // IReadOnlyList<string> / Action<int> / Func<bool> / Action.
            var options = new List<string>(session.Plan.Choices.Count);
            foreach (LilithChoiceItem item in session.Plan.Choices)
                options.Add(LilithChoicePlan.EscapeTmpText(item.Label));
            IReadOnlyList<string> readOnlyOptions = options;
            bool IsCurrent() => _sessionGeneration == gen && session.IsActive
                && _session == session && _boundNativeController == plc && !_usingFallbackUi && !OtherNativeMenu;
            Func<bool> validWhile = () => IsCurrent()
                && (!_waitingForNativeMount || Time.unscaledTime - _shownAt < NativeWaitLimit);
            Action<int> onSelected = idx => { if (IsCurrent()) HandleButtonClicked(gen, idx); };
            _nativeSelection = onSelected;

            // Pin references for the duration of the native choice UI.
            _pinnedDelegates.Clear();
            _pinnedDelegates.Add(options);
            _pinnedDelegates.Add(readOnlyOptions);
            _pinnedDelegates.Add(onSelected);
            _pinnedDelegates.Add(validWhile);

            _boundNativeController = plc;

            void OpenNative()
            {
                _waitingForNativeMount = true;
                ClearPendingCancelSpeak(plc);
                plc.ShowOptions(readOnlyOptions, onSelected, validWhile);
                // ShowOptions can queue its own wait, even without an explicit defer.
                if (IsCurrent()) ObserveNativeMount(Time.unscaledTime);
            }

            if (waitForLineDone)
            {
                _deferredWaitingForLineDone = true;
                Action show = () =>
                {
                    if (!_deferredWaitingForLineDone || !validWhile())
                        return;
                    if (Time.unscaledTime - _shownAt >= NativeWaitLimit)
                    {
                        DismissSilently(false, false);
                        return;
                    }
                    _deferredWaitingForLineDone = false;
                    _shownAt = Time.unscaledTime;
                    try { OpenNative(); }
                    catch (Exception) { onDeferredFailure(); }
                };
                _pinnedDelegates.Add(show);
                // false means there is no line to wait for and no callback was queued.
                if (plc.DeferUntilLilithLineDone(show, validWhile))
                    return true;
                _deferredWaitingForLineDone = false;
            }
            OpenNative();
            return true;
#else
            var il2Options = new Il2CppSystem.Collections.Generic.List<string>(session.Plan.Choices.Count);
            foreach (LilithChoiceItem item in session.Plan.Choices)
                il2Options.Add(LilithChoicePlan.EscapeTmpText(item.Label));

            Action<int> managedOnSelected = idx => HandleButtonClicked(gen, idx);
            Func<bool> managedValidWhile = () => _sessionGeneration == gen && _session is { IsActive: true };

            var il2OnSelected = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(managedOnSelected);
            var il2ValidWhile = DelegateSupport.ConvertDelegate<Il2CppSystem.Func<bool>>(managedValidWhile);
            var il2ReadOnly = il2Options.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<string>>();

            // Pin every managed + IL2CPP reference to prevent GC AccessViolation crashes (Landmine 1).
            _pinnedDelegates.Clear();
            _pinnedDelegates.Add(il2Options);
            _pinnedDelegates.Add(il2ReadOnly);
            _pinnedDelegates.Add(managedOnSelected);
            _pinnedDelegates.Add(managedValidWhile);
            if (il2OnSelected != null) _pinnedDelegates.Add(il2OnSelected);
            if (il2ValidWhile != null) _pinnedDelegates.Add(il2ValidWhile);

            _boundNativeController = plc;

            if (waitForLineDone)
            {
                _deferredWaitingForLineDone = true;
                Action managedShow = () =>
                {
                    if (_sessionGeneration != gen || _session is not { IsActive: true } || _boundNativeController == null)
                        return;
                    _deferredWaitingForLineDone = false;
                    _shownAt = Time.unscaledTime;
                    ClearPendingCancelSpeak(_boundNativeController);
                    _boundNativeController.ShowOptions(il2ReadOnly, il2OnSelected, il2ValidWhile);
                    MarkMounted(Time.unscaledTime);
                };
                var il2Show = DelegateSupport.ConvertDelegate<Il2CppSystem.Action>(managedShow);
                _pinnedDelegates.Add(managedShow);
                if (il2Show != null) _pinnedDelegates.Add(il2Show);
                plc.DeferUntilLilithLineDone(il2Show, il2ValidWhile);
            }
            else
            {
                _deferredWaitingForLineDone = false;
                ClearPendingCancelSpeak(plc);
                plc.ShowOptions(il2ReadOnly, il2OnSelected, il2ValidWhile);
                MarkMounted(Time.unscaledTime);
            }
            return true;
#endif
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("choices.native_unavailable", "mod", "system",
                "PlayerLineController.ShowOptions unavailable; falling back to TMP bar",
                error.GetType().Name + ": " + error.Message);
            return false;
        }
    }

    private bool TryPresentViaFallbackUi(LilithChoiceSession session, Transform hostParent, TMP_Text? styleFont, int gen)
    {
        try
        {
            DestroyFallbackUi();
            var canvasObj = new GameObject("LilithChoiceFallbackCanvas");
            _fallbackRoot = canvasObj;
            canvasObj.transform.SetParent(hostParent, false);
            var canvas = canvasObj.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 1950;
            var scaler = canvasObj.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            canvasObj.AddComponent<GraphicRaycaster>();

            // Transparent outside-click shield so clicking empty desktop dismisses gently without nagging.
            var shieldGo = new GameObject("OutsideDismissShield");
            shieldGo.transform.SetParent(canvasObj.transform, false);
            var shieldRect = shieldGo.AddComponent<RectTransform>();
            shieldRect.anchorMin = Vector2.zero;
            shieldRect.anchorMax = Vector2.one;
            shieldRect.offsetMin = Vector2.zero;
            shieldRect.offsetMax = Vector2.zero;
            shieldGo.AddComponent<Image>().color = new Color(0f, 0f, 0f, 0.005f);
            var shieldBtn = shieldGo.AddComponent<Button>();
            var shieldNav = shieldBtn.navigation;
            shieldNav.mode = Navigation.Mode.None;
            shieldBtn.navigation = shieldNav;
            shieldBtn.onClick.AddListener((UnityEngine.Events.UnityAction)(() =>
            {
                if (_sessionGeneration == gen)
                    DismissSilently(timedOut: false, invokeCallback: true);
            }));

            int count = session.Plan.Choices.Count;
            float panelHeight = 16f + count * 46f + (count - 1) * 8f;
            var panelGo = new GameObject("ChoicePanel");
            panelGo.transform.SetParent(canvasObj.transform, false);
            var panelRect = panelGo.AddComponent<RectTransform>();
            panelRect.anchorMin = new Vector2(0.5f, 0.16f);
            panelRect.anchorMax = new Vector2(0.5f, 0.16f);
            panelRect.pivot = new Vector2(0.5f, 0f);
            panelRect.sizeDelta = new Vector2(440f, panelHeight);
            panelRect.anchoredPosition = Vector2.zero;
            NativeMenuStyle.Paint(panelGo.AddComponent<Image>(), new Color(0.055f, 0.075f, 0.10f, 0.96f));

            _fallbackPanel = panelRect;
            _fallbackButtonRects.Clear();
            _fallbackButtons.Clear();
            _fallbackLabels.Clear();

            for (int i = 0; i < count; i++)
            {
                int idx = i;
                var btnGo = new GameObject("ChoiceBtn_" + i);
                btnGo.transform.SetParent(panelRect, false);
                var btnRect = btnGo.AddComponent<RectTransform>();
                btnRect.anchorMin = new Vector2(0.5f, 1f);
                btnRect.anchorMax = new Vector2(0.5f, 1f);
                btnRect.pivot = new Vector2(0.5f, 1f);
                btnRect.sizeDelta = new Vector2(416f, 44f);
                btnRect.anchoredPosition = new Vector2(0f, -8f - i * 54f);
                var img = btnGo.AddComponent<Image>();
                NativeMenuStyle.Paint(img, new Color(0.11f, 0.17f, 0.22f, 0.98f));
                var btn = btnGo.AddComponent<Button>();
                btn.targetGraphic = img;
                var nav = btn.navigation;
                nav.mode = Navigation.Mode.None;
                btn.navigation = nav;
                var colors = btn.colors;
                colors.normalColor = Color.white;
                colors.highlightedColor = new Color(0.80f, 0.94f, 1f, 1f);
                colors.pressedColor = new Color(0.60f, 0.81f, 0.86f, 1f);
                colors.disabledColor = new Color(0.55f, 0.60f, 0.64f, 0.65f);
                btn.colors = colors;
                btn.onClick.AddListener((UnityEngine.Events.UnityAction)(() =>
                {
                    NativeUiInputGate.ClaimPointer();
                    HandleButtonClicked(gen, idx);
                }));

                var txtGo = new GameObject("Label");
                txtGo.transform.SetParent(btnRect, false);
                var txtRect = txtGo.AddComponent<RectTransform>();
                txtRect.anchorMin = Vector2.zero;
                txtRect.anchorMax = Vector2.one;
                txtRect.offsetMin = new Vector2(14f, 4f);
                txtRect.offsetMax = new Vector2(-14f, -4f);
                var tmp = txtGo.AddComponent<TextMeshProUGUI>();
                if (styleFont != null && styleFont.font != null)
                    tmp.font = styleFont.font;
                tmp.fontSize = 18f;
                tmp.color = new Color(0.92f, 0.95f, 0.97f, 1f);
                tmp.richText = true;
                tmp.raycastTarget = false;
                tmp.enableWordWrapping = true;
                tmp.alignment = TextAlignmentOptions.Center;
                tmp.text = session.GetDisplayText(i);

                _fallbackButtonRects.Add(btnRect);
                _fallbackButtons.Add(btn);
                _fallbackLabels.Add(tmp);
            }

            // Landmine 3: lease full monitor area immediately while fallback UI is visible.
            _fallbackLease.Hold();
            return true;
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("choices.fallback_failed", "mod", "system",
                "fallback choice TMP UI could not be created", error.Message);
            DestroyFallbackUi();
            return false;
        }
    }

    /// <summary>
    /// Called from Harmony Postfix on OptionButtonAnim.OnPointerEnter(PointerEventData).
    /// </summary>
    public static void NotifyNativeOptionPointerEnter(OptionButtonAnim? anim)
    {
        if (anim == null || _activeInstance is not { IsAiChoiceActive: true } inst)
            return;
        inst.HandleNativeOptionHover(anim);
    }

    private void HandleNativeOptionHover(OptionButtonAnim anim)
    {
        if (_session is not { IsActive: true } || _usingFallbackUi || _boundNativeController == null)
            return;
        try
        {
#if MONO
            var buttons = MonoPrivateFields.Get<List<Button>?>(_boundNativeController, MonoPrivateFields.Buttons);
#else
            var buttons = _boundNativeController._buttons;
#endif
            if (buttons == null) return;
            for (int i = 0; i < buttons.Count && i < _session.Plan.Choices.Count; i++)
            {
                Button? btn = buttons[i];
                if (btn == null) continue;
                if (btn.gameObject == anim.gameObject)
                {
                    ApplyHoverAt(i);
                    return;
                }
            }
        }
        catch
        {
            // Hover effect is best-effort and must never throw inside Unity UI events.
        }
    }

    private bool TryGetControls(int index, out Button button, out TextMeshProUGUI label)
    {
        button = null!;
        label = null!;
        try
        {
            if (_usingFallbackUi)
            {
                button = _fallbackButtons[index];
                label = _fallbackLabels[index];
            }
            else if (_boundNativeController != null)
            {
#if MONO
                var buttons = MonoPrivateFields.Get<List<Button>?>(_boundNativeController, MonoPrivateFields.Buttons);
                var texts = MonoPrivateFields.Get<List<TextMeshProUGUI>?>(_boundNativeController, MonoPrivateFields.Texts);
#else
                var buttons = _boundNativeController._buttons;
                var texts = _boundNativeController._texts;
#endif
                if (buttons == null || texts == null || index >= buttons.Count || index >= texts.Count)
                    return false;
                button = buttons[index];
                label = texts[index];
            }
            return button != null && label != null;
        }
        catch { return false; }
    }

    private bool ControlsMatch(LilithChoiceSession session)
    {
        try
        {
            for (int index = 0; index < session.Plan.Choices.Count; index++)
            {
                if (!TryGetControls(index, out var button, out var label)
                    || button.interactable == session.IsBlocked(index)
                    || label.text != session.GetDisplayText(index)
                    || ((session.WasRewritten(index) || session.IsBlocked(index)) && !label.richText))
                    return false;
            }
            return true;
        }
        catch { return false; }
    }

    private void ApplyHoverAt(int index)
    {
        if (_session is not { IsActive: true } session || PresentationPending || (!_usingFallbackUi && !OwnsNativeButtons))
            return;
        var hover = session.OnHover(index);
        if (!hover.Changed)
            return;
        try
        {
            if (TryGetControls(index, out var button, out var label) && button.interactable)
            {
                label.richText = true;
                label.text = hover.FormattedTmpText;
                if (_boundNativeController != null)
                    TryResizeNativeOption(_boundNativeController, label);
                if (hover.DisableButton)
                {
                    if (!_usingFallbackUi)
                        _disabledNativeButton = button;
                    button.interactable = false;
                }
                if (ControlsMatch(session))
                {
                    NativeEventLog.Trace("choices.hover_trick", "mod", "lilith",
                        (_usingFallbackUi ? "carrier=fallback;" : "") + $"index={index};blocked={hover.DisableButton}", hover.FormattedTmpText);
                    return;
                }
            }
        }
        catch { }
        // Never submit from a partially updated menu. Free input remains available.
        DismissSilently(false, false);
    }

    private static void TryResizeNativeOption(PlayerLineController plc, TextMeshProUGUI tmp)
    {
        try
        {
            ApplyOptionWidthCapMethod?.Invoke(plc, new object[] { tmp });
            if (ApplyOptionHeightForWrapMethod != null)
            {
                ParameterInfo[] ps = ApplyOptionHeightForWrapMethod.GetParameters();
                if (ps.Length == 2)
                {
                    float preferredWidth = tmp.rectTransform != null ? Math.Max(120f, tmp.rectTransform.rect.width) : 260f;
                    ApplyOptionHeightForWrapMethod.Invoke(plc, new object[] { tmp, preferredWidth });
                }
            }
        }
        catch
        {
            // Width/height adaptation is optional polish on top of text update.
        }
    }

    public void Tick(float now)
    {
        if (_session is not { IsActive: true })
            return;

        if (OtherNativeMenu)
        {
            DismissSilently(false, false);
            return;
        }
        ObserveNativeMount(now);
        if (PresentationPending)
        {
            if (_boundNativeController == null || now - _shownAt >= NativeWaitLimit)
                DismissSilently(false, false);
            return;
        }
        if (_usingFallbackUi)
        {
            // Landmine 3: renew full-monitor lease every visible frame.
            _fallbackLease.Hold();
            PollFallbackHover();
        }
        else if (_boundNativeController != null)
        {
            // Belt-and-suspenders: also check OptionButtonAnim.IsPointerOver each frame
            // in case pointer was already hovering when options popped up.
            PollNativeHover();
            // Detect outside-click / native hide cancellation.
            try
            {
#if MONO
                if (!MonoPrivateFields.Get<bool>(_boundNativeController, MonoPrivateFields.IsShowing) && !PlayerLineController.IsAnyOptionsShowing
#else
                if (!_boundNativeController._isShowing && !PlayerLineController.IsAnyOptionsShowing
#endif
                    && now - _shownAt > 0.35f)
                {
                    ClearPendingCancelSpeak(_boundNativeController);
                    DismissSilently(timedOut: false, invokeCallback: true);
                    return;
                }
            }
            catch
            {
                // Ignore transient native read errors.
            }
        }

        if (_shownAt >= 0f && now - _shownAt >= _timeoutSeconds)
        {
            DismissSilently(timedOut: true, invokeCallback: true);
        }
    }

    private void PollNativeHover()
    {
        if (_session is not { IsActive: true } || _boundNativeController == null)
            return;
        try
        {
#if MONO
            var buttons = MonoPrivateFields.Get<List<Button>?>(_boundNativeController, MonoPrivateFields.Buttons);
#else
            var buttons = _boundNativeController._buttons;
#endif
            if (buttons == null) return;
            for (int i = 0; i < buttons.Count && i < _session.Plan.Choices.Count; i++)
            {
                Button? btn = buttons[i];
                if (btn == null || !btn.gameObject.activeInHierarchy) continue;
                OptionButtonAnim? anim = btn.GetComponent<OptionButtonAnim>();
                if (anim != null && anim.IsPointerOver)
                    ApplyHoverAt(i);
            }
        }
        catch
        {
            // Ignore.
        }
    }

    private void PollFallbackHover()
    {
        if (_session is not { IsActive: true })
            return;
        try
        {
            Vector3 mouse = Input.mousePosition;
            for (int i = 0; i < _fallbackButtonRects.Count && i < _session.Plan.Choices.Count; i++)
            {
                if (RectTransformUtility.RectangleContainsScreenPoint(_fallbackButtonRects[i], mouse, null))
                {
                    ApplyHoverAt(i);
                }
            }
        }
        catch
        {
            // Ignore.
        }
    }

    private void HandleButtonClicked(int gen, int index)
    {
        if (_sessionGeneration != gen || _session is not { IsActive: true })
            return;
        if (_deferredWaitingForLineDone || index < 0 || index >= _session.Plan.Choices.Count || _session.IsBlocked(index))
            return;
        // Native OnButtonClicked hides its canvas before invoking onSelected.
        // Check the controls themselves, including siblings reflected in stage feedback.
        if (!ControlsMatch(_session))
        {
            DismissSilently(false, false);
            return;
        }
        // An internally queued menu can mount and be clicked between two ticks.
        // The matching native callback survives Hide even though its UI flag does not.
        if (_waitingForNativeMount)
            MarkMounted(Time.unscaledTime);
        if (Time.unscaledTime - _shownAt >= _timeoutSeconds)
        {
            DismissSilently(true);
            return;
        }
        LilithChoiceResolution? resolution = _session.ResolveClick(index);
        if (resolution == null)
            return;

        Action<LilithChoiceResolution>? callback = _onResolved;
        HideCurrentCarrier(popAnim: false);
        CleanupState();
        NativeEventLog.Trace("choices.clicked", "mod", "player",
            resolution.EffectiveLabel,
            $"index={index};rewritten={resolution.WasRewrittenOnHover}");
        callback?.Invoke(resolution);
    }

    /// <summary>
    /// Landmine 2: Player hits Enter while AI choices are open -> table-flip!
    /// Hides options with pop anim, clears _pendingCancelSpeak so vanilla cancel lines never hijack,
    /// and returns the table-flip resolution for the immediately opening chat box.
    /// </summary>
    public LilithChoiceResolution? HandleEnterTableFlip()
    {
        if (_session is not { IsActive: true })
            return null;
        ObserveNativeMount(Time.unscaledTime);
        if (PresentationPending || OtherNativeMenu || !ControlsMatch(_session))
        {
            DismissSilently(false, false);
            return null;
        }
        LilithChoiceResolution? resolution = _session.ResolveTableFlip();
        Action<LilithChoiceResolution>? callback = _onResolved;
        HideCurrentCarrier(popAnim: true);
        CleanupState();
        if (resolution != null)
        {
            NativeEventLog.Trace("choices.table_flip", "mod", "player",
                "AI choices closed without a selection",
                resolution.AllOriginalLabels);
            callback?.Invoke(resolution);
        }
        return resolution;
    }

    /// <summary>
    /// Direct free-text submission while AI choices are still open (e.g., voice/direct submit
    /// without hitting Enter first) preserves the offered-choice context instead of discarding it.
    /// </summary>
    public LilithChoiceResolution? HandleDirectFreeInputOverride() => HandleEnterTableFlip();

    public void DismissSilently(bool timedOut, bool invokeCallback = true)
    {
        if (_waitingForNativeMount)
            ObserveNativeMount(Time.unscaledTime);
        if (PresentationPending || OtherNativeMenu || (invokeCallback && _session != null && !ControlsMatch(_session)))
            invokeCallback = false;
        LilithChoiceResolution? resolution = _session is { IsActive: true }
            ? _session.ResolveTimeoutOrCancel(timedOut)
            : null;
        Action<LilithChoiceResolution>? callback = _onResolved;
        HideCurrentCarrier(popAnim: !PresentationPending);
        CleanupState();
        if (resolution != null)
        {
            NativeEventLog.Trace(timedOut ? "choices.timeout" : "choices.cancelled", "mod", "system",
                timedOut ? "AI choices faded out without click" : "AI choices dismissed",
                resolution.AllOriginalLabels);
            if (invokeCallback)
                callback?.Invoke(resolution);
        }
    }

    public void Destroy()
    {
        DismissSilently(timedOut: false, invokeCallback: false);
        DestroyFallbackUi();
        _fallbackLease.Clear();
        if (ReferenceEquals(_activeInstance, this))
            _activeInstance = null;
    }

    private void HideCurrentCarrier(bool popAnim)
    {
        if (!ReferenceEquals(_boundNativeController, null) && OwnsNativeButtons)
        {
            try
            {
                // Landmine 2: ALWAYS clear _pendingCancelSpeak before hiding so vanilla CancelPromptLineId1..5 never play!
                ClearPendingCancelSpeak(_boundNativeController);
                if (popAnim)
                    _boundNativeController.HideWithPopAnim();
                else
                    _boundNativeController.Hide();
                ClearPendingCancelSpeak(_boundNativeController);
            }
            catch
            {
                // Ignore if native UI already tore down.
            }
        }
        if (_usingFallbackUi)
            DestroyFallbackUi();
        _fallbackLease.Clear();
    }

    private void DestroyFallbackUi()
    {
        if (!ReferenceEquals(_fallbackRoot, null))
        {
            try { UnityEngine.Object.Destroy(_fallbackRoot); }
            catch { }
            _fallbackRoot = null;
        }
        _fallbackPanel = null;
        _fallbackButtonRects.Clear();
        _fallbackButtons.Clear();
        _fallbackLabels.Clear();
        _fallbackLease.Clear();
    }

    private void CleanupState()
    {
        // The native controller reuses its buttons. Undo only our own change.
        try { if (_disabledNativeButton != null && !OtherNativeMenu) _disabledNativeButton.interactable = true; }
        catch { }
        _disabledNativeButton = null;
#if MONO
        _nativeSelection = null;
#endif
        _reservedGate?.ReleaseDisplay();
        _reservedGate = null;
        _session = null;
        _boundNativeController = null;
        _usingFallbackUi = false;
        _deferredWaitingForLineDone = _waitingForNativeMount = false;
        _shownAt = -1f;
        _onResolved = null;
        _pinnedDelegates.Clear();
        SettlePendingDisplay(false);
    }

    internal static void ClearPendingCancelSpeak(PlayerLineController? plc)
    {
        if (plc == null) return;
        try
        {
            if (PendingCancelSpeakProp != null && PendingCancelSpeakProp.CanWrite)
                PendingCancelSpeakProp.SetValue(plc, false);
            else if (PendingCancelSpeakField != null)
                PendingCancelSpeakField.SetValue(plc, false);
        }
        catch
        {
            // Best effort across game versions.
        }
    }
}
