using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace LilithBridge;

internal sealed record SemanticIndexRecord(string EventId, string Text, string Role, string Origin, string Delivery,
    string Kind="utterance",string Version="",string Lifecycle="active")
{
    private string? _textHash;
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? KnownTextHash { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal FollowUpKey? FollowUp { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string TextHash => _textHash ??= KnownTextHash ?? MemoryStore.SemanticTextHash(Text);
    internal string WireId=>SemanticWireCodec.Encode(Kind, EventId);
    [System.Text.Json.Serialization.JsonIgnore]
    internal string SyncFingerprint => TextHash + "|" + Kind + "|" + Lifecycle;
    internal SemanticDomain Domain=>Kind switch {"b1"=>SemanticDomain.B1,"note" or "lesson" or "reading"=>SemanticDomain.Thoughts,_=>SemanticDomain.Events};
}

internal static class SemanticWireCodec
{
    internal static string Encode(string kind, string cleanId)
    {
        if (string.IsNullOrEmpty(cleanId)) return "";
        if (cleanId.StartsWith("derived/", StringComparison.Ordinal)) return cleanId;
        return kind == "utterance" ? cleanId : "derived/" + kind + "/" + cleanId;
    }

    internal static string EncodeExperienceId(string cleanUnitOrEventId)
    {
        if (string.IsNullOrEmpty(cleanUnitOrEventId)) return "";
        if (cleanUnitOrEventId.StartsWith("derived/", StringComparison.Ordinal)) return cleanUnitOrEventId;
        return cleanUnitOrEventId.StartsWith("message/", StringComparison.Ordinal)
            ? "derived/message/" + cleanUnitOrEventId
            : cleanUnitOrEventId;
    }

    internal static string Decode(string wireId, out string kind)
    {
        if (string.IsNullOrEmpty(wireId)) { kind = "utterance"; return ""; }
        if (wireId.StartsWith("derived/", StringComparison.Ordinal))
        {
            int slash = wireId.IndexOf('/', 8);
            if (slash > 8)
            {
                kind = wireId[8..slash];
                return wireId[(slash + 1)..];
            }
        }
        kind = wireId.StartsWith("message/", StringComparison.Ordinal) ? "message" : "utterance";
        return wireId;
    }

    internal static string DecodeExperienceId(string wireId) => Decode(wireId, out _);

    internal static void DecodeBridgeVia(string rawVia, out string kind, out string cleanId)
    {
        kind = "";
        cleanId = "";
        if (string.IsNullOrEmpty(rawVia)) return;
        string candidate = rawVia;
        int colon = candidate.IndexOf(':');
        if (colon > 0 && candidate[..colon] is "b1" or "note" or "lesson" or "generated_reply")
        {
            kind = candidate[..colon];
            candidate = candidate[(colon + 1)..];
        }
        if (candidate.StartsWith("derived/", StringComparison.Ordinal))
        {
            int slash = candidate.IndexOf('/', 8);
            if (slash > 8)
            {
                kind = candidate[8..slash];
                cleanId = candidate[(slash + 1)..];
                return;
            }
        }
        cleanId = candidate;
    }

    internal static string NormalizeBridgeVia(string rawVia)
    {
        DecodeBridgeVia(rawVia, out string kind, out string cleanId);
        if (cleanId.Length == 0) return "";
        return kind.Length > 0 ? kind + ":" + cleanId : cleanId;
    }
}

// One private child per Bridge/data root. It owns derived vectors only. The
// worker never reads MemoryStore or the user's config/credentials itself.
internal sealed class SemanticRecallWorker : IDisposable
{
    internal const string ModelRevision = "7999e1d3359715c523056ef9478215996d62a620";
    private readonly string _python, _script, _model, _manifest, _index;
    private readonly string _dataRoot;
    private readonly bool _testMode;
    private readonly SemaphoreSlim _protocol = new(1,1), _synchronization = new(1,1), _discovery = new(1,1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string,string> _hashes = new(StringComparer.Ordinal);
    private TaskCompletionSource<JsonElement> _handshake = NewCompletion();
    private Process? _process;
    private long _indexGeneration;
    private int _restartUsed;
    private bool _needFullPrune=true;
    // Owned by _synchronization. Retain across a cancelled synchronization so
    // an unchanged next snapshot still persists previously acknowledged changes.
    private bool _indexDirty;
    // Separate from model readiness and pending durability: an unconfirmed
    // mutation may already have changed Python rows while _hashes is still old.
    internal bool IndexMirrorKnown {get;private set;}
    private Task _syncTask=Task.CompletedTask;
    private long _snapshotVersion,_indexedVersion;
    private volatile bool _disposed;
    private IReadOnlyList<SemanticIndexRecord> _lastSnapshot = Array.Empty<SemanticIndexRecord>();
    internal string Epoch { get; private set; } = Guid.NewGuid().ToString("N");
    private volatile bool _ready;
    internal bool Ready { get=>_ready; private set=>_ready=value; }
    internal string Status { get; private set; } = "not_started";
    internal int QueryCount { get; private set; }
    internal int LateResponses { get; private set; }
    internal double InitializationLoadMs {get;private set;}
    internal double InitialIndexMs {get;private set;}
    internal int TestQueryDelayMs { get; set; }
    internal int? ProcessId => _process is { HasExited:false } p ? p.Id : null;
    internal Task Initialization { get; private set; } = Task.CompletedTask;
    internal Task Shutdown { get; private set; } = Task.CompletedTask;
    internal Task IndexSynchronization => _syncTask;

    // An in-place plugin update can leave the previous installer's managed
    // worker intact. Prefer its side-by-side build only for this specific
    // pair of distributed files, never for a custom or upgraded script.
    internal static string CompatibleBatchWorker(string path)
    {
        if (!string.Equals(Path.GetFileName(path), "semantic_worker.py", StringComparison.OrdinalIgnoreCase))
            return path;
        string adjacent = Path.Combine(Path.GetDirectoryName(path)!, "semantic_worker_batched.py");
        if (!File.Exists(adjacent)) return path;
        static string Hash(string file) => PortCompat.ToHexString(PortCompat.Sha256(File.ReadAllBytes(file))).ToLowerInvariant();
        try
        {
            if (Hash(path) == "aa41f9ae6b60a553442aded87d054da026fc7f20cdc06d4b774e041726411f0c"
                && Hash(adjacent) == "c83fb1ec29049e769bc518d0ca51f8f43f19d7c68eeb6d476e20d5b357c9252d")
                return adjacent;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return path;
    }

    internal SemanticRecallWorker(BridgeConfig config,string dataRoot,bool testMode=false)
    {
        string root=Path.GetFullPath(dataRoot);
        _dataRoot=root;
        string Resolve(string value)=>Path.GetFullPath(Path.IsPathRooted(value)?value:Path.Combine(root,value));
        _python=Resolve(config.SemanticPythonPath);_script=CompatibleBatchWorker(Resolve(config.SemanticWorkerScript));
        _model=Resolve(config.SemanticModelPath);_manifest=Path.Combine(Path.GetDirectoryName(_script)!,"model-manifest.json");
        _index=Resolve(config.SemanticIndexDirectory);
        if(!_index.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Derived semantic index must be below its actual data root");
        _testMode=testMode;
    }
    private static TaskCompletionSource<JsonElement> NewCompletion()=>new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Start(IReadOnlyList<SemanticIndexRecord> snapshot)
    {
        if(Status!="not_started"||_disposed)return;
        Status="initializing";_lastSnapshot=snapshot;
        Initialization=Task.Run(()=>InitializeAsync(snapshot));
    }
    private async Task InitializeAsync(IReadOnlyList<SemanticIndexRecord> snapshot)
    {
        var readyWatch=Stopwatch.StartNew();
        try
        {
            _lifetime.Token.ThrowIfCancellationRequested();
            _handshake=NewCompletion();Epoch=Guid.NewGuid().ToString("N");
            var info=new ProcessStartInfo(_python){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
                RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8,
                WorkingDirectory=Path.GetDirectoryName(_script)!};
            foreach(string arg in new[]{"-u",_script,"--model",_model,"--manifest",_manifest,"--index",_index})info.AddArgument(arg);
            if(_testMode)info.AddArgument("--test-mode");
            info.Environment["PYTHONUTF8"]="1";info.Environment["HF_HUB_OFFLINE"]="1";info.Environment["HF_HUB_DISABLE_TELEMETRY"]="1";info.Environment["HF_HUB_DISABLE_IMPLICIT_TOKEN"]="1";
            _lifetime.Token.ThrowIfCancellationRequested();
            _process=Process.Start(info)??throw new IOException("semantic child could not start");
            if(_disposed){StopOwnedProcess();throw new OperationCanceledException();}
            _process.StandardInput.NewLine="\n";
            _=ReadAsync(_process);_=DrainErrorsAsync(_process);
            var ready=await _handshake.Task.WaitAsync(TimeSpan.FromSeconds(60),_lifetime.Token).ConfigureAwait(false);
            if(ready.GetProperty("model_revision").GetString()!=ModelRevision)throw new InvalidDataException("semantic model identity mismatch");
            InitializationLoadMs=readyWatch.Elapsed.TotalMilliseconds;
            var indexWatch=Stopwatch.StartNew();
            bool loaded = ready.TryGetProperty("index_cache",out var cache) && cache.ValueKind == JsonValueKind.String
                && cache.GetString() == "loaded";
            await SynchronizeAsync(snapshot,_lifetime.Token,true,true,loaded).ConfigureAwait(false);
            InitialIndexMs=indexWatch.Elapsed.TotalMilliseconds;
            if(!_disposed){Status="ready";Ready=true;}
        }
        catch(Exception e)
        {
            Ready=false;Status=_disposed?"stopped":"unavailable:"+e.GetType().Name;
            StopOwnedProcess();
        }
    }
    private async Task ReadAsync(Process process)
    {
        try
        {
            while(await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if(!ReferenceEquals(process,_process))return;
                using var doc=JsonDocument.Parse(line);var value=doc.RootElement.Clone();
                if(value.TryGetProperty("index_generation",out var generation))Interlocked.Exchange(ref _indexGeneration,generation.GetInt64());
                if(value.TryGetProperty("event",out var kind)&&kind.GetString()=="ready"){_handshake.TrySetResult(value);continue;}
                string id=value.TryGetProperty("request_id",out var identity)?identity.GetString()??"":"";
                if(_pending.TryRemove(id,out var completion))completion.TrySetResult(value);else LateResponses++;
            }
            throw new EndOfStreamException("semantic child exited");
        }
        catch(Exception e)
        {
            if(!ReferenceEquals(process,_process))return;
            _handshake.TrySetException(e);
            foreach(var pair in _pending)if(_pending.TryRemove(pair.Key,out var c))c.TrySetException(e);
            bool wasReady=Ready;Ready=false;if(!_disposed)Status="unavailable:"+e.GetType().Name;
            if(wasReady)RestartOnce();
        }
    }
    private async Task DrainErrorsAsync(Process process)
    {
        // The child emits error types only. Never copy query/source text into
        // the host log, and drain stderr so it cannot fill and deadlock IPC.
        try{while(await process.StandardError.ReadLineAsync().ConfigureAwait(false) is not null){ }}catch{ }
    }
    private async Task<JsonElement> CommandAsync(string op,Dictionary<string,object?> data,CancellationToken token)
    {
        using(PreparationTiming.Measure(op=="query"?"semantic.protocol_queue":"semantic.index_protocol_queue"))
            await _protocol.WaitAsync(token).ConfigureAwait(false);
        using var ipcTiming=PreparationTiming.Measure(op=="query"?"semantic.ipc_roundtrip":"semantic.index_ipc_roundtrip");
        string id=Guid.NewGuid().ToString("N");var completion=NewCompletion();bool issued=false;
        try
        {
            token.ThrowIfCancellationRequested();if(_disposed)throw new OperationCanceledException();
            var process=_process;if(process==null||process.HasExited)throw new EndOfStreamException();
            data["op"]=op;data["request_id"]=id;
            if(op=="query")data["index_generation"]=Interlocked.Read(ref _indexGeneration);
            _pending[id]=completion;
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(data)).ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
            issued=true;
            return await completion.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            // Cancelling the await does not stop Python. Retain the one occupied
            // protocol slot until its actual response/exit; do not accumulate IPC.
            if(issued&&_pending.ContainsKey(id)&&!completion.Task.IsCompleted)
                _=ReleaseAfterResponseAsync(id,completion.Task);
            else {_pending.TryRemove(id,out _);_protocol.Release();}
        }
    }
    private async Task ReleaseAfterResponseAsync(string id,Task response)
    {try{await response.ConfigureAwait(false);}catch{}finally{_pending.TryRemove(id,out _);_protocol.Release();}}
    // The existing vector worker uses received/delivered as admission states.
    // Adapt only the IPC receipt label: the host kind, provenance and generated
    // expression status remain unchanged; this never makes it delivered speech.
    internal static object IndexWireRecord(SemanticIndexRecord record,string textHash) => new {
        event_id=record.WireId,text=record.Text,role=record.Role,origin=record.Origin,
        delivery=record.Kind=="generated_reply"&&record.Delivery=="received_public_text"?"received":record.Delivery,
        kind=record.Kind,lifecycle=record.Lifecycle,
        text_hash=textHash
    };

    private async Task SynchronizeAsync(IReadOnlyList<SemanticIndexRecord> snapshot,CancellationToken token,bool commit,bool reset=false,bool loaded=false)
    {
        await _synchronization.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Only a newly started worker with a validated disk cache and explicit
            // zero changes on every operation can skip its initial full rewrite.
            if(reset){_hashes.Clear();_needFullPrune=true;IndexMirrorKnown=false;_indexDirty=!loaded;}
            _lastSnapshot=snapshot;
            var hashes=snapshot.ToDictionary(r=>r.WireId,r=>r.SyncFingerprint,StringComparer.Ordinal);
            var changes=snapshot.Where(r=>!_hashes.TryGetValue(r.WireId,out var hash)||hash!=hashes[r.WireId]).ToArray();
            for(int at=0;at<changes.Length;at+=16)
            {
                token.ThrowIfCancellationRequested();
                var batch=changes.Skip(at).Take(16).ToArray();
                var result=await CommandAsync("upsert",new(){["records"]=batch.Select(r=>IndexWireRecord(r,r.TextHash)).ToArray()},token).ConfigureAwait(false);
                if(result.GetProperty("status").GetString()!="ok")throw new InvalidDataException("semantic update rejected");
                _indexDirty |= !result.TryGetProperty("changed",out var count) || count.ValueKind != JsonValueKind.Number
                    || !count.TryGetInt32(out var n) || n != 0;
                foreach(var r in batch)_hashes[r.WireId]=hashes[r.WireId];
                await Task.Yield(); // queries can enter between bounded batches
            }
            if(_needFullPrune||_hashes.Keys.Any(id=>!hashes.ContainsKey(id)))
            {
                var result=await CommandAsync("prune",new(){["event_ids"]=hashes.Keys.ToArray()},token).ConfigureAwait(false);
                if(result.GetProperty("status").GetString()!="ok")throw new InvalidDataException("semantic prune rejected");
                _indexDirty |= !result.TryGetProperty("removed",out var count) || count.ValueKind != JsonValueKind.Number
                    || !count.TryGetInt32(out var n) || n != 0;
                _needFullPrune=false;
            }
            _hashes.Clear();foreach(var pair in hashes)_hashes[pair.Key]=pair.Value;
            if(commit&&_indexDirty)
            {
                using var commitTiming=PreparationTiming.Measure("semantic.commit_roundtrip");
                var result=await CommandAsync("commit",new(),token).ConfigureAwait(false);
                if(result.GetProperty("status").GetString()!="ok")throw new InvalidDataException("semantic commit rejected");
                _indexDirty=false;
            }
            IndexMirrorKnown=true;
            PreparationTiming.Current?.Value("semantic_index_mirror_known",1);
        }
        catch
        {
            // Cancellation only ends this await, not the issued Python command.
            // Invalidate the entire mirror before releasing synchronization. The
            // next operation must upsert its full current snapshot, prune all
            // other identities and confirm commit after the old IPC slot drains.
            // A dirty commit alone cannot restore a row removed by a late prune
            // or restore the prior hash after a late upsert.
            _hashes.Clear();_needFullPrune=true;_indexDirty=true;IndexMirrorKnown=false;
            PreparationTiming.Current?.Value("semantic_index_mirror_known",0);
            throw;
        }
        finally{_synchronization.Release();}
    }
    private void RestartOnce()
    {
        if(!_disposed&&Interlocked.CompareExchange(ref _restartUsed,1,0)==0)
        {StopOwnedProcess();Initialization=Task.Run(()=>InitializeAsync(_lastSnapshot));}
    }
    // Compatibility entry for isolated worker probes. Product callers supply
    // the actual operation identity, domains, scope and absolute deadline.
    internal Task<SemanticRecallResult> QueryAsync(string ownerId,long generation,string query,
        IReadOnlyList<SemanticIndexRecord> snapshot,int timeoutMs,CancellationToken token) =>
        DiscoverAsync(new(ownerId,generation,query,"","",SemanticDomain.All,snapshot,
            DateTimeOffset.UtcNow.AddMilliseconds(Math.Max(1,timeoutMs))),token);

    internal async Task<SemanticRecallResult> DiscoverAsync(SemanticDiscoveryRequest request,CancellationToken token)
    {
        using var queryTiming=PreparationTiming.Measure("semantic.query_total");
        string queryHash=MemoryStore.SemanticTextHash(request.Query),phase="ready";
        long target=0;
        SemanticRecallResult Unavailable(string why)=>new(request.OwnerId,queryHash,ModelRevision,Epoch,
            Array.Empty<SemanticRecallCandidate>(),why,false,request.DataRoot,request.SessionId,request.Domains,
            target,Interlocked.Read(ref _indexedVersion),request.Generation);
        if(request.DataRoot.Length>0&&Path.GetFullPath(request.DataRoot)!=_dataRoot)return Unavailable("semantic_scope_changed");
        var remaining=request.Deadline-DateTimeOffset.UtcNow;
        if(remaining<=TimeSpan.Zero)return Unavailable("semantic_deadline_ready");
        using var deadline=new CancellationTokenSource(remaining);
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,deadline.Token,_lifetime.Token);
        bool held=false;
        try
        {
            if(!Ready)
            {
                using var readyTiming=PreparationTiming.Measure("semantic.ready_wait");
                while(!Ready)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    var initializing=Initialization;
                    if(initializing.IsCompleted)return Unavailable(Status=="stopped"?"semantic_worker_stopped":"semantic_unavailable");
                    await initializing.WaitAsync(linked.Token).ConfigureAwait(false);
                    if(!Ready&&ReferenceEquals(initializing,Initialization))return Unavailable("semantic_unavailable");
                }
            }
            string epoch=Epoch;
            PreparationTiming.Current?.Value("semantic_initialization_load_ms",InitializationLoadMs);
            PreparationTiming.Current?.Value("semantic_initial_index_ms",InitialIndexMs);
            phase="queue";
            using(PreparationTiming.Measure("semantic.operation_queue"))
                await _discovery.WaitAsync(linked.Token).ConfigureAwait(false);
            held=true;
            if(!Ready||epoch!=Epoch)return Unavailable("semantic_identity_changed");
            // Synchronize this immutable target, not the latest moving library.
            // A later operation cannot prune/replace it before its query returns.
            target=Interlocked.Increment(ref _snapshotVersion);
            PreparationTiming.Current?.Value("semantic_target_watermark",target);
            phase="index";
            using(PreparationTiming.Measure("semantic.index_wait"))
            {
                _syncTask=SynchronizeAsync(request.Snapshot,linked.Token,false);
                await _syncTask.ConfigureAwait(false);
                Interlocked.Exchange(ref _indexedVersion,target);
            }
            PreparationTiming.Current?.Value("semantic_completed_watermark",target);
            phase="query";
            var commandData=new Dictionary<string,object?>{["text"]=request.Query,["query_hash"]=queryHash,
                ["conversation_generation"]=request.Generation,["model_revision"]=ModelRevision,
                ["delay_ms"]=_testMode?TestQueryDelayMs:0};
            if(request.EnableGeometry)
            {
                commandData["enable_geometry"]=true;
                if(request.Domains == SemanticDomain.Events) commandData["reading"]=true;
                commandData["recent_event_ids"]=(request.RecentWireIds??Array.Empty<string>())
                    .Select(SemanticWireCodec.EncodeExperienceId).Where(s=>s.Length>0).ToArray();
                commandData["scene_text"]=request.SceneText?? "";
                commandData["probe_event_ids"]=(request.ProbeWireIds??Array.Empty<string>())
                    .Select(SemanticWireCodec.EncodeExperienceId).Where(s=>s.Length>0).ToArray();
                commandData["query_event_id"]=SemanticWireCodec.EncodeExperienceId(request.QueryWireId?? "");
            }
            if(request.EnableGeometry && (request.Domains & SemanticDomain.Events) != 0)
                commandData["companion_turns"]=true;
            var links = request.Snapshot.Where(s => s.FollowUp != null).ToArray();
            if (links.Length > 0 && request.EnableGeometry && (request.Domains & SemanticDomain.Events) != 0)
                commandData["answer_links"] = links.Select(s =>
                    new[] { s.WireId, s.FollowUp!.QuestionWire, s.FollowUp.AnswerId }).ToArray();
            var r=await CommandAsync("query",commandData,linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            if(r.GetProperty("status").GetString()=="error")return Unavailable("semantic_query_failed");
            if(epoch!=Epoch||r.GetProperty("status").GetString()!="ok"||r.GetProperty("model_revision").GetString()!=ModelRevision
                ||r.GetProperty("conversation_generation").GetInt64()!=request.Generation||r.GetProperty("query_hash").GetString()!=queryHash)
                return Unavailable("semantic_identity_changed");
            if(PreparationTiming.Current is { } trace)
            {
                foreach(string name in new[]{"elapsed_ms","encode_ms","geometry_ms","records","chunks"})
                    if(r.TryGetProperty(name,out var number)&&number.TryGetDouble(out double value))trace.Value("worker_"+name,value);
            }
            QueryCount++;
            var byWire=request.Snapshot.ToDictionary(x=>x.WireId,StringComparer.Ordinal);
            var occasions=new Dictionary<string,double>(StringComparer.Ordinal);
            var candidates=new List<SemanticRecallCandidate>();
            var domainCounts=new Dictionary<string,int>(StringComparer.Ordinal);
            int rank=0;
            foreach(var c in r.GetProperty("candidates").EnumerateArray())
            {
                if(!byWire.TryGetValue(c.GetProperty("event_id").GetString()!,out var source)
                    ||(source.Domain&request.Domains)==0||c.GetProperty("text_hash").GetString()!=source.TextHash)continue;
                if(source.Kind==MemoryStore.OccasionKind)
                {
                    occasions[source.EventId]=c.GetProperty("score").GetDouble();
                    continue;
                }
                int fallbackDomainRank = domainCounts[source.Kind] = domainCounts.GetValueOrDefault(source.Kind) + 1;
                int domainRank = c.TryGetProperty("domain_rank", out var drEl) && drEl.TryGetInt32(out int dr) && dr > 0
                    ? dr : fallbackDomainRank;
                candidates.Add(new(source.EventId,c.GetProperty("text_hash").GetString()!,c.GetProperty("score").GetDouble(),
                    c.GetProperty("chunk_start").GetInt32(),c.GetProperty("chunk_end").GetInt32(),source.Kind,source.Version,++rank,
                    c.TryGetProperty("char_start",out var a)?MemoryStore.SemanticCodePointOffset(source.Text,a.GetInt32()):null,
                    c.TryGetProperty("char_end",out var b)?MemoryStore.SemanticCodePointOffset(source.Text,b.GetInt32()):null)
                { DomainRank = domainRank });
            }
            PreparationTiming.Current?.Value("semantic_event_candidates",candidates.Count(c=>c.Kind is "utterance" or "message"));
            PreparationTiming.Current?.Value("semantic_message_candidates",candidates.Count(c=>c.Kind=="message"));
            PreparationTiming.Current?.Value("semantic_b1_hits",candidates.Count(c=>c.Kind=="b1"));
            PreparationTiming.Current?.Value("semantic_thought_hits",candidates.Count(c=>c.Kind is "note" or "lesson" or "reading"));
            var companions = new List<CompanionTurn>();
            if (request.EnableGeometry && r.TryGetProperty("companion_turns",out var linksFound)
                && linksFound.ValueKind==JsonValueKind.Array && linksFound.GetArrayLength()<=28)
            {
                var needed=new HashSet<string>(StringComparer.Ordinal);
                foreach (var link in linksFound.EnumerateArray())
                    if(link.ValueKind==JsonValueKind.Array && link.GetArrayLength()==4)
                        foreach(var i in new[]{0,1})
                            if(link[i].ValueKind==JsonValueKind.String && byWire.TryGetValue(link[i].GetString()!,out var part)
                                && part is { Role:"user", Kind:"utterance" }) needed.Add(part.EventId);
                var live=candidates.Where(c=>c.Kind=="utterance"&&needed.Contains(c.EventId))
                    .ToDictionary(c=>c.EventId,StringComparer.Ordinal);
                SemanticRecallCandidate? ReadPart(JsonElement item)
                    => item.ValueKind==JsonValueKind.String && byWire.TryGetValue(item.GetString()!,out var part)
                        && live.TryGetValue(part.EventId,out var hit)?hit:null;
                foreach (var link in linksFound.EnumerateArray())
                    if(link.ValueKind==JsonValueKind.Array && link.GetArrayLength()==4
                        && ReadPart(link[0]) is { } pivot && ReadPart(link[1]) is { } echo
                        && link[2].ValueKind==JsonValueKind.Number && link[2].TryGetDouble(out double fit) && fit is >=0 and <=1
                        && link[3].ValueKind==JsonValueKind.Number && link[3].TryGetDouble(out double contrast) && contrast>0)
                        companions.Add(new(pivot,echo,fit,contrast));
            }
            var followUps = new Dictionary<string, FollowUpKey>(StringComparer.Ordinal);
            if (request.EnableGeometry && r.TryGetProperty("answers", out var answers) && answers.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in answers.EnumerateArray())
                {
                    if (row.ValueKind == JsonValueKind.String && byWire.TryGetValue(row.GetString()!, out var source)
                        && source.FollowUp is { } pair) followUps[source.EventId] = pair;
                }
            }
            var geometry=request.EnableGeometry?ParseGeometry(r):null;
            var orthogonal=request.EnableGeometry?ParseGeometrySparks(r,"orthogonal_sparks"):SemanticGeometrySpark.Empty;
            var wormholes=request.EnableGeometry?ParseGeometrySparks(r,"wormhole_sparks"):SemanticGeometrySpark.Empty;
            var bridges=request.EnableGeometry?ParseGeometrySparks(r,"bridge_sparks"):SemanticGeometrySpark.Empty;
            var sceneSparks=request.EnableGeometry?ParseGeometrySparks(r,"scene_sparks"):SemanticGeometrySpark.Empty;
            var docSims=request.EnableGeometry?ParseNumberMap(r,"doc_sims"):new Dictionary<string,double>();
            var docQuantiles=request.EnableGeometry?ParseNumberMap(r,"doc_quantiles"):new Dictionary<string,double>();
            var cleanProbes=(request.ProbeWireIds??Array.Empty<string>())
                .Select(SemanticWireCodec.DecodeExperienceId).Where(s=>s.Length>0).Distinct(StringComparer.Ordinal).ToArray();
            bool salienceGated=request.EnableGeometry&&r.TryGetProperty("salience_gated",out var gated)&&gated.ValueKind==JsonValueKind.True;
            double salienceZ=request.EnableGeometry&&r.TryGetProperty("salience_z",out var salience)&&salience.TryGetDouble(out double z)?z:0;
            if (_indexDirty) ScheduleBackgroundCommit();
            return new(request.OwnerId,queryHash,ModelRevision,epoch+":"+r.GetProperty("index_generation").GetInt64(),
                candidates,DataRoot:request.DataRoot,SessionId:request.SessionId,Domains:request.Domains,
                TargetWatermark:target,CompletedWatermark:target,Generation:request.Generation){
                Companions=companions,FollowUps=followUps,Geometry=geometry,SalienceGated=salienceGated,SalienceZ=salienceZ,
                OrthogonalSparks=orthogonal,WormholeSparks=wormholes,BridgeSparks=bridges,
                SceneSparks=sceneSparks,DocSims=docSims,DocQuantiles=docQuantiles,
                ReadingMatches=request.Domains==SemanticDomain.Events ? ParseNumberMap(r,"reading_matches") : null,
                OccasionScores=occasions,ProbeWireIds=cleanProbes};
        }
        catch(OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return Unavailable(_lifetime.IsCancellationRequested?"semantic_worker_stopped":"semantic_deadline_"+phase);
        }
        catch(Exception)
        {
            Ready=false;Status="unavailable:worker_failure";RestartOnce();
            return Unavailable("semantic_worker_failed");
        }
        finally{if(held)_discovery.Release();}
    }
    private static SemanticGeometryMetrics? ParseGeometry(JsonElement reply)
    {
        if (!reply.TryGetProperty("geometry", out JsonElement geometry) || geometry.ValueKind != JsonValueKind.Object)
            return null;
        var dpp=geometry.TryGetProperty("dpp_selected_ids",out var ids)&&ids.ValueKind==JsonValueKind.Array
            ? ids.EnumerateArray().Select(v=>SemanticWireCodec.DecodeExperienceId(v.GetString()?? "")).Where(v=>v.Length>0).ToArray():Array.Empty<string>();
        var orthSins=new Dictionary<string,double>(StringComparer.Ordinal);
        if(geometry.TryGetProperty("orth_sins",out var sins)&&sins.ValueKind==JsonValueKind.Object)
            foreach(var property in sins.EnumerateObject())
                if(property.Value.TryGetDouble(out double value))
                    orthSins[SemanticWireCodec.DecodeExperienceId(property.Name)]=value;
        static double Number(JsonElement element,string name,double fallback=0)=>element.TryGetProperty(name,out var value)&&value.TryGetDouble(out double parsed)?parsed:fallback;
        return new(Number(geometry,"novelty_eta"),Number(geometry,"tortuosity"),
            Number(geometry,"net_displacement_rad"),Number(geometry,"arc_length_rad"),
            Number(geometry,"step_jump_ratio"),(int)Number(geometry,"whitening_d"),dpp,orthSins);
    }
    private static IReadOnlyList<SemanticGeometrySpark> ParseGeometrySparks(JsonElement reply,string property)
    {
        if(!reply.TryGetProperty(property,out var array)||array.ValueKind!=JsonValueKind.Array)
            return SemanticGeometrySpark.Empty;
        var result=new List<SemanticGeometrySpark>();
        foreach(var item in array.EnumerateArray())
        {
            string rawEventId=item.TryGetProperty("event_id",out var id)?id.GetString()?? "":"";
            string eventId=SemanticWireCodec.DecodeExperienceId(rawEventId);
            if(eventId.Length==0) continue;
            string textHash=item.TryGetProperty("text_hash",out var hash)?hash.GetString()?? "":"";
            double score=item.TryGetProperty("score",out var scoreValue)&&scoreValue.TryGetDouble(out double parsedScore)?parsedScore:0;
            double z=item.TryGetProperty("z_score",out var zValue)&&zValue.TryGetDouble(out double parsedZ)?parsedZ:0;
            string via=SemanticWireCodec.NormalizeBridgeVia(item.TryGetProperty("bridge_via",out var viaValue)?viaValue.GetString()?? "":"");
            double viaScore=item.TryGetProperty("bridge_score",out var viaScoreValue)&&viaScoreValue.TryGetDouble(out double parsedViaScore)?parsedViaScore:0;
            string viaHash=item.TryGetProperty("bridge_via_hash",out var viaHashValue)?viaHashValue.GetString()?? "":"";
            result.Add(new(eventId,textHash,score,z,via,viaScore,viaHash));
        }
        return result;
    }
    private static Dictionary<string,double> ParseNumberMap(JsonElement reply,string property)
    {
        var result=new Dictionary<string,double>(StringComparer.Ordinal);
        if(!reply.TryGetProperty(property,out var map)||map.ValueKind!=JsonValueKind.Object) return result;
        foreach(var item in map.EnumerateObject())
            if(item.Value.TryGetDouble(out double value))
                result[SemanticWireCodec.DecodeExperienceId(item.Name)]=value;
        return result;
    }
    private int _backgroundCommitQueued;
    private void ScheduleBackgroundCommit()
    {
        if (_disposed || !Ready || Interlocked.CompareExchange(ref _backgroundCommitQueued, 1, 0) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _synchronization.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                try
                {
                    if (!_disposed && Ready && _indexDirty)
                    {
                        var result = await CommandAsync("commit", new(), _lifetime.Token).ConfigureAwait(false);
                        if (result.GetProperty("status").GetString() == "ok")
                            _indexDirty = false;
                    }
                }
                finally { _synchronization.Release(); }
            }
            catch { /* Best-effort background persistence; Shutdown or next sync persists cleanly. */ }
            finally { Interlocked.Exchange(ref _backgroundCommitQueued, 0); }
        });
    }
    // Compare a handful of phrases already visible to the caller. This is a
    // transient batch on the same local encoder, outside both event indexes.
    // Never start a worker, wait for initial indexing or enqueue a rebuild.
    internal async Task<double[]> ComparePhrasesAsync(string text, string[] phrases, CancellationToken token, bool passages = false)
    {
        if (!Ready || _disposed || phrases.Length == 0 || phrases.Length > (passages?48:15) || string.IsNullOrWhiteSpace(text))
            return Array.Empty<double>();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            var reply = await CommandAsync(passages ? "compare_passages" : "compare_phrases", new() { ["text"]=text, ["phrases"]=phrases }, linked.Token)
                .ConfigureAwait(false);
            if (reply.GetProperty("status").GetString() != "ok") return Array.Empty<double>();
            var items = reply.GetProperty("matches");
            if (items.GetArrayLength() != phrases.Length) return Array.Empty<double>();
            double[] scores = new double[phrases.Length];
            foreach (var item in items.EnumerateArray())
            {
                int i = item.GetProperty("index").GetInt32();
                if ((uint)i < scores.Length) scores[i] = item.GetProperty("score").GetDouble();
            }
            return scores;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException
            or KeyNotFoundException or JsonException or FormatException) { return Array.Empty<double>(); }
    }

    internal Task<JsonElement> InspectAsync()=>CommandAsync("status",new(),_lifetime.Token);
    internal Task<JsonElement> ExitForTestAsync()=>CommandAsync("test_exit",new(),_lifetime.Token);
    private void StopOwnedProcess()
    {
        foreach(var pair in _pending)if(_pending.TryRemove(pair.Key,out var c))c.TrySetException(new EndOfStreamException("owned semantic process stopped"));
        try{if(_process is { HasExited:false } p)PortCompat.KillProcessTree(p);}catch{ }
    }
    public void Dispose()
    {
        if(_disposed)return;
        // Flush any deferred on-disk vector index persistence briefly before stopping child.
        if (Ready && _indexDirty && _process is { HasExited: false })
        {
            try
            {
                using var flushCts = new CancellationTokenSource(1200);
                using var reg = _lifetime.Token.Register(() => flushCts.Cancel());
                if (_synchronization.Wait(400, flushCts.Token))
                {
                    try
                    {
                        if (_indexDirty && Ready)
                        {
                            var res = CommandAsync("commit", new(), flushCts.Token).GetAwaiter().GetResult();
                            if (res.GetProperty("status").GetString() == "ok") _indexDirty = false;
                        }
                    }
                    finally { _synchronization.Release(); }
                }
            }
            catch { }
        }
        _disposed=true;Ready=false;Status="stopped";_lifetime.Cancel();
        var process=_process;
        try{process?.StandardInput.Close();}catch{ }
        Shutdown=Task.Run(async()=>{if(process==null)return;try{using var wait=new CancellationTokenSource(2000);await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);}catch{StopOwnedProcess();}finally{process.Dispose();}});
    }
}
