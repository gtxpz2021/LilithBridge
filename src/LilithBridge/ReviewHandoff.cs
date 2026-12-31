using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
namespace LilithBridge;

internal enum ReviewSupplyAssessment { Allowed, Withheld, Unknown, Invalid }

// One bounded, session-local review process. It never owns speech, commits or a
// scheduler. Only an already dispatched read/note may outlive its main owner.
internal sealed class ReviewProcess
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    internal string OriginEvent { get; }
    internal string Session { get; }
    internal string Root { get; } = DataPaths.Root();
    internal string ConfigRoot {get;}
    private readonly string _originQuery;
    private readonly BridgeConfig _originConfig;
    private IReadOnlyList<MemoryTurn> _inFlightSources=Array.Empty<MemoryTurn>();
    private MethodSource[] _inFlightDerivedSources=Array.Empty<MethodSource>();
    internal void CaptureDerivedSources(MethodSource[] sources){lock(_gate)_inFlightDerivedSources=sources.ToArray();}
    internal void CaptureSources(IReadOnlyList<MemoryTurn> records) {lock(_gate)_inFlightSources=records.Select(t=>t.Copy()).ToArray();}
    internal void RevalidateInFlight(MemoryStore store)
    {lock(_gate)if(Running&&(!store.ReviewTransferPermitted(_inFlightSources,"",_originQuery,_originConfig)
        ||!store.MethodSourcesPermitted(_inFlightDerivedSources,_originQuery,_originConfig)))Stop("source_changed");}
    internal DateTimeOffset Deadline { get; }
    internal string Question { get; private set; } = "";
    internal string State { get; private set; } = "ready";
    internal int Calls { get; private set; }
    internal int Reconsiders { get; private set; }
    internal int Http { get; private set; }
    internal int NoteMaxTokens {get;}
    private bool _noticeOffered;

    // A handoff is for an interrupted owner. After a response reaches the
    // screen its read is already accounted for. Retain explicit take/status.
    internal void AcknowledgeDisplay(string originEvent)
    {
        lock (_gate)
            if (originEvent == OriginEvent && !Running && _result != null)
                _noticeOffered = true;
    }
    internal bool TryClaimNotice()
    {
        lock (_gate)
        {
            if (_noticeOffered || Closed) return false;
            _noticeOffered = true;
            return true;
        }
    }
    private int _step;

    private ReviewToolOutcome? _result;
    private readonly List<ReviewToolOutcome> _steps = new();
    internal CancellationToken Token => _stop.Token;
    internal bool Closed { get { lock(_gate) return State is "stopped" or "expired" or "replaced" or "source_changed" or "permission_revoked" or "scope_changed"; } }
    internal bool Running { get { lock(_gate) return State == "running"; } }
    internal ReviewSourceSnapshot? InheritedSources {get;private set;}
    internal void InheritSources(ReviewSourceSnapshot? sources)
    {
        if(InheritedSources!=null)throw new InvalidOperationException("Review dependencies already frozen");
        InheritedSources=sources;
    }
    // Same lock order as Complete: process, then source/capability. A prepared
    // source callback must never be the first place that acquires this lock.
    internal bool ReplaceCompleted(Func<bool> commit)
    {
        lock(_gate)
        {
            if(Closed||Running||Token.IsCancellationRequested||DateTimeOffset.UtcNow>=Deadline)return false;
            return commit();
        }
    }
    internal ReviewProcess(DialogueRequest request, MemoryStore store, BridgeConfig config)
    {
        OriginEvent=request.UserEventId; Session=store.ReviewSessionIdentity;ConfigRoot=config.DataDirectory;_originQuery=request.ReviewCurrentText;_originConfig=config;
        Calls=request.ReviewCalls; Reconsiders=request.ReconsiderCalls; Http=request.HttpAttempts;NoteMaxTokens=request.ReviewNoteMaxTokens;
        Deadline=DateTimeOffset.UtcNow.AddSeconds(Math.Max(10,config.RequestTimeoutSeconds));
        _stop.CancelAfter(Deadline-DateTimeOffset.UtcNow);
    }
    internal bool Join(DialogueRequest request)
    {
        lock(_gate)
        {
            if(Closed) return false;
            if(ReferenceEquals(request.ReviewBudget,this))return true;
            if(Http+request.HttpAttempts>=DialogueRequest.MaxHttpAttempts)return false;
            Http+=request.HttpAttempts;
            request.ReviewBudget=this; return true;
        }
    }
    internal int RemainingHttp {get {lock(_gate)return Math.Max(0,DialogueRequest.MaxHttpAttempts-Http);}}
    internal int RemainingForMain(int earned)
    { lock (_gate) return Math.Max(0, DialogueRequest.MaxHttpAttempts + earned - Http); }

    // These are main-model continuations of actual object operations.
    // Keep Http monotonic. Join, Accept and review-note calls retain the
    // original cap, deadline, source ownership and cancellation semantics.
    internal bool BeginMainHttp(int earned)
    {
        lock (_gate)
        {
            if (Http >= DialogueRequest.MaxHttpAttempts + earned || Closed && State != "expired") return false;
            Http++;
            return true;
        }
    }

    internal bool AllowsNewSteps {get {lock(_gate)return !Closed&&!Token.IsCancellationRequested&&DateTimeOffset.UtcNow<Deadline;}}
    internal bool BeginHttp(bool reviewExecution=false)
    {lock(_gate){if(Http>=DialogueRequest.MaxHttpAttempts || Closed&&(reviewExecution||State!="expired"))return false;Http++;return true;}}
    internal bool Accept(bool reconsider, out string reason, bool finishLocatedRecord = false)
    {
        lock(_gate)
        {
            reason=Closed?"operation_closed":Running?"operation_running":DateTimeOffset.UtcNow>=Deadline?"operation_expired"
                :Calls>=ReviewContext.MaxCallsPerTurn + (finishLocatedRecord ? 1 : 0)?"limit_calls":reconsider&&Reconsiders>=ReviewContext.MaxReconsiderPerTurn?"limit_reconsider"
                :Http+(reconsider?2:1)>DialogueRequest.MaxHttpAttempts?"http_budget":"";
            if(reason.Length>0)return false;
            Calls++;if(reconsider)Reconsiders++;return true;
        }
    }
    internal Task<ReviewToolOutcome> Start(ReviewToolArgs args,Func<CancellationToken,Task<ReviewToolOutcome>> execute)
    {
        lock(_gate)
        {
            if(Closed||Running||Token.IsCancellationRequested)return Task.FromResult(Status());
            State="running";Question=args.Question;int step=++_step;
            // execute starts synchronously while the request's ownership lock is
            // held. Cancellation cannot authorize a previously unissued step.
            Task<ReviewToolOutcome> dispatched=execute(Token);
            return Complete(dispatched,step);
        }
    }
    private async Task<ReviewToolOutcome> Complete(Task<ReviewToolOutcome> dispatched,int step)
    {
        ReviewToolOutcome outcome;
        try { outcome=await dispatched.ConfigureAwait(false); }
        catch(OperationCanceledException) { outcome=Empty("cancelled",DateTimeOffset.UtcNow>=Deadline?"deadline":"cancelled"); }
        catch { outcome=Empty("unavailable","review_failed"); }
        lock(_gate)
        {
            if(Closed||step!=_step)return Status();
            if(Token.IsCancellationRequested) { Stop("expired");return Status(); }
            bool Register()
            {
                _result=StripThought(outcome);_steps.Add(_result);
                using var doc=JsonDocument.Parse(outcome.Json);
                string status=doc.RootElement.TryGetProperty("status",out var v)?v.GetString()??"unknown":"unknown";
                State=status is "ok" or "truncated" or "not_found" ? "completed" : status;
                return true;
            }
            if(outcome.SourceSnapshot is { } snapshot)
            {
                if(!snapshot.TryUse(Register))
                {
                    // The dispatched step is rejected, not a Take of a retained
                    // result. Preserve its accepted question/dependency snapshot.
                    State="source_changed";_result=null;_stop.Cancel();return Status();
                }
            }
            else Register();
            return outcome;
        }
    }
    internal ReviewToolOutcome Take(MemoryStore store,DialogueRequest? request=null)
    {
        lock(_gate)
        {
            if(Closed||_result==null)return Status();
            if(StopIfExpired())return Status();
            var assessment=InspectSupply(store,request);
            if(assessment==ReviewSupplyAssessment.Invalid){Stop("source_changed");return Status();}
            if(assessment!=ReviewSupplyAssessment.Allowed)return WithheldReceipt(assessment);
            // Taking retained material performs no new model request. Keep the
            // original execution's accounting on its first outcome and _result,
            // but do not count that old HTTP again in this continuation.
            var taken = _result with { ModelRequests=0,PromptTokens=0,CompletionTokens=0,ReasoningTokens=0,
                PromptCacheHitTokens=0,PromptCacheMissTokens=0,IsControlReceipt=false, Json=ReviewContext.Serialize(new { operation_id=Id,status=State,question=Question,
                source_versions=_steps.SelectMany(s=>s.SourceVersions??Array.Empty<DaySourceDependency>()).Distinct().ToArray(),
                steps=_steps.Select(s=>JsonSerializer.Deserialize<JsonElement>(s.Json)).ToArray(),
                used_calls=Calls,remaining_calls=Math.Max(0,ReviewContext.MaxCallsPerTurn-Calls),
                remaining_reconsider=Math.Max(0,ReviewContext.MaxReconsiderPerTurn-Reconsiders),http_used=Http,deadline=Deadline }),
                SourceRecords=_steps.SelectMany(s=>s.SourceRecords??Array.Empty<MemoryTurn>()).GroupBy(t=>t.EventId).Select(g=>g.First()).ToArray(),
                SourceViews=_steps.SelectMany(s=>s.SourceViews??Array.Empty<ReviewMaterialView>()).Distinct().ToArray(),
                SourceVersions=_steps.SelectMany(s=>s.SourceVersions??Array.Empty<DaySourceDependency>()).Distinct().ToArray(),
                DerivedMethodSources=_steps.SelectMany(s=>s.DerivedMethodSources??Array.Empty<MethodSource>()).Distinct().ToArray(),
                MethodSourcesTracked=_steps.All(s=>s.MethodSourcesTracked) };
            var transfer=request==null?null
                :ReviewSourceSnapshot.ForTransfer(_steps.Select(s=>s.SourceSnapshot),request,taken.Json);
            // The retained read may own a logical/archive snapshot whose full
            // version footprint is wider than SourceRecords. A correction can
            // change that footprint while the original raw body is unchanged.
            // Withhold the old payload and return usable control feedback before
            // registration; a fresh read can replace this process normally.
            // An unavailable check is not proof of deletion or a lifecycle edit.
            bool transferPermitted;
            try { transferPermitted=transfer==null||transfer.IsPermitted(); }
            catch { transferPermitted=false; }
            if(!transferPermitted)
                return Empty("unavailable","retained_source_unavailable") with {
                    Json=ReviewContext.Serialize(new {operation_id=Id,status="unavailable",
                        reason="retained_source_unavailable",records=Array.Empty<object>(),
                        next_action="Use a fresh message/read/discover call without operation_id to obtain currently qualified material; the retained result was not supplied.",
                        used_calls=Calls,remaining_calls=Math.Max(0,ReviewContext.MaxCallsPerTurn-Calls),
                        remaining_reconsider=Math.Max(0,ReviewContext.MaxReconsiderPerTurn-Reconsiders),http_used=Http,deadline=Deadline}) };
            return taken with { SourceSnapshot=transfer };
        }
    }
    // Caller holds _gate. This is inspection only: no payload registration,
    // lifecycle change or material transfer. Invalid outranks any unknown step.
    private ReviewSupplyAssessment InspectSupply(MemoryStore store,DialogueRequest? request)
    {
        var assessment=ReviewSupplyAssessment.Allowed;
        foreach(var step in _steps)
        {
            bool permitted,permissionUnknown=false;
            try { permitted=store.ReviewOutcomePermitted(step,request); }
            catch { permitted=false;permissionUnknown=true; }
            if(permitted)continue;
            SourceContinuity continuity;
            try { continuity=store.CheckReviewOutcomeContinuity(step); }
            catch { continuity=SourceContinuity.Unknown; }
            if(continuity==SourceContinuity.KnownInvalid)return ReviewSupplyAssessment.Invalid;
            if(continuity==SourceContinuity.Unknown||permissionUnknown)assessment=ReviewSupplyAssessment.Unknown;
            else if(assessment==ReviewSupplyAssessment.Allowed)assessment=ReviewSupplyAssessment.Withheld;
        }
        return assessment;
    }
    private bool StopIfExpired()
    {
        if(DateTimeOffset.UtcNow<Deadline&&!Token.IsCancellationRequested)return false;
        Stop("expired");return true;
    }
    private ReviewToolOutcome WithheldReceipt(ReviewSupplyAssessment assessment)
        => Empty("unavailable",assessment==ReviewSupplyAssessment.Unknown?"source_check_unavailable":"not_available_this_turn")
            with { Json=ReviewContext.Serialize(new {operation_id=Id,status="unavailable",
                reason=assessment==ReviewSupplyAssessment.Unknown?"source_check_unavailable":"not_available_this_turn",
                used_calls=Calls,remaining_calls=Math.Max(0,ReviewContext.MaxCallsPerTurn-Calls),
                remaining_reconsider=Math.Max(0,ReviewContext.MaxReconsiderPerTurn-Reconsiders),http_used=Http,deadline=Deadline,
                records=Array.Empty<object>()}) };
    internal ReviewToolOutcome OfferResult(MemoryStore store,DialogueRequest request)
    {
        lock(_gate)
        {
            if(Closed||StopIfExpired()||_result==null)return Status();
            var assessment=InspectSupply(store,request);
            if(assessment==ReviewSupplyAssessment.Invalid){Stop("source_changed");return Status();}
            // Only an allowed inspection can attempt Take, which revalidates.
            return assessment==ReviewSupplyAssessment.Allowed?Take(store,request):WithheldReceipt(assessment);
        }
    }
    internal bool HasPermittedCompletedResult(MemoryStore store, DialogueRequest request)
    {
        lock (_gate)
        {
            if(Closed||State!="completed"||_result==null)return false;
            // Declaration probing asks only whether this turn may see it.
            // A later explicit query can permit a temporarily hidden result.
            return !Token.IsCancellationRequested&&DateTimeOffset.UtcNow<Deadline
                &&InspectSupply(store,request)==ReviewSupplyAssessment.Allowed;
        }
    }
    internal ReviewToolOutcome Status() => Empty(State,Id) with { Json=ReviewContext.Serialize(new {
        operation_id=Id,status=State,used_calls=Calls,
        remaining_calls=Math.Max(0,ReviewContext.MaxCallsPerTurn-Calls),remaining_reconsider=Math.Max(0,ReviewContext.MaxReconsiderPerTurn-Reconsiders),
        http_used=Http,deadline=Deadline,operation_status_only=true }) };
    internal void Stop(string reason="stopped") { lock(_gate) { if(Closed)return;State=reason;Question="";_result=null;_steps.Clear();InheritedSources=null;_inFlightSources=Array.Empty<MemoryTurn>();_inFlightDerivedSources=Array.Empty<MethodSource>();_stop.Cancel(); } }
    internal static ReviewToolOutcome Empty(string status,string reason)=>new(ReviewContext.Serialize(new {status,reason,records=Array.Empty<object>()}),0,0,0,0,0,0,false,IsControlReceipt:true);
    private static ReviewToolOutcome StripThought(ReviewToolOutcome outcome)
    {
        var node=JsonNode.Parse(outcome.Json)!.AsObject();
        foreach(string key in new[]{"prior_thought","prior_thought_note","prior_thought_basis"})node.Remove(key);
        node["prior_thought_status"]="not_transferred";
        return outcome with {Json=node.ToJsonString(ReviewContext.Json),SuppliesPriorThought=false};
    }
}

internal sealed record ReviewLastContinuation(
    string Mode,
    string Question,
    string Query,
    string Cursor = "",
    int Offset = 0,
    string MessageRef = "",
    string MessageScope = "",
    string HistoryScope = "",
    string HistoryRef = "",
    string RootVersion = "",
    string ThoughtDomain = "reflection",
    string ThoughtVersion = "",
    int BeforeRevision = 0,
    string SourceRef = "",
    string ArchiveId = "",
    DateTimeOffset RecordedAt = default)
{
    internal bool ShownOnly { get; init; }
}

internal sealed partial class ReviewHandoff
{
    private readonly object _gate=new();
    internal ReviewProcess? Current {get;private set;}
    private ReviewLastContinuation? _lastContinuation;
    internal ReviewLastContinuation? LastContinuation { get { lock (_gate) return _lastContinuation; } }
    internal void RememberContinuation(ReviewToolArgs args, string outcomeJson)
    {
        var next = ReadContinuation(args, outcomeJson);
        lock (_gate) _lastContinuation = next;
    }

    // The parser is shared. A spontaneous turn owns its cursor locally and
    // cannot inherit someone else's process, permissions or prior cursor.
    internal static ReviewLastContinuation? ReadContinuation(ReviewToolArgs args, string outcomeJson)
    {
        if (string.IsNullOrWhiteSpace(outcomeJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(outcomeJson);
            var root = doc.RootElement;
            string Str(string k) => root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            int Int(string k) => root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : 0;
            string nextCursor = Str("next_cursor");
            int nextOffset = Int("next_offset");
            if (nextOffset <= 0) nextOffset = Int("next_offset_utf16");
            int nextBeforeRev = Int("next_before_revision");
            if (nextCursor.Length == 0 && root.TryGetProperty("next_locator", out var nl) && nl.ValueKind == JsonValueKind.Object)
            {
                if (nl.TryGetProperty("history_cursor", out var hlc) && hlc.ValueKind == JsonValueKind.String)
                    nextCursor = hlc.GetString() ?? "";
                if (nextOffset <= 0 && nl.TryGetProperty("offset", out var nlo) && nlo.ValueKind == JsonValueKind.Number && nlo.TryGetInt32(out int lo) && lo > 0)
                    nextOffset = lo;
            }
            string sourceRef = args.SourceRefs.Count == 1 ? args.SourceRefs[0] : "";
            if (nextOffset <= 0 && root.TryGetProperty("records", out var recs) && recs.ValueKind == JsonValueKind.Array && recs.GetArrayLength() == 1)
            {
                var first = recs[0];
                if (first.ValueKind == JsonValueKind.Object)
                {
                    if (first.TryGetProperty("next_offset", out var rno) && rno.ValueKind == JsonValueKind.Number && rno.TryGetInt32(out int rn) && rn > 0)
                        nextOffset = rn;
                    if (sourceRef.Length == 0 && first.TryGetProperty("source_ref", out var sr) && sr.ValueKind == JsonValueKind.String)
                        sourceRef = sr.GetString() ?? "";
                    if (nextCursor.Length == 0 && first.TryGetProperty("next_cursor", out var rnc) && rnc.ValueKind == JsonValueKind.String)
                        nextCursor = rnc.GetString() ?? "";
                    if (first.TryGetProperty("next_locator", out var rnl) && rnl.ValueKind == JsonValueKind.Object)
                    {
                        if (nextCursor.Length == 0 && rnl.TryGetProperty("history_cursor", out var rhc) && rhc.ValueKind == JsonValueKind.String)
                            nextCursor = rhc.GetString() ?? "";
                        if (nextOffset <= 0 && rnl.TryGetProperty("offset", out var rho) && rho.ValueKind == JsonValueKind.Number && rho.TryGetInt32(out int ro) && ro > 0)
                            nextOffset = ro;
                    }
                }
            }
            bool hasMore = nextCursor.Length > 0 || nextOffset > 0 || nextBeforeRev > 0;
            return hasMore
                    ? new ReviewLastContinuation(
                        args.Mode,
                        args.Question,
                        args.Query,
                        Cursor: nextCursor,
                        Offset: nextOffset,
                        MessageRef: args.Message?.Reference ?? "",
                        MessageScope: args.Traversal?.Scope ?? "",
                        HistoryScope: args.HistoryOptions?.Scope ?? "",
                        HistoryRef: args.HistoryOptions?.Reference ?? "",
                        RootVersion: args.RootVersion,
                        ThoughtDomain: args.ThoughtDomain,
                        ThoughtVersion: args.ThoughtVersion,
                        BeforeRevision: nextBeforeRev,
                        SourceRef: sourceRef,
                        ArchiveId: args.Archive?.Id ?? "",
                        RecordedAt: DateTimeOffset.UtcNow) { ShownOnly = args.Traversal?.ShownOnly == true }
                    : null;
        }
        catch
        {
            // An unreadable receipt must not leave a previous page selected.
            return null;
        }
    }
    internal void ClearContinuation() { lock (_gate) _lastContinuation = null; }
    internal Func<BridgeConfig>? Configuration;
    internal BridgeConfig Config(DialogueRequest request)=>Configuration?.Invoke()??request.B1ReadConfig;
    internal ReviewProcess? Find(DialogueRequest request,MemoryStore store,string id="")
    {
        lock(_gate)
        {
            var p=Current;if(p==null)return null;
            if(p.Root!=DataPaths.Root()||p.ConfigRoot!=Config(request).DataDirectory||p.Session!=store.ReviewSessionIdentity)
            {p.Stop("scope_changed");Current=null;return null;}
            if(!store.GetRequestHistory(Config(request)).Any(t=>t.EventId==p.OriginEvent))
            {p.Stop("expired");Current=null;return null;}
            if(id.Length>0&&id!=p.Id)return null;
            return p;
        }
    }
    internal ReviewProcess? Cancellable(DialogueRequest request,MemoryStore store)
    {
        if(ReviewContextModes.Normalize(Config(request).ReviewContextMode)==ReviewContextModes.Off)return null;
        var p=Find(request,store);return p is {Closed:false}&&!p.Token.IsCancellationRequested?p:null;
    }
    internal void InvalidateScope(MemoryStore store,BridgeConfig config)
    {
        lock(_gate)
        {
            if(Current is { } p && (p.Root!=DataPaths.Root()||p.ConfigRoot!=config.DataDirectory||p.Session!=store.ReviewSessionIdentity))
            {p.Stop("scope_changed");Current=null;_lastContinuation=null;}
        }
    }
    internal ReviewProcess? Start(DialogueRequest request,MemoryStore store)=>request.WithReviewOwnership(()=>
    {
        lock(_gate)
        {
            if(request.ReviewBudget is { } existing&&ReferenceEquals(Current,existing))return existing;
            var previous=Current;var next=new ReviewProcess(request,store,Config(request));
            var plan=previous==null?default:request.PrepareReviewReplacement(previous,next);
            bool Publish()
            {
                if(!ReferenceEquals(Current,previous)||request.IsCancelled||next.Token.IsCancellationRequested
                    ||DateTimeOffset.UtcNow>=next.Deadline)return false;
                if(plan.Required&&(previous==null||previous.Token.IsCancellationRequested||DateTimeOffset.UtcNow>=previous.Deadline))return false;
                previous?.Stop("replaced");Current=next;request.ReviewBudget=next;return true;
            }
            bool committed=plan.Required?previous!.ReplaceCompleted(()=>plan.Commit(Publish)):Publish();
            if(!committed){next.Stop("source_changed");return null;}
            return next;
        }
    });
    internal void Stop(string reason="stopped") {lock(_gate) { Current?.Stop(reason); _lastContinuation = null; }}
    internal void Trim(MemoryStore store,BridgeConfig config)
    {lock(_gate)if(Current is { } p && !store.GetRequestHistory(config).Any(t=>t.EventId==p.OriginEvent)){p.Stop("expired");Current=null;}}
    internal bool HasRunning {get {lock(_gate)return Current?.Running==true;}}
    internal string Offer(DialogueRequest request,MemoryStore store)
    {
        var p=Find(request,store);
        if(p==null||p.OriginEvent==request.UserEventId||!request.ReviewToolEnabled
            || MemorySemantics.SkipAutomaticRecall(request.ReviewCurrentText)||!p.TryClaimNotice())return "";
        var taken=p.OfferResult(store,request);
        if(!p.Running && !taken.IsControlReceipt && taken.SourceViews!=null && taken.SourceSnapshot?.HasPointedManuscript!=true)
        {
            string supplied="";
            if(request.RegisterReviewOutcome(taken,()=>
            {
                request.ReviewHandoffSupplied=true;request.ReviewSuppliedText.Add(taken.Json);
                supplied="\n[已取得的回看材料·当前供给] "+taken.Json;
            }))return supplied;
        }
        string status=p.Status().Json;
        request.ReviewControlReceipts.Add(status);
        return "\n[近期回看操作] "+status+"。可直接回应当前话题；需要时以 operation_id 调用 review_context 的 take/status/stop，或在原余额内 read/reconsider；不自动续步。";
    }
}

internal sealed partial class MemoryStore
{
    internal string ReviewSessionIdentity=>_sessionId;
    internal bool ReviewOutcomePermitted(ReviewToolOutcome outcome,DialogueRequest? request=null)
    {
        return ReviewTransferPermitted(outcome.SourceRecords??Array.Empty<MemoryTurn>(),outcome.Json,request?.ReviewCurrentText??"",request?.B1ReadConfig)
            &&MethodSourcesPermitted(outcome.DerivedMethodSources??Array.Empty<MethodSource>(),request?.ReviewCurrentText??"",request?.B1ReadConfig);
    }
    internal bool ReviewTransferPermitted(IReadOnlyList<MemoryTurn> records,string text,string query,BridgeConfig? config)
    {
        var previousMention=_mentionReadPolicy.Value;var previousNative=_nativeDialoguePolicy.Value;
        _mentionReadPolicy.Value=null;_nativeDialoguePolicy.Value=null;
        try
        {
            using var mention=BeginMentionRequest(query,true);
            using var native=BeginNativeDialogueRequest(query,true,config);
            return ReviewRecordsStillPermitted(records)
                &&IsMentionTextAllowed(text)&&!SuppressedTextMatches(text);
        }
        finally {_mentionReadPolicy.Value=previousMention;_nativeDialoguePolicy.Value=previousNative;}
    }
    // An ordinary read cannot borrow the ambient player's scope or a native
    // linkage grant. Match the fresh autonomous view in ReviewOutboundPermitted.
    // Its later recheck remains independent of this read, including withdrawal.
    internal IDisposable BeginAutonomousReviewNativeScope(DialogueRequest request)
    {
        var previous = _nativeDialoguePolicy.Value;
        _nativeDialoguePolicy.Value = null;
        try
        {
            var scope = BeginNativeDialogueRequest(request.ReviewCurrentText, false, request.B1ReadConfig);
            return new MentionScope(() =>
            {
                scope.Dispose();
                _nativeDialoguePolicy.Value = previous;
            });
        }
        catch
        {
            _nativeDialoguePolicy.Value = previous;
            throw;
        }
    }
    internal bool ReviewOutboundPermitted(DialogueRequest request)
    {
        var previousMention=_mentionReadPolicy.Value;var previousNative=_nativeDialoguePolicy.Value;
        _mentionReadPolicy.Value=null;_nativeDialoguePolicy.Value=null;
        try
        {
            bool playerDirected = !request.IsAutonomousImpulse;
            using var mention=BeginMentionRequest(request.ReviewCurrentText,playerDirected);
            using var native=BeginNativeDialogueRequest(request.ReviewCurrentText,playerDirected,request.B1ReadConfig);
            return (playerDirected ? B1ProtocolInputsPermitted(request,request.ReviewCurrentText)
                    : OrdinaryReviewInputsPermitted(request))
                &&MethodSourcesPermitted(request.ReviewDerivedMethodSources,request)
                &&request.ReviewSuppliedText.All(t=>IsMentionTextAllowed(t)&&!SuppressedTextMatches(t));
        }
        finally {_mentionReadPolicy.Value=previousMention;_nativeDialoguePolicy.Value=previousNative;}
    }
}
