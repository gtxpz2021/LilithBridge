using System.Text.Json;

namespace LilithBridge;

internal sealed record SemanticSourceAudit(string Kind,string EventId,string Hash,int Length);
internal sealed record SemanticMaterialAudit(int Revision,string Reason,IReadOnlyList<SemanticSourceAudit> Sources,int HttpAttempts);
internal sealed record RoomDeliverySnapshot(
    PendingRoomChangeBatch? PendingRoomChanges,
    string StageInteractionLine,
    long StageInteractionSeq,
    PocketDiscovery? PocketDiscovery,
    PendingCraftReveal? CraftReveal)
{
    internal bool IsEmpty => PendingRoomChanges == null && StageInteractionLine.Length == 0
        && StageInteractionSeq == 0 && PocketDiscovery == null && CraftReveal == null;
}

internal sealed record SemanticPreparedMaterial(int Revision,string RequestId,long Generation,string QueryHash,string Context,
    IReadOnlyList<MemoryTurn> History,SemanticRecallTrace Trace,IReadOnlyList<MemoryTurn> HostFootprint,IReadOnlyList<MemoryTurn> RecallSources,
    ThoughtRecallBoundary Thought,ClaimRecallBoundary Claim,
    IReadOnlyList<MemoryTurn>? MethodRuntimeSources=null,bool MethodRuntimeTracked=true)
{
    internal PaperSourceSnapshot? PaperSources { get; init; }
    internal RoomDeliverySnapshot? RoomSnapshot { get; init; }
    internal NativeMemoTarget? MemoTarget { get; init; }
    internal string SuppliedSparkNoteId { get; init; } = "";
    internal int RecallSupplementCount {get;init;}
}
internal sealed record SemanticMessageRefresh(List<object> Messages,IReadOnlyList<string> RuntimeBlocks,
    IReadOnlyList<MemoryTurn> History,HistoryProjectionSummary Projection);

// Request-local supply revisions. Immutable audit is identities/hashes only;
// it does not introduce a second store retaining withdrawn source bodies.
internal sealed class SemanticRequestMaterial
{
    internal readonly string RequestId,QueryHash,DataRoot;
    internal readonly long Generation;
    internal SemanticRecallResult? Result;
    internal SemanticPreparedMaterial? Current { get; private set; }
    internal Func<CancellationToken,Task<SemanticPreparedMaterial>>? RefreshOnOwner;
    internal List<object> ProtocolMessages { get; } = new();
    internal List<SemanticMaterialAudit> Retired { get; } = new();
    internal List<(int Revision,string Attempt,string Outcome,IReadOnlyList<SemanticSourceAudit> Sources)> HttpAudit { get; } = new();
    internal bool ReplacementAccepted { get; private set; }
    internal int RefreshCount { get; private set; }
    private int _lastRebasedBoundary=-1;
    internal bool RebasedAtBoundary(int attempts)=>_lastRebasedBoundary==attempts;
    private readonly object _auditLock=new();
    private readonly List<PaperSourceSnapshot> _sentPaperSources = new();
    private readonly List<RoomDeliverySnapshot> _sentRoomSnapshots = new();
    private int _httpStartedCount;
    internal int StartedHttpCount { get { lock (_auditLock) return _httpStartedCount; } }
    private readonly List<RecallSupplement> _recallSupplements=new();
    internal bool RecallSupplementsPermitted()=>_recallSupplements.All(s=>s.IsPermitted());
    // Registration and composition run on the existing main-thread material owner.
    internal void AddRecallSupplement(RecallSupplement supplement,DialogueRequest owner)
    {
        if(owner.Id!=RequestId||owner.IsCancelled||!supplement.IsPermitted()
            ||_recallSupplements.Any(s=>s.Kind==supplement.Kind))
            throw new SemanticMaterialException("recall_source_changed");
        _recallSupplements.Add(supplement);
        ApplyRecallSupplements(Current??throw new InvalidOperationException("No initial material"),owner);
    }
    internal SemanticPreparedMaterial ApplyRecallSupplements(SemanticPreparedMaterial material,DialogueRequest owner)
    {
        if(!RecallSupplementsPermitted())throw new SemanticMaterialException("recall_source_changed");
        var additions=_recallSupplements.Skip(material.RecallSupplementCount).ToArray();
        if(additions.Length==0)return material;
        var sources=additions.SelectMany(s=>s.Sources).Select(t=>t.Copy()).ToArray();
        var paper=material.PaperSources;
        foreach(var item in additions)paper=PaperSourceSnapshot.Combine(paper,item.PaperSources);
        var revised=material with {Revision=material.Revision+1,
            Context=material.Context+Environment.NewLine+string.Join(Environment.NewLine,additions.Select(s=>s.Context)),
            HostFootprint=material.HostFootprint.Concat(sources).ToArray(),
            RecallSources=material.RecallSources.Concat(sources).ToArray(),PaperSources=paper,
            RecallSupplementCount=_recallSupplements.Count};
        Accept(revised,owner,"recall_supplement");
        return revised;
    }
    internal SemanticRequestMaterial(string id,long generation,string query,string dataRoot)
    {RequestId=id;Generation=generation;QueryHash=MemoryStore.SemanticTextHash(query);DataRoot=dataRoot;}
    internal static IReadOnlyList<SemanticSourceAudit> Audit(IEnumerable<MemoryTurn> turns)=>turns
        .GroupBy(t=>t.EventId).Select(g=>g.First()).Select(t=>new SemanticSourceAudit(MemoryStore.SemanticAuditKind(t),t.EventId,MemoryStore.SemanticTextHash(t.Text),t.Text.Length)).ToArray();
    internal void Accept(SemanticPreparedMaterial material,DialogueRequest owner,string reason)
    {
        if(owner.Id!=RequestId||owner.IsCancelled||material.RequestId!=RequestId||material.Generation!=Generation||material.QueryHash!=QueryHash)
            throw new OperationCanceledException("semantic material owner changed");
        if(Current!=null)
        {
            Retired.Add(new(Current.Revision,reason,Audit(owner.B1HostFootprint.Concat(Current.History)),owner.HttpAttempts));
            RefreshCount++;
            if(reason=="materials_rebased")_lastRebasedBoundary=owner.HttpAttempts;
        }
        Current=material;
        owner.BindFirstLook(Result,material.Trace);
        owner.ReplaceSuppliedReflections(material.RecallSources);
        owner.MethodMaterialRevision++;
        owner.MethodRuntimeSources=(material.MethodRuntimeSources??Array.Empty<MemoryTurn>()).Select(t=>t.Copy()).ToArray();
        owner.MethodRuntimeTracked=material.MethodRuntimeTracked;
        if (material.MemoTarget != null || reason == "materials_rebased")
            owner.MemoAnnotationTarget = material.MemoTarget;
        if (material.SuppliedSparkNoteId.Length > 0 || reason == "materials_rebased")
            owner.SuppliedSparkNoteId = material.SuppliedSparkNoteId;
        if (material.RoomSnapshot is { } roomSnap)
        {
            owner.PendingRoomChanges = roomSnap.PendingRoomChanges;
            owner.ConsumedStageInteractionLine = roomSnap.StageInteractionLine;
            owner.ConsumedStageInteractionSeq = roomSnap.StageInteractionSeq;
            owner.ConsumedPocketDiscovery = roomSnap.PocketDiscovery;
            owner.ConsumedCraftReveal = roomSnap.CraftReveal;
        }
        // Old footprint has already been retained as immutable identities.
        owner.B1HostFootprint.Clear();owner.B1HostFootprint.AddRange(material.HostFootprint.Select(t=>t.Copy()));
        if(reason=="materials_rebased")ReplacementAccepted=true;
    }
    internal async Task<SemanticPreparedMaterial> PrepareAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!RecallSupplementsPermitted())throw new SemanticMaterialException("recall_source_changed");
        if(RefreshOnOwner==null)throw new InvalidOperationException("semantic owner refresh is unavailable");
        var material=await RefreshOnOwner(token).ConfigureAwait(false);token.ThrowIfCancellationRequested();
        if(!RecallSupplementsPermitted())throw new SemanticMaterialException("recall_source_changed");
        return material;
    }
    internal void ObserveHttp(string attempt,string outcome)
    {
        lock(_auditLock)
        {
            int at=HttpAudit.FindIndex(a=>a.Attempt==attempt);
            if(at<0&&Current!=null)
            {
                HttpAudit.Add((Current.Revision,attempt,outcome,Audit(Current.RecallSources)));
                if (outcome == "started")
                {
                    _httpStartedCount++;
                    if (Current.PaperSources is { } paper) _sentPaperSources.Add(paper);
                    if (Current.RoomSnapshot is { } roomSnap && !roomSnap.IsEmpty) _sentRoomSnapshots.Add(roomSnap);
                }
            }
            else if(at>=0){var old=HttpAudit[at];HttpAudit[at]=(old.Revision,old.Attempt,outcome,old.Sources);}
        }
    }
    internal PaperSourceSnapshot PaperSourcesForReply(PaperSourceSnapshot fallback)
    {
        lock (_auditLock)
        {
            // Keep each actually dispatched version (including B1Refs and Unverifiable);
            // a later refresh does not erase sources already read in this logical reply's protocol.
            if (_sentPaperSources.Count == 0) return Current?.PaperSources ?? fallback;
            PaperSourceSnapshot? merged = null;
            foreach (var item in _sentPaperSources)
                merged = PaperSourceSnapshot.Combine(merged, item);
            if (merged == null) return fallback;
            if (merged.Unverifiable) return merged;
            return merged with { Query = fallback.Query, PlayerDirected = fallback.PlayerDirected };
        }
    }
    internal RoomDeliverySnapshot? RoomSnapshotForReply(RoomDeliverySnapshot? fallback)
    {
        lock (_auditLock)
        {
            // Only actually started HTTP dispatches may consume room/stage/discovery/craft notices.
            if (_httpStartedCount == 0) return null;
            if (_sentRoomSnapshots.Count == 0) return Current?.RoomSnapshot ?? fallback;
            PendingRoomChangeBatch? latestBatch = null;
            string latestStageLine = "";
            long maxStageSeq = 0;
            PocketDiscovery? latestPocket = null;
            PendingCraftReveal? latestReveal = null;
            foreach (var snap in _sentRoomSnapshots)
            {
                if (snap.PendingRoomChanges != null) latestBatch = snap.PendingRoomChanges;
                if (snap.StageInteractionSeq > maxStageSeq)
                {
                    maxStageSeq = snap.StageInteractionSeq;
                    latestStageLine = snap.StageInteractionLine;
                }
                else if (maxStageSeq == 0 && snap.StageInteractionLine.Length > 0)
                {
                    latestStageLine = snap.StageInteractionLine;
                }
                if (snap.PocketDiscovery != null) latestPocket = snap.PocketDiscovery;
                if (snap.CraftReveal != null) latestReveal = snap.CraftReveal;
            }
            return new RoomDeliverySnapshot(latestBatch, latestStageLine, maxStageSeq, latestPocket, latestReveal);
        }
    }
}
