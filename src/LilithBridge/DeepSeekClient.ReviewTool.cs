using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed record ReviewToolOutcome(string Json, int ModelRequests, int PromptTokens,
    int CompletionTokens, int ReasoningTokens, int PromptCacheHitTokens, int PromptCacheMissTokens,
    bool SuppliesPriorThought, IReadOnlyList<MemoryTurn>? SourceRecords = null,
    IReadOnlyList<ReviewMaterialView>? SourceViews = null, IReadOnlyList<DaySourceDependency>? SourceVersions = null,
    bool IsControlReceipt = false, MethodSource[]? DerivedMethodSources = null, bool MethodSourcesTracked = false,
    ReviewSourceSnapshot? SourceSnapshot = null, string ReadDataVersion = "", ChatHistoryPacket? ChatHistory = null, LegacyArchivePacket? LegacyArchive = null, MethodOffer? LegacyOffer = null, DayArtifactReadPacket? DayArtifacts = null,
    LogicalMessageReadPacket? LogicalMessage = null,
    [property: System.Text.Json.Serialization.JsonIgnore] GeneratedReplySnapshot? GeneratedReply = null,
    [property: System.Text.Json.Serialization.JsonIgnore] ContextDiscoverySnapshot? ContextDiscovery = null,
    [property: System.Text.Json.Serialization.JsonIgnore] ExperienceTraversalPage? ExperienceTraversal = null,
    [property: System.Text.Json.Serialization.JsonIgnore] B1ExactReviewPage? ExactB1Read = null,
    [property: System.Text.Json.Serialization.JsonIgnore] RevisitReadPacket? RevisitRead = null,
    [property: System.Text.Json.Serialization.JsonIgnore] ThoughtReadPacket? ThoughtRead = null,
    [property: System.Text.Json.Serialization.JsonIgnore] B1DirectoryPacket? B1Directory = null,
    [property: System.Text.Json.Serialization.JsonIgnore] PaperReadPacket? PaperRead = null)
{
    internal bool InspectionBodiesOmitted { get; init; }
    internal FutureView? OpenedFuture { get; init; }
    internal ThoughtTrail? OpenedTrail { get; init; }
    internal void ObservePointedSources(DialogueRequest request)
    {
        if (IsControlReceipt || InspectionBodiesOmitted || LogicalMessage?.Status == "body_omitted"
            || SourceSnapshot?.HasPointedManuscript != true) return;
        SourceSnapshot.ObservePointedSources(request);
    }
}

// The child payload's immutable permission footprint, independent of main-owner
// cancellation. An authorized read may finish under its own operation lifetime.
internal sealed class ReviewSourceSnapshot
{
    private readonly MemoryStore _store;
    private readonly MethodSource[] _derived;
    private readonly MemoryTurn[] _records;
    private readonly string _text,_query,_root,_session,_configRoot;
    private readonly Func<BridgeConfig> _configuration;
    private readonly ReviewProcess? _operation;
    // A new execution grant never extends the absolute lease of inherited data.
    private readonly DateTimeOffset? _operationDeadline;
    private readonly bool _authorized,_methodTracked;
    private readonly MethodCapabilityOwner? _capability;
    private readonly long _generation;
    private readonly SessionReadMethodOwner? _methods;
    private readonly long? _epoch;
    private readonly ReviewSourceSnapshot? _nextTransfer;
    private readonly Func<bool>[] _workChecks;
    private readonly ChatHistoryPacket? _chatHistory;
    private readonly LegacyArchivePacket? _legacyArchive;
    private readonly DayArtifactReadPacket? _dayArtifacts;
    private readonly RevisitReadPacket? _revisit;
    private readonly ThoughtReadPacket? _thoughtRead;
    private readonly B1DirectoryPacket? _b1Directory;
    private readonly ThoughtTrail? _trail;
    private readonly PaperReadPacket? _paperRead;
    private readonly PaperTraceStore? _paperStore;
    private readonly B1ExactReviewPage? _exactB1;
    private readonly LogicalMessageReadPacket? _logicalMessage;
    private readonly ContextDiscoverySnapshot? _contextDiscovery;
    private readonly ExperienceTraversalPage? _experienceTraversal;
    private readonly DialogueRequest? _historyOwner;
    // Archive discovery shares the existing read-only logical-material dispatch
    // footprint without activating a new history budget or writable aliases.
    internal bool HasLogicalMessage => _logicalMessage != null || _contextDiscovery != null || _experienceTraversal != null || _nextTransfer?.HasLogicalMessage == true;
    internal bool HasPointedManuscript => _logicalMessage?.Pointed != null || _nextTransfer?.HasPointedManuscript == true;
    internal void ObservePointedSources(DialogueRequest request)
    {
        // A retained Take can carry several read steps. Keep the edition and
        // its gesture revocable without adding manuscript text to speech.
        foreach (var step in Flatten(new[] { this }))
        {
            if (step._logicalMessage is not { Pointed: {} page } packet) continue;
            var seen = request.PrivateLineToolDependencies;
            var source = new PrivateLineDependency("encounter_draft", page.Position.Edition, page.Position.Digest);
            var gesture = new PrivateLineDependency("utterance", page.EventId, packet.MemberVersions[page.EventId]);
            if (!seen.Contains(source)) seen.Add(source);
            if (!seen.Contains(gesture)) seen.Add(gesture);
        }
    }
    internal bool HasExactB1=>_exactB1!=null||_nextTransfer?.HasExactB1==true;
    // Preserve the actual wording used to open the directory. It remains
    // part of the permission check and is never turned into a new query.
    internal string ThoughtDirectoryQuestion => _thoughtRead?.Options.Scope == "focus" ? _text : "";
    // Formatting a page may allocate handles before clipping it to the request
    // budget. Only a row on the final, registered page is a follow-up target.
    internal ThoughtReadItem? ListedThought(ReviewCandidateHandle handle)
    {
        var row = _thoughtRead?.Items.FirstOrDefault(i => i.Material.Ref.Key == handle.HistoryRef
            && i.Material.VersionFingerprint == handle.VersionFingerprint);
        // Logical messages resolve by key. Revalidate their versioned source
        // before crossing into that reader. Thought reads check the version directly.
        return row is { MessageRef.Length: > 0 } && !IsPermitted() ? null : row;
    }
    internal bool HasDayArtifacts=>_dayArtifacts!=null||_nextTransfer?.HasDayArtifacts==true;
    internal bool HasChatHistory => _chatHistory != null || _legacyArchive != null || _dayArtifacts != null || _revisit != null || _thoughtRead != null || _b1Directory != null || _trail != null || _experienceTraversal?.PersonalReading != null || _paperRead != null || _nextTransfer?.HasChatHistory == true;
    internal ReviewSourceSnapshot(BridgeConfig config,DialogueRequest request,MemoryStore store,
        string text,IReadOnlyList<MemoryTurn> records,MethodSource[] derived,MethodOffer? offer,ChatHistoryPacket? chatHistory=null,LegacyArchivePacket? legacyArchive=null,DayArtifactReadPacket? dayArtifacts=null,B1ExactReviewPage? exactB1=null,LogicalMessageReadPacket? logicalMessage=null,ContextDiscoverySnapshot? contextDiscovery=null,ExperienceTraversalPage? experienceTraversal=null,RevisitReadPacket? revisit=null,ThoughtReadPacket? thoughtRead=null,B1DirectoryPacket? b1Directory=null,PaperReadPacket? paperRead=null,Func<bool>? checkPage=null,ThoughtTrail? trail=null)
    {
        _store=store;_derived=derived.Distinct().ToArray();_records=records.Select(t=>t.Copy()).ToArray();
        _text=text;_query=request.ReviewCurrentText;_root=DataPaths.Root();
        _session=store.ReviewSessionIdentity;_configRoot=config.DataDirectory;
        _configuration=request.ReviewHandoff?.Configuration??(()=>config);
        _operation=request.ReviewBudget;_operationDeadline=_operation?.Deadline;_authorized=request.ReviewAuthorizedTurn;
        // Frozen before this result exists; later Take must retain these inputs.
        _nextTransfer=_operation?.InheritedSources;
        _methodTracked=offer!=null||_derived.Length>0;
        _capability=request.MethodCapability;_generation=offer?.CapabilityGeneration??request.MethodCapabilityGeneration;
        _methods=offer?.Owner??request.MethodOwner;_epoch=request.MethodProtocolEpoch??offer?.Epoch;
        _workChecks=checkPage==null ? request.StorySupplyChecks.ToArray() : request.StorySupplyChecks.Append(checkPage).ToArray();_chatHistory=chatHistory;_legacyArchive=legacyArchive;_dayArtifacts=dayArtifacts;_revisit=revisit;_thoughtRead=thoughtRead;_b1Directory=b1Directory;_trail=trail;_paperRead=paperRead;_paperStore=request.PaperTraces;_exactB1=exactB1;_logicalMessage=logicalMessage;_contextDiscovery=contextDiscovery;_experienceTraversal=experienceTraversal;_historyOwner=chatHistory==null&&legacyArchive==null&&dayArtifacts==null&&logicalMessage==null&&contextDiscovery==null&&experienceTraversal==null&&revisit==null&&thoughtRead==null&&b1Directory==null&&trail==null&&paperRead==null?null:request;
    }
    private ReviewSourceSnapshot(ReviewSourceSnapshot origin,DialogueRequest request,string text,ReviewSourceSnapshot? next,
        ReviewProcess? operation,DateTimeOffset? deadline)
    {
        _store=origin._store;_derived=origin._derived;_records=origin._records;
        _text=text;_query=request.ReviewCurrentText;_root=origin._root;_session=origin._session;_configRoot=origin._configRoot;
        _configuration=origin._configuration;_operation=operation;_operationDeadline=deadline;_authorized=request.ReviewAuthorizedTurn;
        _methodTracked=origin._methodTracked;_capability=origin._capability;_generation=origin._generation;
        _methods=origin._methods;_epoch=origin._epoch;_nextTransfer=next;
        _workChecks=origin._workChecks;_chatHistory=origin._chatHistory;_legacyArchive=origin._legacyArchive;_dayArtifacts=origin._dayArtifacts;_revisit=origin._revisit;_thoughtRead=origin._thoughtRead;_b1Directory=origin._b1Directory;_trail=origin._trail;_paperRead=origin._paperRead;_paperStore=origin._paperStore??request.PaperTraces;_exactB1=origin._exactB1;_logicalMessage=origin._logicalMessage;_contextDiscovery=origin._contextDiscovery;_experienceTraversal=origin._experienceTraversal;_historyOwner=origin._chatHistory==null&&origin._legacyArchive==null&&origin._dayArtifacts==null&&origin._logicalMessage==null&&origin._contextDiscovery==null&&origin._experienceTraversal==null&&origin._revisit==null&&origin._thoughtRead==null&&origin._b1Directory==null&&origin._trail==null&&origin._paperRead==null?null:request;
    }
    private static ReviewSourceSnapshot[] Flatten(IEnumerable<ReviewSourceSnapshot?> snapshots)
    {
        var result=new List<ReviewSourceSnapshot>();
        var seen=new HashSet<ReviewSourceSnapshot>(ReferenceEqualityComparer.Instance);
        foreach(var head in snapshots)
            for(var step=head;step!=null&&seen.Add(step);step=step._nextTransfer)result.Add(step);
        return result.ToArray();
    }
    internal bool UsesOperation(ReviewProcess operation)=>Flatten(new[]{this}).Any(s=>ReferenceEquals(s._operation,operation));
    // Only the current owner's already supplied dependency chain is copied.
    // Callers must validate the old chain and serialize publication with Stop.
    internal static ReviewSourceSnapshot? ForReplacement(IEnumerable<ReviewSourceSnapshot> snapshots,
        DialogueRequest request,ReviewProcess previous,ReviewProcess next)
    {
        ReviewSourceSnapshot? result=null;
        foreach(var snapshot in Flatten(snapshots).Reverse())
        {
            bool replace=ReferenceEquals(snapshot._operation,previous);
            var operation=replace?next:snapshot._operation;
            var deadline=snapshot._operationDeadline??snapshot._operation?.Deadline;
            if(replace&&(!deadline.HasValue||next.Deadline<deadline.Value))deadline=next.Deadline;
            result=new(snapshot,request,snapshot._text,result,operation,deadline);
        }
        return result;
    }
    // Retained Take is a new supply. Flatten every inherited link, including
    // dependencies of a later derived result, rather than dropping nested tails.
    internal static ReviewSourceSnapshot? ForTransfer(IEnumerable<ReviewSourceSnapshot?> snapshots,DialogueRequest request,string text)
    {
        ReviewSourceSnapshot? result=null;
        foreach(var snapshot in Flatten(snapshots).Reverse())
            result=new(snapshot,request,text,result,snapshot._operation,snapshot._operationDeadline);
        return result;
    }
    internal bool IsPermitted()=>TryUse(()=>true);
    internal bool TryUse(Func<bool> use)=>TryUseMany(new[]{this},use);
    internal static bool TryUseMany(IEnumerable<ReviewSourceSnapshot> snapshots,Func<bool> use)
        =>PrepareUseMany(snapshots)(use);
    internal static Func<Func<bool>,bool> PrepareUseMany(IEnumerable<ReviewSourceSnapshot> snapshots)
    {
        // Configuration publication can take the capability lock. Resolve every
        // transfer step's live config before entering any source/capability lock.
        var checks=new List<(ReviewSourceSnapshot Snapshot,BridgeConfig Config,bool WorkAllowed)>();
        foreach(var step in Flatten(snapshots))
        {
            var config = step._configuration();
            // Do not acquire B1 under the source lock. The method generation
            // also binds B1 revocations and is checked again at dispatch.
            bool allowed = step._experienceTraversal?.PersonalReading == null
                || config.B1CapabilityOwner?.Permits(config.B1CapabilityGeneration) == true;
            checks.Add((step,config,allowed && step.WorkPermitted()));
        }
        return use=> {
            bool Apply(int index)=>index==checks.Count?use()
                :checks[index].Snapshot.TryUsePrepared(checks[index].Config,checks[index].WorkAllowed,()=>Apply(index+1));
            return Apply(0);
        };
    }
    private bool WorkPermitted()
    {
        try { return _workChecks.All(check=>check()); }
        catch { return false; }
    }
    private bool TryUsePrepared(BridgeConfig config,bool workAllowed,Func<bool> use)
    {
        // Operation stop/deadline/scope remain local. No parent IsCancelled gate.
        bool ScopePermitted()=>workAllowed&&_root==DataPaths.Root()&&_session==_store.ReviewSessionIdentity
            &&_configRoot==config.DataDirectory
            && (_experienceTraversal?.PersonalReading is not {} personal ||
                _historyOwner is { CanReadTrail: true, IsAutonomousImpulse: false }
                && _historyOwner.UserEventId == personal.ExcludedEventId
                && _capability?.Permits(_generation) == true)
            &&(_logicalMessage?.Pointed == null || _historyOwner is { IsAutonomousImpulse: false, CanUseEncounterText: true })
            &&(_logicalMessage?.EditionRead is not {} edition || _historyOwner is { CanUseEncounterText: true }
                && _historyOwner.Id == edition.Owner && _historyOwner.IsAutonomousImpulse == _logicalMessage.ProgramRead)
            &&(_chatHistory==null&&_legacyArchive==null&&_dayArtifacts==null&&_revisit==null&&_thoughtRead==null&&_b1Directory==null&&_trail==null&&_paperRead==null||_capability?.Permits(_generation)==true)
            && (_logicalMessage?.PendingRead?.Permitted(_historyOwner, config) != false)
            &&(_logicalMessage?.DraftRead is not {} draft || _historyOwner != null
                && _historyOwner.Id == draft.RequestId && ReferenceEquals(_historyOwner.DraftAtHand, draft.Line))
            &&(_historyOwner==null || !_historyOwner.IsCancelled
                &&ReferenceEquals(_historyOwner.ReviewStore,_store)&&_historyOwner.ReviewSessionIdentity==_session
                &&_historyOwner.ReviewDataRoot==_root&&_historyOwner.ReviewConfigRoot==_configRoot)
            &&(_operation==null||!_operation.Token.IsCancellationRequested&&DateTimeOffset.UtcNow<_operation.Deadline)
            &&(!_operationDeadline.HasValue||DateTimeOffset.UtcNow<_operationDeadline.Value)
            &&ReviewContextModes.Normalize(config.ReviewContextMode)!=ReviewContextModes.Off
            &&(ReviewContextModes.Normalize(config.ReviewContextMode)==ReviewContextModes.OnDemand||_authorized)
            &&(!_methodTracked||config.SessionReadMethodsEnabled
                &&_capability?.Permits(_generation)!=false&&(_epoch==null||_methods?.Snapshot().Epoch==_epoch));
        if(!ScopePermitted())return false;
        return _store.TryUseReviewSources(_derived,_records,_text,_query,config,()=>
        {
            // Source lock -> existing short capability boundary; neither waits for
            // the returned HTTP task. Publication cannot cross check/start here.
            bool UseTraversal()
            {
                bool Check(Func<bool> next)=>_store.TryUseExperienceTraversal(_experienceTraversal!,_query,config,next);
                return _historyOwner?.MeasureTraversalCheck(Check,use) ?? Check(use);
            }
            bool QualifiedUse()=>_trail!=null?_store.TryUseThoughtTrail(_trail,_query,config,use):_paperRead!=null?_store.TryUsePaperRead(_paperStore,_paperRead,_query,config,use):_b1Directory!=null?_store.TryUseB1Directory(_b1Directory,_query,config,use):_thoughtRead!=null?_store.TryUseThoughtRead(_thoughtRead,_query,config,use):_revisit!=null?_store.TryUseRevisitRead(_revisit,_query,config,use):_experienceTraversal!=null?UseTraversal():_contextDiscovery!=null?_store.TryUseContextDiscovery(_contextDiscovery,_query,config,use):_exactB1!=null?_store.TryUseExactB1(_exactB1,_query,config,use):_dayArtifacts!=null?_store.TryUseDayArtifacts(_dayArtifacts,_query,config,use):_legacyArchive!=null?_store.TryUseLegacyArchive(_legacyArchive,_query,config,use):_chatHistory==null?use():_store.TryUseChatRelationshipHistory(_chatHistory,_query,config,use);
            bool Apply()=>ScopePermitted()&&(_logicalMessage==null?QualifiedUse():
                _store.TryUseLogicalMessageRead(_logicalMessage,_query,config,QualifiedUse));
            return (_methodTracked||_chatHistory!=null||_legacyArchive!=null||_dayArtifacts!=null||_revisit!=null||_thoughtRead!=null||_b1Directory!=null||_trail!=null||_paperRead!=null||_experienceTraversal?.PersonalReading!=null)&&_capability!=null?_capability.WithBoundary(Apply):Apply();
        });
    }
}

internal sealed partial class DeepSeekClient
{
    private static bool CanReviewPointed(DialogueRequest request, BridgeConfig config) =>
        !request.IsAutonomousImpulse && request.CanUseEncounterText && config.SealedEncounterEnabled
        && config.LongTermMemoryEnabled && config.ExperienceArchiveEnabled;

    private static bool IsContinuityReference(string value) =>
        value.Equals("previous_session", StringComparison.OrdinalIgnoreCase)
        || value.Equals("before_window", StringComparison.OrdinalIgnoreCase)
        || value.Equals("#older", StringComparison.OrdinalIgnoreCase)
        || value.Equals("draft_context", StringComparison.OrdinalIgnoreCase)
        || PendingNoteReview.IsHandle(value)
        || value.StartsWith("#edition-", StringComparison.Ordinal)
        || value.Equals("my_pages", StringComparison.OrdinalIgnoreCase)
        || value.Equals("my_replies", StringComparison.OrdinalIgnoreCase)
        || value.Equals("my_trail", StringComparison.OrdinalIgnoreCase)
        || value.Equals("#draft_more", StringComparison.OrdinalIgnoreCase)
        || value.Equals("#earlier", StringComparison.OrdinalIgnoreCase)
        || value.Equals("#received", StringComparison.OrdinalIgnoreCase)
        || value.Equals("#day", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("#T", StringComparison.OrdinalIgnoreCase);

    private static ReviewToolOutcome ExecuteContinuityRead(BridgeConfig config, DialogueRequest request,
        ReviewToolArgs args, MemoryStore owner, MethodSource[] derived, MethodOffer? offer, CancellationToken token)
    {
        if (args.Mode != "read" || args.SourceRefs.Count != 1 || args.IncludePriorThought || args.Offset != 0)
            return ReviewProcess.Empty("invalid_arguments", "continuity_read_requires_one_reference");
        if (request.IsCancelled || !request.ReviewToolEnabled
            || !ReferenceEquals(request.ReviewStore, owner) || request.ReviewSessionIdentity != owner.ReviewSessionIdentity
            || request.ReviewDataRoot != DataPaths.Root() || request.ReviewConfigRoot != config.DataDirectory)
            return ReviewProcess.Empty("unavailable", "continuity_owner_mismatch");
        var locator = args.SourceRefs[0];
        bool before = locator.StartsWith("#prev-", StringComparison.Ordinal);
        if (before || locator.Equals("my_trail", StringComparison.OrdinalIgnoreCase))
        {
            if (!request.CanReadTrail || before && args.Query.Length != 0)
                return ReviewProcess.Empty("unavailable", "no_matching_retained_trail");
            var trail = before ? owner.ReadBeforeTrailInput(request, locator)
                : args.ThoughtDomain == "personal_links" ? owner.ReadCitationTrail(request, args.ThoughtVersion)
                : args.ThoughtDomain == "trail_history" ? owner.ReadTrailHistory(request, args.ThoughtVersion)
                : owner.ReadThoughtTrail(request, args.Query, args.Question);
            if (trail == null)
                return ReviewProcess.Empty("unavailable", "no_matching_retained_trail");
            var trailSnapshot = new ReviewSourceSnapshot(config, request, owner, args.Question, Array.Empty<MemoryTurn>(),
                derived, offer, trail: trail);
            if (!trailSnapshot.IsPermitted()) return ReviewProcess.Empty("unavailable", "source_changed");
            return new ReviewToolOutcome(trail.Json, 0, 0, 0, 0, 0, 0, false, SourceSnapshot: trailSnapshot,
                ReadDataVersion: MemoryStore.SemanticTextHash(trail.Json)) { OpenedTrail = trail };
        }
        if (locator.Equals("my_pages", StringComparison.OrdinalIgnoreCase))
        {
            if (!request.CanSeekFuture || request.SeekFuture?.Invoke(args.Query, args.Question) is not { } selected)
                return ReviewProcess.Empty("unavailable", "no_matching_private_page");
            var snap = new ReviewSourceSnapshot(config, request, owner, args.Question, Array.Empty<MemoryTurn>(),
                derived, offer, checkPage: () => request.ViewPermitted?.Invoke(selected) == true);
            if (!snap.IsPermitted()) return ReviewProcess.Empty("unavailable", "source_changed");
            var page = selected.Thread;
            object Written(FutureEntry e) => new { at = e.WrittenAt.ToLocalTime(), thought = e.Text,
                when = e.Occasion == page.Head.Occasion ? null : e.Occasion };
            string reading = ReviewContext.Serialize(new
            {
                later = selected.Later,
                private_page = Written(page.Head), when = page.Head.Occasion,
                manuscript = page.Head.KeptDraft != null && request.CanUseEncounterText
                    ? "这页还夹了一版存稿，可另用 encounter_text 的 read_kept 翻开。" : null,
                reading = page.Head.Reading is { } method && (!method.UsesEdition
                    || page.Head.KeptDraft != null && request.CanUseEncounterText) ? method.Offer(request) : null,
                earlier = selected.IncludePrevious ? Written(page.Leaves[page.Leaves.Length - 2]) : null,
                meaning = selected.Via=="try_back" ? "这是你们那次的交谈。要看省略的部分可以翻 draft_context。"
                    + (selected.NextWord.Length > 0 && request.CanWriteFuture
                       ? "想接着写在这页上，用 leave_for_later。text 留给自己，when 写下次想试的场合，照旧就填 revise。"
                       : "")
                    : selected.Via=="try_open" ? "你曾想找个机会试一次。现在自己翻到这页，以后碰上仍会提醒。"
                    : selected.Via=="after_talk" ? "先列后来收到的输入，下面是你事前写的。想看那次交谈，可翻 draft_context。"
                    : selected.Via=="unfold_now" ? "这是你在这次输入前写下的。draft_context 能回到当时。"
                    : selected.Via=="after_card" ? "你刚翻过这张信笺。这页是它收下之前写的，draft_context 能看留稿那次交谈。"
                    : "你当时私下留给自己的想法。想看那时的交谈，可以翻 draft_context。"
            });
            return new ReviewToolOutcome(reading, 0, 0, 0, 0, 0, 0, false, SourceSnapshot: snap,
                ReadDataVersion: MemoryStore.SemanticTextHash(reading)) { OpenedFuture = selected };
        }
        LogicalMessageReadPacket? packet;
        bool earlier = locator.Equals("#earlier", StringComparison.OrdinalIgnoreCase);
        if (locator.Equals("#received", StringComparison.OrdinalIgnoreCase))
        {
            if (!request.CanReadPreviousConversation || request.PreviousReply is not {} receipt)
                return ReviewProcess.Empty("unavailable", "no_received_reply_on_this_page");
            var read = args with { Mode = "message", SourceRefs = Array.Empty<string>(),
                Message = new LogicalMessageReadOptions("generated/" + receipt.Key) };
            return ExecuteGeneratedReplyRead(config, request, read, owner, token, derived, offer, receipt.Version);
        }
        bool moreDraft = locator.Equals("#draft_more", StringComparison.OrdinalIgnoreCase);
        if (locator.Equals("my_replies", StringComparison.OrdinalIgnoreCase))
            packet = args.ReplyPlace is { } place
                ? owner.ReadReplySequence(request, config, place, args.Query, token)
                : owner.ReadOwnRepliesRegarding(request, config, args.Query, args.Question, token);
        else if (PendingNoteReview.IsHandle(locator))
            packet = args.Query.Length == 0 ? owner.OpenPendingConversation(request, config, locator) : null;
        else if (locator.StartsWith("#edition-", StringComparison.Ordinal))
        {
            if (request.ResolveEditionRead(locator) is not {} edition)
                return ReviewProcess.Empty("unavailable", "edition_not_in_this_request");
            packet = owner.ReadEditionConversation(request.ReviewCurrentText, config, request.IsAutonomousImpulse, edition);
            if (packet is { DraftMaterialOmitted: true } && request.CanStartReviewRead)
                packet = packet with { NextEditionRead = request.RegisterEditionRead(
                    edition with { Offset = edition.Offset + packet.Units.Count }) };
        }
        else if (moreDraft || locator.Equals("draft_context", StringComparison.OrdinalIgnoreCase))
        {
            if (!request.CanReadDraftConversation || request.DraftAtHand is not {} line)
                return ReviewProcess.Empty("unavailable", "draft_not_in_this_request");
            var read = moreDraft ? request.MoreDraft : owner.CaptureDraftRead(request, line);
            if (read == null || read.RequestId != request.Id || !ReferenceEquals(read.Line, line))
                return ReviewProcess.Empty("unavailable", "draft_page_not_in_this_request");
            packet = owner.ReadDraftConversation(request.ReviewCurrentText, config, request.IsAutonomousImpulse, read);
            if (packet is { DraftMaterialOmitted: true } && request.CanStartReviewRead)
                packet = packet with { OfferMoreDraft = true, SlimSchema = request.RequestConfig.ReviewContextSlimSchema };
        }
        else if (locator.Equals("before_window", StringComparison.OrdinalIgnoreCase)
            || locator.Equals("#older", StringComparison.OrdinalIgnoreCase))
        {
            bool more = locator.StartsWith('#');
            if (!request.CanReadPreviousConversation || request.HistoryEdge is not {} edge
                || more && request.EarlierConversation?.Window != edge)
                return ReviewProcess.Empty("unavailable", "window_edge_not_available");
            packet = owner.ReadConversationPage(request.ReviewCurrentText, config, request.IsAutonomousImpulse,
                more ? request.EarlierConversation : null, edge, args.Query);
        }
        else if (earlier || locator.Equals("previous_session", StringComparison.OrdinalIgnoreCase))
        {
            if (!request.CanReadPreviousConversation || earlier && request.EarlierConversation == null)
                return ReviewProcess.Empty("unavailable", "continuity_source_not_available");
            packet = owner.ReadPreviousConversation(request.ReviewCurrentText, config,
                request.IsAutonomousImpulse, earlier ? request.EarlierConversation : null);
            if (packet != null && !earlier)
                packet = packet with { PreviousReply = owner.CapturePreviousReply(packet, request.ReviewCurrentText, config) };
        }
        else
        {
            if (request.IsAutonomousImpulse || !request.ThoughtSourceHandles.TryGetValue(locator, out var source))
                return ReviewProcess.Empty("unavailable", "thought_handle_not_in_this_request");
            packet = owner.ReadContinuityMessages(request.ReviewCurrentText, config, source);
        }
        if (packet == null) return ReviewProcess.Empty("unavailable", "continuity_source_not_available");
        if ((packet.PreviousSession || packet.Window != null) && CanReviewPointed(request, config))
            packet = packet with { OfferPointed = true, SlimSchema = request.RequestConfig.ReviewContextSlimSchema };
        var snapshot = new ReviewSourceSnapshot(config, request, owner, args.Question,
            Array.Empty<MemoryTurn>(), derived, offer, logicalMessage: packet);
        if (!snapshot.IsPermitted()) return ReviewProcess.Empty("unavailable", "source_changed");
        string json = packet.Json;
        return new(json, 0, 0, 0, 0, 0, 0, false, SourceSnapshot: snapshot,
            ReadDataVersion: MemoryStore.SemanticTextHash(json), LogicalMessage: packet, MethodSourcesTracked: false);
    }

    // The slim tool expands archive_search + ref as one exchange. Only its
    // explicit anchor is being pointed at. Keep the original traversal proof
    // and cursor, and check the independently rendered quotation alongside it.
    private static ReviewToolOutcome WithPointedExchange(ReviewToolOutcome outcome, BridgeConfig config,
        DialogueRequest request, ReviewToolArgs args, MemoryStore owner, MethodSource[] derived, MethodOffer? offer,
        CancellationToken token)
    {
        if (args.Message is not { ReadPointedManuscript: true } message
            || args.Traversal is not { Scope: "exchange", Cursor.Length: 0 } options
            || outcome.ExperienceTraversal is not { EntryStart: 0, OffsetStart: 0, Entries.Count: > 0 } page
            || page.Graph.Nodes[0].Reference != message.Reference
            || page.Graph.Nodes[0].Unit is not { Members.Count: 1 } unit
            || !ManuscriptReference.RecordedOn(unit.Members[0])) return outcome;
        var exact = owner.ReadLogicalMessage(request.ReviewCurrentText, config, message);
        if (exact.Pointed is not {} pointed || exact.Units[0].VersionFingerprint != unit.VersionFingerprint)
            return outcome;

        int limit = page.PageBytes;
        string Render(ExperienceTraversalPage current)
        {
            var entries = current.Entries.ToArray();
            entries[0] = ContextDiscoveryScope.Attach(entries[0], "pointed_manuscript", pointed.Projection());
            return (current with { Entries = entries, PageBytes = limit }).Json;
        }
        string json = Render(page);
        if (Encoding.UTF8.GetByteCount(json) > limit)
        {
            // Reserve space through the existing paginator. Never cut the
            // serialized JSON or borrow from a later page's reading budget.
            int reserve = Encoding.UTF8.GetByteCount(json) - Encoding.UTF8.GetByteCount(page.Json);
            if (limit - reserve < 4096) return outcome;
            var smaller = owner.CaptureExperienceTraversal(request.ReviewCurrentText, message.Reference,
                config, options with { PageBytes = limit - reserve }, token, out _);
            if (smaller == null || smaller.Graph.Fingerprint != page.Graph.Fingerprint || smaller.Entries.Count == 0)
                return outcome;
            page = smaller;
            json = Render(page);
            if (Encoding.UTF8.GetByteCount(json) > limit) return outcome;
        }
        var snapshot = new ReviewSourceSnapshot(config, request, owner, args.Question,
            Array.Empty<MemoryTurn>(), derived, offer, logicalMessage: exact, experienceTraversal: page);
        if (!snapshot.IsPermitted()) return ReviewProcess.Empty("unavailable", "source_changed");
        return outcome with { Json = json, ReadDataVersion = MemoryStore.SemanticTextHash(json),
            SourceSnapshot = snapshot, ExperienceTraversal = page };
    }

    // Offline seam after early validation, immediately before the final source gate.
    internal Action<string>? ReviewSourceBoundaryForTests {get;set;}
    // Derivation follows every carrier (question, nested steps and note), not
    // only the records retrieved by the read. The offer belongs to this HTTP.
    private async Task<ReviewToolOutcome> ExecuteReviewToolAsync(BridgeConfig config,
        DialogueRequest request,PendingNativeCall call,MemoryStore owner,CancellationToken token,
        HistoryProjectionSummary historyProjection)
    {
        // The sender no longer owns the scopes used to compose the first packet.
        // Select only what an autonomous continuation can actually carry. Never
        // use the model's search text to grant a player-directed exception.
        using var mention = request.IsAutonomousImpulse ? owner.ForWorkIn(request) : null;
        using var native = request.IsAutonomousImpulse ? owner.BeginAutonomousReviewNativeScope(request) : null;
        var offer=call.MethodSnapshot??request.MethodHttpOffer;
        var derived=(offer?.Sources??Array.Empty<MethodSource>()).Concat(request.MethodProtocolSources)
            .Concat(request.ReviewDerivedMethodSources).Distinct().ToArray();
        bool tracked=offer is {TrackingError.Length:0} && !request.ReviewDerivationUntracked
            &&owner.MethodSourcesPermitted(derived,request);
        request.ReviewBudget?.CaptureDerivedSources(derived);
        var outcome=await ExecuteReviewToolCoreAsync(config,request,call,owner,token,historyProjection,derived,offer).ConfigureAwait(false);
        if (!request.IsAutonomousImpulse && call.Review != null && !outcome.IsControlReceipt)
            request.ReviewHandoff?.RememberContinuation(call.Review, outcome.Json);
        return outcome with {DerivedMethodSources=derived,MethodSourcesTracked=tracked&&outcome.OpenedFuture==null&&outcome.OpenedTrail==null&&outcome.SourceSnapshot?.HasPointedManuscript!=true&&outcome.LogicalMessage?.CrossSessionRead!=true&&call.Review?.Mode is not ("discover" or "history" or "archive" or "artifact" or "revisit" or "thought" or "paper" or "message")
            &&call.Review?.SourceRefs.Any(r=>r.StartsWith("b1:",StringComparison.Ordinal))!=true};
    }
    /// <summary>
    /// Executes one already-validated review_context call. Materials are read
    /// through MemoryStore only; reconsider adds at most one extra model request
    /// with no tools. Failures return a structured tool status and let the main
    /// model finish the turn with what it already has.
    /// </summary>
    private async Task<ReviewToolOutcome> ExecuteReviewToolCoreAsync(BridgeConfig config,
        DialogueRequest request, PendingNativeCall call, MemoryStore owner, CancellationToken token,
        HistoryProjectionSummary historyProjection,MethodSource[] derived,MethodOffer? offer)
    {
        ReviewToolArgs args = call.Review!;
        if (args.SourceRefs.Any(r => IsContinuityReference(r) || r.StartsWith("#prev-", StringComparison.Ordinal)))
        {
            token.ThrowIfCancellationRequested();
            return ExecuteContinuityRead(config, request, args, owner, derived, offer, token);
        }
        if (args.Mode == "discover" || args.Mode == "reconsider" && args.Discovery?.ExchangeRef != null)
        {
            var reading = await ExecuteContextDiscoveryAsync(config,request,args,owner,token,derived,offer).ConfigureAwait(false);
            return args.Mode == "reconsider"
                ? await AnotherTakeAsync(config,request,reading,historyProjection,token,args.Discovery!.WithoutPersona).ConfigureAwait(false) : reading;
        }
        if(args.SourceRefs.Any(r=>r.StartsWith("b1:",StringComparison.Ordinal)))
        {
            token.ThrowIfCancellationRequested();
            if(args.Mode!="read" || args.SourceRefs.Count!=1 || args.IncludePriorThought)
                return ReviewProcess.Empty("invalid_arguments","b1_exact_read_requires_single_reference_and_no_prior_thought");
            if(!request.ReviewToolEnabled || !ReferenceEquals(request.ReviewStore,owner)
                ||request.ReviewSessionIdentity!=owner.ReviewSessionIdentity||request.ReviewDataRoot!=DataPaths.Root()
                ||request.ReviewConfigRoot!=config.DataDirectory)
                return ReviewProcess.Empty("unavailable","b1_exact_owner_mismatch");
            var page=owner.ReadExactB1(args.SourceRefs[0][3..],args.Offset,request.ReviewCurrentText,config);
            var snapshot=new ReviewSourceSnapshot(config,request,owner,args.Question,Array.Empty<MemoryTurn>(),derived,offer,exactB1:page);
            if(!snapshot.IsPermitted())return ReviewProcess.Empty("unavailable","source_changed");
            return new(page.Json,0,0,0,0,0,0,false,SourceSnapshot:snapshot,ReadDataVersion:page.Fingerprint,ExactB1Read:page);
        }
        if(args.Mode=="thought")return ExecuteThoughtRead(config,request,args,owner,token,derived,offer);
        if(args.Mode=="paper")return ExecutePaperRead(config,request,args,owner,token,derived,offer);
        if(args.Mode=="revisit")return ExecuteRevisitRead(config,request,args,owner,token,derived,offer);
        if(args.Mode=="artifact")return ExecuteDayArtifacts(config,request,args,owner,token,derived,offer);
        if(args.Mode=="archive")return ExecuteLegacyArchive(config,request,args,owner,token,derived,offer);
        if(args.Mode=="history")return ExecuteChatRelationshipHistory(config,request,args,owner,token,derived,offer);
        if (args.Mode == "message")
        {
            if (args.Message is {} message && CanReviewPointed(request, config))
                args = args with { Message = message with { ReadPointedManuscript = true } };
            var read = ExecuteLogicalMessageRead(config,request,args,owner,token,derived,offer);
            return WithPointedExchange(read, config, request, args, owner, derived, offer, token);
        }
        int promptTokens = 0, completionTokens = 0, reasoningTokens = 0, cacheHits = 0, cacheMisses = 0;
        int modelRequests = 0;
        string beforeRead = args.Mode == "read" ? owner.ReviewReadDataVersion() : "";
        ReviewSourceSnapshot? sourceSnapshot=null;
        try
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<MemoryTurn> records;
            var missingRefs = new List<string>();
            int effectiveMax = Math.Clamp(config.ReviewMaxRecords, 1, ReviewContext.MaxRecordsLimit);
            bool moreRecords = false;
            SemanticRecallResult? discovery=null;
            LogicalMessageReadPacket? logicalMessages = null;
            if (args.SourceRefs.Count > 0)
            {
                var ids = new List<string>();
                foreach (string reference in args.SourceRefs)
                {
                    if (request.ReviewSourceRecords.TryGetValue(reference, out MemoryTurn? turn))
                        ids.Add(turn.EventId);
                    else missingRefs.Add(reference);
                }
                records = owner.GetReviewRecordsByIds(ids);
            }
            else
            {
                string query = args.Query.Length > 0 ? args.Query + " " + args.Question : args.Question;
                if(config.SemanticRecallEnabled)
                {
                    var operation=request.ReviewBudget;
                    var deadline=DateTimeOffset.UtcNow.AddMilliseconds(config.SemanticQueryTimeoutMs);
                    if(operation!=null&&operation.Deadline<deadline)deadline=operation.Deadline;
                    discovery=await owner.DiscoverSemanticAsync(operation?.Id??request.Id,0,query,
                        SemanticDomain.Events,deadline,token).ConfigureAwait(false);
                }
                records = owner.GetReviewCandidates(query, effectiveMax + 1,semantic:discovery);
                if (records is LogicalDialogueSelection selection)
                {
                    moreRecords = selection.Units.Count > effectiveMax;
                    logicalMessages = owner.CaptureLogicalMessageSupply(records, request.ReviewCurrentText, config);
                    if (logicalMessages == null) return ReviewProcess.Empty("unavailable", "logical_message_membership_changed");
                    logicalMessages = logicalMessages.ProjectBodies(selection.Units.Take(effectiveMax).Select(unit => unit.Key).ToArray());
                    logicalMessages = logicalMessages with { Pages = logicalMessages.Pages.OrderBy(page => page.Unit.FirstSequence).ToArray() };
                    records = logicalMessages.ActualSourceRecords.OrderBy(turn => turn.Sequence).ToArray();
                }
                else if (records.Count > 0)
                    return ReviewProcess.Empty("unavailable", "logical_query_selection_identity_unavailable");
            }
            if (args.Offset > 0 && records.Count > 1)
            {
                records = Array.Empty<MemoryTurn>();
                missingRefs.Add("offset_requires_single_record");
            }

            var sourceVersions = owner.CaptureReviewSourceVersions(records);
            PreparationTiming.Current?.Value("semantic_review_supplied",records.Count);
            if (logicalMessages != null) PreparationTiming.Current?.Value("semantic_review_supplied_messages",logicalMessages.Pages.Count(p=>p.BodyIncluded));
            request.ReviewBudget?.CaptureSources(records);
            // Only a single exact raw reference, never a search neighbour,
            // receives the same attachment as an exact message read.
            LogicalMessageReadPacket? gesture = null;
            if (args.Mode == "read" && args.Offset == 0 && args.SourceRefs.Count == 1 && records.Count == 1
                && ManuscriptReference.RecordedOn(records[0]) && CanReviewPointed(request, config)
                && request.ReviewSourceRecords.TryGetValue(args.SourceRefs[0], out var offered)
                && offered.PageReference == records[0].PageReference
                && owner.CaptureLogicalMessageSupply(records, request.ReviewCurrentText, config) is {} current)
            {
                var checkedPage = owner.WithPointedManuscript(current, request.ReviewCurrentText, config);
                if (checkedPage.Pointed?.Position == records[0].PageReference) gesture = checkedPage;
            }
            sourceSnapshot=new(config,request,owner,args.Question,records,derived,offer,logicalMessage:logicalMessages ?? gesture);
            if(!sourceSnapshot.IsPermitted())
                return ReviewProcess.Empty("unavailable","source_changed") with {SourceSnapshot=sourceSnapshot};
            var views = new List<object>();
            var materialViews = new List<ReviewMaterialView>();
            var sources = new List<object>();
            int truncatedRecords = 0;
            if (logicalMessages != null)
            {
                materialViews.AddRange(logicalMessages.ActualSourceViews);
                bool compact = request.IsAutonomousImpulse && request.RequestConfig.ReviewContextSlimSchema
                    && args.Mode == "read" && !args.IncludePriorThought;
                var revisions = logicalMessages.SourceContexts.Where(p => p.Value.Length > 0).Select(p => p.Key).ToArray();
                views.AddRange(logicalMessages.Pages.Select(page =>
                    (compact ? LogicalMessageProjection.CompactRecent(page, logicalMessages) : null)
                    ?? LogicalMessageProjection.Message(page.Unit,
                    page.Offset, page.Text, page.BodyIncluded, page.NextOffset, page.NextCursor, page.SourceViews,
                    writable: true, revisionAssociations: revisions,
                    includeOpportunities: logicalMessages.IncludeOpportunities,
                    offerPointed: args.Mode == "read" && CanReviewPointed(request, config),
                    slimSchema: request.RequestConfig.ReviewContextSlimSchema)));
                sources.AddRange(records.Select(turn => (object)new { id = ReviewContext.ShortId(turn),
                    speaker = turn.Role == "user" ? "player" : "lilith", time = turn.Timestamp.ToString("O"), turn = turn.Sequence }));
            }
            else foreach (MemoryTurn turn in records)
            {
                string id = ReviewContext.ShortId(turn);
                string cleaned = ReviewContext.Clean(turn.Text);
                int start = Math.Min(Math.Max(0, args.Offset), cleaned.Length);
                int length = Math.Min(ReviewContext.MaxRecordChars, cleaned.Length - start);
                if (length > 0 && start + length < cleaned.Length && char.IsHighSurrogate(cleaned[start + length - 1])) length--;
                string text = cleaned.Substring(start, length);
                bool truncated = start + length < cleaned.Length;
                int? nextOffset = truncated ? start + length : null;
                if (truncated) truncatedRecords++;
                string speakerName = turn.Role == "user" ? "player" : "lilith";
                materialViews.Add(new ReviewMaterialView(id, speakerName, turn.Timestamp,
                    turn.DeliveryState, start, cleaned.Length, text, truncated));
                string? gestureKind = UtteranceAttribution.GestureKind(turn);
                var entry = new
                {
                    id,
                    source_ref = id,
                    type = gestureKind ?? (turn.Role == "user" ? "user_speech" : "assistant_speech"),
                    speaker = gestureKind != null ? UtteranceAttribution.InputSource(turn) : speakerName,
                    time = turn.Timestamp.ToString("O"),
                    turn = turn.Sequence,
                    delivery = turn.DeliveryState,
                    offset = start,
                    total_chars = cleaned.Length,
                    next_offset = nextOffset,
                    text,
                    truncated,
                    source = "current_session"
                };
                views.Add(gesture?.Pointed is {} pointed
                    ? ContextDiscoveryScope.Attach(entry, "pointed_manuscript", pointed.Projection()) : entry);
                sources.Add(new { id, speaker = turn.Role == "user" ? "player" : "lilith", time = turn.Timestamp.ToString("O"), turn = turn.Sequence });
            }

            // Prior thought must be tied to the source records actually selected
            // for this call; a shared word alone is not object correspondence.
            IReadOnlyCollection<string>? allowedEventIds = records.Count > 0
                ? records.Select(turn => turn.EventId).ToList()
                : null;

            string status;
            bool discoveryIncomplete=discovery!=null&&(discovery.Unavailable.Length>0||!discovery.IndexComplete);
            if (records.Count == 0 && discoveryIncomplete) status = "unavailable";
            else if (missingRefs.Count > 0 && records.Count == 0) status = "not_found";
            else if (records.Count == 0) status = "not_found";
            else if (truncatedRecords > 0 || moreRecords) status = "truncated";
            else status = "ok";

            string priorStatus;
            List<object>? prior = null;
            if (!args.IncludePriorThought)
            {
                priorStatus = "not_requested";
            }
            else if (records.Count == 0)
            {
                priorStatus = "unavailable";
            }
            else
            {
                var entries = owner.SelectReviewThoughts(args.Query.Length > 0 ? args.Query : args.Question,
                    allowedEventIds, 2);
                if (entries.Count == 0)
                {
                    priorStatus = "unavailable";
                }
                else
                {
                    priorStatus = "available";
                    prior = entries.Select(entry => (object)new
                    {
                        id = ReviewContext.PriorShortId(entry.RequestId, entry.UserEventId),
                        linked_sources = records.Where(t => t.EventId == entry.UserEventId
                                || (t.Role == "assistant" && t.SourceEventId == entry.UserEventId))
                            .Select(ReviewContext.ShortId).Distinct().ToList(),
                        text = ReviewContext.Truncate(ReviewContext.Clean(entry.Reasoning), ReviewContext.MaxPriorThoughtChars),
                        truncated = ReviewContext.Clean(entry.Reasoning).Length > ReviewContext.MaxPriorThoughtChars,
                        total_chars = ReviewContext.Clean(entry.Reasoning).Length,
                        delivery = entry.DeliveryState,
                        delivered_chars = entry.DeliveredChars,
                        recorded_at = entry.RecordedAt.ToString("O")
                    }).ToList();
                }
            }

            string note = "";
            if (args.Mode == "reconsider" && !(records.Count==0&&discoveryIncomplete))
            {
                if (!owner.ReviewRecordsStillPermitted(records))
                    return new ReviewToolOutcome(ReviewContext.Serialize(new { status = "unavailable", reason = "source_changed", records = Array.Empty<object>() }),
                        0, 0, 0, 0, 0, 0, false);
                var reviewEnvelope = new ApiResult
                {
                    RequestId = request.Id,
                    DialogueRequest = request
                };
                // Contract: the review sub-model organizes the requested material
                // records only. Any eligible past thought is attached to the main
                // model's tool result as a separate typed field, never presented to
                // the sub-model as if it were material or speech.
                string payload = BuildReviewPayload(config, request, args, materialViews);
                string? text = await SendCompletionAsync(config, config.Model, payload, "review", "review_note",
                    reviewEnvelope, token, null, null, historyProjection,sourceSnapshot).ConfigureAwait(false);
                modelRequests = text == null ? 0 : 1;
                promptTokens += reviewEnvelope.PromptTokens;
                completionTokens += reviewEnvelope.CompletionTokens;
                reasoningTokens += reviewEnvelope.ReasoningTokens;
                cacheHits += reviewEnvelope.PromptCacheHitTokens;
                cacheMisses += reviewEnvelope.PromptCacheMissTokens;
                if (text == null)
                {
                    if(reviewEnvelope.Response.Outcome=="review_source_changed")
                        return ReviewProcess.Empty("unavailable","source_changed") with {SourceSnapshot=sourceSnapshot};
                    // Selected prior is deliberately not attached here: the main model
                    // did not receive it, so the boundary must stay unchanged and the
                    // supplied flag must not be set.
                    return new ReviewToolOutcome(ReviewContext.Serialize(new
                    {
                        status = "review_unavailable",
                        mode = args.Mode,
                        error = reviewEnvelope.Error.Length > 0 ? reviewEnvelope.Error : "review_note_failed",
                        records = views,
                        sources,
                        prior_thought = (object?)null,
                        prior_thought_status = "not_supplied",
                        truncated = truncatedRecords > 0
                    }), modelRequests, promptTokens, completionTokens, reasoningTokens, cacheHits, cacheMisses,
                        false, records, materialViews, sourceVersions,SourceSnapshot:sourceSnapshot,LogicalMessage:logicalMessages);
                }
                note = ReviewContext.Truncate(ReviewContext.Clean(text), ReviewContext.MaxNoteChars);
            }

            string json = ReviewContext.Serialize(new
            {
                status,
                mode = args.Mode,
                read_unit = logicalMessages != null ? "logical_message" : "exact_raw_record",
                question = ReviewContext.Truncate(args.Question, ReviewContext.MaxQuestionChars),
                records = views,
                omitted_messages = logicalMessages == null ? Array.Empty<object>() : LogicalMessageProjection.OmissionLocators(logicalMessages),
                sources,
                review_note = note,
                prior_thought = prior,
                prior_thought_status = priorStatus,
                prior_thought_note = prior == null ? null
                    : "找到以下与本次返回源记录关联的候选旧思考（候选身份，需要你判断是否对应当前所问经历），不是已核实的历史事实。可以有限引用（例如“当时留下的记录里……”），仍以原记录为准，不补写记录之外的心理。prior_thought 的 t: 标识只用于引用这条旧思考，不能作为 source_refs；原话定位请使用 u:/a: 标识。",
                prior_thought_basis = prior == null ? null : "linked_source_record_candidate",
                discovery_status = discovery==null?"not_requested":discovery.Unavailable.Length>0?discovery.Unavailable:
                    discovery.IndexComplete?"complete":"partial",
                discovery_reason=records.Count==0&&discoveryIncomplete?"discovery_incomplete":null,
                discovery_target_watermark=discovery?.TargetWatermark,
                discovery_completed_watermark=discovery?.CompletedWatermark,
                missing_refs = missingRefs,
                truncated = truncatedRecords > 0 || moreRecords,
                used_calls = request.ReviewCalls,
                remaining_calls = Math.Max(0, request.ReadLimit - request.ReviewCalls),
                remaining_reconsider = Math.Max(0, ReviewContext.MaxReconsiderPerTurn - request.ReconsiderCalls)
            });
            if (status == "not_found") json = request.WithRecentReadScope(json, args);
            NativeEventLog.Trace("review.tool", "mod", "system", "review tool executed",
                "mode=" + args.Mode + ";status=" + status + ";records=" + records.Count
                + ";count_unit=" + (logicalMessages == null ? "raw_record" : "logical_message")
                + ";logical_units=" + (logicalMessages?.Pages.Count(p=>p.BodyIncluded) ?? 0)
                + ";omitted_units=" + (logicalMessages?.Pages.Count(p=>!p.BodyIncluded) ?? 0)
                + ";truncated=" + (truncatedRecords > 0)
                + ";prior=" + priorStatus + ";calls=" + request.ReviewCalls
                + ";reconsider=" + request.ReconsiderCalls + ";note_chars=" + note.Length);
            // The flag is registered by the tool loop only after this JSON actually
            // becomes a tool message in the current generation.
            return new ReviewToolOutcome(json, modelRequests, promptTokens, completionTokens,
                reasoningTokens, cacheHits, cacheMisses, prior != null, records, materialViews, sourceVersions,
                SourceSnapshot:sourceSnapshot, ReadDataVersion: beforeRead.Length > 0 && beforeRead == owner.ReviewReadDataVersion()
                    ? JsonSerializer.Serialize(new { version = beforeRead, discovery?.ModelRevision, discovery?.IndexVersion,
                        discovery?.TargetWatermark, discovery?.CompletedWatermark, discovery?.IndexComplete, discovery?.Unavailable }) : "",
                    LogicalMessage:logicalMessages);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            NativeEventLog.Trace("review.tool_error", "mod", "system", "review tool failed", error.GetType().Name);
            return new ReviewToolOutcome(ReviewContext.Serialize(new
            {
                status = "unavailable",
                mode = args.Mode,
                error = "review_failed"
            }), modelRequests, promptTokens, completionTokens, reasoningTokens, cacheHits, cacheMisses, false);
        }
    }

    private static string BuildReviewPayload(BridgeConfig config, DialogueRequest request,
        ReviewToolArgs args, IReadOnlyList<ReviewMaterialView> materials)
        => ReviewPairPayload(config, request, ReviewContext.ReviewSystemPrompt(config.PersonaPrompt),
            ReviewContext.ReviewUserMessage(args.Question, materials));

    private static string ReviewPairPayload(BridgeConfig config,DialogueRequest request,string direction,string line)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = config.Model,
            ["messages"] = new object[]
            {
                new { role = "system", content = direction },
                new { role = "user", content = line }
            },
            ["temperature"] = config.Temperature,
            ["max_tokens"] = Math.Min(request.ReviewNoteMaxTokens,request.ReviewBudget?.NoteMaxTokens??request.ReviewNoteMaxTokens),
            ["thinking"] = new { type = request.Generation.Thinking ? "enabled" : "disabled" },
            ["stream"] = false
        };
        if (request.Generation.Thinking)
        {
            payload["reasoning_effort"] = request.Generation.Effort;
            payload["top_p"] = 1.0;
        }
        return JsonSerializer.Serialize(payload, ReviewContext.Json);
    }
}
;

// Cumulative on this request only. End each measurement before its consumer
// runs, even for nested gates. A rejected traversal is a completed check too.
internal sealed partial class DialogueRequest
{
    private readonly object _traversalTimingLock = new();
    private int _traversalChecks;
    private long _traversalTicks;

    internal bool MeasureTraversalCheck(Func<Func<bool>,bool> check,Func<bool> use)
    {
        if (!RequestConfig.TraceEnabled) return check(use);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        bool recorded = false;
        void Record()
        {
            if (recorded) return;
            recorded = true;
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            lock (_traversalTimingLock)
            {
                ++_traversalChecks;
                _traversalTicks += elapsed;
            }
        }
        try { return check(() => { Record(); return use(); }); }
        finally { Record(); }
    }

    internal string WithTraversalTiming(string details)
    {
        try
        {
            int count;
            long ticks;
            lock (_traversalTimingLock) { count = _traversalChecks; ticks = _traversalTicks; }
            if (count > 0)
                return details.Insert(details.Length - 1,",\"traversal_validation_total\":" + JsonSerializer.Serialize(new {
                    checks = count, ms = ticks * 1000 / System.Diagnostics.Stopwatch.Frequency
                }));
        }
        catch { /* Optional telemetry must not disturb a delivery receipt. */ }
        return details;
    }
}
