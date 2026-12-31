using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

internal sealed partial class BridgeController
{
    [HideFromIl2Cpp]
    private void AttachCode(DialogueRequest owner)
    {
        string root = DataPaths.Root();
        if (owner.RequestConfig.EmbodiedRoomEnabled) EnsureRoomSandbox();
        // The runner shares the out-of-process WebView runtime, not the room's files.
        _stageClient ??= new LilithStageClient(root, Path.Combine(root, "LilithRoom"));
        LilithStageClient stage = _stageClient;
        var session = new CellSession(owner, _roomSandbox, stage, root,
            () => stage == _stageClient && root == DataPaths.Root() && _config.EmbodiedVerbsEnabled && _config.EmbodiedCodeEnabled)
        {
            TrialLive = () => _config.LongTermMemoryEnabled && _config.MemoryDerivedWriteEnabled && ReferenceEquals(_memory,owner.ReviewStore),
            Sun = _windowLight, Bright=()=>WindowLight.Enabled(_config) && !_endingSession,
            DraftsEnabled = () => _config.SealedEncounterEnabled && ReferenceEquals(_memory, owner.ReviewStore)
                && (!owner.IsAutonomousImpulse || _config.EmbodiedIdleLifeEnabled && _config.ProactiveScopedReadEnabled
                    && ReviewContextModes.Normalize(_config.ReviewContextMode) == ReviewContextModes.OnDemand),
            PhraseWorker = () => owner.RequestConfig.SemanticRecallEnabled && _config.SemanticRecallEnabled
                ? _semanticWorker : null
        };
        owner.CodeDesk = _sessionState.WorkingDesk;
        owner.CodeActions = () => owner.CanCompute && owner.ReviewStore is { } memory
            ? _sessionState.WorkingDesk.Actions(owner.RequestConfig, memory, _roomSandbox, _craftWorker) : null;
        owner.Gestures = _sessionState.Moments.Capture(owner.RequestConfig, _sessionState.RecentEvents, DateTimeOffset.UtcNow);
        AttachMix(owner);
        owner.LiveBeats = () => MomentFrame.BeatsEnabled(_config);
        owner.CellHandler = session.CallAsync;
        owner.UseMomentProgram = session.UseMomentProgram;
        owner.LookOutside = session.WhileFree;
        owner.PendingLook = session.Pending;
        owner.Across = session.Across;
        if (owner.RequestConfig.EmbodiedRoomEnabled && _roomSandbox != null)
        {
            owner.ComposePage = session.Place;
            owner.OfferPlayedPage = session.RecognizePlayedPage;
            owner.InspectProgramPage = session.InspectProgram;
        }
    }
}

// Results belong to one dialogue transaction. A later check must not
// displace the report or picture the model actually wants to keep.
internal sealed partial class CellSession
{
    private readonly DialogueRequest _owner;
    private readonly LilithRoomSandbox? _room;
    private readonly LilithStageClient _stage;
    private readonly CellFiles _files;
    private readonly Func<bool> _live;
    internal Func<SemanticRecallWorker?>? PhraseWorker { get; init; }
    private sealed record Run(string Id, CellOrigin Origin, CellResult Result, byte[]? Png, VisionImage? Image,
        object? Compared)
    {
        internal bool UsesMix { get; init; }
        internal object? LiveStudy { get; init; }
        internal object? Pair { get; init; }
        internal VisionImage? Overview { get; init; }
        internal object? Pictures { get; init; }
        internal bool? StudyKept { get; init; }
    }
    private readonly string _root;
    private readonly Dictionary<string, Run> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Code, CellModule[]? Modules)> _attempts = new(StringComparer.Ordinal);
    private string[] Results => _owner.CodeResults.ToArray();
    private readonly Dictionary<string, CellInput> _indexes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _savedPrograms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _shelf = new(StringComparer.Ordinal);

    internal CellSession(DialogueRequest owner, LilithRoomSandbox? room, LilithStageClient stage, string root, Func<bool> live)
    {
        _owner = owner;
        _room = room;
        _stage = stage;
        _root = root;
        _files = new CellFiles(root, Allowed) { CanReadEdition = CanReadEdition };
        _live = live;
        owner.LinkDraftProgram = LinkDraftProgram;
        owner.FindDraftProgram = FindDraftProgram;
        // No holding a manuscript or reading its body just to list the shelf.
        // Only a matching origin record triggers the normal edition checks.
        owner.HasDraftProgram = meta =>
        {
            try
            {
                return _files.DraftProgram(new("encounter_draft", meta.SourceKey, meta.Sha256),
                    includeSamples: false) != null;
            }
            catch { return false; }
        };
        owner.PaperInLight = () => _files.OnSill;
        owner.NewTrials = NoticeTrials;
        owner.WorkInbox = () =>
        {
            try { return Available ? _files.InboxView() : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        };
    }

    internal Func<bool>? DraftsEnabled { get; init; }
    private bool MayUseDraftProgram => Available && _owner.CanUseEncounterText && DraftsEnabled?.Invoke() != false
        && _owner.PrivateLinePermission?.Invoke() != false && _owner.FuturePermission?.Invoke() != false;

    private bool CanReadEdition(CellOrigin recipe)
    {
        if (!MayUseDraftProgram || _owner.ReviewStore is not { } memory
            || recipe.DraftEdition is not { } edition || !PrivateLineSourceGuard.IsDraftEdition(edition)
            || edition.Fingerprint != recipe.ResultDigest || recipe.RanAt == default || recipe.ResultKind is not ("text" or "json"))
            return false;
        var manuscript = new CraftManuscript(_owner.EncounterWorkspace!, memory, edition);
        return manuscript.Read() != null && memory.AllowsOwnDraft(recipe.Note, recipe.Code, recipe.RanAt)
            && (recipe.Modules == null || recipe.Modules.All(m => memory.AllowsOwnDraft(m.Reference, m.Source, recipe.RanAt)));
    }

    // Optional provenance must never turn an already successful manuscript
    // write into a failed save. Keep only the actual run, never a new execution.
    private bool LinkDraftProgram(string result, EncounterDraftVersionMeta meta)
    {
        try
        {
            if (!MayUseDraftProgram || !_owner.DraftResults.ContainsKey(result)) return false;
            var run = _runs.TryGetValue(result, out var local) ? local : FromShelf(result);
            return run != null && StillReadable(run) && run.Origin.ResultDigest == meta.Sha256
                && _files.LinkDraft(new("encounter_draft", meta.SourceKey, meta.Sha256), run.Origin);
        }
        catch { return false; }
    }

    private CellOrigin? FindDraftProgram(string handle)
    {
        try
        {
            return MayUseDraftProgram && _owner.BindHeldEdition(handle) is { } manuscript
                ? _files.DraftProgram(manuscript.Source) : null;
        }
        catch { return null; }
    }

    private static async Task<CellMethodLead[]> OtherMethods(SemanticRecallWorker worker, string query,
        List<CellMethodLead> options, CancellationToken token)
    {
        // Saving both a program and its result, or reusing an old note,
        // should not give one description extra votes. Prefer the program.
        var notes = options.GroupBy(m => m.note.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.FirstOrDefault(m => m.command.IndexOf('/') < 0) ?? g.First()).ToArray();
        var scores = await PhraseSearch.Score(worker,query,notes.Select(m=>m.note),token).ConfigureAwait(false);
        var scored = new List<(CellMethodLead lead, double similarity)>();
        foreach(var note in notes)
            if(scores.TryGetValue(PhraseSearch.Clip(note.note),out var similarity) && similarity>=.42)
                scored.Add((note,similarity));
        if (scored.Count == 0) return Array.Empty<CellMethodLead>();
        double peak = scored.Max(m => m.similarity);
        return scored.Where(m => m.similarity >= peak - .12).OrderByDescending(m => m.similarity)
            .Take(3).Select(m => m.lead).ToArray();
    }

    private bool Allowed(string text) => _owner.ReviewStore?.IsMentionTextAllowed(text) == true;
    private bool StillReadable(Run run) => (!run.UsesMix || _owner.AvailableMix != null)
        && Allowed(run.Origin.Code) && Allowed(run.Origin.Note)
        && run.Origin.Sources.All(s => Allowed(s.Input) && FilmSourceAllowed(s.Input)) && CellModule.Valid(run.Origin.Modules, Allowed)
        && run.Origin.Study?.Permitted(Allowed) != false
        && (run.Png != null || Allowed(run.Result.Body)) && Allowed(run.Result.Log);

    private bool Available => _owner.CanCompute && _live() && _owner.SelectedPagePermitted()
        && (_owner.HeldCards.Count == 0 || _owner.StorySupplyPermitted())
        && (_owner.ReadingKeys.Length == 0 || _owner.ReviewSupplyPermitted());
    private CellInput? Resolve(string key)
    {
        if (key == "#here" && _owner.Near) return Surface();
        if (_films.TryGetValue(key, out var film)) return CanUseFilm(film) ? film.Data : null;
        if (_indexes.TryGetValue(key, out var page)) return Allowed(page.Text) ? page : null;
        if(key==Sunprint.Key)return FromWindow();
        if(key==MixContour.Key)return _owner.AvailableMix;
        if (key==MomentFrame.Key && _owner.Gestures is { } senses && _owner.ReviewStore is { } store)
            return MomentFrame.Input(senses.Read(store,DateTimeOffset.MinValue,UseTempo));
        if (key.StartsWith("#map",StringComparison.Ordinal)) return _owner.OldPicture(key);
        if (_owner.HeldCards.TryGetValue(key, out var card))
            return _owner.RequestConfig.EmbodiedRoomTrialEnabled && _owner.StorySupplyPermitted() ? card.Input : null;
        if (key == CellStudies.Art) return CellStudies.Visual();
        if (key == "#turn") return CellObservation.Turn(_owner);
        if (key == "#actions") return _owner.CodeActions?.Invoke();
        if (key == "#activity") return CellObservation.Recent(_root, _owner);
        if (_runs.TryGetValue(key, out var prior))
        {
            if (!StillReadable(prior)) return null;
            if (prior.Png == null) return new(key, prior.Result.Body);
            return new(key, "", new VisionImage
            {
                Kind = "code_result", MimeType = "image/png", Width = prior.Image!.SourceWidth, Height = prior.Image.SourceHeight,
                DataUrl = "data:image/png;base64," + Convert.ToBase64String(prior.Png)
            });
        }
        return _files.Input(key) ?? _owner.HeldCodeInput(key, _room);
    }

    // One local desk, one turn. The most recently opened picture can be
    // painted on directly. A saved procedure still asks for fresh inputs,
    // and the original must resolve again, pixel for pixel.
    private (string Key, string Data)? _onEasel;
    private bool CanRestOnEasel(VisionImage? image) => _owner.RequestConfig.IsLocal
        && image is { Kind: "workbench_file", Width: <= 1600, Height: <= 1600 };

    internal async Task<(string Receipt, VisionImage? Image)> CallAsync(CellCall call, CancellationToken token)
    {
        static (string, VisionImage?) Fail(string reason) =>
            (ReviewContext.Serialize(new { status = "unavailable", reason }), null);
        try
        {
            token.ThrowIfCancellationRequested();
            using var reading = _owner.ReviewStore?.ForWorkIn(_owner);
            var picture = _onEasel;
            _onEasel = null;
            if (!Available) return Fail("permissions");
            if (call.Action is "pass" or "retire") return (GiveTrial(call), null);
            if (call.Action == "read" && call.Command == "#trials") return (SeeTrials(), null);
            if (call.Action == "read" && TrialKey(call.Command)) return Read(call.Command,call.Offset,true);
            if (call.Action == "run" && (call.Imports.Any(TrialKey) || TrialKey(call.Against)) &&
                call.Imports.Concat(new[] {call.Against}).Any(k => TrialKey(k) && _files.GetOffer(k)?.Recipient == "self_once"))
                return Fail("run_single_use_directly");
            if (call.AsPage.Length > 0 && (!_owner.CanSavePage || _owner.RoomBudgetSpent))
                return Fail("room_unavailable");
            if (call.Action is "look" or "unwatch" or "arrange" || call.Watch)
            {
                if (!_owner.Near) return Fail("not_available");
                if (call.Action == "arrange") return (Arrange(call),null);
                if (call.Action == "unwatch") return (StopWatching(), null);
                if (call.Action == "look") return (Gather(call.Inputs), null);
            }
            if(call.Action=="proof")
            {
                reading?.Dispose();
                return await TryLight(call,token).ConfigureAwait(false);
            }
            if(call.Action is "sun" or "develop" || call.Action=="read" && call.Command==Sunprint.Key)
            {
                reading?.Dispose();
                return await Expose(call,token).ConfigureAwait(false);
            }
            if (call.Action == "list")
            {
                var worker = call.Query.Trim().Length >= 3 && Allowed(call.Query) ? PhraseWorker?.Invoke() : null;
                var possible = worker?.Ready == true ? new List<CellMethodLead>() : null;
                var page = _files.Catalogue(call.Query, call.Offset ?? 0, token, possible);
                if (worker != null && possible is { Count: > 0 } && page.methods.Length < 3)
                {
                    var nearby = await OtherMethods(worker, call.Query, possible, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    using var refreshed = _owner.ReviewStore?.ForWorkIn(_owner);
                    if (!Available) return Fail("permissions");
                    if (nearby.Length > 0 && worker == PhraseWorker?.Invoke()
                        && nearby.All(m => Allowed(m.command) && Allowed(m.note)))
                        page = page with { by_purpose = nearby };
                }
                if (page.by_words is { } partial)
                {
                    var visible = partial.Where(m => Allowed(m.command) && Allowed(m.note)
                        && !(page.by_purpose?.Any(p => p.command == m.command) ?? false)).ToArray();
                    page = page with { by_words = visible.Length == 0 ? null : visible };
                }
                string key = "#index" + (_indexes.Count + 1);
                // A directory page in hand is metadata at the time of the read.
                // It never grants access to any file, program, or former input.
                _indexes.Add(key, new(key, ReviewContext.Serialize(page)));
                var receipt = ReviewContext.Serialize(_files.Index(_owner, Results, page, key));
                return (WithTrials(_owner.Near ? CrossFromList(receipt, page) : receipt), null);
            }
            if (call.Action=="read" && !call.Source && call.Offset==null && call.Query.Length==0 &&
                RoomNote(call.Command) && _owner.UnifiedRoomHandler is { } inspect)
            {
                reading?.Dispose();
                _owner.RoomCallsThisTurn++;
                PrivateLineSourceGuard.ObserveRoomRead(_owner,call.Command);
                return await inspect(new LilithRoomToolArgs("inspect",call.Command,"","",""),token).ConfigureAwait(false);
            }
            if (call.Action == "read") _owner.ReadListedPage(_room,call.Command);
            // A data view named like a command still denotes a read. No
            // execution, even on the alias, and never honour bundled writes.
            bool view = call.Command is MixContour.Key or MomentFrame.Key or "#activity" or "#turn" or "#actions" or CellStudies.Art || DialogueRequest.BuiltInGame(call.Command) != null
                || _owner.HeldCards.ContainsKey(call.Command);
            if (call.Action == "read" || view && call.Action == "run" && call.Inputs.Length == 0
                && call.Args == null && call.Imports.Length == 0 && call.Examples.Length == 0 && call.Against.Length == 0 && call.SaveAs.Length == 0 && call.Output.Length == 0 && call.SetAside.Length == 0 && call.Edits.Length == 0)
            {
                if (call.Command == "#world" && Allowed("#world"))
                    return (ReviewContext.Serialize(new {
                        status="read", id="#world",
                        use="run 的 imports 填 [\"#world\"]。const world=await use[0](); const w=world(初态,演变,看见,比较); 都在你的程序里推演，不碰外界。world.toString() 是能放进自制网页的完整函数。",
                        rules="演变(状态副本,动作,谁) 同步返回下一状态，做不到返回 null。看见(状态,谁) 和比较(状态,谁) 各返回一层键值，值用数字、文字或真假。比较默认用看见，看见默认用状态。",
                        actions="w.view(谁) 看当下。preview(谁,动作) 试算，act(谁,动作) 落实。时间也能作为一方行动。offer(谁) 取一张票，票.view 是当时所见。answer(票,动作) 接手，省略动作就交还。cancel() 收回。期间局面推进会使旧票失效。",
                        feedback="w.check(谁) 对照这方上次行动的事实 facts 和可见效果 effect。各有当时改的键 changed、其中现在同值的 still、与当时不同的 later、中途变过又复原的 back、当时值 after 和现值 now。可见未必被注意，后来变化未必由你造成。restore(状态) 另起一版，清票和对照。",
                        example="const make=await use[0]();const w=make({n:0},(s,d)=>({n:s.n+d}),s=>({响:s.n>1}),s=>s);w.act('我',1);w.act('风',1);return w.check('我');"
                    }),null);
                if (call.Query.Length > 0) return FindText(call.Command, call.Query, call.Offset ?? 0);
                var (receipt, original) = Read(call.Command, call.Offset, call.Source);
                if (original is not { Kind: "workbench_file", Width: <= 1600, Height: <= 1600 }
                    || call.Offset != null || !DeepSeekModels.AllowsImages(_owner.RequestConfig)) return (receipt,original);
                reading?.Dispose();
                var guided = await ReadWithGuide(receipt, original, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                using var checkedAgain = _owner.ReviewStore?.ForWorkIn(_owner);
                if (!Available || !_owner.ReviewSupplyPermitted() || !Allowed(call.Command)) return Fail("withdrawn");
                if (CanRestOnEasel(original)) _onEasel = (call.Command, original.DataUrl);
                return (guided,original);
            }
            if (view) return Fail("data_view_use_as_input_with_code");
            if (call.Action == "keep")
            {
                var chosen = _runs.TryGetValue(call.ResultRef, out var local) ? local : FromShelf(call.ResultRef);
                if (chosen == null)
                    return (ReviewContext.Serialize(new { status = "not_saved", reason = "choose_result_ref", results = Results }), null);
                return Finish(call, chosen, token);
            }
            if(call.Listen && call.Inputs.Length==0)
                return (ReviewContext.Serialize(new {status="not_executed", reason="connect_next_input",
                    meaning="这版没接上下一段。用 inputs=[\"#moments\"]，把手抄的那几行换成 JSON.parse(files[0].text)，下次就能读新动作了。"}),null);
            CellOrigin? prior = call.Command.Length == 0 ? null
                : ProgramFor(call.Command);
            // Only a deliberate run on the opened page rebinds inputs. No new
            // public file handle, implicit full-text receipt or cached old words.
            bool useReading = call.Command == KeptReading.Alias
                && (_owner.ReadingAtHand?.NeedsReading == true || call.Inputs.Length == 0 && call.Examples.Length == 0);
            if (useReading)
            {
                if (prior == null || _owner.ReadingAtHand is not { } method) return Fail("reading_unavailable");
                if (method.WithReadings(_owner, call.Inputs) is not { } inputs)
                    return (ReviewContext.Serialize(new { status = "not_executed", reason = "choose_readings",
                        inputs = method.Inputs.Where(KeptReading.IsReview).Select(KeptReading.Describe),
                        available = _owner.ReadingKeys, meaning = "只填本轮已读过、想交给程序的对应材料编号。旧材料不会自动重读。" }), null);
                call = call with { Inputs = inputs };
            }
            string relative = call.Against;
            if (relative.Length == 0 && call.Examples.Length > 0 && call.Edits.Length > 0 && prior != null)
                relative = call.Command;
            var other = relative.Length == 0 ? null : relative == call.Command ? prior : ProgramFor(relative);
            if (relative.Length != 0 && (other == null || !Allowed(relative) || !Allowed(other.Code)
                || !CellModule.Valid(other.Modules, Allowed)) || !call.Examples.All(Allowed))
                return Fail("comparison_unavailable");
            _attempts.TryGetValue(call.Command, out var attempt);
            string? code = call.Command.Length == 0 ? call.Code : prior?.Code ?? attempt.Code;
            if (code == null || !Allowed(code)) return Fail("command_unavailable");
            if (prior != null && prior.Sources.Length > 0 && call.Inputs.Length == 0 && call.Examples.Length == 0)
                return (ReviewContext.Serialize(new { status = "not_executed", reason = "choose_inputs", previous = prior.Sources.Select(s => s.Input) }), null);
            string? onDesk = null;
            if (picture is { } open && call.Action == "run" && call.Command.Length == 0
                && call.Inputs.Length == 0 && call.Examples.Length == 0 && call.Against.Length == 0
                && call.Imports.Length == 0 && code.IndexOf("files",StringComparison.Ordinal) >= 0)
            {
                call = call with { Inputs = new[] { open.Key } };
                onDesk = open.Data;
            }
            bool usesMix = call.Inputs.Any(UsesMix);
            var selected = new List<CellInput>();
            if (call.Examples.Length > 0 && call.Inputs.Length == 0)
                selected.Add(new CellInput("sample.txt", call.Examples[0]));
            long textBytes = 0, pictureChars = 0;
            foreach (string key in call.Inputs)
            {
                CellInput? file = useReading && key == KeptReading.Page
                    ? _owner.ProgramPage() is { } page ? new CellInput(page.Meta.Name, page.Text) : null
                    : Resolve(key);
                if (onDesk != null && file?.Picture?.DataUrl != onDesk) return Fail("open_picture_changed");
                if (file == null || !Allowed(file.Name) || !Allowed(file.Text))
                    return (ReviewContext.Serialize(new { status = "unavailable", reason = "input_unavailable",
                        index = selected.Count, readings = _owner.ReadingKeys, opened = _owner.LetterKeys,
                        inputs = "这里只填材料标识。list 可查看可用材料，直接给程序的参数可放 args。" }), null);
                textBytes += Encoding.UTF8.GetByteCount(file.Text);
                pictureChars += file.Picture?.DataUrl.Length ?? 0;
                if (textBytes > CellFiles.MaxInputBytes) return Fail("inputs_exceed_512KiB");
                if (pictureChars > 17 * 1024 * 1024) return Fail("images_exceed_12MiB");
                selected.Add(file);
            }
            for (int i = 0; i < call.Edits.Length; i++)
            {
                var edit = call.Edits[i];
                int at = code.IndexOf(edit.Find, StringComparison.Ordinal);
                if (at < 0 || at != code.LastIndexOf(edit.Find, StringComparison.Ordinal))
                    return (ReviewContext.Serialize(new { status = "not_executed", reason = "expected_one_match",
                        edit = i + 1, matches = at < 0 ? "none" : "more_than_one" }), null);
                code = code.Substring(0, at) + edit.Replace + code.Substring(at + edit.Find.Length);
                if (code.Length is 0 or > 60000) return Fail("invalid_revision");
            }
            if (call.Edits.Length > 0 && !Allowed(code)) return Fail("invalid_revision");
            // A rerun inherits its exact dependencies. Explicit imports instead
            // give it another set, resolved as code only from an earlier run.
            var modules = prior?.Modules ?? attempt.Modules;
            // Source access can be withdrawn while JS is running off-process.
            // Do not accept a result if the opening grant disappeared.
            List<CellOrigin>? privatePrograms = null;
            void RememberEdition(CellOrigin? recipe)
            {
                if (recipe?.DraftEdition != null) (privatePrograms ??= new()).Add(recipe);
            }
            RememberEdition(prior);
            RememberEdition(other);
            if (call.Imports.Length != 0)
            {
                modules = new CellModule[call.Imports.Length];
                for (int i = 0; i < modules.Length; i++)
                {
                    var key = call.Imports[i];
                    if (key == "#world")
                    {
                        // Static library in the same worker and subject to the
                        // same module checks, snapshot and replay as user code.
                        var library = BridgeController.EmbeddedPage("Interaction");
                        if (library.Length == 0) return Fail("import_unavailable");
                        modules[i] = new CellModule(key, library + "\nreturn interaction;");
                        continue;
                    }
                    var part = ProgramFor(key);
                    if (part == null || !Allowed(key) || !Allowed(part.Code))
                        return (ReviewContext.Serialize(new { status = "not_executed", reason = "import_unavailable", index = i }), null);
                    RememberEdition(part);
                    modules[i] = new CellModule(key, CellModule.Body(part.Code, part.Modules));
                }
            }
            if (!CellModule.Valid(modules, Allowed)) return Fail("invalid_or_oversize_imports");
            string body = CellModule.Body(code, modules);
            string packet = ProgramPacket(body, selected, call.Args);
            if (Encoding.UTF8.GetByteCount(packet) > 20 * 1024 * 1024) return Fail("packet_size");
            token.ThrowIfCancellationRequested();
            if (!Available || usesMix && _owner.AvailableMix == null) return Fail("permissions");
            reading?.Dispose();
            var result = await _stage.RunCellAsync(packet, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var study = await TryExamples(call, prior, other, relative, code, modules, selected, result, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            using var returned = _owner.ReviewStore?.ForWorkIn(_owner);
            if (!Available || usesMix && _owner.AvailableMix == null || !_owner.ReviewSupplyPermitted() || !Allowed(code) || !CellModule.Valid(modules, Allowed)
                || selected.Any(f => !Allowed(f.Name) || !Allowed(f.Text)) || !Allowed(result.Log) || (result.Kind != "png" && !Allowed(result.Body))) return Fail("withdrawn");
            if (privatePrograms?.Any(recipe => !CanReadEdition(recipe)) == true || !call.Inputs.All(FilmSourceAllowed)) return Fail("withdrawn");
            if (call.Command == KeptReading.Alias && (_owner.ReadingAtHand?.Resolve(_owner) == null
                || call.Inputs.Contains(KeptReading.Page) && _owner.ProgramPage() == null))
                return Fail("reading_withdrawn");
            if (result.Returned || result.Kind is "error" or "timeout")
                _owner.ObserveCodeExecution(packet);
            if (!result.Returned)
            {
                string? retry = null;
                if (result.Kind is "error" or "timeout")
                {
                    retry = "#try" + (_attempts.Count + 1);
                    _attempts.Add(retry, (code, modules));
                }
                _owner.CodeDesk?.RecordProgram(_owner.IsAutonomousImpulse, call, result.Kind);
                return (ReviewContext.Serialize(new { status = result.Kind, reason = result.Body, log = result.Log,
                    failed_command = retry, retry = retry == null ? null
                        : "可用 run + command 重试这段源码，重传 inputs 和 args。可带 edits。没有结果，不能 keep。",
                    js = selected.Count == 0 ? null : "files[0].text 对应 inputs 的第一项，每次独立运行。",
                    practice = study?.Page, saved = false, delivered = false }), null);
            }
            if (TrialKey(call.Command) && (!TrialsEnabled || prior == null || !_files.TriedBySelf(call.Command,ProgramHash(prior))))
                return Fail("trial_changed");
            string id = "#r" + (_runs.Count + 1);
            var origin = new CellOrigin(code, call.Note, selected.Select((file, i) => new CellSource(SourceKey(call, i), file.InputStamp)).ToArray(),
                call.Args is { } parameters ? PersonaSourceDiagnostics.ComputeSha256Hex(ReviewContext.Serialize(parameters)) : "",
                result.Kind == "png" ? "" : CellOrigin.Digest(null, result.Body), result.Kind, DateTimeOffset.UtcNow, _owner.IsAutonomousImpulse) { Modules = modules, Study = study?.Study };
            Run[]? pictures = null;
            if (result.Kind == "png")
            {
                pictures = Prints(result, origin, "#r", usesMix, prior);
                if (pictures == null) return Fail("invalid_png");
                origin = pictures[0].Origin;
            }
            var run = pictures != null ? pictures[0] : new Run(id, origin, result, null, null,
                prior?.RanAt != default(DateTimeOffset) ? prior?.Contrast(origin) : null) { UsesMix = usesMix };
            bool? retained = null;
            if (call.Examples.Length > 0 && study?.Study.Examples.Length > 0 && !token.IsCancellationRequested)
            {
                string hash = ProgramHash(origin);
                if (_savedPrograms.Contains(hash) || prior != null && !call.Command.StartsWith("#", StringComparison.Ordinal)
                    && ProgramHash(prior) == hash)
                    retained = _files.LeaveSamples(origin);
            }
            run = run with { Pair = PairedObservation(run, selected, call), StudyKept = retained, LiveStudy = study?.Page };
            OfferPage(id, result.Kind, result.Body);
            if (_owner.PageResults.Contains(id) && _owner.HeldCards.Count > 0)
                run = run with { Origin = origin with { EarlierCards = _owner.GameSources(origin) } };
            PutOnDesk(run);
            if (pictures != null)
                for (int i = 1; i < pictures.Length; i++) PutOnDesk(pictures[i]);
            if (run.Png == null && result.Body.Length is > 0 and <= 16000 && !string.IsNullOrWhiteSpace(result.Body)
                && _owner.CanUseEncounterText)
                _owner.DraftResults[id] = () => Available && StillReadable(run) ? result.Body : null;
            if (call.AsPage.Length != 0 || _owner.PageResults.Contains(id) && selected.Count == 1
                && selected[0].Picture == null && PageKind("text", selected[0].Text) != null && result.Body.Length > 6000)
                return await FinishPage(call, run, selected, token).ConfigureAwait(false);
            return Finish(call, run, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Fail(ex.GetType().Name); }
    }

    // Re-open the exact retained file, not its potentially nondeterministic
    // generator. A replaced file or a new turn without a read is not in hand.
    private Run? FromShelf(string key)
    {
        if (!_owner.CodeResults.Contains(key) || !_shelf.TryGetValue(key, out string digest) || _files.Input(key) is not { } file
            || _files.OriginFor(file) is not { } origin || digest != origin.ResultDigest) return null;
        byte[]? bytes = file.Picture == null ? null : Convert.FromBase64String(
            file.Picture.DataUrl.Substring(file.Picture.DataUrl.IndexOf(',') + 1));
        return new Run(key, origin, new CellResult(origin.ResultKind, file.Text), bytes, file.Picture, null);
    }

    private (string, VisionImage?) Finish(CellCall call, Run run, CancellationToken token)
    {
        string? saved = null, delivered = null, aside = null;
        bool first = call.Action == "run";
        bool? linked = null;
        var origin = call.Note.Length == 0 ? run.Origin : run.Origin with { Note = call.Note };
        var errors = new List<string>();
        if (!StillReadable(run) || !Allowed(origin.Note))
            return (ReviewContext.Serialize(new { status = "not_saved", reason = "source_unavailable" }), null);
        if (call.SaveAs.Length != 0 && Available && !token.IsCancellationRequested)
        {
            try
            {
                saved = _files.Save(call.SaveAs, origin);
                _savedPrograms.Add(ProgramHash(origin));
            }
            catch (Exception ex) { errors.Add("save_as:" + ex.GetType().Name); }
        }
        // Computing is not a decision to hand something over. Only keep
        // can deliver an earlier, named result that the model has received.
        if ((call.SetAside.Length > 0 || !first && call.Output.Length > 0) && Available && !token.IsCancellationRequested)
        {
            try
            {
                if (call.SetAside.Length > 0) aside = _files.SetAside(call.SetAside, run.Result, run.Png);
                else delivered = _files.Deliver(call.Output, run.Result, run.Png);
                linked = _files.Link((aside ?? delivered)!, origin);
                if (delivered != null && linked == true)
                    _owner.WitnessDelivery(Path.GetFileName(delivered),origin.ResultDigest,call);
            }
            catch (Exception ex) { errors.Add((call.SetAside.Length > 0 ? "set_aside:" : "output:") + ex.GetType().Name); }
        }
        string? listening = null;
        if (call.Listen && !token.IsCancellationRequested)
            try { listening=SaveMomentChoice(call,run,saved); } catch (Exception error) { errors.Add("listen:"+error.GetType().Name); }
        string? watching = null;
        if (call.Watch && !token.IsCancellationRequested)
            try { watching = Watch(origin, saved ?? call.Command); } catch (Exception ex) { errors.Add("watch:"+ex.GetType().Name); }
        bool movements = origin.Sources.Any(s=>s.Input==MomentFrame.Key);
        bool words = origin.Sources.Any(s=>s.Input=="#input");
        string methodName=saved ?? call.Command;
        string? trial = OfferTrial(run, methodName);
        if (movements && run.Result.MomentsRead && origin.Sources.Length==1 && methodName.Length>1 && CanWaitForMoment
            && _owner.ReviewStore is { } memory && _owner.Gestures!.FreshTouches(memory,DateTimeOffset.MinValue)
            && !methodName.StartsWith("#",StringComparison.Ordinal) && CellFiles.IsLabel(methodName))
        {
            var used = new UsedInstrument(methodName, ProgramHash(origin));
            if(used.Current(_owner.ReviewDataRoot,Allowed)) _owner.TriedOnTouches=used;
        }
        string? fileRef = (aside ?? delivered) is { } stored ? CellFiles.ReferenceFor(stored) : null;
        _owner.CodeDesk?.RecordProgram(_owner.IsAutonomousImpulse, call, run.Result.Kind, fileRef, saved, linked);
        string? body = run.Png == null ? run.Result.Body : null;
        var vision = first ? run.Overview ?? ToSee(run) : null;
        var preview = first && body != null ? CellPreview.Of(body) : null;
        // A run that also shelves a copy still hands this result_ref back.
        // The same result can go straight to keep, without another preview.
        string? order = preview is { Window: null } && run.Result.Kind == "text"
            && call.AsPage.Length == 0 && !_owner.PageResults.Contains(run.Id)
            ? _owner.RowOrderNote(preview.Text) : null;
        var receipt = ReviewContext.Serialize(new
        {
            status = first ? "returned" : "previous_result", kind = run.Result.Kind, result_ref = run.Id,
            work_in_hand = first && !_owner.PageResults.Contains(run.Id) ? WorkInHand(origin) : null,
            value = preview?.Text, characters = body?.Length, clipped = preview?.Window != null, window = preview?.Window,
            width = run.Image?.SourceWidth, height = run.Image?.SourceHeight, log = first ? run.Result.Log : null,
            vision_attached = vision != null && DeepSeekModels.AllowsImages(_owner.RequestConfig),
            pictures = first ? run.Pictures : null,
            overview = first && run.Pictures != null ? "总览每行两幅，从左到右再向下。read 看单张，keep 选那一张的 result_ref。" : null,
            basis = words || movements ? (words ? "#input 是交来的文字。标点和字符之间没有逐字计时。" : "")
                + (movements ? "#moments 的时间来自实际记录，怎么听由你。" : "") : null,
            saved_command = saved, delivered_file = delivered, set_aside = aside, listening,
            reading_ref = trial, reading_use = trial == null ? null
                : (_owner.TrialReadings[trial].Draft != null ? "这一版和读法" : "这次的程序")
                    + (_owner.Future == null ? "可在 leave_for_later 用 reading_ref 留给一个话题。不会自动运行。"
                        : "可在 revise 时用这次的 reading_ref 重选。不选不会沿用。"),
            imports = origin.Modules?.Select(m => m.Reference),
            transfer = first ? "尚未交出。" + order + "交文件用 action=keep、result_ref 和 output。另存自己的底稿用 set_aside。" : null,
            file_ref = fileRef, origin_linked = linked,
            晒印 = origin.Code==PrintBlue ? "这张照片只留拍下的那一刻。sun 能看窗边现在的纸。" : null,
            draft_source = _owner.DraftResults.ContainsKey(run.Id) ? run.Id : null,
            manuscript = _owner.DraftResults.ContainsKey(run.Id) ? "可用 encounter_text 的 write_draft + result_ref 保存原稿。" : null,
            page = _owner.CanSavePage && !_owner.RoomBudgetSpent && _owner.PageResults.Contains(run.Id) ? "lilith_room compose 用 result_ref 和 title 私下存成独立页。" : null,
            compare = run.Compared, earlier_on_same_input = first ? run.Pair : null,
            practice = first ? run.LiveStudy : null, samples_kept = first ? run.StudyKept : null, errors
        });
        if (watching != null && System.Text.Json.Nodes.JsonNode.Parse(receipt) is System.Text.Json.Nodes.JsonObject info)
        {
            info["watching"]=watching;
            receipt=info.ToJsonString(ReviewContext.Json);
        }
        return (receipt,vision);
    }

    private CellOrigin? ProgramFor(string key)
    {
        if (TrialKey(key)) return TrialsEnabled ? _files.GetOffer(key)?.Runnable : null;
        if (key == KeptReading.Alias) return _owner.ReadingAtHand?.Resolve(_owner);
        if (_owner.HasHeldEdition(key)) return FindDraftProgram(key);
        if (_runs.TryGetValue(key, out var loaded)) return StillReadable(loaded) ? _files.WithSamples(loaded.Origin) : null;
        if (_owner.HasPointerKey(key) || key == "#attachment")
            return Resolve(key) is { DeliveredDigest: not null } result ? _files.OriginFor(result) : null;
        if (key.StartsWith("creations/", StringComparison.OrdinalIgnoreCase))
            return Resolve(key) is { } work ? _files.OriginFor(work) : null;
        return _files.Command(key);
    }

    private (string, VisionImage?) FindText(string key, string words, int offset)
    {
        var file = Resolve(key);
        if (file == null || file.Picture != null || !Allowed(file.Name) || !Allowed(file.Text) || !Allowed(words))
            return (ReviewContext.Serialize(new { status = "unavailable", reason = "no_text_input" }), null);
        int at = file.Text.IndexOf(words, Math.Min(file.Text.Length, offset), StringComparison.OrdinalIgnoreCase);
        if (at < 0) return (ReviewContext.Serialize(new { status = "not_found", id = key, characters = file.Text.Length }), null);
        var page = CellPreview.Of(file.Text, Math.Max(0, at - 640));
        if (_owner.HttpAttempts > 0)
        {
            _owner.HasObjectInHand = true;
            if (DialogueRequest.BuiltInGame(key) != null || key.StartsWith("creations/", StringComparison.OrdinalIgnoreCase))
                _owner.HasProgramInHand = true;
        }
        _owner.CodeDesk?.RecordInspection(_owner.IsAutonomousImpulse, key, "text");
        return (ReviewContext.Serialize(new { status = "read", id = key, match_offset = at, data = page.Text,
            window = page.Window, use = "这里是一段原文。把 id 放进 inputs，程序就能用完整的这一版。" }), null);
    }

    private (string, VisionImage?) Read(string key, int? offset, bool source)
    {
        if (_attempts.TryGetValue(key, out var failed) && Allowed(failed.Code) && CellModule.Valid(failed.Modules, Allowed))
        {
            var snippet = CellPreview.Of(failed.Code, offset);
            return (ReviewContext.Serialize(new { status = "failed_source", command = key, code = snippet.Text,
                code_window = snippet.Window, imports = failed.Modules?.Select(m => m.Reference) }), null);
        }
        if (source)
        {
            var verified = ProgramFor(key);
            if (verified == null) return (ReviewContext.Serialize(new { status = "unavailable", reason = "source_unavailable" }), null);
            if (_owner.HttpAttempts > 0) _owner.HasProgramInHand = _owner.HasObjectInHand = true;
            _owner.CodeDesk?.RecordInspection(_owner.IsAutonomousImpulse, key, "source");
            return (ReviewContext.Serialize(new { status = "read", command = key, origin = verified.Describe(offset),
                earlier = offset == null ? _owner.CardTrail(verified) : null }), null);
        }
        if (_runs.TryGetValue(key, out var run))
        {
            if (!StillReadable(run)) return (ReviewContext.Serialize(new { status = "unavailable", reason = "withdrawn" }), null);
            var portion = CellPreview.Of(run.Result.Body, offset);
            var vision = ToSee(run);
            return (ReviewContext.Serialize(new { status = "inspected", result_ref = key, origin = offset == null ? run.Origin.Describe() : null,
                kind = run.Result.Kind, value = portion.Text, window = portion.Window, log = run.Result.Log,
                width = run.Image?.SourceWidth, height = run.Image?.SourceHeight,
                vision_attached = vision != null && DeepSeekModels.AllowsImages(_owner.RequestConfig) }), vision);
        }
        var file = Resolve(key);
        if (file != null && Allowed(file.Name) && Allowed(file.Text))
        {
            if (offset == null && _films.TryGetValue(key, out var film))
                return (ReviewContext.Serialize(new {
                    status = "read", id = key, 试晒秒 = film.Seconds, 不同格数 = film.Changes, B色阶数 = film.Distinct,
                    用法 = "run 把这个 id 放进 inputs。JSON.parse(files[0].text).frames[i] 里 s 为秒，a、b 是两张全纸的 120×75 个色阶。"
                }), null);
            bool shelf = key.StartsWith("shelf/", StringComparison.Ordinal);
            var origin = shelf || key.StartsWith("out/", StringComparison.Ordinal) || file.DeliveredDigest != null
                || key.StartsWith("creations/", StringComparison.OrdinalIgnoreCase)
                ? _files.OriginFor(file) : null;
            if (origin != null && file.Picture != null && offset != null)
                return (ReviewContext.Serialize(new { status = "read", id = key, image_resent = false,
                    origin = origin.Describe(offset) }), null);
            if (shelf && origin != null)
            {
                _shelf[key] = origin.ResultDigest;
                _owner.CodeResults.Add(key);
                OfferPage(key, origin.ResultKind, file.Text);
                if (_owner.CanUseEncounterText && file.Picture == null && file.Text.Length is > 0 and <= 16000
                    && !string.IsNullOrWhiteSpace(file.Text))
                    _owner.DraftResults[key] = () => Available ? FromShelf(key)?.Result.Body : null;
            }
            if (_owner.HttpAttempts > 0)
            {
                _owner.HasObjectInHand = true;
                if (origin != null) _owner.HasProgramInHand = true;
            }
            if (offset == null && _owner.CanPlaceProgram && GameBook(key, file.Text, origin) is { } game)
            {
                if (_owner.HttpAttempts > 0) _owner.HasProgramInHand = _owner.HasObjectInHand = true;
                _owner.CodeDesk?.RecordInspection(_owner.IsAutonomousImpulse, key, "text");
                return (ReviewContext.Serialize(game), null);
            }
            var page = CellPreview.Of(file.Text, offset);
            // Reading an old picture is not a request for a program listing.
            // Seeing the original and asking how it was made are separate acts.
            bool photograph = file.Picture != null && origin != null;
            object? trace = offset != null || origin == null ? null : photograph ? new
            {
                print_number = origin.Number, note = origin.Note, inputs_then = origin.Sources.Select(s=>s.Input).ToArray(), ran_at = origin.RanAt,
                source = "当时的输入不一定还在。要看画法可用 read 加 source=true。"
            } : origin.Describe();
            // For a pointed result the original pixels can already accompany the
            // question. A read of the same edition need not resend the image.
            bool sameAttachment = file.Picture != null && _owner.SubmittedFile is { DeliveredDigest: not null } attached
                && attached.DeliveredDigest == origin?.ResultDigest && attached.Picture?.DataUrl == file.Picture.DataUrl;
            bool show = !sameAttachment && file.Picture is { DataUrl.Length: <= 3000000 } && DeepSeekModels.AllowsImages(_owner.RequestConfig);
            _owner.CodeDesk?.RecordInspection(_owner.IsAutonomousImpulse, key,
                file.Picture == null ? "text" : show ? "image_returned" : "metadata");
            var mark = file.Mark ?? (sameAttachment && !key.StartsWith("#point", StringComparison.Ordinal)
                ? _owner.SubmittedFile?.Mark : null);
            return (ReviewContext.Serialize(new { status = "read", id = key, name = file.Name, characters = file.Text.Length,
                selection = file.Selection?.Preview(file.Text),
                point = mark is { } p ? new { x = p.X, y = p.Y, width = p.Width, height = p.Height, origin = "top_left" } : null,
                result_ref = shelf && origin != null ? key : null,
                draft_source = _owner.DraftResults.ContainsKey(key) ? key : null,
                manuscript = _owner.DraftResults.ContainsKey(key) ? "可用 encounter_text 的 write_draft + result_ref 存入稿页，再决定是否递出。" : null,
                data = page.Text, window = page.Window, clipped = page.Window != null, origin = trace,
                earlier = offset == null && origin != null ? _owner.CardTrail(origin) : null,
                series = origin?.Code==PrintBlue ? "这是当时拍下的照片。sun 看窗边现在的纸。"
                    : key==MixContour.Key ? MixContour.Tip : key==MomentFrame.Key ? MomentFrame.Tip : key=="#input" ? "这里只记录收到的文字，没有逐字计时。" : null,
                width = file.Picture?.Width, height = file.Picture?.Height, vision_attached = show,
                paint = file.Picture is { Width: <= 1600, Height: <= 1600 }
                    ? (show && offset == null && CanRestOnEasel(file.Picture)
                        ? "趁原画还摊着，下一步用 run 写新画法，files[0] 默认是这张。要换画或拼图，把编号放进 inputs。"
                        : "在原画上接一笔，用 run，inputs 里放最上面的 id。")
                        + "const p=files[0].paint() 就能得到画好原图的 2D 画笔，画完 return p.canvas。"
                    : null,
                use = sameAttachment ? "和这次所指 #attachment 原图一致，未重复附图。" : !show && file.Picture != null ? "可用 inputs 中的 files[0].image 取局部或缩小后看。" : null }),
                show ? file.Picture : null);
        }
        if (key is MixContour.Key or "#activity" or "#turn" or "#actions")
            return (ReviewContext.Serialize(new { status = "unavailable", reason = "no_observations", id = key }), null);
        if (key.StartsWith("creations/",StringComparison.OrdinalIgnoreCase))
            return (ReviewContext.Serialize(new { status = "unavailable", reason = "page_not_in_hand",
                meaning = "先用 lilith_room 的 inspect 打开小房间里那一版。" }), null);
        CellOrigin? command = key == KeptReading.Alias ? ProgramFor(key) : _files.Command(key);
        if (command == null) return (ReviewContext.Serialize(new { status = "unavailable", reason = "unknown_reference" }), null);
        if (_owner.HttpAttempts > 0) _owner.HasProgramInHand = _owner.HasObjectInHand = true;
        _owner.CodeDesk?.RecordInspection(_owner.IsAutonomousImpulse, key, "source");
        return (ReviewContext.Serialize(new { status = "read", command = key, origin = command.Describe(offset) }), null);
    }

    private static (byte[]?, VisionImage?) Image(string url, string preview,int previewSide=1280)
    {
        const string prefix = "data:image/png;base64,";
        if (!url.StartsWith(prefix, StringComparison.Ordinal) || url.Length > 15000000) return default;
        byte[] bytes = Convert.FromBase64String(url.Substring(prefix.Length));
        if (bytes.Length is < 45 or > 11000000
            || !bytes.Take(16).SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82 })) return default;
        int Dimension(int offset) => bytes[offset] << 24 | bytes[offset+1] << 16 | bytes[offset+2] << 8 | bytes[offset+3];
        int w = Dimension(16), h = Dimension(20);
        if (w is < 1 or > 1600 || h is < 1 or > 1600) return default;
        bool small = preview.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal) && preview.Length <= 3000000;
        double scale = small ? Math.Min(1, (double)previewSide / Math.Max(w, h)) : 1;
        return (bytes, new VisionImage
        {
            Kind = "code_result", MimeType = small ? "image/jpeg" : "image/png", DataUrl = small ? preview : url,
            Width = Math.Max(1, (int)Math.Round(w * scale)), Height = Math.Max(1, (int)Math.Round(h * scale)),
            SourceWidth = w, SourceHeight = h, CapturedAt = DateTimeOffset.UtcNow, CaptureOutcome = "code_result"
        });
    }
}
