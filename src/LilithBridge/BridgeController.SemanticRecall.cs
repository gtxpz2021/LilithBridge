using System.Diagnostics;
using System.Threading;

namespace LilithBridge;

internal sealed class SemanticMaterialException : Exception
{
    internal string Outcome { get; }
    internal SemanticMaterialException(string outcome):base(outcome)=>Outcome=outcome;
}

internal sealed partial class BridgeController
{
    // Optional wakeup only. The queue and all ownership checks stay authoritative.
    // Unity has its own frame pump and leaves this unset.
    internal Action? SemanticOwnerPosted { get; set; }
    private void NotifySemanticOwner()
    {
        try { SemanticOwnerPosted?.Invoke(); }
        catch (Exception) { } // The host still drains the queue on its normal clock.
    }
    private SemanticRecallWorker? _semanticWorker;
    private string _semanticWorkerKey="",_semanticLastStatus="";
    private bool _semanticDestroyed;
    private bool _semanticCreationAttempted;
    internal IContextEnvironment? SemanticEnvironmentForTests { get; set; }
    internal Action<DialogueRequest>? SemanticBoundaryHookForTests { get; set; }
    internal bool SemanticWorkerTestMode { get; set; }
    internal Func<string,string,SemanticRecallResult>? SemanticResultForIsolatedTests {get;set;}
    internal SemanticRecallWorker? SemanticWorkerForTests=>_semanticWorker;
    internal double LastSemanticOwnerMs { get; private set; }
    internal double LastRequestComposeMs { get; private set; }
    internal double LastSemanticSnapshotMs { get; private set; }

    private void TickSemanticRuntime()
    {
        if(_semanticDestroyed)return;
        _memory.SemanticExposureCooldownTurns=Math.Clamp(_config.SemanticExposureCooldownTurns,1,48);
        string key=string.Join("|",_memory.SemanticDataRoot,_config.SemanticPythonPath,_config.SemanticWorkerScript,_config.SemanticModelPath,_config.SemanticIndexDirectory);
        if(!_config.SemanticRecallEnabled||key!=_semanticWorkerKey)
        {
            if(_semanticWorker!=null){InterruptSharedActivity();CancelReflectionPreparation("semantic_configuration_changed");if(_activeDialogue?.SemanticMaterial!=null)CancelPendingDialogue();_semanticWorker.Dispose();_semanticWorker=null;_memory.SemanticDiscovery=null;_memory.SemanticIndexCurrent=null;}
            _semanticWorkerKey=key;
            _semanticCreationAttempted=false;
        }
        if(_config.SemanticRecallEnabled&&_semanticWorker==null&&!_semanticCreationAttempted)
        {
            _semanticCreationAttempted=true;
            try
            {
                IReadOnlyList<SemanticIndexRecord> snapshot;
                try{snapshot=_memory.CaptureSemanticIndexSnapshot();}
                catch(SemanticSnapshotUnavailableException)
                {
                    // Model prewarming is independent of source availability.
                    // Every real query captures again and must report failure;
                    // this empty warmup is never its completed source snapshot.
                    snapshot=Array.Empty<SemanticIndexRecord>();
                }
                _semanticWorker=new(_config,_memory.SemanticDataRoot,SemanticWorkerTestMode);
                _semanticWorker.Start(snapshot);_memory.SemanticDiscovery=_semanticWorker.DiscoverAsync;
                var installed = _semanticWorker;
                _memory.SemanticIndexCurrent = index => !_semanticDestroyed && _config.SemanticRecallEnabled
                    && ReferenceEquals(installed, _semanticWorker) && installed.Ready
                    && key == string.Join("|", _memory.SemanticDataRoot, _config.SemanticPythonPath, _config.SemanticWorkerScript, _config.SemanticModelPath, _config.SemanticIndexDirectory)
                    && index.StartsWith(installed.Epoch + ":", StringComparison.Ordinal);
            }
            catch(Exception error){_semanticLastStatus="unavailable:"+error.GetType().Name;}
        }
        string status=_semanticWorker?.Status??(_config.SemanticRecallEnabled?_semanticLastStatus:"disabled");
        if(status!=_semanticLastStatus){_semanticLastStatus=status;NativeEventLog.Trace("semantic.state","mod","system","local semantic worker state",status);}
    }
    private void StopSemanticRuntime()
    {InterruptSharedActivity();CancelReflectionPreparation("shutdown");_semanticDestroyed=true;_memory.SemanticDiscovery=null;_memory.SemanticIndexCurrent=null;_memory.ReadMethods.Sync("",false);_semanticWorker?.Dispose();}

    private static bool SemanticExplicitLookup(string query) =>
        MemorySemantics.RecallIdentifiers(query).Length > 0 || UtteranceAttribution.LiteralQuotes(query).Length > 0
        || MemorySemantics.ParseExperienceRecallQuery(query) != null
        || MemorySemantics.RequestedHistorySpeaker(query).Length > 0;

    private static int EffectiveSemanticCharacters(string? text)
    {
        if(string.IsNullOrWhiteSpace(text)) return 0;
        int count=0;
        foreach(char value in text)
            if(char.IsLetterOrDigit(value)) count++;
        return count;
    }

    private IReadOnlyList<string> BuildRecentSemanticWireIds(DialogueRequest owner)
    {
        var history=_memory.GetRequestHistory(_config);
        return _memory.ResolveRecentSemanticUnitIds(history, owner.UserEventId, EffectiveSemanticCharacters, 6);
    }

    private static string StripSceneTitle(string tail)
    {
        if(tail.StartsWith('['))
        {
            int end=tail.IndexOf(']');
            if(end>0) tail=tail[(end+1)..].TrimStart();
        }
        return tail;
    }

    private string BuildSemanticSceneText(bool enabled)
    {
        if(!enabled) return "";
        return BuildSemanticSceneTextFromSnapshot(_sensoryClient.Latest);
    }

    private static string BuildSemanticSceneTextFromSnapshot(SensorySnapshot snapshot)
    {
        if(!snapshot.Available) return "";
        var clauses=new List<string>();
        string tail=StripSceneTitle(snapshot.TailText.Trim());
#if MONO
        foreach(string clause in PortCompat.SplitRemoveEmptyTrimmed(tail, '；'))
#else
        foreach(string clause in tail.Split('；', StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
#endif
        {
            if(clause.Length==0||clause.Contains("心情",StringComparison.Ordinal)
                ||clause.Contains("情绪",StringComparison.Ordinal)||clause.Contains("开心",StringComparison.Ordinal)
                ||clause.Contains("难过",StringComparison.Ordinal)||clause.Contains("生气",StringComparison.Ordinal)
                ||clause.Contains("高兴",StringComparison.Ordinal)||clause.Contains("焦虑",StringComparison.Ordinal)
                ||clause.Contains("兴奋",StringComparison.Ordinal)||clause.Contains("孤独",StringComparison.Ordinal)
                ||clause.Contains("寂寞",StringComparison.Ordinal)||clause.Contains("压力",StringComparison.Ordinal))
                continue;
            clauses.Add(clause.TrimEnd('。'));
        }
        if(snapshot.BeatBpm>0) clauses.Add($"背景节拍约{snapshot.BeatBpm:F0}BPM");
        if(snapshot.PendingFocusNote is {FocusMinutes:>0}) clauses.Add($"连续专注约{snapshot.PendingFocusNote.FocusMinutes:F0}分钟");
        string scene=string.Join("；",clauses.Distinct(StringComparer.Ordinal).Take(3));
        return scene.Length<=64?scene:scene[..64];
    }

    // Capture scene and request state on the owner. Only index records go
    // to the semantic worker, after the store's asynchronous projection.
    private void QueueSemanticDialogue(DialogueRequest owner,long generation,string query,Action<TemporaryWorkCarry?> continuation)
    {
        // No search, probe or recovery from an old archive for this turn.
        // Keep request ownership and revision checks even with an empty result.
        if (MemorySemantics.SkipAutomaticRecall(query))
        {
            owner.SemanticMaterial = new(owner.Id, generation, query, _memory.SemanticDataRoot);
            owner.SemanticMaterial.Result = new(owner.Id, MemoryStore.SemanticTextHash(query),
                SemanticRecallWorker.ModelRevision, "none", Array.Empty<SemanticRecallCandidate>(),
                "disabled_for_query", false, _memory.SemanticDataRoot, _memory.ReviewSessionIdentity,
                Generation: generation);
            continuation(null);
            return;
        }
        if(SemanticWorkerTestMode&&SemanticResultForIsolatedTests!=null)
        {
            owner.SemanticMaterial=new(owner.Id,generation,query,_memory.SemanticDataRoot);
            owner.SemanticMaterial.Result=SemanticResultForIsolatedTests(owner.Id,query);continuation(null);return;
        }
        long semanticStarted=Stopwatch.GetTimestamp();
        int timeout=_config.SemanticQueryTimeoutMs;
        var deadline=DateTimeOffset.UtcNow.AddMilliseconds(timeout);
        owner.WaitStatus.Prepare();
        owner.PreparationTrace?.Value("semantic_deadline_budget_ms",timeout);
        // Establish state/deadline before the first synchronous prewarm snapshot.
        // Sync locks/I/O and the later owner queue are measured, not preempted.
        using(PreparationTiming.MeasureOn(owner.PreparationTrace,"semantic.runtime_tick"))TickSemanticRuntime();
        owner.PreparationTrace?.Value("semantic_ready",_semanticWorker?.Ready==true?1:0);
        var state=new SemanticRequestMaterial(owner.Id,generation,query,_memory.SemanticDataRoot);owner.SemanticMaterial=state;
        var worker=_semanticWorker;
        var root=_memory.SemanticDataRoot;
        var session=_memory.ReviewSessionIdentity;
        SemanticRecallResult Unavailable(string reason)=>new(owner.Id,MemoryStore.SemanticTextHash(query),SemanticRecallWorker.ModelRevision,worker?.Epoch??"none",Array.Empty<SemanticRecallCandidate>(),reason,false,
            root,session,Generation:generation);
        if(worker==null)
        {
            state.Result=Unavailable("semantic_unavailable");owner.PreparationTrace?.Mark("semantic.unavailable");
            NativeEventLog.Trace("semantic.query","mod","system","local semantic query unavailable","semantic_unavailable");
            owner.PreparationTrace?.Record("semantic.owner_resume_total",semanticStarted,Stopwatch.GetTimestamp());
            continuation(null);return;
        }
        // Read the current scene on the owner. Catalogue construction, matching
        // old probes and the SQLite snapshot run with the archive reader below.
        var snapshotWatch=Stopwatch.StartNew();
        var store = _memory;
        var config = _config;
        bool enableGeometry = config.SemanticGeometryEnabled && !SemanticExplicitLookup(query);
        var recentHistory = enableGeometry ? store.GetRequestHistory(config) : Array.Empty<MemoryTurn>();
        var sceneText = enableGeometry && config.SemanticSceneResonanceEnabled
            ? BuildSemanticSceneText(true) : "";
        var userId = owner.UserEventId;
        var ownerId = owner.Id;
        LastSemanticSnapshotMs = snapshotWatch.Elapsed.TotalMilliseconds;
        owner.SemanticBasisMs = (int)LastSemanticSnapshotMs;
        var settled = _temporaryExpressions.SettledVersions;
        var input = owner.ReviewCurrentText;
        var cancellation = owner.Token;
        Task.Run(async()=>
        {
            var diagnostic=owner.PreparationTrace;
            using var timing=PreparationTiming.Use(diagnostic);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                Task<SemanticRecallResult> discovery;
                var basisWatch = Stopwatch.StartNew();
                try
                {
                    using var basis = PreparationTiming.Measure("semantic.background_basis");
                    var recent = enableGeometry
                        ? store.ResolveRecentSemanticUnitIds(recentHistory,userId,EffectiveSemanticCharacters,6)
                        : Array.Empty<string>();
                    var probes = enableGeometry ? store.SelectSemanticProbeWireIds(query) : Array.Empty<string>();
                    discovery = store.DiscoverSemanticAsync(ownerId,generation,query,SemanticDomain.All,deadline,
                        cancellation,recent,sceneText,enableGeometry,probes,userId);
                }
                catch(OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch(Exception error)
                {
                    NativeEventLog.Trace("semantic.query", "mod", "system", "probe selection unavailable", error.GetType().Name);
                    discovery = Task.FromResult(Unavailable("semantic_discovery_failed"));
                }
                int backgroundMs = (int)basisWatch.ElapsedMilliseconds;
                var recoveryMeasurement = new ArchiveRecoveryMeasurement();
                var recoveryWatch = Stopwatch.StartNew();
                TemporaryWorkCarry recovered;
                try
                {
                    using var scope = SourcePermissionScope.Enter();
                    using var read = PreparationTiming.Measure("input.recover_archive_worker");
                    recovered = store.RecoverPublicExpressionCarryMeasured(config, input, null, settled, cancellation, recoveryMeasurement);
                }
                catch(OperationCanceledException) when(cancellation.IsCancellationRequested){ throw; }
                catch(Exception error)
                {
                    recovered = new("", () => true);
                    NativeEventLog.Trace("work.expression.recovery_unavailable","mod","system","Archive recovery unavailable",error.GetType().Name);
                }
                int archiveMs = (int)recoveryWatch.ElapsedMilliseconds;
                var result=await discovery.ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                long completed=Stopwatch.GetTimestamp();diagnostic?.Mark("semantic.result_complete");
                _mainThread.Enqueue(()=>
                {
                    using var ownerTiming=PreparationTiming.Use(diagnostic);
                    diagnostic?.Record("semantic.owner_queue",completed,Stopwatch.GetTimestamp());
                    diagnostic?.Record("semantic.owner_resume_total",semanticStarted,Stopwatch.GetTimestamp());
                    diagnostic?.Value("index_complete",result.IndexComplete?1:0);
                    diagnostic?.Value("candidate_count",result.Candidates.Count);
                    diagnostic?.Value("semantic_unavailable",result.Unavailable.Length>0?1:0);
                    if (diagnostic != null) ObservePreparationOwner(diagnostic,"worker_continuation");
                    if(_semanticDestroyed||!IsCurrentDialogue(owner)||generation!=_conversationGeneration||owner.IsCancelled)return;
                    if (!ReferenceEquals(store,_memory) || owner.ReviewSessionIdentity!=store.ReviewSessionIdentity
                        || owner.ReviewDataRoot!=DataPaths.Root()) { CancelPendingDialogue(); return; }
                    owner.ArchiveRecoveryMs=archiveMs;
                    owner.ArchiveRecovery = recoveryMeasurement;
                    owner.ArchiveBasisMs=backgroundMs;
                    state.Result=ReferenceEquals(worker,_semanticWorker)&&(result.Unavailable.Length>0||result.IndexVersion.StartsWith(worker.Epoch,StringComparison.Ordinal))
                        && result.QueryId==owner.Id&&result.QueryHash==state.QueryHash&&result.Generation==generation
                        ?result:Unavailable("semantic_scope_changed");
                    NativeEventLog.Trace("semantic.query","mod","system","local semantic query completed",state.Result.Unavailable.Length>0?state.Result.Unavailable:state.Result.IndexComplete?"available":"partial");
                    continuation(recovered);
                });
                NotifySemanticOwner();
            }
            catch(OperationCanceledException){ }
        });
    }
    private void BindSemanticMaterial(DialogueRequest owner,long generation,string query,BridgeConfig config,string extraContext,
        string context,IReadOnlyList<MemoryTurn> history,SemanticRecallTrace trace,IReadOnlyList<MemoryTurn> recalled,
        ThoughtRecallBoundary thought,ClaimRecallBoundary claim,PaperSourceSnapshot paperSources,
        RoomDeliverySnapshot? roomSnapshot = null)
    {
        owner.PreparationTrace ??= PreparationTiming.Current;
        var state=owner.SemanticMaterial!;
        state.Accept(new(1,owner.Id,generation,MemoryStore.SemanticTextHash(query),context,history,trace,
            owner.B1HostFootprint.Select(t=>t.Copy()).ToArray(),recalled,thought,claim,
            owner.MethodRuntimeSources,owner.MethodRuntimeTracked)
        {
            PaperSources = paperSources,
            RoomSnapshot = roomSnapshot,
            MemoTarget = owner.MemoAnnotationTarget,
            SuppliedSparkNoteId = owner.SuppliedSparkNoteId
        },owner,"initial");
        state.RefreshOnOwner=token=>
        {
            var completion=new TaskCompletionSource<SemanticPreparedMaterial>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration=token.Register(()=>completion.TrySetCanceled(token));
            var diagnostic=owner.PreparationTrace;int ordinal=diagnostic?.NextPrepare()??0;
            long enqueued=Stopwatch.GetTimestamp();
            _mainThread.Enqueue(()=>
            {
                long started=Stopwatch.GetTimestamp();
                diagnostic?.Record("prepare."+ordinal+".queue",enqueued,started);
                if (diagnostic != null) ObservePreparationOwner(diagnostic,"prepare."+ordinal);
                using var timing=PreparationTiming.Use(diagnostic);
                var sw=Stopwatch.StartNew();
                void RecordValidation()
                {
                    if (!sw.IsRunning) return;
                    sw.Stop();
                    LastSemanticOwnerMs=sw.Elapsed.TotalMilliseconds;
                    owner.ValidationMs=(int)LastSemanticOwnerMs;
                    owner.ValidationTotalMs+=owner.ValidationMs.Value;
                    owner.ValidationChecks++;
                }
                void Complete(SemanticPreparedMaterial ready)
                {
                    // Publish counters before waking the HTTP continuation.
                    RecordValidation();
                    completion.TrySetResult(ready);
                }
                try
                {
                    token.ThrowIfCancellationRequested();
                    if(_semanticDestroyed||!IsCurrentDialogue(owner)||generation!=_conversationGeneration||state.DataRoot!=_memory.SemanticDataRoot)throw new OperationCanceledException();
                    using var experienceMatching=_memory.BeginExperienceMatchingPreparation();
                    using var mention=PreparationTiming.Run("owner.mention_scope",()=>_memory.BeginMentionRequest(query,true));
                    using var native=PreparationTiming.Run("owner.native_scope",()=>_memory.BeginNativeDialogueRequest(query,true,config));
                    SemanticBoundaryHookForTests?.Invoke(owner);
                    var current=state.Current!;
                    bool b1Current,materialCurrent;
                    using(_memory.BeginB1ReadSession())
                    {
                        if(!_memory.SemanticCurrentInputAllowed(owner,query))throw new OperationCanceledException("current player source is no longer available");
                        if(!_memory.SemanticProtocolPermitted(owner,query))throw new SemanticMaterialException("protocol_source_changed");
                        b1Current=!owner.B1Participates||owner.B1DisabledForRequest&&state.ReplacementAccepted
                            ||owner.B1CanWrite&&(owner.B1Packet==null||_memory.B1PacketPermitted(owner.B1Packet,query));
                        materialCurrent=_memory.SemanticMaterialCurrent(owner,query,current);
                    }
                    if(materialCurrent&&b1Current){Complete(state.ApplyRecallSupplements(current,owner));return;}
                    // One completed refresh for this boundary, never a loop that
                    // retries until a moving source happens to pass.
                    if(state.RebasedAtBoundary(owner.HttpAttempts))throw new SemanticMaterialException("material_changed_after_one_refresh");
                    var fresh=BuildFreshSemanticMaterial(owner,generation,query,config,extraContext,current.Revision+1);
                    if(!_memory.SemanticMaterialCurrent(owner,query,fresh)||!_memory.SemanticProtocolPermitted(owner,query))
                        throw new SemanticMaterialException("material_changed_during_refresh");
                    if(owner.B1Participates)owner.DisableB1("materials_rebased");
                    state.Accept(fresh,owner,"materials_rebased");Complete(state.ApplyRecallSupplements(fresh,owner));
                }
                catch(OperationCanceledException){completion.TrySetCanceled(token.IsCancellationRequested?token:new CancellationToken(true));}
                catch(Exception error){completion.TrySetException(error);}
                finally
                {
                    RecordValidation();
                    diagnostic?.Record("prepare."+ordinal+".owner",started,Stopwatch.GetTimestamp());
                    registration.Dispose();
                }
            });
            NotifySemanticOwner();
            return completion.Task;
        };
    }
    private void ObserveSemanticTelemetry(ApiResult result)
    {
        // Read-only observation only. These numbers never adjust retrieval,
        // persona state, scheduling weights or any affection-like value.
        try
        {
            double cacheRatio=result.PromptCacheHitTokens/(double)Math.Max(1,result.PromptTokens);
            NativeEventLog.Trace("telemetry.kv_cache","mod","system","provider prompt cache usage observed",
                "prompt_tokens="+result.PromptTokens+";cache_hit_tokens="+result.PromptCacheHitTokens
                +";cache_hit_ratio="+cacheRatio.ToString("0.####",System.Globalization.CultureInfo.InvariantCulture));
            var trace=result.DialogueRequest?.SemanticMaterial?.Current?.Trace;
            if(trace==null||trace.SparkTokens.Count==0) return;
            var replyTokens=MemorySemantics.MatchingTokens(result.DeliveredText.Length>0?result.DeliveredText:result.Text);
            int overlap=replyTokens.Count(trace.SparkTokens.Contains);
            double overlapRatio=overlap/(double)Math.Max(1,trace.SparkTokens.Count);
            NativeEventLog.Trace("telemetry.spark_adoption","mod","system","semantic spark word-overlap observed",
                "spark_candidates="+trace.SparkCandidateCount+";spark_supplied="+trace.SparkUnitsSupplied
                +";token_overlap="+overlap+";overlap_ratio="+overlapRatio.ToString("0.####",System.Globalization.CultureInfo.InvariantCulture));
        }
        catch
        {
            // Telemetry must never affect or fail a completed delivery.
        }
    }

    private SemanticPreparedMaterial BuildFreshSemanticMaterial(DialogueRequest owner,long generation,string query,BridgeConfig config,string extra,int revision)
    {
        var footprint=new List<MemoryTurn>();var recalled=new List<MemoryTurn>();var trace=new SemanticRecallTrace();trace.BindQuery(query);
        var history=_memory.RevalidateRequestHistory(_memory.GetRequestHistory(config));
        using var capture=B1Continuity.BeginCapture(footprint);
        using var methodRuntime=MethodRuntimeEvidence.Begin(true);
        using var memoCapture=new NativeMemoCapture(enabled:config.MemoWriteEnabled&&config.MemoAnnotationEnabled);
        CapturePendingRoomDeliverySnapshot(
            out PendingRoomChangeBatch? freshRoomBatch,
            out string freshStageLine,
            out PocketDiscovery? freshPocket,
            out PendingCraftReveal? freshCraftReveal);
        long freshStageSeq = PeekCurrentStageInteractionSeq();
        var freshRoomSnapshot = new RoomDeliverySnapshot(
            freshRoomBatch, freshStageLine, freshStageSeq, freshPocket, freshCraftReveal);
        var freshObservations = new List<ReflectionProjectionObservation>();
        string context;
        using (_memory.BeginDeferredSparkScope())
            context=ContextBuilder.BuildForSubmission(owner,"",_memory,_sessionState,config,list=>recalled.AddRange(list),environment:SemanticEnvironmentForTests,
            reviewAuthorized:owner.ReviewAuthorizedTurn,
            allowReflectionChatProjection:true,recallQueryOverride:query,imageAttached:owner.Frame is {DataUrl.Length:>0},
            onReflectionProjectionObservation:freshObservations.Add,playerDirected:true,
            requestHistory:history,includeVisionStatus:false,semanticRecall:owner.SemanticMaterial!.Result,semanticTrace:trace,
            sourceEnvelopeForRequest:owner.SourceEnvelope,onSceneBodyReferences:owner.BindSceneBodyReferences,
            onRecallBoundary:owner.BindRecallBoundary, onContextBodySources:owner.BindContextSourceBodies,
            carriedExpressions:owner.CarriedExpressionsIn(extra),
            onGeneratedReplyMaterial:material=>owner.BindGeneratedReplyMaterial(_memory,material,query,config));
        context+=Environment.NewLine+_sessionState.VisualSupply.Describe(_memory.GetRequestHistorySelection(config,history));
        if(!string.IsNullOrWhiteSpace(extra))context+=Environment.NewLine+"[程序自动观察] "+extra;
        if (owner.LineAtStart != null)
        {
            if (!ReferenceEquals(owner.LineAtStart, _sessionState.CurrentLineSlot))
                throw new SemanticMaterialException("self_line_changed");
            context += PrivateLineForTurn(owner);
        }
        context+=Environment.NewLine+"[本轮材料更新] 以当前来源和状态为准，旧B1编号不再作为可写引用；继续原交流，不重复已经完成的工具。";
        var thought=_memory.CaptureThoughtRecallBoundary(query,config.ReflectionEnabled,owner.SemanticMaterial?.Result);
        var claim=_memory.CaptureClaimBoundary(query);
        recalled.AddRange(claim.Sources);
        return new(revision,owner.Id,generation,MemoryStore.SemanticTextHash(query),context,history,trace,footprint,recalled,thought,claim,
            methodRuntime.Sources,methodRuntime.Available&&string.IsNullOrWhiteSpace(extra))
        {
            PaperSources = _memory.CapturePaperSources(methodRuntime.Sources
                .Concat(_memory.GetRequestHistorySelection(config, history)).Concat(claim.Sources),
                _sessionState.RecentEvents, query, true),
            RoomSnapshot = freshRoomSnapshot,
            MemoTarget = memoCapture.Target,
            SuppliedSparkNoteId = freshObservations
                .FirstOrDefault(o => o.NoteAddedToProjection && string.Equals(o.SupplyReason, "associative_spark", StringComparison.Ordinal))
                ?.NoteId ?? ""
        };
    }
}
