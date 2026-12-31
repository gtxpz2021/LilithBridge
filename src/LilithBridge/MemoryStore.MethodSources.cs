namespace LilithBridge;

internal sealed partial class MemoryStore
{
    internal SessionReadMethodOwner ReadMethods { get; } = new();
    internal SessionReadMethodOwner SyncReadMethods(BridgeConfig config)
    {
        ReadMethods.Sync(string.Join("|",_sessionId,_root,DataPaths.Root(),config.DataDirectory),config.SessionReadMethodsEnabled);
        return ReadMethods;
    }
    // Resolver reuse does not open a B1 database for ordinary/history/review sources.
    // Only a genuinely supplied B1 identity needs its existing store resolver.
    private MethodSource? ResolveMethodSource(B1Ref reference, B1Document? doc)
    {
        if(reference.Kind=="recent_slot")
        {
            var matches=SceneRows(_events).Where(IsMethodRecentSlot).Where(t=>MethodRecentSlotId(t)==reference.Version).ToArray();
            if(matches.Length!=1)return null;
            var turn=matches[0];
            if(!IsDerivedMemoryVisible(turn)||!IsMentionAllowed(turn)||!IsNativeSupplyAllowed(turn)
                ||SuppressedTextMatches(turn.Text))return null;
            string hash=B1Hash(turn.Text);
            if(reference.Sha256.Length>0&&reference.Sha256!=hash)return null;
            return new("recent_slot",reference.Version,hash,SourceVersion("recent_slot",turn).Fingerprint,
                reference.Purpose,"current_recent_slot");
        }
        if(reference.Kind=="profile_slot")
        {
            var matches=_profile.Where(t=>t.Role==reference.Version).ToArray();
            if(matches.Length!=1)return null;
            var profile=matches[0];
            if(!IsDerivedMemoryVisible(profile)||!IsMentionAllowed(profile)||!IsNativeSupplyAllowed(profile)
                ||SuppressedTextMatches(profile.Text))return null;
            string hash=B1Hash(profile.Text);
            if(reference.Sha256.Length>0&&reference.Sha256!=hash)return null;
            return new("profile_slot",reference.Version,hash,SourceVersion("profile_slot",profile).Fingerprint,
                reference.Purpose,"current_profile_slot");
        }
        var result=ResolveB1(reference,doc??new B1Document(),new(StringComparer.Ordinal));
        if(!result.Found)return null;
        var m=result.Material!;
        if(reference.Kind=="b1" && doc!=null && B1ManagementState(doc,reference.Version) is "withdrawn" or "suppressed")return null;
        return new(reference.Kind,reference.Version,m.Ref.Sha256,m.VersionFingerprint,reference.Purpose,m.State);
    }
    private static bool IsMethodRecentSlot(MemoryTurn t)=>t.EventId.Length==0
        &&(t.Kind=="native.memory"||t.Kind.StartsWith("interaction.",StringComparison.OrdinalIgnoreCase));
    private static string MethodRecentSlotId(MemoryTurn t)=>B1Hash(System.Text.Json.JsonSerializer.Serialize(new{t.Kind,t.Role,t.Timestamp}));
    internal bool MethodSourcesPermitted(IEnumerable<MethodSource> sources,DialogueRequest request)
        =>MethodSourcesPermitted(sources,request.ReviewCurrentText,request.B1ReadConfig);
    // Catalog lifetime check only: this does not authorize or supply anything.
    // Reuse exact source resolution without the enclosing request's temporary
    // mention/native selection. Persistent suppression and version checks stay.
    internal bool MethodSourcesCurrent(IEnumerable<MethodSource> sources)
    {
        var dependencies=sources.Distinct().ToArray();
        if(dependencies.Length==0)return true;
        return WithNeutralMethodSourceView(()=>MethodSourceVersionsMatch(dependencies));
    }
    private T WithNeutralMethodSourceView<T>(Func<T> inspect)
    {
        lock(_experienceLock)
        {
            var mention=_mentionReadPolicy.Value;var native=_nativeDialoguePolicy.Value;
            var turns=_b1ReadTurns;var borrowed=_b1BorrowedArchive;var permission=_b1Permission;
            var corrections=_readSourceCorrections;
            bool session=_b1ReadSession,built=_b1ReadSessionBuilt;
            var document=_b1MemoDocument;var resolved=_b1ResolutionMemo.ToArray();
            var entries=_b1IndexedEntries;var index=_b1Index;var search=_b1SearchIndex;var meaning=_b1MeaningSearchIndex;
            var sourceSearch=_b1SourceSearchIndex;var discovery=_b1DiscoveryIndex;
            _mentionReadPolicy.Value=null;_nativeDialoguePolicy.Value=null;
            // The lifetime probe has its own resolver view even if called in
            // an existing B1 read session. Never reuse or publish its memo.
            _b1ReadSession=false;
            // A boolean hit under one read policy cannot authorize the other.
            _b1FoundMemo.Clear();
            try{return inspect();}
            finally
            {
                _mentionReadPolicy.Value=mention;_nativeDialoguePolicy.Value=native;
                _b1ReadTurns=turns;_b1BorrowedArchive=borrowed;_b1Permission=permission;
                _readSourceCorrections=corrections;
                _b1ReadSession=session;_b1ReadSessionBuilt=built;_b1MemoDocument=document;
                _b1FoundMemo.Clear();
                _b1ResolutionMemo.Clear();foreach(var item in resolved)_b1ResolutionMemo.Add(item.Key,item.Value);
                _b1IndexedEntries=entries;_b1Index=index;_b1SearchIndex=search;_b1MeaningSearchIndex=meaning;
                _b1SourceSearchIndex=sourceSearch;_b1DiscoveryIndex=discovery;
            }
        }
    }
    // Failure of exact resolution is not proof that a retained result died.
    // Only explicit tombstones or a unique object's actual version can prove it.
    internal SourceContinuity CheckMethodSourceContinuity(IEnumerable<MethodSource> sources)
        => InspectMethodSourceContinuity(sources, null);

    // A reflection needs both the aggregate and the leaves that actually
    // resolved. Record both in one neutral pass. Never reuse this resolver
    // for the second pass under the request's live mention/native policy.
    private SourceContinuity InspectMethodSourceContinuity(IEnumerable<MethodSource> sources, List<MethodSource>? same)
        => WithNeutralMethodSourceView(()=>
        {
            var result=SourceContinuity.Same;
            bool ready=false;
            B1Document? batchDocument=null;
            foreach(var source in sources.Distinct())
            {
                SourceContinuity next;
                try
                {
                    if(SuppressedExperienceIds().Contains(source.Id))next=SourceContinuity.KnownInvalid;
                    else
                    {
                        if (!ready || same == null)
                        {
                            BeginB1Read();
                            ready=true;
                        }
                        var doc=source.Kind=="b1" ? (same == null ? LoadB1() : batchDocument ??= LoadB1()) : null;
                        var now=source.Kind=="b1"&&doc==null?null
                            :ResolveMethodSource(new(source.Kind,source.Id,source.Hash,source.Purpose),doc);
                        next=now==source?SourceContinuity.Same:MethodSourceInvalidationFacts(source,doc);
                    }
                }
                catch { ready=false; batchDocument=null; next=SourceContinuity.Unknown; }
                if (next == SourceContinuity.Same) same?.Add(source);
                result=MergeContinuity(result,next);
            }
            return result;
        });
    private SourceContinuity MethodSourceInvalidationFacts(MethodSource source,B1Document? doc)
    {
        if(source.Kind=="b1")
        {
            if(doc==null)return SourceContinuity.Unknown;
            string management=B1ManagementState(doc,source.Id);
            if(management is "withdrawn" or "suppressed" or "deleting" or "deleted")return SourceContinuity.KnownInvalid;
            var entries=doc.Entries.Where(e=>e.Version==source.Id).ToArray();
            if(entries.Length!=1)return SourceContinuity.Unknown;
            var entry=entries[0];
            if(SuppressedTextMatches(entry.Text)||B1Hash(entry.Text)!=source.Hash)return SourceContinuity.KnownInvalid;
            string? head=doc.Current.GetValueOrDefault(entry.LogicalId);
            if(source.Purpose=="current")
            {
                if(string.IsNullOrEmpty(head))return SourceContinuity.Unknown;
                if(head!=source.Id)return SourceContinuity.KnownInvalid;
            }
            string fingerprint=B1Hash(System.Text.Json.JsonSerializer.Serialize(entry)+"|management="+management
                +(source.Purpose=="current"?"|"+head:""));
            return fingerprint!=source.Fingerprint?SourceContinuity.KnownInvalid:SourceContinuity.Unknown;
        }
        var candidates=source.Kind switch
        {
            "profile_slot"=>_profile.Where(t=>t.Role==source.Id),
            "recent_slot"=>SceneRows(_events).Where(IsMethodRecentSlot).Where(t=>MethodRecentSlotId(t)==source.Id),
            _=>ReadExperiences(true,false).Concat(_reflectionNotes).Concat(_reflectionLessons)
                .Concat(_relationshipReadings).Concat(_dreams).Concat(_autonomous).Concat(_profile).Concat(_summaries)
                .Concat(SceneRows(_native)).Concat(SceneRows(_events)).Where(t=>t.EventId==source.Id&&B1Kind(t)==source.Kind)
        };
        var matches=candidates.ToArray();
        if(matches.Length!=1||matches[0].SchemaVersion!=1)return SourceContinuity.Unknown;
        var turn=matches[0];
        if(HasReviewRetractionFact(turn))return SourceContinuity.KnownInvalid;
        return B1Hash(turn.Text)!=source.Hash||SourceVersion(source.Kind,turn).Fingerprint!=source.Fingerprint
            ?SourceContinuity.KnownInvalid:SourceContinuity.Unknown;
    }
    internal bool MethodSourcesPermitted(IEnumerable<MethodSource> sources,string query,BridgeConfig? config)
    {
        // Public checkpoints already hold frozen source arrays. Look for a
        // known missing leaf before allocating a set for an entire long list.
        // Streams that could observe live state are still materialized once.
        var dependencies = sources as MethodSource[] ?? sources.Distinct().ToArray();
        if(dependencies.Length==0)return true;
        lock(_experienceLock)
        {
            var validation=CurrentSourceValidation;
            // Public-expression closure checks use the same empty-query source
            // policy. Reuse exact leaves within that synchronous operation;
            // an interactive query can have time-relative native recall rules.
            bool reuse=validation!=null&&query.Length==0&&_nativeDialoguePolicy.Value?.Authorization==null;
            MethodReadBatch? batch=null;
            if(reuse)
            {
                // Hoist the policy/config comparison out of the leaf loop.
                var key=new MethodReadKey(config,config?.ConversationMaxMessages??0,
                    config?.HistoryGroupReplies??false,config?.HistoryWindowInMessages??false,
                    _mentionReadPolicy.Value,_nativeDialoguePolicy.Value,ContextMutationStamp);
                if (!validation!.MethodReads.TryGetValue(key,out batch))
                    validation.MethodReads.Add(key,batch=new());
                List<MethodSource>? remaining = null;
                foreach (var source in dependencies)
                    if (!batch.Leaves.TryGetValue(source,out bool allowed))
                        (remaining ??= new()).Add(source);
                    else if (!allowed) return false;
                if (remaining == null) return true;
                dependencies = remaining.Distinct().ToArray();
            }
            else if (ReferenceEquals(dependencies, sources)) dependencies = dependencies.Distinct().ToArray();
            long revision=validation?.Revision??0;
            // The outer lock fixes history and the current native block for
            // this synchronous validation. Empty searches never use timed recall.
            // Never replace an existing enclosing policy or let this escape.
            bool shareNative=batch!=null && _mentionReadPolicy.Value!=null && _nativeDialoguePolicy.Value==null;
            using var mention=BeginMentionRequest(query,true);
            using var native=shareNative && batch!.EmptyNative is {} prior
                ? RestoreEmptyNative(prior) : BeginNativeDialogueRequest(query,true,config);
            if (shareNative) batch!.EmptyNative=_nativeDialoguePolicy.Value;
            // Adjacent checkpoints often have the very same large source list.
            // One withdrawn leaf near its end should not force all earlier leaves
            // through the resolver again for every revision. A missing database
            // or exception never populates a result. No generated DAG denials
            // (which can depend on the recursion path) are memoized here.
            void Observe(MethodSource source, bool allowed)
            {
                if(validation!.Revision==revision) batch!.Leaves[source]=allowed;
            }
            return MethodSourceVersionsMatch(dependencies,reuse ? Observe : null,batch);
        }
    }
    private IDisposable RestoreEmptyNative(NativeDialoguePolicy policy)
    {
        var previous=_nativeDialoguePolicy.Value;
        _nativeDialoguePolicy.Value=policy;
        return new MentionScope(()=>_nativeDialoguePolicy.Value=previous);
    }
    // Shared material gate. Consumers keep their own owner/operation lifecycle.
    // use starts/accepts synchronously; no network task is awaited under this lock.
    internal bool TryUseReviewSources(IEnumerable<MethodSource> derived,IReadOnlyList<MemoryTurn> records,
        string suppliedText,string query,BridgeConfig config,Func<bool> use)
    {
        lock(_experienceLock)
        {
            var mention=_mentionReadPolicy.Value;var native=_nativeDialoguePolicy.Value;
            _mentionReadPolicy.Value=null;_nativeDialoguePolicy.Value=null;
            try
            {
                using var mentionScope=BeginMentionRequest(query,true);
                using var nativeScope=BeginNativeDialogueRequest(query,true,config);
                if(!MethodSourceVersionsMatch(derived)||!ReviewRecordsStillPermitted(records)
                    ||!IsMentionTextAllowed(suppliedText)||SuppressedTextMatches(suppliedText))return false;
                return use();
            }
            finally{_mentionReadPolicy.Value=mention;_nativeDialoguePolicy.Value=native;}
        }
    }
    // Caller holds _experienceLock and selects the appropriate policy scope.
    private bool MethodSourceVersionsMatch(IEnumerable<MethodSource> dependencies, Action<MethodSource,bool>? observe = null,
        MethodReadBatch? batch = null)
    {
        using var validation=BeginSourceValidation();
        using var borrowed=BeginBorrowedB1BooleanRead();
        // Consecutive drafts add few new leaves. Build their in-memory
        // indexes once per locked, policy-matched synchronous batch. Each
        // call still starts with empty resolver memos and checks storage
        // only when a B1 entry is actually needed.
        if (batch?.Basis is {} basis && basis.MutationStamp == ContextMutationStamp)
            RestoreB1Basis(basis);
        else
        {
            BeginB1Read(borrowArchive:true);
            if (batch != null) batch.Basis = CaptureB1Basis(null);
        }
        B1Document? doc=null;
        B1Document? placeholder=null;
        foreach(var s in dependencies)
        {
            if(s.Kind=="b1" && (doc??=LoadB1())==null)return false;
            var reference=new B1Ref(s.Kind,s.Id,s.Hash,s.Purpose);
            bool same;
            if(observe!=null && s.Kind=="utterance" && s.Purpose is "permission" or "history")
            {
                // A version check consumes no formatted prose, display labels
                // or natural-memory context. Keep the complete permission walk,
                // exact digest, provenance, and current-vs-historical distinction.
                same=ResolveB1(reference,doc??(placeholder??=new()),new(StringComparer.Ordinal),needMaterial:false).Found
                    && B1Turn(s.Kind,s.Id) is {} turn && B1SourceTextHash(turn.Text)==s.Hash
                    && (B1TurnIsCurrent(turn)?"current":"historical")==s.State
                    && B1SourceFingerprint(s.Kind,turn)==s.Fingerprint;
            }
            else same=ResolveMethodSource(reference,doc)==s;
            observe?.Invoke(s,same);
            if(!same)return false;
        }
        return true;
    }
    internal MethodSource[]? CaptureMethodSources(DialogueRequest request,out string error,
        IReadOnlyList<MemoryTurn>? expressionBase = null, bool expressionTracked = false, bool allowGeneratedDerivation = false)
    {
        error="source_tracking_unavailable";
        if(!(expressionBase == null ? request.MethodBaseTrackingAvailable : expressionTracked) || request.Frame is {DataUrl.Length:>0}
            ||request.ReviewPriorThoughtSupplied || request.ReviewDerivationUntracked&&!(expressionBase!=null&&allowGeneratedDerivation) || request.MethodProtocolUntracked)return null;
        error="source_identity_unresolvable";
        lock(_experienceLock)
        {
            using var mention=BeginMentionRequest(request.ReviewCurrentText,true);
            using var native=BeginNativeDialogueRequest(request.ReviewCurrentText,true,request.B1ReadConfig);
            // Only detached identities leave this synchronous capture. Reuse the
            // archive rows' pure digests, never their read permissions. The old
            // detached view excludes empty ids. Keep it for legacy archives and
            // for callers already inside a read session.
            bool borrow=!_b1ReadSession && !GetExperienceValidationView().ContainsId("");
            using var validation=borrow?BeginSourceValidation():null;
            using var borrowed=borrow?BeginBorrowedB1BooleanRead():null;
            BeginB1Read(borrowArchive:borrow);B1Document? doc=null;var sources=new List<MethodSource>();
            var seen=new HashSet<MethodSource>();
            var input=B1Turn("utterance",request.UserEventId);
            if(input==null||input.Role!="user"||input.Origin!="user"||input.DeliveryState!="received"
                ||input.Text!=request.ReviewCurrentText){error="current_user_source_unavailable";return null;}
            // Capture only the identity here. As in reflection capture,
            // ordinary permission leaves need no display labels or prose.
            var beforeB1 = new B1Document();
            MethodSource? ReadSource(B1Ref r)
            {
                if (r.Kind!="utterance" || r.Purpose!="permission" || _nativeDialoguePolicy.Value?.Authorization!=null)
                    return ResolveMethodSource(r,doc);
                if (!ResolveB1(r,doc??beforeB1,new(),needMaterial:false).Found
                    || B1Turn(r.Kind,r.Version) is not {} t) return null;
                return new(r.Kind,r.Version,B1SourceTextHash(t.Text),B1SourceFingerprint(r.Kind,t),
                    r.Purpose,B1TurnIsCurrent(t)?"current":"historical");
            }
            bool Add(B1Ref reference,string fingerprint="",string state="")
            {
                if(reference.Kind=="b1" && (doc??=LoadB1())==null)return false;
                var s=ReadSource(reference);
                if(s==null || fingerprint.Length>0 && s.Fingerprint!=fingerprint || state.Length>0 && s?.State!=state)return false;
                if(!seen.Add(s))return true;
                sources.Add(s);
                if(reference.Kind=="b1")
                {
                    var e=FindB1(doc!,reference.Version)!;
                    foreach(var r in e.Sources.Concat(e.ObjectAnchors).Concat(B1EntryPermissionFootprint(e)).Concat(B1DisplayFootprint(e.Packet)))
                        if(!Add(r with{Purpose="permission"}))return false;
                }
                return true;
            }
            foreach(var t in (expressionBase ?? request.MethodBaseSources).Append(input).Concat(request.ReviewSourceRecords.Values))
            {
                if(t.Kind=="profile")
                {
                    if(string.IsNullOrWhiteSpace(t.Role)||!Add(new("profile_slot",t.Role,B1Hash(t.Text),"permission"),
                        SourceVersion("profile_slot",t).Fingerprint))return null;
                    continue;
                }
                if(IsMethodRecentSlot(t))
                {
                    if(!Add(new("recent_slot",MethodRecentSlotId(t),B1Hash(t.Text),"permission"),
                        SourceVersion("recent_slot",t).Fingerprint))return null;
                    continue;
                }
                string kind=B1Kind(t);
                if(!Add(new(kind,t.EventId,B1Hash(t.Text),"permission"),SourceVersion(kind,t).Fingerprint))return null;
            }
            // Permission footprint may be conservative. It is not a declaration
            // that the full bodies of those records were shown to the model.
            if(request.PendingPayloadIncludesB1 && request.B1Packet is { } packet)
            {
                foreach(var m in packet.Materials)
                    if(!Add(m.Ref,m.VersionFingerprint,m.State))return null;
                foreach(var r in packet.Footprint.Concat(B1DisplayFootprint(packet)))
                    if(!Add(r with{Purpose="permission"}))return null;
            }
            foreach(var s in request.MethodProtocolSources.Concat(request.ReviewDerivedMethodSources))
                if(!Add(new(s.Kind,s.Id,s.Hash,s.Purpose),s.Fingerprint,s.State))return null;
            error="";return sources.ToArray();
        }
    }
}
