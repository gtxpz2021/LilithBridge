namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Synchronous read operation only. Never survives a Tick, await, or use
    // callback. Each top-level operation re-reads generated bodies/metadata;
    // exact unchanged file bytes may reuse their immutable parsed projection.
    [ThreadStatic] private static SourceValidationState? _sourceValidation;

    private sealed record RawDigest(string Value);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, RawDigest> _sourceTextDigests = new();

    private sealed class SourceValidationState
    {
        internal readonly MemoryStore Owner;
        internal readonly Dictionary<string, GeneratedReplySnapshot?> Loaded = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, MethodSource[]> SourceLists = new(StringComparer.Ordinal);
        internal readonly Dictionary<GeneratedQualificationKey, GeneratedQualificationMemo> Qualified = new();
        internal readonly Dictionary<MethodReadKey, MethodReadBatch> MethodReads = new();
        internal readonly List<GeneratedQualificationFrame> Frames = new();
        // Only set when a single archive lookup has two different readers of
        // the same disk snapshot. Each still resolves its own source policy.
        internal GeneratedReplySnapshot[]? CompleteScan;
        internal HashSet<string>? Denied;
        // Only the pure string comparison of the configured path to this
        // store's root. Never memoize the result of storage policy checks.
        internal string? MatchingDataDirectory, MatchingRoot;
        internal long Revision;
        internal SourceValidationState(MemoryStore owner) => Owner = owner;

        // Never cache availability or permissions here. This map is local to
        // one synchronous read and the exact entry list of its B1 snapshot.
        internal int VersionMapBuilds; // Cumulative for the lifetime of this synchronous validation.
        private List<B1Entry>? _entries;
        private Dictionary<string, B1Entry>? _versions;
        internal B1Entry? FindB1Version(B1Document doc, string id)
        {
            if (_versions == null || !ReferenceEquals(_entries, doc.Entries))
            {
                using var building = PreparationTiming.Measure("b1.validation_versions");
                _versions = doc.Entries.ToDictionary(e => e.Version, StringComparer.Ordinal);
                _entries = doc.Entries;
                VersionMapBuilds++;
            }
            return _versions.GetValueOrDefault(id);
        }
        internal void Clear()
        {
            Loaded.Clear(); SourceLists.Clear(); Qualified.Clear(); MethodReads.Clear();
            CompleteScan = null; Denied = null; MatchingDataDirectory = MatchingRoot = null; _entries = null; _versions = null; Revision++;
        }
    }
    private sealed record GeneratedQualificationKey(string Key, string Version, string Body,
        object? MentionPolicy, object? NativePolicy, BridgeConfig? Config, string DataRoot);
    private sealed record GeneratedQualificationMemo(GeneratedReplyQualification Result,
        DateTimeOffset? Deadline, int PublicDepth);
    // All callers here use the empty lookup query. A real player query or
    // a dynamic native grant always goes through its own unshared read.
    private readonly record struct MethodReadKey(BridgeConfig? Config, int Budget, bool Group, bool Window,
        MentionReadPolicy? Mention, NativeDialoguePolicy? Native, long Stamp);
    private sealed class MethodReadBatch
    {
        // A cheap bucket for very long permission lists. The entire immutable
        // record (including hash, revision, purpose and state) still has to match.
        private sealed class ById : IEqualityComparer<MethodSource>
        {
            public bool Equals(MethodSource? left, MethodSource? right) => left == right;
            public int GetHashCode(MethodSource item) => item.Id?.GetHashCode() ?? 0;
        }
        internal readonly Dictionary<MethodSource,bool> Leaves = new(new ById());
        internal NativeDialoguePolicy? EmptyNative;
        internal BorrowedB1ReadBasis? Basis;
    }
    private sealed class GeneratedQualificationFrame
    {
        internal readonly int BasePublicDepth;
        internal DateTimeOffset? Deadline;
        internal int PublicDepth;
        internal GeneratedQualificationFrame(int depth) => BasePublicDepth = depth;
    }

    private IDisposable BeginSourceValidation()
    {
        var previous = _sourceValidation;
        if (previous?.Owner == this) return new MentionScope(() => { });
        _sourceValidation = new(this);
        return new MentionScope(() => _sourceValidation = previous);
    }

    // Also called by history invalidation. A reentrant write must not leave a
    // result from before that write eligible for another use in this operation.
    private void InvalidateSourceValidation()
    {
        if (_sourceValidation?.Owner == this) _sourceValidation.Clear();
        NotifySourcePermissionMutation();
    }
    private SourceValidationState? CurrentSourceValidation => _sourceValidation?.Owner == this ? _sourceValidation : null;

    private bool UseAfterSourceValidation(Func<bool> use)
    {
        var validation=_sourceValidation;
        if(validation==null)return use();
        validation.Clear();
        _sourceValidation=null;
        try{return use();}
        finally
        {
            // A nested consumer's reads never populate its caller's memo.
            validation.Clear();
            _sourceValidation=validation;
        }
    }

    private void ObserveSourceDeadline(DateTimeOffset? deadline)
    {
        if (!deadline.HasValue || CurrentSourceValidation is not { } state) return;
        foreach (var frame in state.Frames)
            if (!frame.Deadline.HasValue || deadline.Value < frame.Deadline.Value) frame.Deadline = deadline;
    }
    private void ObserveSourceDepth(int absoluteDepth)
    {
        if (CurrentSourceValidation is not { } state) return;
        foreach (var frame in state.Frames)
            frame.PublicDepth = Math.Max(frame.PublicDepth, absoluteDepth - frame.BasePublicDepth);
    }

    private GeneratedReplySnapshot? LoadGeneratedForValidation(string key)
    {
        var state = CurrentSourceValidation;
        if (state != null && state.Loaded.TryGetValue(key, out var existing)) return existing;
        var loaded = LoadGeneratedCore(key);
        if (state != null) state.Loaded[key] = loaded;
        return loaded;
    }

    private GeneratedReplyQualification QualifyGeneratedReplyInScope(GeneratedReplySnapshot snapshot, GeneratedReplySnapshot? preloaded = null)
    {
        var state = CurrentSourceValidation!;
        var key = new GeneratedQualificationKey(snapshot.Key, snapshot.VersionFingerprint, snapshot.Body,
            _mentionReadPolicy.Value, _nativeDialoguePolicy.Value, ConfigStore.PublishedForInitialExperience, DataPaths.Root());
        // A live native authorization can have its own dynamic lifetime. Source
        // reads can be shared, but that permission is still evaluated per use.
        bool canMemo = _nativeDialoguePolicy.Value?.Authorization == null;
        if (canMemo && state.Qualified.TryGetValue(key, out var memo)
            && (!memo.Deadline.HasValue || DateTimeOffset.UtcNow < memo.Deadline.Value)
            && _publicExpressionReadStack.Count + memo.PublicDepth <= 16
            && !_publicExpressionReadStack.Contains(snapshot.Key))
        {
            ObserveSourceDeadline(memo.Deadline);
            ObserveSourceDepth(_publicExpressionReadStack.Count + memo.PublicDepth);
            return memo.Result;
        }
        long revision = state.Revision;
        var frame = new GeneratedQualificationFrame(_publicExpressionReadStack.Count);
        state.Frames.Add(frame);
        try
        {
            var result = QualifyGeneratedReplyCore(snapshot, preloaded);
            // Denials can depend on the current recursion path/depth. Only a
            // completed successful closure is reusable elsewhere in this DAG.
            if (canMemo && result.Permitted && revision == state.Revision)
                state.Qualified[key] = new(result, frame.Deadline, frame.PublicDepth);
            return result;
        }
        finally { state.Frames.RemoveAt(state.Frames.Count - 1); }
    }

    private bool GeneratedRepliesPermitted(IEnumerable<GeneratedReplySnapshot> sources, string query, BridgeConfig config)
    {
        if (!GeneratedConfigAllows(config)) return false;
        lock (_experienceLock)
        lock (_generatedRepliesLock)
        {
            using var isolated = IsolatePlayerDirectedReadPoliciesIfDifferentQuery(query);
            using var mention = BeginMentionRequest(query);
            using var validation = BeginSourceValidation();
            return sources.All(source => QualifyGeneratedReply(source).Permitted);
        }
    }
}
