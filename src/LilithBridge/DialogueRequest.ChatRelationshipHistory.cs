namespace LilithBridge;

// This request-local footprint grants read-only replay, never a writable B1 ref.
// Stop using the candidate DLL to roll back; no new persistent schema is added.
internal sealed partial class DialogueRequest
{
    internal List<ReviewSourceSnapshot> ChatHistorySnapshots {get;}=new();
    internal bool HasChatHistorySupply=>ChatHistorySnapshots.Count>0;
    internal bool HasDayArtifactSupply=>ChatHistorySnapshots.Any(s=>s.HasDayArtifacts);
    internal bool ChatHistoryBudgetActive {get;set;}
    internal ChatHistoryContinuation? ChatHistoryLastPacket {get;set;}
    internal bool ReviewAuxiliaryBudgetAllowed {get;set;}=true;
    internal bool CanStartReviewReconsider=>CanStartReviewRead&&(ReviewBudget?.Reconsiders??ReconsiderCalls)<ReviewContext.MaxReconsiderPerTurn
        &&ReviewHttpLeft>2&&RemainingHttpAttempts>2&&ReviewAuxiliaryBudgetAllowed;
    // Candidate resource limits, measured in adapted UTF-8 JSON bytes except inline image payloads.
    // These are neither a tokenizer estimate nor a measured cost/quality gain.
    internal const long ChatHistoryMaxRequestBytes=262144;
    internal const long ChatHistoryMaxTotalBytes=786432;
    internal long ChatHistoryReservedBytes {get;private set;}
    internal long ChatHistoryLastRequestBytes {get;private set;}
    // A directory, one opened page and one other reading can coexist in
    // an ordinary quiet interval. HTTP and material limits are unchanged.
    internal int ReadLimit => ReviewContext.MaxCallsPerTurn + (PersonalTime && ScopedParticipationRead
        && SharedTurn == null && ReviewHandoff == null && ReviewBudget == null ? 1 : 0);
    // Before admission we need this HTTP slot and a slot to answer after
    // the read. At dispatch TryBeginHttp has already charged this packet.
    // No new read, extra attempt or extension of an expired grant is issued.
    private bool ReviewReadFits(int needed) => (ReviewBudget?.Calls ?? ReviewCalls) < ReadLimit
        && ReviewBudget?.AllowsNewSteps != false && ReviewHttpLeft >= needed
        && RemainingHttpAttempts >= needed && !IsCancelled;
    internal bool CanStartReviewRead => ReviewReadFits(2);
    internal bool ReviewHintStillUsable(int before, ReviewProcess? budget) =>
        ReferenceEquals(budget, ReviewBudget)
        && (HttpAttempts == before ? CanStartReviewRead
            : HttpAttempts == before + 1 && ReviewReadFits(1));
    internal bool ChatHistoryRequestFits(long bytes)=>bytes>=0
        && bytes<=ChatHistoryMaxRequestBytes && ChatHistoryReservedBytes+bytes<=ChatHistoryMaxTotalBytes;
    internal bool ObserveChatHistoryRequestBytes(long bytes)
    {
        if(ChatHistoryBudgetActive&&!ChatHistoryRequestFits(bytes))return false;
        ChatHistoryLastRequestBytes=bytes;ChatHistoryReservedBytes+=bytes;return true;
    }
    // Replaying an accepted transcript during actual object work is not
    // another retrieval. New reads, new snapshots and child requests still
    // pay the full existing budget. Transport limits and revocation apply
    // to every outbound packet even if this is a continuation.
    private (int Calls, int Supplies, int Control, int Snapshots)? _mainReadFootprint;
    private ReviewSourceSnapshot? _lastReadSnapshot;
    internal long WorkContinuationTextBytes { get; private set; }
    internal bool ObserveOutboundMaterial(long bytes, bool main)
    {
        var footprint = (ReviewCalls, ReviewSuppliedText.Count, ReviewControlReceipts.Count, ChatHistorySnapshots.Count);
        var snapshot = ChatHistorySnapshots.LastOrDefault();
        if (main && bytes >= 0 && (HasObjectInHand || TrialCredits > 0 || ExecutionCredits > 0)
            && _mainReadFootprint == footprint && ReferenceEquals(_lastReadSnapshot, snapshot))
        {
            WorkContinuationTextBytes += bytes;
            return true;
        }
        if (!ObserveChatHistoryRequestBytes(bytes)) return false;
        if (main) { _mainReadFootprint = footprint; _lastReadSnapshot = snapshot; }
        return true;
    }
    internal bool ChatHistorySupplyPermitted()=>TryUseChatHistory(()=>true);
    internal bool TryUseChatHistory(Func<bool> use,ReviewSourceSnapshot? additional=null)
        =>PrepareChatHistoryUse(additional)(use);
    internal Func<Func<bool>,bool> PrepareChatHistoryUse(ReviewSourceSnapshot? additional=null)
    {
        ReviewSourceSnapshot[] snapshots;
        lock(_b1Ownership)
        {
            if(IsCancelled||_disposed)return _=>false;
            snapshots=additional==null?ChatHistorySnapshots.ToArray():ChatHistorySnapshots.Append(additional).ToArray();
        }
        var prepared=ReviewSourceSnapshot.PrepareUseMany(snapshots);
        return use=>!IsCancelled&&prepared(()=>!IsCancelled&&use());
    }
}
