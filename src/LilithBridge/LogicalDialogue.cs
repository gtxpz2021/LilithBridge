using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LilithBridge;

internal sealed record LogicalDialogueSourceSpan(string EventId, string TextHash,
    int OffsetInUnit, int SourceOffset, int Chars);
internal sealed record LogicalDialogueGap(int OffsetInUnit, int Chars, string Reason,
    string BeforeEventId, string AfterEventId);

internal sealed class LogicalDialogueRun
{
    private readonly MemoryTurn[] _members;
    internal LogicalDialogueRun(IReadOnlyList<MemoryTurn> members, string text, int offsetInUnit,
        int? firstChunkIndex, int? lastChunkIndex, long firstSequence, long lastSequence)
        : this(members, text, offsetInUnit, firstChunkIndex, lastChunkIndex, firstSequence, lastSequence, false) { }
    private LogicalDialogueRun(IReadOnlyList<MemoryTurn> members, string text, int offsetInUnit,
        int? firstChunkIndex, int? lastChunkIndex, long firstSequence, long lastSequence, bool ownedSnapshots)
    {
        _members = ownedSnapshots ? members.ToArray() : members.Select(t => t.Copy()).ToArray();
        Text = text; OffsetInUnit = offsetInUnit;
        FirstChunkIndex = firstChunkIndex; LastChunkIndex = lastChunkIndex;
        FirstSequence = firstSequence; LastSequence = lastSequence;
    }
    // Only the builder/unit's private detached records may enter this path.
    // Neither the run nor its unit mutates them; Members still returns copies.
    internal static LogicalDialogueRun FromOwnedSnapshots(IReadOnlyList<MemoryTurn> members, string text, int offsetInUnit,
        int? firstChunkIndex, int? lastChunkIndex, long firstSequence, long lastSequence)
        => new(members, text, offsetInUnit, firstChunkIndex, lastChunkIndex, firstSequence, lastSequence, true);
    public IReadOnlyList<MemoryTurn> Members => _members.Select(t => t.Copy()).ToArray();
    public string Text { get; }
    public int OffsetInUnit { get; }
    public int? FirstChunkIndex { get; }
    public int? LastChunkIndex { get; }
    public long FirstSequence { get; }
    public long LastSequence { get; }
}

// An available request owner, not a certified whole generation or HTTP attempt.
// Gapped owners remain one retrieval choice but never one unbroken quotation.
internal sealed class LogicalDialogueUnit
{
    private readonly MemoryTurn[] _members;
    internal LogicalDialogueUnit(IReadOnlyList<MemoryTurn> members, bool isMessage, string? overrideCoverage = null)
        : this(members, isMessage, overrideCoverage, false, LogicalDialogueCatalog.RawFingerprint) { }
    private LogicalDialogueUnit(IReadOnlyList<MemoryTurn> members, bool isMessage, string? overrideCoverage,
        bool ownedSnapshots, Func<MemoryTurn, string> fingerprint)
    {
        _members = ownedSnapshots ? members.ToArray() : members.Select(t => t.Copy()).ToArray();
        if (_members.Length == 0) throw new ArgumentException("A logical unit requires source records");
        IsMessage = isMessage;
        // Same immutable attribution as the detached Members view, without
        // cloning each turn and its dependencies for every pair comparison.
        SingleInputEvidence = UtteranceAttribution.SingleInputEvidence(_members);
        var first = _members[0]; var last = _members[^1];
        AnchorEventId = first.EventId; Role = first.Role; Origin = first.Origin;
        SessionId = first.SessionId; SourceEventId = first.SourceEventId; Timestamp = first.Timestamp;
        if (isMessage && HistoryBoundary.TryReplyBubble(first, out string request, out int chunk))
        {
            RequestId = request; FirstChunkIndex = chunk;
            HistoryBoundary.TryReplyBubble(last, out _, out int lastChunk); LastChunkIndex = lastChunk;
        }
        else RequestId = "";
        Key = isMessage ? "message/" + MemoryStore.SemanticTextHash(JsonSerializer.Serialize(new[] {
            SessionId, RequestId, Origin, SourceEventId })) : "utterance/" + first.EventId;
        FirstSequence = first.Sequence; LastSequence = last.Sequence;
        var runs = new List<LogicalDialogueRun>(); var spans = new List<LogicalDialogueSourceSpan>();
        var gaps = new List<LogicalDialogueGap>(); var text = new StringBuilder();
        int start = 0;
        for (int i = 1; i <= _members.Length; i++)
        {
            if (i < _members.Length && isMessage && HistoryBoundary.SameReplyRun(_members[i - 1], _members[i])) continue;
            if (runs.Count > 0)
            {
                var before = _members[start - 1]; var after = _members[start];
                string reason = "non_contiguous_source_records";
                string marker = "\n[logical_source_gap: non-contiguous recorded fragments; no missing text supplied]\n";
                gaps.Add(new(text.Length, marker.Length, reason, before.EventId, after.EventId)); text.Append(marker);
            }
            int runStart = text.Length; var rows = _members.Skip(start).Take(i - start).ToArray();
            foreach (var row in rows)
            {
                spans.Add(new(row.EventId, MemoryStore.SemanticTextHash(row.Text), text.Length, 0, row.Text.Length));
                text.Append(row.Text);
            }
            int? firstIndex = HistoryBoundary.TryReplyBubble(rows[0], out _, out int a) ? a : null;
            int? lastIndex = HistoryBoundary.TryReplyBubble(rows[^1], out _, out int b) ? b : null;
            runs.Add(LogicalDialogueRun.FromOwnedSnapshots(rows, string.Concat(rows.Select(t => t.Text)), runStart,
                firstIndex, lastIndex, rows[0].Sequence, rows[^1].Sequence));
            start = i;
        }
        Text = text.ToString(); TextHash = MemoryStore.SemanticTextHash(Text);
        Runs = runs.AsReadOnly(); SourceSpans = spans.AsReadOnly(); Gaps = gaps.AsReadOnly();
        HasGaps = gaps.Count > 0; HeadKnown = isMessage ? FirstChunkIndex == 0 : first.Role == "user";
        TailKnown = !isMessage && first.Role == "user";
        Coverage = overrideCoverage ?? (isMessage
            ? (HeadKnown ? "head_known" : "head_missing") + (HasGaps ? ";gapped_available_runs" : ";continuous_available_run")
                + ";generation_tail_unknown;request_owner_not_http_attempt"
            : first.Role == "user" ? "single_user_record" : "single_record_extent_unknown");
        VersionFingerprint = LogicalDialogueCatalog.JsonFingerprint(new {
            key = Key, coverage = Coverage, members = _members.Select(fingerprint).ToArray()
        });
    }
    // Build has already detached these records once. Sharing private snapshots
    // inside this immutable catalog never grants access to store-owned turns.
    internal static LogicalDialogueUnit FromOwnedSnapshots(IReadOnlyList<MemoryTurn> members, bool isMessage,
        string? overrideCoverage, Func<MemoryTurn, string> fingerprint)
        => new(members, isMessage, overrideCoverage, true, fingerprint);
    internal static LogicalDialogueUnit Create(IReadOnlyList<MemoryTurn> members, bool isMessage,
        string? overrideCoverage, Func<MemoryTurn, string> fingerprint)
        => new(members, isMessage, overrideCoverage, false, fingerprint);
    public string Key { get; }
    public string VersionFingerprint { get; }
    public string Text { get; }
    public string TextHash { get; }
    public string Role { get; }
    public string Origin { get; }
    public string SessionId { get; }
    public string RequestId { get; }
    public string SourceEventId { get; }
    public bool IsMessage { get; }
    internal string? SingleInputEvidence { get; }
    public bool HasGaps { get; }
    public bool HeadKnown { get; }
    public bool TailKnown { get; }
    public string Coverage { get; }
    public int? FirstChunkIndex { get; }
    public int? LastChunkIndex { get; }
    public long FirstSequence { get; }
    public long LastSequence { get; }
    public string AnchorEventId { get; }
    // Immutable values only. Do not copy a complete MemoryTurn and all
    // dependency arrays merely to build one semantic index row.
    internal string AnchorDeliveryState => _members[0].DeliveryState;
    internal string AnchorSemanticVersion => MemoryStore.SemanticSourceVersion(_members[0]);
    internal ManuscriptReference? PageReference => _members.Length == 1 ? _members[0].PageReference : null;
    public DateTimeOffset Timestamp { get; }
    public IReadOnlyList<MemoryTurn> Members => _members.Select(t => t.Copy()).ToArray();
    public IReadOnlyList<LogicalDialogueRun> Runs { get; }
    public IReadOnlyList<LogicalDialogueSourceSpan> SourceSpans { get; }
    public IReadOnlyList<LogicalDialogueGap> Gaps { get; }
    public bool ContainsExact(string text) => Runs.Any(r => r.Text.Contains(text, StringComparison.Ordinal));
    // The single-record unit already knows the hash of this exact raw text.
    // Inspect the owned immutable snapshot without allocating a new MemoryTurn
    // (with all of its source arrays) for every archive candidate on every read.
    internal bool MatchesRaw(SemanticRecallCandidate hit)
    {
        if (hit.Kind != "utterance") return false;
        if (_members.Length == 1 && _members[0].Text == Text)
            return hit.EventId == _members[0].EventId && hit.TextHash == TextHash
                && (hit.Version.Length == 0 || hit.Version == MemoryStore.SemanticSourceVersion(_members[0]));
        foreach (var member in _members)
            if (member.EventId == hit.EventId) return MemoryStore.SemanticCandidateMatches(hit, member);
        return false;
    }
    private HashSet<string>? _matchingTokens;
    private bool? _isLowInfoFiller;
    private string? _comparableText;
    // Pure text computation; never a relevance or source permission decision.
    internal ISet<string> MatchingTokens => _matchingTokens ??= MemorySemantics.MatchingTokens(Text);
    // Pure text computation; never a relevance or source permission decision.
    internal bool IsLowInfoFiller => _isLowInfoFiller ??= MemorySemantics.IsLowInfoGreetingOrFiller(Text);
    // Pure text computation; never a relevance or source permission decision.
    internal string ComparableText => _comparableText ??= MemorySemantics.NormalizeComparableText(Text);
}

// A posting only says where a token occurs in an already-qualified catalog.
// Reuse an immutable block only if every logical unit survived at the very
// same position. A suffix append, a re-grouped reply, a hidden utterance
// or an out-of-order import therefore cannot shift an old posting.
internal sealed class LogicalTokenIndex
{
    private const int BlockSize = 256;
    private readonly Block[] _blocks;
    private sealed class Block
    {
        private readonly LogicalDialogueUnit[] _units;
        internal readonly Dictionary<string, int[]> Postings;
        internal Block(IReadOnlyList<LogicalDialogueUnit> units, int start, int count)
        {
            _units = new LogicalDialogueUnit[count];
            var postings = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            for (int j = 0; j < count; j++)
            {
                var unit = _units[j] = units[start + j];
                foreach (string token in unit.MatchingTokens)
                {
                    if (!postings.TryGetValue(token, out var list))
                        postings[token] = list = new List<int>(2);
                    list.Add(start + j);
                }
            }
            Postings = new Dictionary<string, int[]>(postings.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in postings) Postings.Add(kv.Key, kv.Value.ToArray());
        }
        internal bool Matches(IReadOnlyList<LogicalDialogueUnit> units, int start, int count)
        {
            if (count != _units.Length) return false;
            for (int j = 0; j < count; j++)
                if (!ReferenceEquals(_units[j], units[start + j])) return false;
            return true;
        }
    }

    internal LogicalTokenIndex(IReadOnlyList<LogicalDialogueUnit> units, LogicalTokenIndex? prior)
    {
        _blocks = new Block[(units.Count + BlockSize - 1) / BlockSize];
        for (int i = 0; i < _blocks.Length; i++)
        {
            int start = i * BlockSize, count = Math.Min(BlockSize, units.Count - start);
            var old = prior != null && i < prior._blocks.Length ? prior._blocks[i] : null;
            _blocks[i] = old != null && old.Matches(units, start, count)
                ? old : new Block(units, start, count);
        }
    }

    // Consumers only read postings. Preserve the old ascending order and
    // multiplicity, including case-insensitive lookups.
    internal bool TryGetValue(string token, out int[] indices)
    {
        int length = 0;
        indices = Array.Empty<int>();
        foreach (var block in _blocks)
            if (block.Postings.TryGetValue(token, out var part))
            {
                length += part.Length;
                indices = part;
            }
        if (length == indices.Length) return length > 0;
        indices = new int[length];
        int offset = 0;
        foreach (var block in _blocks)
            if (block.Postings.TryGetValue(token, out var part))
            {
                Array.Copy(part, 0, indices, offset, part.Length);
                offset += part.Length;
            }
        return true;
    }
}

internal sealed class LogicalDialogueCatalog
{
    private readonly Dictionary<string, LogicalDialogueUnit> _events;
    private readonly Dictionary<string, LogicalDialogueUnit> _keys;
    private LogicalTokenIndex? _tokenIndex, _priorTokens;
    internal LogicalTokenIndex? ExistingTokens => System.Threading.Volatile.Read(ref _tokenIndex) ?? _priorTokens;
    internal void SeedTokens(LogicalTokenIndex? prior) => _priorTokens = prior;
    private LogicalDialogueCatalog(IReadOnlyList<LogicalDialogueUnit> units, IReadOnlyList<string> omissions)
    {
        Units = Array.AsReadOnly(units.ToArray()); Omissions = Array.AsReadOnly(omissions.ToArray());
        _keys = Units.ToDictionary(u => u.Key, StringComparer.Ordinal);
        _events = new(StringComparer.Ordinal);
        foreach (var unit in Units) foreach (var span in unit.SourceSpans) _events.Add(span.EventId, unit);
    }
    internal LogicalTokenIndex TokenIndex
    {
        get
        {
            var published = System.Threading.Volatile.Read(ref _tokenIndex);
            if (published != null) return published;
            var built = new LogicalTokenIndex(Units, _priorTokens);
            published = System.Threading.Interlocked.CompareExchange(ref _tokenIndex, built, null);
            _priorTokens = null;
            return published ?? built;
        }
    }
    public IReadOnlyList<LogicalDialogueUnit> Units { get; }
    public IReadOnlyList<string> Omissions { get; }
    public LogicalDialogueUnit? FindByEvent(string eventId) => _events.GetValueOrDefault(eventId);
    public LogicalDialogueUnit? FindByKey(string key) => _keys.GetValueOrDefault(key);
    internal static string JsonFingerprint<T>(T value) => PortCompat.ToHexString(
        PortCompat.Sha256(JsonSerializer.SerializeToUtf8Bytes(value))).ToLowerInvariant();
    internal static string RawFingerprint(MemoryTurn turn) => JsonFingerprint(turn);
    private static bool Copyable(MemoryTurn? t) => t != null && !string.IsNullOrEmpty(t.EventId)
        && t.Text != null && t.Role != null && t.Origin != null && t.Kind != null && t.SessionId != null
        && t.SourceEventId != null && t.DeliveryState != null && t.SourceEventIds != null
        && t.SourceNoteIds != null && t.SourceDayIds != null && t.SourceDependencies != null && t.DayCoveredEventIds != null
        && t.ContextDependencies != null;
    public static LogicalDialogueCatalog Build(IEnumerable<MemoryTurn> raw) => Build(raw, null, null);
    internal static LogicalDialogueCatalog Build(IEnumerable<MemoryTurn> raw, Func<MemoryTurn, string>? knownFingerprint)
        => Build(raw, knownFingerprint, null);
    internal static LogicalDialogueCatalog Build(IEnumerable<MemoryTurn> raw, Func<MemoryTurn, string>? knownFingerprint,
        Func<IReadOnlyList<MemoryTurn>, bool, string?, Func<MemoryTurn, string>, LogicalDialogueUnit>? getOrCreateUnit)
    {
        var omissions = new List<string>(); var source = new List<MemoryTurn>();
        bool ownAtInput = getOrCreateUnit == null;
        var originals = ownAtInput && knownFingerprint != null
            ? new Dictionary<MemoryTurn, MemoryTurn>(ReferenceEqualityComparer.Instance) : null;
        foreach (var row in raw)
            if (Copyable(row))
            {
                var item = ownAtInput ? row.Copy() : row;
                source.Add(item);
                if (originals != null) originals[item] = row;
            }
            else omissions.Add("invalid_source_record");
        Dictionary<MemoryTurn, string>? duplicateFingerprints = null;
        string Fingerprint(MemoryTurn turn) => duplicateFingerprints != null && duplicateFingerprints.TryGetValue(turn, out var known)
            ? known
            : !ownAtInput && knownFingerprint != null ? knownFingerprint(turn)
            : originals != null && originals.TryGetValue(turn, out var orig) ? knownFingerprint!(orig) : RawFingerprint(turn);
        Func<MemoryTurn, string> fingerprint = Fingerprint;
        LogicalDialogueUnit BuildUnit(IReadOnlyList<MemoryTurn> members, bool isMessage, string? coverage)
            => getOrCreateUnit != null
                ? getOrCreateUnit(members, isMessage, coverage, fingerprint)
                : LogicalDialogueUnit.FromOwnedSnapshots(members, isMessage, coverage, fingerprint);

        // Avoid allocating a grouping for every singleton in the ordinary
        // archive. On duplicate IDs retain the original exact conflict check,
        // including first-occurrence ordering of omissions.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var accepted = source;
        if (source.Any(t => !seen.Add(t.EventId)))
        {
            accepted = new List<MemoryTurn>(source.Count);
            foreach (var group in source.GroupBy(t => t.EventId, StringComparer.Ordinal))
            {
                var first = group.First();
                if (group.Count() > 1)
                {
                    var versions = group.Select(fingerprint).Distinct(StringComparer.Ordinal).Take(2).ToArray();
                    if (versions.Length > 1) { omissions.Add("conflicting_source_identity:" + group.Key); continue; }
                    (duplicateFingerprints ??= new())[first] = versions[0];
                }
                accepted.Add(first);
            }
        }
        var positions = new Dictionary<(string, long), int>(accepted.Count);
        var ambiguousSequence = new bool[accepted.Count];
        for (int i = 0; i < accepted.Count; i++)
        {
            var row = accepted[i];
            if (row.SessionId.Length == 0 || row.Sequence <= 0) continue;
            var key = (row.SessionId, row.Sequence);
            if (positions.TryGetValue(key, out int prior)) ambiguousSequence[i] = ambiguousSequence[prior] = true;
            else positions.Add(key, i);
        }

        // Place each logical unit at its first input position, even if the
        // bubbles themselves arrive out of sequence. Each source belongs
        // to exactly one unit, so no second catalog-wide sort is necessary.
        var units = new LogicalDialogueUnit[accepted.Count];
        var groups = new Dictionary<(string, string, string, string), List<(MemoryTurn Turn, int Slot, int Chunk)>>();
        for (int i = 0; i < accepted.Count; i++)
        {
            var row = accepted[i];
            if (!HistoryBoundary.TryReplyBubble(row, out string request, out int chunk))
            {
                // Keep the original evidence in the archive. A recognisable
                // display fragment with no usable owner is not an utterance.
                if (row.Role == "assistant" && HistoryBoundary.TryReplyId(row.EventId, out _, out _))
                {
                    omissions.Add("unresolved_reply_owner:" + row.EventId);
                    continue;
                }
                units[i] = BuildUnit(new[] { row }, false,
                    ambiguousSequence[i] ? "ambiguous_sequence;independent_record_only" : null);
                continue;
            }
            var key = (row.SessionId, request, row.Origin, row.SourceEventId);
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = new();
            group.Add((row, i, chunk));
        }
        foreach (var group in groups.Values)
        {
            int slot = group[0].Slot;
            // Quarantine the whole owner if its order is indeterminate.
            // Its presentation records must never vote independently.
            group.Sort((a,b) => a.Turn.Sequence.CompareTo(b.Turn.Sequence));
            bool ambiguous = group.Any(entry => ambiguousSequence[entry.Slot]);
            for (int i = 1; i < group.Count; i++)
                if (group[i].Chunk <= group[i-1].Chunk) { ambiguous = true; break; }
            if (ambiguous)
                omissions.Add("ambiguous_reply_order:" + group[0].Turn.EventId);
            else units[slot] = BuildUnit(group.Select(t => t.Turn).ToArray(), true, null);
        }
        return new(units.Where(unit => unit != null).ToArray(), omissions.AsReadOnly());
    }
    public LogicalDialogueUnit? ResolveCandidate(SemanticRecallCandidate candidate)
    {
        if (candidate.Kind == "message")
        {
            var unit = FindByKey(candidate.EventId);
            return unit != null && MemoryStore.SemanticMessageCandidateMatches(candidate, unit) ? unit : null;
        }
        if (candidate.Kind != "utterance") return null;
        var rawUnit = FindByEvent(candidate.EventId);
        return rawUnit?.MatchesRaw(candidate) == true ? rawUnit : null;
    }
}

internal sealed class LogicalDialogueSelection : IReadOnlyList<MemoryTurn>
{
    private readonly MemoryTurn[] _records;
    public LogicalDialogueSelection(IEnumerable<LogicalDialogueUnit> units, IEnumerable<string>? directHitEventIds = null,
        Func<MemoryTurn, MemoryTurn>? materialize = null, IEnumerable<string>? sparkEventIds = null,
        IEnumerable<string>? probeEventIds = null)
    {
        var chosen = units.ToArray();
        foreach (var group in chosen.GroupBy(u => u.Key, StringComparer.Ordinal))
            if (group.Select(u => u.VersionFingerprint).Distinct(StringComparer.Ordinal).Skip(1).Any())
                throw new InvalidOperationException("Conflicting logical dialogue snapshots");
        Units = Array.AsReadOnly(chosen.DistinctBy(u => u.Key).ToArray());
        _records = Units.SelectMany(u => u.Members).DistinctBy(t => t.EventId)
            .Select(t => materialize?.Invoke(t.Copy()) ?? t.Copy()).ToArray();
        DirectHitEventIds = Array.AsReadOnly((directHitEventIds ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToArray());
        SparkEventIds = Array.AsReadOnly((sparkEventIds ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToArray());
        ProbeEventIds = Array.AsReadOnly((probeEventIds ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToArray());
    }
    public static LogicalDialogueSelection FromRecords(IEnumerable<MemoryTurn> records, IEnumerable<string>? directHitEventIds = null,
        IEnumerable<string>? sparkEventIds = null)
        => new(LogicalDialogueCatalog.Build(records).Units, directHitEventIds, null, sparkEventIds);
    public IReadOnlyList<LogicalDialogueUnit> Units { get; }
    public IReadOnlyList<string> DirectHitEventIds { get; }
    // Let the independent semantic pass run as if the follow-up had not
    // filled any lexical seats. Its own hits retain their original roles.
    internal IReadOnlyCollection<string> FollowUpEventIds { get; init; } = Array.Empty<string>();
    // Exact answer versions surfaced via their original inputs. This is
    // request-local retrieval provenance, never saved to an utterance.
    internal IReadOnlyDictionary<string, string>? ReplySearchCues { get; init; }
    public IReadOnlyList<string> SparkEventIds { get; }
    public IReadOnlyList<string> ProbeEventIds { get; }
    public int Count => _records.Length;
    public MemoryTurn this[int index] => _records[index].Copy();
    public IEnumerator<MemoryTurn> GetEnumerator() => _records.Select(t => t.Copy()).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
