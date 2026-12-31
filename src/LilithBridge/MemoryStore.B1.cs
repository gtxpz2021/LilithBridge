using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    internal const string B1File = "v4-b1-continuity-v1.json";
    private B1Document? _b1;
    private B1ReadTable _b1ReadTurns = new(new(StringComparer.Ordinal), null);
    private ExperienceValidationView? _b1BorrowedArchive;
    private Func<DaySourceDependency, bool> _b1Permission = _ => false;
    // No composite string allocation on each recursive lookup. Version
    // chooses the bucket only. Equality includes kind, digest and purpose.
    private sealed class B1MemoComparer : IEqualityComparer<B1Ref>
    {
        public bool Equals(B1Ref? x, B1Ref? y) => x == y;
        public int GetHashCode(B1Ref item) => item.Version?.GetHashCode() ?? 0;
    }
    private static readonly B1MemoComparer B1MemoKeys = new();
    private Dictionary<B1Ref, B1Resolution> _b1ResolutionMemo = new(B1MemoKeys);
    private Dictionary<B1Ref, bool> _b1FoundMemo = new(B1MemoKeys);
    private List<B1Entry>? _b1IndexedEntries;
    private Dictionary<string, B1Entry> _b1Index = new(StringComparer.Ordinal);
    private Dictionary<string, HashSet<string>> _b1SearchIndex = new(StringComparer.Ordinal);
    // Preserve the old body rank; full meaning is an additional discovery lane.
    private Dictionary<string, HashSet<string>> _b1MeaningSearchIndex = new(StringComparer.Ordinal);
    private static string B1DiscoveryText(B1Entry e) => e.Text + " " + e.Scope
        + (e.Conditions.Length == 0 ? "" : " " + e.Conditions);
    private Dictionary<string, HashSet<string>> _b1SourceSearchIndex = new(StringComparer.Ordinal);
    private Dictionary<string, List<(B1Ref Ref, HashSet<string> Tokens)>> _b1DiscoveryIndex = new(StringComparer.Ordinal);
    private B1Entry? FindB1(B1Document doc, string id)
    {
        if (!ReferenceEquals(_b1IndexedEntries, doc.Entries))
        {
            // Source closure needs only a version lookup. Borrowed reads restore
            // the caller's search indexes, so building them here for every
            // source batch would discard the same work over and over. The
            // explicit empty-id warmups for ranking still build all indexes.
            if (id.Length != 0 && CurrentSourceValidation is { } read)
                return read.FindB1Version(doc, id);
            using var building = PreparationTiming.Measure("b1.search_index");
            _b1Index = doc.Entries.ToDictionary(e => e.Version, StringComparer.Ordinal);
            _b1SearchIndex = doc.Entries.ToDictionary(e => e.Version, e => WordsFor(e).Body, StringComparer.Ordinal);
            _b1MeaningSearchIndex = doc.Entries.ToDictionary(e => e.Version,
                e => WordsFor(e).Meaning, StringComparer.Ordinal);
            // Discovery hints may include legacy declared sources. This never
            // backfills semantic object anchors or strengthens historical provenance.
            _b1SourceSearchIndex = doc.Entries.ToDictionary(e => e.Version,
                e => B1SearchTokens(string.Join(" ", e.ObjectAnchors.Concat(e.Sources.Where(r => r.Kind != "b1"))
                    .Select(r => B1Turn(r.Kind, r.Version)?.Text ?? ""))), StringComparer.Ordinal);
            _b1DiscoveryIndex = doc.Entries.ToDictionary(e => e.Version, B1DiscoverySources, StringComparer.Ordinal);
            _b1IndexedEntries = doc.Entries;
        }
        return _b1Index.GetValueOrDefault(id);
    }
    private bool _b1ReadSession, _b1ReadSessionBuilt, _b1ReadSessionBorrowed;
    private int _b1ReadSessionThreadId;
    private B1Document? _b1MemoDocument;
    // Caller owns fixed mention/native scopes. Thread-affine, synchronous, ends before owner yield.
    internal IDisposable BeginB1ReadSession()
    {
        System.Threading.Monitor.Enter(_experienceLock);
        if(_b1ReadSession){System.Threading.Monitor.Exit(_experienceLock);throw new InvalidOperationException("nested B1 read session");}
        _b1ReadSession=true;_b1ReadSessionBuilt=false;_b1ReadSessionBorrowed=false;_b1MemoDocument=null;
        _b1ReadSessionThreadId=Environment.CurrentManagedThreadId;
        return new B1ReadSession(this);
    }
    internal IDisposable? BeginOrReuseB1ReadSession()
    {
        if (_b1ReadSession && _b1ReadSessionThreadId == Environment.CurrentManagedThreadId) return null;
        return BeginB1ReadSession();
    }
    private sealed class B1ReadSession:IDisposable
    {
        private MemoryStore? _store;
        internal B1ReadSession(MemoryStore store)=>_store=store;
        public void Dispose()
        {
            if(_store==null)return;var store=_store;_store=null;
            store._b1ReadSession=false;store._b1ReadSessionBuilt=false;store._b1ReadSessionBorrowed=false;store._b1ReadSessionThreadId=0;store._b1MemoDocument=null;store._b1ResolutionMemo.Clear();store._b1FoundMemo.Clear();
            System.Threading.Monitor.Exit(store._experienceLock);
        }
    }
    private void BeginB1Read(bool borrowArchive = false)
    {
        if(_b1ReadSession&&_b1ReadSessionBuilt&&_b1ReadSessionBorrowed==borrowArchive){using var reused=PreparationTiming.Measure("b1.read_reused");return;}
        using var diagnostic=PreparationTiming.Measure("b1.read_build");
        _b1ResolutionMemo.Clear();
        _b1FoundMemo.Clear();
        _b1BorrowedArchive=borrowArchive?GetExperienceValidationView():null;
        _b1ReadTurns = B1TurnMap(Enumerable.Empty<MemoryTurn>(),
            borrowArchive ? null : GetExperienceValidationView().DetachedB1Archive);
        BuildRawSourceCorrectionReadView();
        _b1Permission = CreateMaterialPermissionEvaluator(borrowArchive);
        if(_b1ReadSession){_b1ReadSessionBuilt=true;_b1ReadSessionBorrowed=borrowArchive;}
    }

    // The archive template has no permission decisions. Its rows are detached
    // under the experience lock and never returned, even to a B1 reader.
    // A normal read gets its own copies on first access. The live overlay
    // (including corrections) is rebuilt with the original last-wins order.
    private sealed class B1ReadTable
    {
        private readonly Dictionary<string, MemoryTurn> _overlay;
        private readonly Dictionary<string, MemoryTurn>? _archive;
        private readonly Dictionary<string, MemoryTurn> _copies = new(StringComparer.Ordinal);
        internal B1ReadTable(Dictionary<string, MemoryTurn> overlay, Dictionary<string, MemoryTurn>? archive)
        { _overlay = overlay; _archive = archive; }

        internal bool TryGetValue(string key, out MemoryTurn? turn)
        {
            if (_overlay.TryGetValue(key, out turn)) return true;
            if (_archive == null || !_archive.TryGetValue(key, out var source)) return false;
            turn = Detached(key, source);
            return true;
        }

        private MemoryTurn Detached(string key, MemoryTurn source)
        {
            lock (_copies)
            {
                if (!_copies.TryGetValue(key, out var copy)) _copies[key] = copy = source.Copy();
                return copy;
            }
        }

        // Only the three pure identity/role filters for B1 projection use
        // this iterator. A shadowing overlay keeps the archive key's slot.
        internal IEnumerable<MemoryTurn> Matching(Func<MemoryTurn, bool> include)
        {
            var result = new List<MemoryTurn>();
            if (_archive != null)
            {
                lock (_copies)
                foreach (var pair in _archive)
                {
                    if (_overlay.TryGetValue(pair.Key, out var overlay))
                    {
                        if (include(overlay)) result.Add(overlay);
                        continue;
                    }
                    _copies.TryGetValue(pair.Key, out var existing);
                    if (include(existing ?? pair.Value)) result.Add(existing ?? Detached(pair.Key, pair.Value));
                }
            }
            foreach (var pair in _overlay)
                if (_archive?.ContainsKey(pair.Key) != true && include(pair.Value)) result.Add(pair.Value);
            return result;
        }
    }

    private B1ReadTable B1TurnMap(IEnumerable<MemoryTurn> archive,
        Dictionary<string, MemoryTurn>? detached = null)
    {
        var map = new Dictionary<string, MemoryTurn>(StringComparer.Ordinal);
        void Collect(IEnumerable<MemoryTurn> items)
        {
            foreach (var t in items)
                if (t.EventId.Length > 0) map[B1Kind(t) + ":" + t.EventId] = t;
        }
        Collect(archive);
        Collect(_reflectionNotes);
        Collect(_reflectionLessons);
        Collect(_relationshipReadings);
        Collect(_dreams);
        Collect(_autonomous);
        Collect(_profile);
        Collect(_summaries);
        Collect(SceneRows(_native));
        Collect(SceneRows(_events));
        return new(map, detached);
    }

    private long _sourceMutationStamp = 1;
    private void NotifySourcePermissionMutation()
    {
        Interlocked.Increment(ref _sourceMutationStamp);
        SourcePermissionScope.Invalidate();
    }
    private sealed class BorrowedB1ReadBasis
    {
        internal long MutationStamp;
        internal B1Document? Doc;
        internal ExperienceValidationView? BorrowedArchive;
        internal B1ReadTable ReadTurns = null!;
        internal Dictionary<string, List<string>> ExactCorrections = null!;
        internal Func<DaySourceDependency, bool> Permission = null!;
    }
    private BorrowedB1ReadBasis CaptureB1Basis(B1Document? doc) => new()
    {
        MutationStamp = ContextMutationStamp, Doc = doc,
        BorrowedArchive = _b1BorrowedArchive, ReadTurns = _b1ReadTurns,
        ExactCorrections = _readSourceCorrections, Permission = _b1Permission
    };
    private void RestoreB1Basis(BorrowedB1ReadBasis basis)
    {
        _b1BorrowedArchive = basis.BorrowedArchive;
        _b1ReadTurns = basis.ReadTurns;
        _readSourceCorrections = basis.ExactCorrections;
        _b1Permission = basis.Permission;
    }
    private B1Document? BeginBorrowedB1ReadInScope()
    {
        var scope = SourcePermissionScope.Current;
        long stamp = ContextMutationStamp;
        if (scope != null && scope.BorrowedB1Bases.TryGetValue(this, out var raw)
            && raw is BorrowedB1ReadBasis basis && basis.MutationStamp == stamp)
        {
            RestoreB1Basis(basis);
            return basis.Doc;
        }
        BeginB1Read(borrowArchive: true);
        var doc = ReadB1Storage(initializeMissing: false);
        if (scope != null) scope.BorrowedB1Bases[this] = CaptureB1Basis(doc);
        return doc;
    }

    // Exact boolean gates may borrow archive records under _experienceLock.
    // They never return a material/turn. Restore all resolver views afterwards,
    // so a later general B1 read cannot expose a borrowed MemoryTurn.
    private IDisposable BeginBorrowedB1BooleanRead()
    {
        var turns=_b1ReadTurns;var archive=_b1BorrowedArchive;var permission=_b1Permission;
        var corrections=_readSourceCorrections;
        var memo=_b1ResolutionMemo;var found=_b1FoundMemo;var document=_b1MemoDocument;
        bool session=_b1ReadSession,built=_b1ReadSessionBuilt;
        var entries=_b1IndexedEntries;var index=_b1Index;var search=_b1SearchIndex;
        var meaning=_b1MeaningSearchIndex;var sourceSearch=_b1SourceSearchIndex;var discovery=_b1DiscoveryIndex;
        _b1ReadSession=false;_b1ReadSessionBuilt=false;_b1MemoDocument=null;
        _b1ResolutionMemo=new(B1MemoKeys);_b1FoundMemo=new(B1MemoKeys);
        return new MentionScope(()=>
        {
            _b1ReadTurns=turns;_b1BorrowedArchive=archive;_b1Permission=permission;
            _readSourceCorrections=corrections;
            _b1ResolutionMemo=memo;_b1FoundMemo=found;_b1MemoDocument=document;
            _b1ReadSession=session;_b1ReadSessionBuilt=built;
            _b1IndexedEntries=entries;_b1Index=index;_b1SearchIndex=search;
            _b1MeaningSearchIndex=meaning;_b1SourceSearchIndex=sourceSearch;_b1DiscoveryIndex=discovery;
        });
    }
    internal string B1StorageStatus { get; private set; } = "unopened";
    // Fault seam used by isolated tests, never configured by product inputs.
    internal Action<string>? B1SaveFault { get; set; }
    private string B1Path => Path.Combine(_root, B1File);
    internal static string B1Hash(string text) => PortCompat.ToHexString(PortCompat.Sha256(Encoding.UTF8.GetBytes(text)));

    private B1Document? LoadB1(bool force = false) => ReadB1Storage(force);

    private bool SaveB1(B1Document next) => WriteB1Storage(next);

    private static string B1Kind(MemoryTurn t) => t.Kind switch
    {
        "reflection.note" => "note", "reflection.lesson" => "lesson",
        RelationshipReadingKind => "reading", DayConsolidationKind or DayDreamKind => "day",
        _ => t.DeliveryState is "received" or "delivered" ? "utterance" : "record"
    };
    private MemoryTurn? B1Turn(string kind, string id)
    {
        if(_b1ReadTurns.TryGetValue(kind+":"+id,out var overlay))return overlay;
        return _b1BorrowedArchive!=null&&_b1BorrowedArchive.TryGetUnique(id,out var raw)&&B1Kind(raw)==kind?raw:null;
    }
    private IEnumerable<B1Ref> B1DisplayFootprint(B1Packet packet) => packet.Materials
        .SelectMany(m => m.DisplayedReplyFragments ?? Array.Empty<B1Delivery>())
        .Where(d => d.Text.Length > 0).Select(d => new B1Ref("utterance", d.EventId, B1SourceTextHash(d.Text), "permission"));

    internal IEnumerable<B1Ref> B1EntryPermissionFootprint(B1Entry e)
    {
        var citedKeys = e.Sources.Concat(e.ObjectAnchors)
            .Concat(e.Packet.Materials.Select(m => m.Ref))
            .Select(r => r.Key)
            .ToHashSet(StringComparer.Ordinal);
        var suppressed = SuppressedExperienceIds();
        return e.Packet.Footprint.Where(r =>
        {
            if (citedKeys.Contains(r.Key) || r.Kind != "utterance") return true;
            var turn = B1Turn(r.Kind, r.Version);
            if (turn == null || !IsNativeUtterance(turn)) return true;
            // Uncited ambient native game greetings from the creation session must not
            // permanently brick a stored B1 entry across future sessions, unless the
            // native line was explicitly suppressed, mention-restricted, or tampered.
            return suppressed.Contains(turn.EventId)
                || suppressed.Contains(turn.SourceEventId)
                || SuppressedTextMatches(turn.Text, turn.Timestamp)
                || !IsMentionAllowed(turn)
                || (r.Sha256.Length > 0 && r.Sha256 != B1SourceTextHash(turn.Text));
        });
    }

    private B1Resolution ResolveB1(B1Ref reference, B1Document doc, HashSet<string> visiting, bool needMaterial = true)
    {
        using var diagnostic=PreparationTiming.MeasureResolve();
        if(_b1ReadSession&&!ReferenceEquals(_b1MemoDocument,doc)){_b1ResolutionMemo.Clear();_b1FoundMemo.Clear();_b1MemoDocument=doc;}
        var key = reference;
        if (_b1ResolutionMemo.TryGetValue(key, out var known)) return known;
        if (!needMaterial && _b1FoundMemo.TryGetValue(key, out bool found))
            return found ? new(true, reference.Purpose) : new(false, "memo_not_found");
        var result = ResolveB1Core(reference, doc, visiting, needMaterial);
        if (result.Reason != "cycle")
        {
            if (needMaterial || !result.Found) _b1ResolutionMemo[key] = result;
            else _b1FoundMemo[key] = result.Found;
        }
        return result;
    }
    // Only the digest of an immutable string. No read authority follows it.
    private string B1SourceTextHash(string text) => text.Length > 8192 ? B1Hash(text)
        : _sourceTextDigests.GetValue(text, static value => new RawDigest(B1Hash(value))).Value;

    // Plain utterances have no mutable dependency elements. The key covers
    // each byte-bearing scalar of DayDependencyWithCorrections + SourceVersion.
    // Timestamp.Equals alone ignores a change in offset, which JSON preserves.
    private readonly record struct RawIdentity(string EventId, int Revision, string Text, string Role, string Origin,
        string Kind, string Delivery, string Parent, DateTimeOffset Timestamp, TimeSpan Offset, string Session,
        long Sequence, int Provenance, string InputPrefix, string Lifecycle, string Validity);
    // Locked solely by _experienceLock. The weak key is an archive row, never its event ID.
    private sealed record RawVersion(RawIdentity Identity, string Digest);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<MemoryTurn, RawVersion> _rawVersions = new();

    private string B1SourceFingerprint(string kind, MemoryTurn t)
    {
        if (kind != "utterance" ||
            !System.Threading.Monitor.IsEntered(_experienceLock) ||
            t.SourceEventIds is not { Length: 0 } || t.SourceDayIds is not { Length: 0 } ||
            t.SourceNoteIds is not { Length: 0 } || t.SourceDependencies is not { Length: 0 } ||
            t.ContextDependencies is not { Length: 0 } || t.Text.Length > 8192 ||
            _autonomous.Any(a => a.RequestKind == "correct" && IsAuthoritativeStoredCorrection(a)
                && a.SourceEventIds.Contains(t.EventId)))
            return SourceVersion(kind, t).Fingerprint;

        var key = new RawIdentity(t.EventId, t.Revision, t.Text, t.Role, t.Origin, t.Kind, t.DeliveryState,
            t.SourceEventId, t.Timestamp, t.Timestamp.Offset, t.SessionId, t.Sequence, t.DayProvenanceVersion,
            UtteranceAttribution.InputEvidence(t) == null ? "" : t.RequestKind + "|", t.LifecycleState, t.Validity);
        // Detached copies have a new identity on every read. Use the archive
        // row only as a weak cache slot, never as the source of the calculation.
        // All inputs above and below are still those of the resolved live turn.
        var slot = _experienceValidationView != null && _experienceValidationView.TryGetUnique(t.EventId, out var row) ? row : t;
        if (_rawVersions.TryGetValue(slot, out var old) && old.Identity == key) return old.Digest;
        var result = SourceVersion(kind, t).Fingerprint;
        _rawVersions.Remove(slot);
        _rawVersions.Add(slot, new(key, result));
        return result;
    }

    private bool B1TurnIsCurrent(MemoryTurn t) => AssessMaterialSupply(t).Current
        && !HasUnincorporatedCorrection(new MemoryTurn { SourceEventIds = new[] { t.EventId } })
        && !HasRawSourceCorrection(t.EventId);

    private B1Resolution ResolveB1Core(B1Ref reference, B1Document doc, HashSet<string> visiting, bool needMaterial = true)
    {
        if (reference.Purpose is not ("current" or "history" or "permission")) return new(false, "purpose_required");
        if (!visiting.Add(reference.Key)) return new(false, "cycle");
        try
        {
            if (reference.Kind == "b1")
            {
                var e = FindB1(doc, reference.Version);
                if (doc.DeletedVersions.Contains(reference.Version) || B1ManagementState(doc, reference.Version) is "deleting" or "deleted") return new(false, "deleted");
                if (e == null) return new(false, "version_missing");
                if (reference.Sha256.Length > 0 && reference.Sha256 != B1SourceTextHash(e.Text)) return new(false, "fragment_mismatch");
                if (!IsMentionTextAllowed(e.Text + " " + e.Scope) || SuppressedTextMatches(e.Text, e.At)
                    || SuppressedExperienceIds().Contains(e.Version)) return new(false, "permission_denied");
                foreach (var r in e.Sources.Concat(e.ObjectAnchors).Concat(B1EntryPermissionFootprint(e)).Concat(B1DisplayFootprint(e.Packet)))
                    if (!ResolveB1(r.Purpose == "permission" ? r : r with { Purpose = "permission" }, doc, visiting, needMaterial: false).Found)
                        return new(false, "source_permission_denied");
                if (!needMaterial && reference.Purpose != "current") return new(true, reference.Purpose);
                bool objectQualified = e.AnchorStatus is not ("turn_only" or "unbound_limited" or "legacy_turn_only");
                string mgmtState = B1ManagementState(doc, e.Version);
                bool current = objectQualified && mgmtState != "withdrawn" && !IsB1SettledState(mgmtState)
                    && doc.Current.TryGetValue(e.LogicalId, out string? currentHead) && currentHead == e.Version
                    // Historical supply permits discussion, not promotion of a
                    // corrected raw object into a current object assertion.
                    // A historical B judgment may itself be the stated object
                    // of a new qualification/revision, so keep that purpose.
                    && e.ObjectAnchors.All(r => ResolveB1(r.Kind == "b1" ? r : r with { Purpose = "current" }, doc, visiting, needMaterial: false).Found)
                    && e.Sources.All(r => ResolveB1(r, doc, visiting, needMaterial: false).Found)
                    && e.Packet.Materials.Where(m => m.DependencyRole == "object")
                        .All(m => ResolveB1(m.Ref, doc, visiting, needMaterial: false).Found);
                string? head = doc.Current.GetValueOrDefault(e.LogicalId);
                if (reference.Purpose == "current" && !current) return new(false, objectQualified ? "not_current" : e.AnchorStatus);
                if (!needMaterial) return new(true, current ? "current" : "historical");
                return new(true, current ? "current" : "historical", new(reference with { Sha256 = B1SourceTextHash(e.Text) }, e.Text, e.Scope,
                    e.At, e.GeneratedBy switch { "b1_reconsideration" => "reconsideration_retained_result_not_utterance",
                        _ => "main_model_retained_result_not_utterance" },
                    // Temporal status survives even when the object is unbound and
                    // the successor does not fit. AnchorStatus remains independent.
                    IsB1SettledState(mgmtState) ? "historical_retained_settled"
                        : head != null && head != e.Version ? "historical_retained"
                        : !objectQualified ? e.AnchorStatus + "_retained_not_object_assertion"
                        : current ? "current_retained_not_endorsement" : "historical_retained",
                    B1Entry.EntryDigest.Get(e,mgmtState,reference.Purpose == "current",head),
                    doc.Deliveries.Where(d => d.StepId == e.StepId && d.Text.Length > 0
                        && ResolveB1(new("utterance", d.EventId, B1SourceTextHash(d.Text), "permission"), doc, visiting, needMaterial: false).Found).ToList(),
                    Relation: e.Relation, Target: e.Target, LogicalId: e.LogicalId, Revision: e.Revision,
                    Nature: e.Nature, Conditions: e.Conditions, AnchorStatus: e.AnchorStatus)
                    { OriginKeys = B1Origins(doc, e) });
            }
            MemoryTurn? t = B1Turn(reference.Kind, reference.Version);
            if (t == null || t.SchemaVersion != 1) return new(false, "version_missing");
            if (reference.Sha256.Length > 0 && reference.Sha256 != B1SourceTextHash(t.Text)) return new(false, "fragment_mismatch");
            var suppressed = SuppressedExperienceIds();
            if (suppressed.Contains(t.EventId) || suppressed.Contains(t.SourceEventId) || SuppressedTextMatches(t.Text, t.Timestamp)
                || !IsMentionAllowed(t) || !IsNativeSupplyAllowed(t)) return new(false, "permission_denied");
            if (reference.Kind is "note" or "lesson" or "reading" or "day")
            {
                if (!_b1Permission(new(reference.Kind, t.EventId, ""))
                    || t.SourceEventIds.Any(id => !ResolveB1(new("utterance", id, "", "permission"), doc, visiting, needMaterial: false).Found))
                    return new(false, "source_permission_denied");
            }
            else if (t.SourceEventIds.Any(suppressed.Contains) || t.ContextDependencies.Any(d =>
                         !_b1Permission(d))) return new(false, "source_permission_denied");
            if (reference.Kind == "utterance" && t.DeliveryState is not ("received" or "delivered")) return new(false, "delivery_unknown");
            if (reference.Kind == "utterance" && (t.Role is not ("user" or "assistant")
                || t.Origin is not ("user" or "model" or "game" or LocalFallbackOrigin))) return new(false, "source_identity_unknown");
            if (!needMaterial && reference.Purpose != "current") return new(true, reference.Purpose);
            bool isCurrent = B1TurnIsCurrent(t);
            if (reference.Purpose == "current" && !isCurrent) return new(false, "not_current");
            if (!needMaterial) return new(true, "current");
            return new(true, isCurrent ? "current" : "historical", new(reference with { Sha256 = B1SourceTextHash(t.Text) }, t.Text,
                "source_kind=" + t.Kind + ";role=" + t.Role + ";delivery=" + t.DeliveryState + ";" + NaturalMemoryContext(t),
                t.Timestamp, t.Origin, isCurrent ? "current" : "historical", B1SourceFingerprint(reference.Kind, t),
                InputSource: UtteranceAttribution.InputSource(t))
                { SubmissionLabel = UtteranceAttribution.InputEvidence(t) });
        }
        finally { visiting.Remove(reference.Key); }
    }

    // Exact resolution never tests lexical similarity. Empty digest means a
    // caller selected the whole version; a supplied digest must match exactly.
    internal B1Resolution ResolveB1(B1Ref reference, string query = "")
    {
        lock (_experienceLock)
        {
            using var isolated = query.Length > 0 ? IsolatePlayerDirectedReadPoliciesIfDifferentQuery(query) : null;
            using var mention = BeginMentionRequest(query);
            using var native = BeginNativeDialogueRequest(query, true);
            BeginB1Read();
            var doc = LoadB1();
            return doc == null ? new(false, "store_" + B1StorageStatus) : ResolveB1(reference, doc, new(StringComparer.Ordinal));
        }
    }

    internal B1Packet CaptureB1(DialogueRequest request, string query, IEnumerable<MemoryTurn> footprint,
        IReadOnlyList<RequestSourceBody>? hostBodies = null,
        IReadOnlyList<RequestSourceBody>? jsonFallbackHostBodies = null,
        bool naturalPresentation = false)
    {
        using var timing=PreparationTiming.Measure("b1.capture");
        request.B1CaptureReadContext=NativeReadDiagnostic();
        return CaptureB1View(request, query, footprint, hostBodies, jsonFallbackHostBodies, naturalPresentation);
    }

    // An opportunity is never player permission to reopen a limited topic or
    // native dialogue. Isolate it even if a caller accidentally has a true scope.
    // Existing nested read helpers then preserve these explicit false scopes.
    private IDisposable BeginB1ReadOnlyContext(string query, BridgeConfig config)
    {
        var previousMention = _mentionReadPolicy.Value;
        var previousNative = _nativeDialoguePolicy.Value;
        _mentionReadPolicy.Value = null; _nativeDialoguePolicy.Value = null;
        void ResetResolution()
        {
            _b1ReadSessionBuilt = false; _b1MemoDocument = null; _b1ResolutionMemo.Clear(); _b1FoundMemo.Clear();
        }
        void Restore()
        {
            _mentionReadPolicy.Value = previousMention; _nativeDialoguePolicy.Value = previousNative;
            ResetResolution();
        }
        ResetResolution();
        IDisposable? mention = null, native = null;
        try
        {
            mention = BeginMentionRequest(query, false);
            native = BeginNativeDialogueRequest(query, false, config);
            return new MentionScope(() => { native.Dispose(); mention.Dispose(); Restore(); });
        }
        catch { native?.Dispose(); mention?.Dispose(); Restore(); throw; }
    }

    // Resolve only in the caller's active mention/native scopes. This optional
    // projection must not create storage, re-enable B1 or promote a prior thought.
    internal (B1Material Prior, B1Material Later)? SelectPositionB1Pair(
        BridgeConfig config, string query, double reflectionScore)
    {
        if (!B1CapabilityOwner.Enabled(config)
            || config.B1CapabilityOwner?.Permits(config.B1CapabilityGeneration) == false)
            return null;

        using var session = BeginOrReuseB1ReadSession();
        var doc = ReadB1Storage(initializeMissing: false);
        if (doc == null || doc.Entries.Count < 2) return null;
        BeginB1Read();

        (B1Material Prior, B1Material Later)? best = null;
        double bestScore = reflectionScore;
        foreach (var entry in doc.Entries)
        {
            if (entry.Relation is not ("revises" or "qualify" or "compare")
                || string.IsNullOrWhiteSpace(entry.Target) || string.IsNullOrWhiteSpace(entry.Text)
                || doc.Current.GetValueOrDefault(entry.LogicalId) != entry.Version
                || IsB1ManagedInactiveState(B1ManagementState(doc, entry.Version))) continue;

            string id = entry.Target.StartsWith("b1:", StringComparison.Ordinal) ? entry.Target[3..] : entry.Target;
            var prior = FindB1(doc, id);
            if (prior == null || prior.Version == entry.Version || string.IsNullOrWhiteSpace(prior.Text)) continue;
            if (entry.Relation == "revises" && (entry.LogicalId != prior.LogicalId || entry.Revision <= prior.Revision))
                continue;
            if (entry.Text == prior.Text && entry.Conditions == prior.Conditions
                && entry.Scope == prior.Scope && entry.Nature == prior.Nature) continue;

            double score = string.IsNullOrWhiteSpace(query) ? 0.08
                : Math.Max(MemorySemantics.Similarity(entry.Text, query), MemorySemantics.Similarity(prior.Text, query));
            if (score <= reflectionScore || best != null && (score < bestScore - 0.01
                || score <= bestScore + 0.01 && entry.At <= best.Value.Later.At)) continue;

            // Both ends and their dependencies must still be readable. Resolve
            // the precise target, never a newer version of the same family.
            var visited = new HashSet<string>(StringComparer.Ordinal);
            if (!SelectionTargetAvailable(doc, prior.Version, visited)
                || !SelectionTargetAvailable(doc, entry.Version, visited)) continue;
            var left = ResolveB1(new("b1", prior.Version, "", "history"), doc, new()).Material;
            var right = ResolveB1(new("b1", entry.Version, "", "history"), doc, new()).Material;
            if (left == null || right == null) continue;
            best = (left, right);
            bestScore = score;
        }
        return best;
    }

    private bool B1ReadOnlyMaterialAllowed(B1Material material)
        => IsMentionTextAllowed(material.Text + " " + material.Scope + " " + material.Conditions)
            && !SuppressedTextMatches(material.Conditions);

    internal B1Packet CaptureB1ReadOnly(string requestId, string query, IEnumerable<MemoryTurn> footprint, BridgeConfig config, bool includeHistoricalProposals = true, B1ReadQueryPurpose readQueryPurpose = B1ReadQueryPurpose.HistoricalQuery, SemanticRecallResult? semantic = null)
    {
        lock (_experienceLock)
        {
            using var timing = PreparationTiming.Measure("b1.capture_read_only");
            using var context = BeginB1ReadOnlyContext(query, config);
            return CaptureB1View(requestId, "", semantic, query, footprint, proactiveReadOnly: true, config: config, includeHistoricalProposals: includeHistoricalProposals, readQueryPurpose: readQueryPurpose);
        }
    }

    private bool B1ReadOnlyCorrectionStillMatches(B1Material material)
    {
        string root = material.ReadOnlyCorrectionRoot;
        if (root.Length == 0) return material.DependencyRole is not ("later_user_correction" or "later_user_wording_candidate");
        if (material.Ref.Kind != "utterance" || !B1CorrectingUtterances(root).Contains(material.Ref.Version)) return false;
        bool recorded = _autonomous.Any(c => c.RequestKind == "correct" && IsAuthoritativeStoredCorrection(c)
            && c.SourceEventId == material.Ref.Version && c.SourceEventIds.Contains(root) && IsActiveLifecycle(c));
        bool exact = recorded || IsExactReadCorrection(root, material.Ref.Version);
        // Recheck the exact rendered relation, including possible-to-literal or
        // reported-to-literal changes. An unrelated root cannot substitute for it.
        return material.Relation == (recorded ? "user_reported_source_correction"
                : exact ? "literal_full_source_correction" : "possible_later_wording_unbound")
            && material.Target == (exact ? "utterance:" + root : "")
            && material.DependencyRole == (exact ? "later_user_correction" : "later_user_wording_candidate");
    }

    // Only rendered identities are new read dependencies. Ordinary host inputs
    // are not silently made a blanket B gate; inherited B dependencies continue
    // to be resolved by ResolveB1 without changing their withdrawal policy.
    internal bool B1ReadOnlyPacketPermitted(B1Packet packet, string query, BridgeConfig config, B1ReadQueryPurpose readQueryPurpose = B1ReadQueryPurpose.HistoricalQuery)
    {
        lock (_experienceLock)
        {
            using var context = BeginB1ReadOnlyContext(query, config);
            BeginB1Read();
            var doc = ReadB1Storage(initializeMissing: false);
            if (doc == null || packet.Availability != "ready" || packet.ReadQueryPurpose != readQueryPurpose) return false;
            if (packet.SearchMode == "association_driven_b1_retrospective"
                && !ReflectionSpeechUnchanged(packet, doc)) return false;
            foreach (var material in packet.Materials)
            {
                if (material.Ref.Kind == "b1" && B1ManagementState(doc, material.Ref.Version)
                    is "suppressed" or "withdrawn" or "deleting" or "deleted") return false;
                var resolved = ResolveB1(material.Ref, doc, new());
                if (!resolved.Found || resolved.Material is not { } current || !B1ReadOnlyMaterialAllowed(current)
                    || current.VersionFingerprint != material.VersionFingerprint) return false;
                bool bodyMatches = current.Text == material.Text
                    || (material.Ref.Kind != "b1"
                        && material.SuppliedRanges is { Count: 1 } sr
                        && sr[0].TextBasis == "episode_window_utf16"
                        && sr[0].TotalChars == current.Text.Length
                        && sr[0].Offset >= 0 && sr[0].Chars == material.Text.Length
                        && sr[0].Offset <= current.Text.Length - sr[0].Chars
                        && string.CompareOrdinal(current.Text, sr[0].Offset, material.Text, 0, sr[0].Chars) == 0);
                if (!bodyMatches || current.InputSource != material.InputSource || current.Scope != material.Scope || current.At != material.At
                    || current.Origin != material.Origin || current.State != material.State
                    || current.Nature != material.Nature || current.Conditions != material.Conditions
                    || current.AnchorStatus != material.AnchorStatus) return false;
                if (material.Ref.Kind == "b1" && (current.Relation != material.Relation || current.Target != material.Target
                    || current.LogicalId != material.LogicalId || current.Revision != material.Revision)) return false;
                if (!B1ReadOnlyCorrectionStillMatches(material)) return false;
            }
            return B1DisplayFootprint(packet).All(r => ResolveB1(r with { Purpose = "permission" }, doc, new()).Found);
        }
    }

    internal bool B1PacketPermitted(B1Packet packet, string query)
    {
        lock (_experienceLock)
        {
            using var isolated = IsolatePlayerDirectedReadPoliciesIfDifferentQuery(query);
            using var mention = BeginMentionRequest(query);
            BeginB1Read();
            var doc = LoadB1();
            return doc != null && RejoinedB1Current(doc, packet)
                && packet.Materials.All(m => ResolveB1(m.Ref with { Purpose = "permission" }, doc, new(), needMaterial: false).Found)
                && packet.Footprint.Concat(B1DisplayFootprint(packet)).All(r => ResolveB1(r with { Purpose = "permission" }, doc, new(), needMaterial: false).Found);
        }
    }

    internal B1Commit CommitB1(DialogueRequest request, ApiResult result, Func<bool> isOwner)
        => request.WithB1Ownership(() =>
        {
            if (!isOwner()) { request.DisableB1("owner_lost_before_commit"); return new(false, "owner_lost"); }
            if (!request.B1CanWrite) { request.DisableB1("disabled_before_commit"); return new(false, "b1_disabled"); }
            lock (_experienceLock)
            {
                using var mention = BeginMentionRequest(result.SourceUserText);
                using var native = BeginNativeDialogueRequest(result.SourceUserText, true, request.B1ReadConfig);
                BeginB1Read();
                try
                {
                    Directory.CreateDirectory(_root);
                    using var fileLock = new FileStream(B1Path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    var doc = LoadB1(true);
                    if (doc == null) return new(false, "store_" + B1StorageStatus);
                    string step = request.Id + "/b1";
                    var prior = doc.Receipts.FirstOrDefault(r => r.StepId == step);
                    if (prior != null)
                    {
                        TrySaveB1ReadIndex(request, result, prior.ResultVersion);
                        return new(true, "already_committed_" + prior.Outcome, prior.ResultVersion);
                    }
                    if ((result.SelectionSnapshot?.Generation ?? 0) != doc.ControlGeneration
                        || result.SelectionSnapshot != null && !ReferenceEquals(result.SelectionSnapshot.Store, this))
                        return new(false, "selection_generation_changed");
                    if (!request.B1CanWrite) { request.DisableB1("disabled_before_commit"); return new(false, "b1_disabled"); }
                    B1Packet? packet = request.B1Packet;
                    if (packet == null || packet.Availability != "ready" || packet.Id != step || packet.UserEventId != request.UserEventId)
                        return new(false, "packet_missing_or_unavailable");
                    if (!ReferenceEquals(result.DialogueRequest, request) || result.RequestId != request.Id || result.SourceUserEventId != request.UserEventId)
                        return new(false, "request_mismatch");
                    if (result.Error.Length > 0 || result.IsLocalFallback || result.Response.Outcome != "accepted") return new(false, "generation_failed");
                    B1Choice? readableChoice = result.B1;
                    if(readableChoice!=null && result.ReadableB1SentView is {} readable)
                    {
                        if(!ReferenceEquals(request.ReadableB1,readable)
                            || !readable.TryTranslate(packet,readableChoice,out readableChoice))
                            return new(false,"readable_reference_not_supplied_or_changed");
                    }
                    packet = B1CommitPacket(request, packet, doc);
                    if (packet == null) return new(false, "review_source_version_changed");
                    for(int at=0;at<packet.Footprint.Count;at++)
                    {
                        var reference=packet.Footprint[at];
                        var resolved=ResolveB1(reference with { Purpose="permission" },doc,new());
                        if(resolved.Found)continue;
                        string alias=request.B1Packet!.ShortRefs.FirstOrDefault(p=>p.Value.Key==reference.Key).Key??("fp"+(at+1));
                        request.B1FirstFailure=new("commit_footprint",alias,reference.Kind,resolved.Reason,request.Id,
                            request.B1CaptureReadContext,NativeReadDiagnostic(),result.B1ChoiceProvided,result.B1!=null);
                        NativeEventLog.Trace("b1.first_failure","mod","system","B1 source check rejected",
                            JsonSerializer.Serialize(request.B1FirstFailure));
                        return new(false,"footprint_permission_changed");
                    }
                    B1Choice? choice = readableChoice;
                    string version = "";
                    B1Entry? entry = null;
                    if (choice != null)
                    {
                        // Withdrawing a supplied judgment revokes this pending
                        // retention execution, even if its action now omits all
                        // declared premises. Historical discussion remains readable.
                        if (packet.Materials.Any(m => m.Ref.Kind == "b1"
                            && B1ManagementState(doc, m.Ref.Version) is "suppressed" or "withdrawn" or "deleting" or "deleted"))
                            return new(false, "supplied_judgment_withdrawn");
                        // Adapt legacy protocols before qualification. In v2+, nature is the
                        // public question identity; the legacy kind is redundant.
                        string normalizedNature = choice.Nature?.Trim().ToLowerInvariant() ?? "";
                        string normalizedKind = choice.ProtocolVersion >= 2
                            ? normalizedNature == "question" ? "question" : "observation"
                            : choice.Kind?.Trim().ToLowerInvariant() ?? "";
                        if (choice.ProtocolVersion is not (1 or 2 or 3) || choice.Text == null || choice.Scope == null
                            || choice.Sources == null || choice.Target == null || choice.Relation == null
                            || choice.Text.Trim().Length < 1 || choice.Text.Trim().Length > B1Continuity.MaxResultChars
                            || choice.Scope.Trim().Length < 1 || choice.Scope.Trim().Length > B1Continuity.MaxScopeChars
                            || normalizedKind is not ("observation" or "question") || choice.Sources.Length > B1Continuity.MaxSourceReferences
                            || choice.Relation is not ("" or "compare" or "qualify" or "revises")
                            || normalizedNature is not ("unspecified" or "reported" or "inference" or "hypothesis" or "question")
                            || choice.Conditions == null || choice.Conditions.Length > B1Continuity.MaxConditionsChars)
                            return new(false, "invalid_choice");
                        if (choice.ProtocolVersion == 3 && choice.About == null)
                            return new(false, "missing_about");
                        if (choice.About != null && (choice.About.Length > B1Continuity.MaxAboutReferences
                            || choice.About.Any(k => string.IsNullOrWhiteSpace(k) || k != k.Trim())))
                            return new(false, "invalid_about_reference");
                        // Optional model data never reaches Dictionary lookup as
                        // null/blank. Duplicate exact refs are normalized below;
                        // unknown and foreign-request refs remain unsupplied.
                        if (choice.Sources.Length == 1 && choice.Sources[0] == B1Continuity.B1ShorthandCurrentInputToken)
                        {
                            string? curShort = packet.ShortRefs.FirstOrDefault(p => p.Value.Key == "utterance:" + request.UserEventId).Key;
                            choice = new B1Choice
                            {
                                ProtocolVersion = choice.ProtocolVersion, Text = choice.Text ?? "", Scope = choice.Scope ?? "", Kind = choice.Kind ?? "",
                                Sources = !string.IsNullOrEmpty(curShort) ? new[] { curShort } : Array.Empty<string>(),
                                About = choice.About, Target = choice.Target ?? "", Relation = choice.Relation ?? "", Nature = choice.Nature ?? "", Conditions = choice.Conditions ?? ""
                            };
                        }
                        if (choice.Sources.Any(k => string.IsNullOrWhiteSpace(k) || k != k.Trim()))
                            return new(false, "invalid_source_reference");
                        string? Map(string key)
                        {
                            if (string.IsNullOrWhiteSpace(key)) return null;
                            if (choice.ProtocolVersion == 1) return key;
                            return packet.ShortRefs.TryGetValue(key, out var actual)
                                && packet.Materials.Any(m => m.Ref == actual) ? actual.Key
                                : B1ReviewSourceKey(request, packet, key);
                        }
                        var mapped = choice.Sources.Select(Map).ToArray();
                        if (mapped.Any(k => k == null)) return new(false, "source_not_supplied");
                        var keys = mapped.Cast<string>().Distinct().ToList();
                        if (choice.ProtocolVersion == 1 && !keys.Contains("utterance:" + request.UserEventId))
                            return new(false, "current_input_required");
                        // About is model-declared object selection, not evidence
                        // and not a semantic truth certificate. Missing old fields
                        // retain compatibility qualification; no anchors are invented.
                        var objectAnchors = new List<B1Ref>();
                        string anchorStatus;
                        if (choice.About != null)
                        {
                            foreach (string about in choice.About.Distinct())
                            {
                                string? objectKey = Map(about);
                                var material = packet.Materials.FirstOrDefault(m => m.Ref.Key == objectKey);
                                if (material == null) return new(false, "about_not_supplied");
                                var now = ResolveB1(material.Ref, doc, new());
                                if (!now.Found || now.Material!.VersionFingerprint != material.VersionFingerprint)
                                    return new(false, "object_version_changed");
                                objectAnchors.Add(material.Ref);
                            }
                            anchorStatus = objectAnchors.Count == 0 ? "unbound_limited"
                                : objectAnchors.All(r => r.Key == "utterance:" + request.UserEventId
                                    || packet.Materials.Any(m => m.Ref.Key == r.Key && m.DependencyRole == "trigger"))
                                    ? "turn_only" : "model_declared_object_binding_not_semantically_verified";
                            if (objectAnchors.Count == 0 && normalizedNature == "reported")
                                return new(false, "unbound_reported_not_allowed");
                        }
                        else anchorStatus = keys.Count > 0 && keys.All(k => k == "utterance:" + request.UserEventId)
                            ? "legacy_turn_only" : "legacy_declared_only";
                        string targetKey = choice.Target.Length == 0 ? "" : Map(choice.Target) ?? "!unmapped";
                        if (choice.Relation.Length == 0 != (targetKey.Length == 0)) return new(false, "relation_target_required");
                        if (targetKey.Length > 0)
                        {
                            if (!targetKey.StartsWith("b1:", StringComparison.Ordinal)
                                || !packet.Materials.Any(m => m.Ref.Key == targetKey && m.Ref.Kind == "b1"))
                                return new(false, "target_not_supplied");
                            if (!keys.Contains(targetKey)) keys.Add(targetKey);
                            if (choice.About == null) anchorStatus = "legacy_declared_only";
                        }
                        if (keys.Count == 0 && objectAnchors.Count == 0 && normalizedKind != "question"
                            && normalizedNature != "hypothesis" && choice.About == null)
                            return new(false, "source_required");
                        var sources = new List<B1Ref>();
                        foreach (string key in keys)
                        {
                            B1Material? supplied = packet.Materials.FirstOrDefault(m => m.Ref.Key == key);
                            if (supplied == null) return new(false, "source_not_supplied");
                            var now = ResolveB1(supplied.Ref, doc, new());
                            if (!now.Found || now.Material!.VersionFingerprint != supplied.VersionFingerprint)
                                return new(false, "semantic_version_changed");
                            sources.Add(key == targetKey && choice.Relation == "revises" ? supplied.Ref with { Purpose = "history" } : supplied.Ref);
                        }
                        B1Entry? target = targetKey.Length == 0 ? null : doc.Entries.FirstOrDefault(e => "b1:" + e.Version == targetKey);
                        bool revision = choice.Relation == "revises";
                        if (revision && (target == null || doc.Current.GetValueOrDefault(target.LogicalId) != target.Version))
                            return new(false, "target_version_conflict");
                        if (revision) objectAnchors = objectAnchors.Select(r => r.Key == targetKey
                            ? r with { Purpose = "history" } : r).ToList();
                        version = Guid.NewGuid().ToString("N");
                        entry = new() { Version = version, LogicalId = revision ? target!.LogicalId : version,
                            Revision = revision ? NextB1FamilyRevision(doc, target!.LogicalId) : 1, Text = choice.Text.Trim(), Scope = choice.Scope.Trim(), Kind = normalizedKind,
                            Relation = choice.Relation, Target = targetKey, StepId = step, AttemptId = result.Response.AttemptId, At = DateTimeOffset.UtcNow,
                            GeneratedBy = "main_reply", Selection = "explicit_retain", Nature = normalizedNature, Conditions = choice.Conditions.Trim(),
                            ObjectAnchors = objectAnchors, AnchorStatus = anchorStatus,
                            Sources = sources, Packet = packet };
                    }
                    var next = new B1Document { Entries = entry == null ? doc.Entries : doc.Entries.Append(entry).ToList(),
                        Receipts = doc.Receipts.ToList(), Current = entry == null ? doc.Current : new(doc.Current, StringComparer.Ordinal),
                        Deliveries = doc.Deliveries };
                    CopyB1State(doc, next);
                    if (entry != null) next.Current[entry.LogicalId] = entry.Version;
                    string outcome = entry == null ? result.B1ChoiceProvided ? "no_retention" : "no_choice" : "retained";
                    next.Receipts.Add(new(step, version, outcome, result.Response.AttemptId, request.HttpAttempts, DateTimeOffset.UtcNow));
                    // Recheck the live feature and owner at the actual transaction boundary.
                    if (!request.B1CanWrite || !isOwner())
                    { request.DisableB1("disabled_or_owner_lost_before_save"); return new(false, "b1_disabled_or_owner_lost"); }
                    if (!SaveB1(next)) return new(false, "save_failed_or_uncertain");
                    TrySaveB1ReadIndex(request, result, version);
                    return new(true, outcome, version);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(false, "store_busy_or_io"); }
            }
        });

    internal void RecordB1Delivery(ApiResult result, MemoryTurn? turn = null, int startChar = 0, string outcome = "shown")
    {
        var request = result.DialogueRequest;
        if (turn != null) RememberB1ShownDiscovery(result, turn);
        if (request == null || !request.HasB1AuditPacket(request.Id + "/b1")) return;
        lock (_experienceLock)
        {
            try
            {
                using var fileLock = new FileStream(B1Path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var doc = LoadB1(true);
                string step = request.Id + "/b1";
                if (doc == null || !doc.Receipts.Any(r => r.StepId == step && r.ResultVersion.Length > 0)) return;
                var entry = doc.Entries.FirstOrDefault(e => e.StepId == step);
                if (entry == null) return;
                using var mention = BeginMentionRequest(result.SourceUserText);
                BeginB1Read();
                if (!ResolveB1(new("b1", entry.Version, "", "permission"), doc, new()).Found) return;
                string id = turn?.EventId ?? result.RequestId + ":terminal";
                if (doc.Deliveries.Any(d => d.StepId == step && d.EventId == id)) return;
                var next = new B1Document { Entries = doc.Entries, Current = doc.Current, Receipts = doc.Receipts, Deliveries = doc.Deliveries.ToList() };
                CopyB1State(doc, next);
                next.Deliveries.Add(new(step, result.RequestId, id, startChar, turn?.Text ?? "", outcome, DateTimeOffset.UtcNow));
                SaveB1(next);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { B1StorageStatus = "delivery_unknown"; }
        }
    }

    private bool PurgeB1Sources(HashSet<string> ids)
    {
        bool RemoveTemps()
        {
            try { foreach (var path in Directory.EnumerateFiles(_root, B1File + ".tmp-*")) File.Delete(path); return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
        if (!File.Exists(B1Path) && !File.Exists(Path.Combine(_root, B1DatabaseFile))) return RemoveTemps();
        try
        {
            using var fileLock = new FileStream(B1Path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var doc = LoadB1(true);
            if (doc == null) return false;
            var removed = new HashSet<string>(ids, StringComparer.Ordinal);
            bool changed;
            do
            {
                changed = false;
                foreach (var entry in doc.Entries.Where(e => e.Sources.Concat(e.Packet.Footprint).Concat(B1DisplayFootprint(e.Packet)).Any(r => removed.Contains(r.Version))))
                    changed |= removed.Add(entry.Version);
            } while (changed);
            var steps = doc.Entries.Where(e => removed.Contains(e.Version)).Select(e => e.StepId).ToHashSet(StringComparer.Ordinal);
            // Return the affected B1 version closure, including a prior
            // incomplete purge, so parked reflections can be removed too.
            ids.UnionWith(removed);
            ids.UnionWith(doc.DeletedVersions);
            var stopped = new B1Document { Entries = doc.Entries, Current = doc.Current, Receipts = doc.Receipts, Deliveries = doc.Deliveries };
            CopyB1State(doc, stopped);
            foreach (var entry in doc.Entries.Where(e => removed.Contains(e.Version))) stopped.Management[entry.Version] = "deleting";
            if (!SaveB1(stopped)) return false;
            if (!PurgeB1ReflectionWork(removed) || !PurgeLegacyB1Versions(removed)) return false;
            PurgeB1ProactiveExposure(removed);
            var latest = LoadB1(true);
            if (latest == null) return false;
            var next = new B1Document { Entries = latest.Entries.Where(e => !removed.Contains(e.Version)).ToList(),
                Current = latest.Current.Where(kv => !removed.Contains(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value),
                Receipts = latest.Receipts.Select(r => steps.Contains(r.StepId) ? r with { Outcome = "source_deleted" } : r).ToList(),
                Deliveries = latest.Deliveries.Where(d => !steps.Contains(d.StepId) && !removed.Contains(d.EventId)).ToList() };
            CopyB1State(latest, next);
            foreach (var entry in latest.Entries.Where(e => removed.Contains(e.Version)))
            {
                next.Management[entry.Version] = "deleted";
                if (!next.DeletedVersions.Contains(entry.Version)) next.DeletedVersions.Add(entry.Version);
            }
            return SaveB1(next) && RemoveTemps();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
