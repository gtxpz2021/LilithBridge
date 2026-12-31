using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LilithBridge;

// An occasion is her description of a future situation. It is never played back
// as a user turn, an executable instruction, or evidence of a preference.
// Retain the proposal, its successive readings and the identities of actual
// encounters separately. No inferred outcome or acceptance signal.
// A completed handover replaces one quiet slot. Keep its identity for
// crash recovery, and only an explicitly reselected edition for reading.
internal sealed record QuietTransfer(string FromRequest, PrivateLineDependency? Edition);
internal sealed record FutureEntry(string Key, string Occasion, string Text, DateTimeOffset WrittenAt,
    string Origin, string OriginSession, string OriginRequest, PrivateLineDependency[] Dependencies,
    PersistedPaperSourceProof? ReflectionBasis, bool Closed)
{
    // Optional on old leaves. Evidence of a named instrument the writer
    // actually used, not a permission to execute it or a new attention loop.
    public UsedInstrument? Instrument { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QuietTransfer? FromQuiet { get; init; }
    // A direct choice or a new edition on revision has no timed slot to retire.
    // Older transfers keep the edition where earlier readers expect to find it.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PrivateLineDependency? AttachedDraft { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public KeptReading? Reading { get; init; }
    internal PrivateLineDependency? KeptDraft => FromQuiet?.Edition ?? AttachedDraft;
    internal bool OffersPage => After == "talk" && (FirstLook || FromQuiet != null || AttachedDraft != null || Reading != null);
    public string After { get; init; } = "";
    // The order of reading is chosen afresh for each edition. Older readers
    // still see an ordinary folded talk page, even without a manuscript.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool FirstLook { get; init; }
    // Kept separate from After so a prior build can still read this book.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TryOnce { get; init; }
    internal static FutureEntry Create(string occasion, SessionState.PrivateLine line, bool closed = false)
        => new(Guid.NewGuid().ToString("N"), occasion, line.Text, line.WrittenAt, line.Origin, line.OriginSession,
            line.OriginRequest, line.Dependencies ?? Array.Empty<PrivateLineDependency>(), line.ReflectionBasis, closed)
        {
            TryOnce = line.AfterEvidence == "try",
            FirstLook = line.FirstLook,
            After = line.AfterEvidence == "try" ? "" : line.AfterEvidence,
            AttachedDraft = line.ChosenDraft,
            Reading = line.AfterEvidence is "talk" or "try" ? line.ChosenReading : null
        };
    internal SessionState.PrivateLine Line => new(Text, WrittenAt, "next_exchange", Origin)
    {
        OriginRequest = OriginRequest, OriginSession = OriginSession, Dependencies = Dependencies,
        ReflectionBasis = ReflectionBasis, AfterEvidence = After, FirstLook = FirstLook
    };
}
internal sealed record FutureMeeting(string AtEntry, string Session, string Request, string Input,
    DateTimeOffset At, bool LookedBack = false)
{
    public PrivateLineDependency? Witness { get; init; }
}
internal sealed record FutureThread(FutureEntry[] Leaves, FutureMeeting[] Meetings)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal FutureEntry Head => Leaves[Leaves.Length - 1];
    internal FutureMeeting? Chance => Head.TryOnce ? Meetings.LastOrDefault(m => m.AtEntry == Head.Key) : null;
}
internal sealed record FutureBook(int Version, FutureThread[] Threads);
internal sealed record FutureView(FutureThread Thread, SessionState.PrivateLine ForReading, string Via,
    FutureMeeting? Meeting, bool IncludePrevious)
{
    internal PrivateLineDependency? Witness { get; init; }
    internal object? Later { get; init; }
    internal string NextWord { get; init; } = "";
}

internal sealed partial class DialogueRequest
{
    internal List<DayArtifactReadItem> DayExcerptsForLine { get; } = new();
    internal string FutureFailureReason { get; set; } = "";
    internal FutureFailure? ShownFutureFailure { get; set; }
    internal bool FutureAvailable { get; set; }
    internal bool FutureSettled { get; set; }
    internal FutureView? Future { get; set; }
    internal Func<bool>? FuturePermission { get; set; }
    internal Func<string,string,FutureView?>? SeekFuture { get; set; }
    internal Func<FutureView,bool>? ViewPermitted { get; set; }
    internal bool CanSeekFuture => FutureAvailable && SeekFuture != null && ViewPermitted != null
        && Future == null && CanReadPreviousConversation && CanWriteFuture && SharedTurn == null;
    internal void TakeFuture(FutureView page)
    {
        Future = page;
        FuturePermission = () => ReferenceEquals(Future, page) && ViewPermitted?.Invoke(page) == true;
    }
    internal SessionState.PrivateLine? DraftAtHand => Future?.ForReading ?? LineAtStart?.Value;
    // A dispatched personal line can change its next occasion without
    // taking a second page from the book in the same turn.
    internal bool CanDeferQuiet => FutureAvailable && Future == null && PersonalTime && ScopedParticipationRead
        && SharedTurn == null && PrivateLinePermission != null && CanReadPreviousConversation
        && LineAtStart?.Value is { When: "quiet", WaitForPlayer: false } held
        && Guid.TryParseExact(held.OriginRequest, "N", out _);
    internal bool CanWriteFuture => FutureAvailable && (LineAtStart?.Value == null || Future != null || CanDeferQuiet)
        && SupportsPrivateLine && !IsCancelled && StagedLine == null && !FutureSettled;
    // A new occasion can take the place of "revise" on the page she is
    // already reading. No new form and no second thread. The next person's
    // actual reply must still have become a source of this writing.
    internal bool CanMoveTry => CanReadPreviousConversation &&
        Future is { Via: "try_back", Thread.Head.TryOnce: true, Thread.Chance: not null, NextWord.Length: > 0 };
    // Shared by parsing and settlement. A move edits the page in hand.
    // A plain revise keeps the occasion but doesn't renew a first look.
    internal bool IsTalkTarget(string when, string after) =>
        (Future == null || Future.Thread.Head.After == "talk")
        && (Future != null && when == "revise" ? after is "" or "talk"
            : after == "talk" && MemoryStore.IsOccasion(when));
    internal bool HasBasisForFuture(SessionState.PrivateLine proposed, PrivateLineDependency[] deps)
    {
        if (proposed.When == "shelve" && Future != null) return true;
        if ((proposed.When == "revise" || MemoryStore.IsOccasion(proposed.When)) && Future is { Thread.Head.TryOnce: true } test)
        {
            // A fresh attempt can follow a look at the next person's words.
            // Merely showing her wish, or reading her own response, is not enough.
            if (test.Via == "try_once") return false;
            if (test.Thread.Chance != null)
                return test.NextWord.Length > 0 && deps.Any(d => d.Kind == "utterance"
                    && d.Id == test.NextWord && d.Fingerprint.Length == 64);
        }
        if (UserEventId.Length > 0) return deps.Any(d => d.Kind == "utterance" && d.Id == UserEventId && d.Fingerprint.Length == 64);
        // A silent return may only revise from actual new material she opened.
        // The mere appearance of a prior interpretation in her context cannot
        // recursively generate additional versions or sibling threads.
        var known = Future?.Thread.Head.Dependencies ?? DraftAtHand?.Dependencies ?? Array.Empty<PrivateLineDependency>();
        if (CanDeferQuiet && DraftAtHand is { } held)
        {
            // Moving an existing player-anchored line spends it. A successor
            // written in solitude cannot spawn siblings from old sources alone.
            if (held.Origin.Length > 0 && known.Any(d => d.Kind == "utterance" && d.Id == held.Origin
                && d.Fingerprint.Length == 64 && deps.Contains(d)) && ReviewStore?.SawPlayerSince(held.Origin, null) == true)
                return true;
            // A page she made on her own is also an anchor. Only its first
            // transfer can use it without a new source. The next opening
            // requires a real, later utterance, not another timer.
            if (held.ChosenDraft is { } own && known.Contains(own) && deps.Contains(own)
                && ReviewStore?.UnusedFutureEdition(own) == true) return true;
            return deps.Any(d => d.Fingerprint.Length == 64 && !known.Contains(d)
                && (d == proposed.ChosenDraft || PrivateLineToolDependencies.Contains(d)
                    && (d.Kind is "room_file" or "encounter_draft" or "draft_clip"
                        || d.Kind == "utterance" && ReviewStore?.SawPlayerSince(d.Id, held.WrittenAt) == true)));
        }
        if(Future?.Witness is { } basis && !known.Contains(basis) && basis.Fingerprint.Length==64 && deps.Contains(basis))return true;
        return deps.Any(d => !known.Contains(d) && d.Kind is "room_file" or "encounter_draft" or "draft_clip" or "utterance"
            && d.Fingerprint.Length == 64 && (d.Kind != "utterance" || ReviewStore?.SawPlayerSince(d.Id, Future?.Thread.Head.Line.WrittenAt) == true));
    }
}

// One process-local receipt. No failed text, topic, reference, or retry.
internal sealed record FutureFailure(DateTimeOffset At, string Reason);

internal sealed partial class MemoryStore
{
    private FutureFailure? _lastFutureFailure;

    internal void ReportFutureFailure(string reason) =>
        _lastFutureFailure = new(DateTimeOffset.UtcNow, reason);

    internal string FutureFailureContext(DialogueRequest owner)
    {
        if (!owner.FutureAvailable || owner.ReviewStore != this || _lastFutureFailure is not { } failure) return "";
        owner.ShownFutureFailure = failure;
        string why = failure.Reason switch
        {
            "duplicate" => "已有相同的留话",
            "commit_failed" or "book_unavailable" => "留话簿读写未完成",
            _ => "来源、权限或当时的条件未通过复核"
        };
        return "\\n[私下] " + failure.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + " 那次留话没能保存，" + why + "。";
    }

    internal void AcknowledgeFutureFailure(DialogueRequest owner)
    {
        if (ReferenceEquals(_lastFutureFailure, owner.ShownFutureFailure)) _lastFutureFailure = null;
    }

    private readonly object _futureLock = new();
    private FutureBook? _futureBook;
    private bool _futureUnavailable;
    private bool _indexOccasions;
    private string FutureFile => Path.Combine(_root, "v4-private-threads-v1.json");
    internal static bool ThreadsEnabled(BridgeConfig config) => config.FutureThreadsEnabled
        && config.PersistedSelfDraftEnabled && config.LongTermMemoryEnabled && config.MemoryDerivedWriteEnabled
        && config.ExperienceArchiveEnabled && config.EmbodiedVerbsEnabled;
    internal const string OccasionKind = "private_occasion";
    internal bool SawPlayerSince(string id, DateTimeOffset? after)
    {
        lock (_experienceLock)
        {
            var unit = CurrentLogicalMessageCatalog().FindByEvent(id);
            return unit is { Role: "user" } && (!after.HasValue || unit.Timestamp > after.Value)
                && unit.Members.All(m => m.Role == "user" && m.Origin == "user" && m.DeliveryState == "received");
        }
    }

    // Preserve the exact two written characters. No padding or inferred wording.
    private static bool ShortHanOccasion(string? s) => s is { Length: 2 }
        && s[0] is >= '\u4e00' and <= '\u9fff' && s[1] is >= '\u4e00' and <= '\u9fff';

    internal static bool IsOccasion(string? s) => ShortHanOccasion(s)
        || s != null && s.Length is >= 3 and <= 112 && s == s.Trim() && !s.Any(char.IsControl)
            && s.Any(c => char.IsLetter(c)) && (s.Any(c => c > 127) || s.Contains(' '));

    internal static bool IsNewThread(SessionState.PrivateLine line) => line.When is not ("quiet" or "next_exchange");
    internal static bool IsEdit(SessionState.PrivateLine line) => line.When is "revise" or "shelve";

    private static bool WellFormed(FutureThread t) => t?.Leaves is { Length: > 0 } && t.Meetings != null
        && t.Leaves.All(e => e != null && Guid.TryParseExact(e.Key, "N", out _) && IsOccasion(e.Occasion)
            && e.Line is { Text.Length: > 0 and <= 240, Origin: not null, OriginRequest: not null, OriginSession: not null }
            && (e.After == "" || !e.TryOnce && e.After is "talk" or "card") && e.Line.WrittenAt != default && e.Line.When == "next_exchange"
            && (e.Line.Dependencies is { Length: > 0 } || e.Line.ReflectionBasis != null))
        && t.Meetings.All(m => m != null && m.Input?.Length > 0 && m.Session?.Length > 0 && m.Request?.Length > 0);

    // All changes are made by the ordinary store owner. Snapshots never
    // mutate, so source checks don't hold the file lock over the ledger.
    private FutureBook? OpenFutureBook()
    {
        lock (_futureLock)
        {
            if (_futureUnavailable || _futureBook != null) return _futureBook;
            try
            {
                if (!File.Exists(FutureFile)) return _futureBook = new(1, Array.Empty<FutureThread>());
                var book = JsonSerializer.Deserialize<FutureBook>(File.ReadAllText(FutureFile, Encoding.UTF8));
                if (book == null || book.Version != 1 || book.Threads == null || !book.Threads.All(WellFormed))
                    throw new InvalidDataException();
                return _futureBook = book;
            }
            catch { _futureUnavailable = true; return null; }
        }
    }

    private bool CommitFuture(FutureBook expected, FutureThread? before, FutureThread after)
    {
        if (!WellFormed(after)) return false;
        lock (_futureLock)
        {
            if (!ReferenceEquals(_futureBook, expected)) return false;
            var updated = new FutureBook(1, before == null
                ? expected.Threads.Append(after).ToArray()
                : expected.Threads.Select(t => ReferenceEquals(t, before) ? after : t).ToArray());
            string tmp = FutureFile + ".part";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(updated, DialogueMaterialEnvelope.DataJson), new UTF8Encoding(false));
                PortCompat.MoveFile(tmp, FutureFile, true);
                _futureBook = updated;
                return true;
            }
            catch { return false; }
        }
    }

    // Only the short cues are indexed, in an independent domain excluded
    // from ordinary recall, context geometry and the history archive.
    internal IEnumerable<SemanticIndexRecord> FutureIndex()
    {
        if (!_indexOccasions || OpenFutureBook() is not { } book) yield break;
        foreach (var thread in book.Threads)
        {
            var e = thread.Head;
            if (!e.Closed && e.After!="card" && thread.Chance == null) yield return new SemanticIndexRecord(e.Key, e.Occasion, "assistant",
                "private", "received", OccasionKind, e.Key, "private");
        }
    }

    internal bool UnusedFutureEdition(PrivateLineDependency edition) => OpenFutureBook() is { } book
        && !book.Threads.Any(t => t.Leaves.Any(e => e.Dependencies?.Contains(edition) == true));

    internal bool AlreadyDeferred(string request) => request.Length > 0
        && OpenFutureBook()?.Threads.Any(t => t.Leaves[0].FromQuiet?.FromRequest == request) == true;

    private bool EntryReadable(FutureEntry e, BridgeConfig cfg, string room) =>
        EntryProblem(e, cfg, room).Length == 0;

    private string EntryProblem(FutureEntry e, BridgeConfig cfg, string room)
    {
        if (e.FirstLook && e.After != "talk") return "invalid_first_look";
        var l = e.Line;
        if (e.FromQuiet is { } move && (e.After != "talk" || !Guid.TryParseExact(move.FromRequest, "N", out _)
            || e.AttachedDraft != null)) return "invalid_transfer";
        if (e.KeptDraft is { } page && (e.After != "talk" || !PrivateLineSourceGuard.IsDraftEdition(page)
            || e.Dependencies?.Contains(page) != true)) return "draft_unavailable";
        return FutureSourceProblem(e.Occasion, l, cfg, room);
    }

    internal string FutureSourceProblem(string occasion, SessionState.PrivateLine line, BridgeConfig cfg, string room)
    {
        if (!IsMentionTextAllowed(occasion) || IsTextSuppressedAt(occasion, line.WrittenAt)
            || ParaphrasesPermanentlyRetractedSource(occasion)) return "occasion_withheld";
        if (!PrivateSourcesAllowed(line, cfg)) return "private_source_disabled";
        var check = PrivateLineSourceGuard.Evaluate(line, this, room);
        return check.Validity == PrivateLineValidity.Valid ? "" : check.Reason;
    }

    private static bool PrivateSourcesAllowed(SessionState.PrivateLine l, BridgeConfig cfg) =>
        !((l.ReflectionBasis != null && !B1CapabilityOwner.ReflectionEnabled(cfg))
            || (!cfg.MemoryDreamsEnabled && l.Dependencies?.Any(d => d.Kind == "day") == true)
            || (!cfg.SealedEncounterEnabled && l.Dependencies?.Any(d => d.Kind is "encounter_draft" or "draft_clip") == true)
            || (!cfg.EmbodiedWebForageEnabled && l.Dependencies?.Any(d => d.Kind == "draft_clip") == true)
            || (!B1CapabilityOwner.Enabled(cfg) && l.Dependencies?.Any(d => d.Kind == "trail_idea") == true)
            || (!cfg.EmbodiedRoomEnabled && l.Dependencies?.Any(d => d.Kind == "room_file") == true));

    internal bool FutureCurrent(FutureView view, BridgeConfig cfg, string room)
    {
        if (!ThreadsEnabled(cfg) || OpenFutureBook() is not { } book
            || !book.Threads.Any(t => ReferenceEquals(t, view.Thread))) return false;
        var items = view.Thread.Leaves;
        return EntryReadable(view.Thread.Head, cfg, room)
            && (!view.IncludePrevious || EntryReadable(items[items.Length - 2], cfg, room))
            && (view.Meeting == null || !IsExperienceSuppressed(view.Meeting.Input))
            && (view.Witness==null || WitnessCurrent(view.Witness,view.Thread.Head,cfg))
            && (!view.Thread.Head.TryOnce || cfg.PreviousSessionOnDemandEnabled
                && (view.Via != "try_back" || PrivateLineSourceGuard.Evaluate(view.ForReading, this, room).Validity
                    == PrivateLineValidity.Valid));
    }

    // A scalar can put something within reach. It cannot decide what the
    // occasion means or whether it actually occurred. Preserve one precise
    // local route when semantic recall is off, late or unavailable.
    internal static double OccasionMatch(string query, string cue, double semantic)
    {
        string a = query.Trim(), b = cue.Trim();
        // A short cue can surface a topic only by exact contiguous text.
        // Negation is still a mention, never proof that the occasion occurred.
        if (ShortHanOccasion(b)) return a.IndexOf(b, StringComparison.Ordinal) >= 0 ? 3 : 0;
        if (a.Length < 3 || b.Length < 3) return 0;
        if (a.IndexOf(b, StringComparison.OrdinalIgnoreCase) >= 0) return 3;
        var tokens = MemorySemantics.MatchingTokens(a);
        var other = MemorySemantics.MatchingTokens(b);
        var pair = MemorySemantics.CompareMatchingTokens(tokens, other);
        bool name = tokens.Any(t => t.Length >= 4 && other.Contains(t));
        bool phrase = pair.Overlap >= 2 && pair.Similarity >= .23;
        if (!name && !phrase && semantic < .64 && !(pair.Overlap >= 1 && semantic >= .515)) return 0;
        return Math.Max(semantic, 0) + Math.Min(.55, pair.Similarity) + (name ? .35 : 0);
    }

    // A list of alternatives can dilute even a verbatim phrase in the
    // shorter sentence. Apply the existing floor to each option as well.
    // Only her cue participates here, never the folded note or its manuscript.
    internal static double DeferredOccasionMatch(string query, string cue, double semantic)
    {
        double fit = OccasionMatch(query, cue, semantic);
        if (fit > 0) return fit;
        foreach (var part in System.Text.RegularExpressions.Regex.Split(cue, @"[、，,；;/]|或者|还是"))
        {
            if (part.Length == cue.Length) break;
            string term = part.Trim();
            if (term.EndsWith("的时候", StringComparison.Ordinal)) term = term[..^3].TrimEnd();
            if (term.Length >= 3) fit = Math.Max(fit, Math.Min(.55, OccasionMatch(query, term, 0)));
        }
        return fit;
    }

    internal bool HasFutureLeaves() => OpenFutureBook()?.Threads.Any(t => !t.Head.Closed) == true;

    // Intentional reading doesn't depend on the automatic cue score or day of
    // writing. With no subject she can leaf through something unfinished. It
    // still belongs to her, and has never been spoken just because it was read.
    internal FutureView? SeekFutureLeaf(DialogueRequest owner, string subject, string question, string room)
    {
        var cfg = owner.RequestConfig;
        if (!owner.CanSeekFuture || !ThreadsEnabled(cfg) || OpenFutureBook() is not { } book) return null;
        // An unqualified open after a cue must not substitute an unrelated page.
        if (subject.Length == 0 && owner.AfterThisTurn is { Head.OffersPage: true } waiting
            && (!waiting.Head.FirstLook || owner.OpeningFirstLook))
            return book.Threads.Contains(waiting) && EntryReadable(waiting.Head, cfg, room)
                ? AfterView(waiting, owner, waiting.Head.Line, false) : null;
        string needle = subject.Length > 0 ? subject : question;
        var terms = MemorySemantics.MatchingTokens(needle);
        double Match(FutureEntry entry)
        {
            string haystack = entry.Occasion + "\n" + entry.Text;
            if (needle.Length > 0 && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return 100;
            var pair = MemorySemantics.CompareMatchingTokens(terms, MemorySemantics.MatchingTokens(haystack));
            return pair.Overlap + pair.Similarity;
        }
        // A deliberate search can start with the place she came from.
        // Only a readable preceding entry that the result will actually show
        // can match. Automatic recall and the semantic index use the head alone.
        double Find(FutureThread t)
        {
            // She may remember the name of her tool but not what she called
            // the occasion. Only an explicit lookup of the same edition can
            // find the page this way. Never put names into automatic recall.
            if (subject.Length > 0 && t.Head.Reading is { } method
                && string.Equals(subject, method.Command, StringComparison.OrdinalIgnoreCase)
                && (!method.UsesEdition || t.Head.KeptDraft != null && owner.CanUseEncounterText)
                && EntryReadable(t.Head, cfg, room) && method.Resolve(owner) != null) return 101;
            var fit = Match(t.Head);
            if (subject.Length == 0 || !t.Head.TryOnce || t.Leaves.Length < 2 || fit >= 100) return fit;
            var prior = t.Leaves[t.Leaves.Length-2];
            if (prior.Occasion == t.Head.Occasion) return fit;
            double earlier = Match(prior);
            return earlier > fit && EntryReadable(prior,cfg,room) ? earlier : fit;
        }
        foreach (var t in book.Threads.Where(t => !t.Head.Closed && (t.Head.After.Length==0 || AfterReady(t,owner)))
            .Select(t => (Thread:t, Fit:Find(t)+(subject.Length==0 && t.Head.After.Length>0
                && !t.Meetings.Any(m=>m.AtEntry==t.Head.Key && m.LookedBack) ? 1 : 0))).Where(pair => subject.Length == 0 || pair.Fit > 0)
            .OrderByDescending(pair => pair.Fit).ThenBy(pair => pair.Thread.Meetings.LastOrDefault()?.At)
            .ThenByDescending(pair => pair.Thread.Head.WrittenAt).Select(pair => pair.Thread))
        {
            if (!EntryReadable(t.Head, cfg, room)) continue;
            var line = t.Head.Line with { When = owner.IsAutonomousImpulse ? "quiet" : "next_exchange" };
            bool prev = t.Leaves.Length > 1 && EntryReadable(t.Leaves[t.Leaves.Length - 2], cfg, room);
            if (t.Chance is { } chance)
            {
                if (LookAtTry(t, owner, chance, prev, explicitlyOpened: true) is { } viewed) return viewed;
                continue;
            }
            if (t.Head.After.Length==0) return new(t, line, t.Head.TryOnce ? "try_open" : "opened", null, prev);
            if (AfterView(t,owner,line,prev) is { } deferred) return deferred;
        }
        return null;
    }

    private MemoryTurn[] LatestPeople()
    {
        lock (_experienceLock)
        {
            var visible = new List<MemoryTurn>();
            var units = CurrentLogicalMessageCatalog().Units;
            for (int i = units.Count - 1; i >= 0 && visible.Count < 4; --i)
            {
                var unit = units[i];
                if (unit.Role != "user") continue;
                var original = unit.Members.FirstOrDefault(m => m.Role == "user" && m.Origin == "user" && m.DeliveryState == "received");
                if (original != null && !IsExperienceSuppressed(original.EventId) && IsMentionTextAllowed(original.Text))
                    visible.Add(original);
            }
            return visible.ToArray();
        }
    }

    internal FutureView? PickFuture(DialogueRequest owner, string music, string room)
    {
        var cfg = owner.RequestConfig;
        if (!ThreadsEnabled(cfg) || OpenFutureBook() is not { } book || book.Threads.Length == 0) return null;
        bool alone = owner.IsAutonomousImpulse;
        if (alone && (!owner.PersonalTime || !owner.ScopedParticipationRead)) return null;
        if (!alone && (owner.UserEventId.Length == 0 || MemorySemantics.SkipAutomaticRecall(owner.ReviewCurrentText)
            || MemorySemantics.DeclinesArchiveRecall(owner.ReviewCurrentText))) return null;
        string q = alone ? music : owner.ReviewCurrentText;
        var result = owner.SemanticMaterial?.Result;
        bool semantic = !alone && cfg.SemanticRecallEnabled && SemanticResultMatches(q, result, SemanticDomain.Events)
            && result!.QueryId == owner.Id;
        var ranked = new List<(double Score, FutureThread Thread, FutureMeeting? Meeting, string Via)>();
        // The short window may have reset on restart. Only real received
        // turns in the local record can open the "what happened later" route.
        var people = book.Threads.Any(t => !t.Head.Closed && t.Head.After.Length == 0 && !t.Head.TryOnce && t.Meetings.Length > 0) ? LatestPeople() : Array.Empty<MemoryTurn>();
        double laterFit = 0;
        FutureThread? waiting = null;
        foreach (var t in book.Threads)
        {
            var h = t.Head;
            if (h.Closed || h.Line.Origin.Length > 0 && h.Line.Origin == owner.UserEventId) continue;
            if(h.After.Length>0)
            {
                // Match only the occasion. A first look also needs a live
                // witness before the sender can take this particular page.
                if (!alone && owner.CanReadPreviousConversation && h.After == "talk"
                    && (!h.FirstLook || owner.SupportsFirstLook)
                    && !t.Meetings.Any(m => m.AtEntry == h.Key && m.Witness != null))
                {
                    double closeness=semantic && result!.OccasionScores.TryGetValue(h.Key,out var hit) ? hit : 0;
                    double relevance = h.OffersPage ? DeferredOccasionMatch(q, h.Occasion, closeness)
                        : OccasionMatch(q, h.Occasion, closeness);
                    bool better = relevance > laterFit || relevance == laterFit && h.OffersPage
                        && waiting?.Head.OffersPage == false;
                    if (better && EntryReadable(h, cfg, room)
                        && (!h.OffersPage || MeetingNow(t, owner.Id, owner.UserEventId) != null))
                    {
                        waiting = t;
                        laterFit = relevance;
                    }
                }
                continue;
            }
            if (h.TryOnce)
            {
                if (!owner.CanReadPreviousConversation) continue;
                if (t.Chance is { } once)
                {
                    if (alone && !once.LookedBack) ranked.Add((1.5, t, once, "try_back"));
                }
                else if (!alone && (q.Length >= 3 || ShortHanOccasion(h.Occasion)))
                {
                    double related = semantic && result!.OccasionScores.TryGetValue(h.Key, out var found) ? found : 0;
                    double chance = OccasionMatch(q, h.Occasion, related);
                    if (chance > 0) ranked.Add((chance, t, null, "try_once"));
                }
                continue;
            }
            var last = t.Meetings.LastOrDefault();
            if (alone && last is { LookedBack: false } && !IsExperienceSuppressed(last.Input)
                && people.Any(m => m.Timestamp > last.At && m.EventId != last.Input))
                ranked.Add((1.5, t, last, "after"));
            if (!alone && last==null && owner.CanCompute && h.Instrument is { } instrument
                && owner.Gestures?.FreshTouches(this,h.WrittenAt)==true && instrument.Current(_root,IsMentionTextAllowed))
                ranked.Add((0.05, t, null, "touches"));
            if (q.Length < 3 && !ShortHanOccasion(h.Occasion)) continue;
            if (last != null && people.Any(m => m.EventId == last.Input)) continue;
            double sim = semantic && result!.OccasionScores.TryGetValue(h.Key, out var score) ? score : 0;
            double fit = OccasionMatch(q, h.Occasion, sim);
            if (fit > 0) ranked.Add((fit, t, null, alone ? "music" : "current"));
        }
        owner.AfterThisTurn = waiting;
        // Automatic previews take the only page slot and disable my_pages.
        // Keep that choice open for the selected cue. Other pages remain unseen.
        if (waiting?.Head.OffersPage == true) return null;
        foreach (var row in ranked.OrderByDescending(r => r.Score).ThenBy(r => r.Thread.Meetings.Length))
        {
            var t = row.Thread;
            if (!EntryReadable(t.Head, cfg, room)) continue;
            // draft_context stays a read of the actual occasion or its later
            // encounter, never an automatic reconstruction of hidden thought.
            var line = t.Head.Line;
            if (row.Meeting is { } met)
                line = line with { Origin = met.Input, OriginRequest = met.Request, OriginSession = met.Session, WrittenAt = met.At };
            if (alone) line = line with { When = "quiet" };
            // The first encounter in a different setting is for today's
            // proposal. Her older one stays on the page for a deliberate visit.
            bool prev = t.Leaves.Length >= 2
                && (row.Via != "try_once" || t.Head.Occasion == t.Leaves[t.Leaves.Length - 2].Occasion)
                && EntryReadable(t.Leaves[t.Leaves.Length - 2], cfg, room);
            if (row.Via == "try_back")
            {
                if (LookAtTry(t, owner, row.Meeting!, prev, explicitlyOpened: false) is { } view) return view;
                continue;
            }
            return new(t, line, row.Via, row.Meeting, prev);
        }
        return null;
    }

    internal bool NewFuture(string occasion, SessionState.PrivateLine basis, BridgeConfig cfg, string room)
        => AddFuture(occasion, basis, cfg, room, null);

    private bool AddFuture(string occasion, SessionState.PrivateLine basis, BridgeConfig cfg, string room, UsedInstrument? instrument,
        QuietTransfer? transfer = null, DialogueRequest? owner = null)
    {
        bool Failed(string reason)
        {
            if (owner != null) owner.FutureFailureReason = reason;
            return false;
        }
        if (!ThreadsEnabled(cfg) || !IsOccasion(occasion) || OpenFutureBook() is not { } book) return Failed("book_unavailable");
        var line = basis with { When = "next_exchange", WaitForPlayer = false };
        var entry = FutureEntry.Create(occasion, line) with { Instrument = instrument };
        if (transfer != null) entry = entry with { FromQuiet = transfer, AttachedDraft = null };
        string problem = EntryProblem(entry, cfg, room);
        if (problem.Length != 0) return Failed(problem);
        if (book.Threads.Any(t => !t.Head.Closed && t.Head.Occasion == occasion && t.Head.Line.Text == line.Text))
            return Failed("duplicate");
        return CommitFuture(book, null, new(new[] { entry }, Array.Empty<FutureMeeting>())) || Failed("commit_failed");
    }

    internal string RecordFuture(DialogueRequest owner, SessionState.PrivateLine? staged, string request,
        BridgeConfig cfg, string room)
    {
        owner.FutureFailureReason = "";
        string Refuse(string reason, string status = "not_kept")
        {
            owner.FutureFailureReason = reason;
            return status;
        }
        if (!ThreadsEnabled(cfg)) return Refuse("thread_disabled", "disabled");
        if (OpenFutureBook() is not { } book) return Refuse("book_unavailable", "disabled");
        if (owner.Future is { } prior && !FutureCurrent(prior, cfg, room)) return Refuse("page_changed", "missing");
        if (staged != null && IsNewThread(staged))
        {
            bool trying = staged.AfterEvidence == "try" || owner.Future?.Thread.Head.TryOnce == true;
            if (staged.ChosenReading is { } method && (!cfg.EmbodiedCodeEnabled || !cfg.EmbodiedVerbsEnabled
                || !owner.CanCompute || method.Resolve(owner) == null
                || trying && (!method.NeedsReading || method.UsesEdition))) return Refuse("reading_changed");
            if ((staged.FirstLook || staged.ChosenDraft != null || staged.ChosenReading != null)
                && (!cfg.PreviousSessionOnDemandEnabled || !owner.CanReadPreviousConversation
                || staged.FirstLook && (staged.AfterEvidence != "talk" || !owner.SupportsFirstLook || cfg.IsLocal || cfg.IsOpenAI)
                || (trying ? staged.FirstLook || staged.ChosenDraft != null || owner.Future != null && !owner.CanMoveTry
                    : !owner.IsTalkTarget(staged.When, staged.AfterEvidence))
                || !owner.HasBasisForFuture(staged, staged.Dependencies ?? Array.Empty<PrivateLineDependency>())))
                return Refuse("choice_unavailable");
            var line = staged with { OriginSession = _sessionId, OriginRequest = request, When = "next_exchange",
                ReflectionBasis = owner.DraftAtHand?.ReflectionBasis };
            if (!IsEdit(staged) && owner.Future == null)
            {
                QuietTransfer? transfer = null;
                if (owner.LineAtStart?.Value is { } held)
                {
                    if (!owner.CanDeferQuiet || staged.AfterEvidence != "talk" || !cfg.PreviousSessionOnDemandEnabled
                        || AlreadyDeferred(held.OriginRequest) || !owner.HasBasisForFuture(staged, staged.Dependencies ?? Array.Empty<PrivateLineDependency>()))
                        return Refuse("quiet_transfer_unavailable");
                    transfer = new(held.OriginRequest, staged.ChosenDraft);
                }
                return AddFuture(staged.When, line, cfg, room, owner.InstrumentFor(staged.When,line.Text), transfer, owner) ? "opened" : "not_kept";
            }
            if (owner.Future is not { } view) return Refuse("page_missing", "missing");
            var t = view.Thread;
            string occasion = t.Head.Occasion;
            if (!IsEdit(staged))
            {
                bool moveTalk = cfg.PreviousSessionOnDemandEnabled && owner.CanReadPreviousConversation
                    && owner.IsTalkTarget(staged.When, staged.AfterEvidence);
                if (!(owner.CanMoveTry || moveTalk) || !IsOccasion(staged.When) || !owner.HasBasisForFuture(staged,
                    staged.Dependencies ?? Array.Empty<PrivateLineDependency>())) return Refuse("move_unavailable");
                occasion = staged.When;
            }
            // Revise keeps the occasion, not the prior decision to open a draft or use a program.
            var entry = FutureEntry.Create(occasion, line with { AfterEvidence = t.Head.TryOnce ? "try" : t.Head.After }, staged.When == "shelve")
                with { Instrument = owner.InstrumentFor(occasion, line.Text), TryOnce = t.Head.TryOnce };
            string problem = EntryProblem(entry, cfg, room);
            if (problem.Length != 0) return Refuse(problem);
            var meetingsAtEdit = t.Meetings.Select(m => m == view.Meeting ? m with { LookedBack = true } : m).ToList();
            if (view.Via == "unfold_now" && view.Meeting is { } openedNow)
                meetingsAtEdit.Add(openedNow with { LookedBack = true, Request = request });
            if (!entry.TryOnce && !owner.IsAutonomousImpulse && owner.UserEventId.Length > 0)
                meetingsAtEdit.Add(new FutureMeeting(entry.Key, _sessionId, request, owner.UserEventId, DateTimeOffset.UtcNow));
            var after = t with { Leaves = t.Leaves.Append(entry).ToArray(), Meetings = meetingsAtEdit.TakeLast(40).ToArray() };
            return CommitFuture(book, t, after) ? entry.Closed ? "put_away" : "revised" : Refuse("commit_failed");
        }
        if (owner.Future is not { } offered) return "none";
        var original = offered.Thread;
        var meetings = original.Meetings;
        if (offered.Via == "try_open" || offered.Via == "try_back" && offered.NextWord.Length == 0)
            return "consulted";
        if (offered.Via == "unfold_now" && offered.Meeting is { } opened)
            meetings = meetings.Append(opened with { LookedBack = true, Request = request }).TakeLast(40).ToArray();
        else if (offered.Meeting != null)
            meetings = meetings.Select(m => m == offered.Meeting ? m with { LookedBack = true } : m).ToArray();
        else if (offered.Via=="after_card") return "consulted_card";
        else if (!owner.IsAutonomousImpulse && owner.UserEventId.Length > 0 && request.Length > 0)
            meetings = meetings.Append(new FutureMeeting(original.Head.Key, _sessionId, request, owner.UserEventId,
                DateTimeOffset.UtcNow)).TakeLast(40).ToArray();
        else return "available";
        return CommitFuture(book, original, original with { Meetings = meetings }) ? "available" : "not_kept";
    }
}
