using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

// This envelope is created only by the real auxiliary transport adapter. The
// public content is preserved unchanged before the optional choice is applied.
internal sealed record B1ReflectionAccepted(string RequestId, string AttemptId, int HttpAttempts,
    string Outcome, string RawContent, B1Choice? Choice, bool ParsedChoice = true, long SelectionGeneration = 0,
    string OptionalPaper = "", bool RevisesUnreadPaper = false,
    IdleImpulsePlan? OptionalIdleImpulse = null)
{
    // An unfinished observation does not need to become a judgment or an act.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ForLater { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OnOccasion { get; init; }
}

internal sealed partial class DeepSeekClient
{
    internal async Task<B1ReflectionAccepted?> RunB1ReflectionAsync(BridgeConfig config,
        string material, CancellationToken cancellation, ReflectionDispatch dispatch, MemoryStore? selectionStore = null,
        string? operationId = null)
    {
        var envelope = new ApiResult();
        CaptureSelection(config, envelope, selectionStore);
        bool experienceAnchored = material.Contains("\"work_kind\":\"experience_anchored_b1_retrospective\"", StringComparison.Ordinal);
        bool originalWordsOnly=experienceAnchored && material.StartsWith(
            "{\"work_kind\":\"experience_anchored_b1_retrospective\",\"original_words_only\":true,",StringComparison.Ordinal);
        bool personal = originalWordsOnly && config.PairedReadingForLater && B1CapabilityOwner.ReflectionEnabled(config)
            && config.ProactiveEnabled && config.EmbodiedVerbsEnabled && config.EmbodiedIdleLifeEnabled;
        bool situational = personal && MemoryStore.ThreadsEnabled(config);
        string systemPrompt = originalWordsOnly ? MemoryStore.AnotherReadingPrompt : experienceAnchored
            ? ReadingInvitation(config, material)
            : MemoryStore.B1ReconsiderationOwner.Contract +
                " This is a B1-only reflection, not MAIN, dialogue, note, lesson, relationship, or day_task. " +
                "Use only the supplied prior judgment. Its original sources are NOT supplied. " +
                "Return exactly JSON {\"b1\":null} or {\"b1\":{\"v\":3,\"text\":\"...\",\"scope\":\"...\",\"conditions\":\"...\",\"nature\":\"hypothesis\",\"about\":[],\"sources\":[\"source_ref\"],\"relation\":\"revises\",\"target\":\"source_ref\"}}. " +
                "Maintaining the prior judgment without a new entry is a complete answer, not failure.";
        if (personal)
            systemPrompt += "\n这次想到的可以就停在这里。若还想回去，有两种留给自己的写法，任选一种另加在同一行，b1 照样可以是 null。"
                + "\"for_later\":\"给自己的话\" 留到有空，或用 \"for_later\":{\"when\":\"next_exchange\",\"text\":\"给自己的话\"}，" + NextExchangeTerms
                + (situational ? "若想等某种场合再翻，可把 next_exchange 换成你对那个场合的简短描述。未必会遇到。" : "")
                + "给自己的话最多240字，不会直接发给对方。";
        bool think = experienceAnchored && !config.IsOpenAI && config.B1ReflectionThinkingMode is "low" or "high"
            && DeepSeekModels.SelectionId(config.ReflectionModel) is DeepSeekModels.Flash or DeepSeekModels.Pro;
        var receipt = new ReadingReceipt();
        try
        {
            string? raw = await SendTextAsync(config, config.ReflectionModel,
                systemPrompt, material, think ? Math.Max(config.ReflectionMaxTokens, config.DialogueThinkingMaxTokens)
                    : config.ReflectionMaxTokens, experienceAnchored ? 0.45 : 0.25, think, cancellation,
                "reflection", reflectionDispatch: dispatch, envelopeOverride: envelope, jsonObject: true,
                effort: think ? config.B1ReflectionThinkingMode : null).ConfigureAwait(false);
            if (raw is { Length: > 32768 }) { receipt.Reject("oversize"); return null; }
            if (cancellation.IsCancellationRequested || raw == null
                || envelope.Response.Outcome != "accepted" || envelope.IsLocalFallback
                || envelope.Response.HttpSendStartedMs == null || envelope.Response.AttemptId.Length == 0) return null;
            // A single reflection SendCompletion attempt; auxiliary transport has no
            // MAIN transport retry. The attempt count is observed, not caller input.
            B1ReflectionAccepted Invalid() => new(envelope.RequestId, envelope.Response.AttemptId, 1,
                envelope.Response.Outcome, raw, null, false, envelope.SelectionSnapshot?.Generation ?? 0);
            if(originalWordsOnly)
            {
                if(!ParsePairedChoice(receipt,raw,material,personal,situational,out var thought,out var line,out var occasion))return Invalid();
                return new(envelope.RequestId,envelope.Response.AttemptId,1,envelope.Response.Outcome,raw,
                    thought,true,envelope.SelectionSnapshot?.Generation ?? 0) { ForLater=line, OnOccasion=occasion };
            }
            if (!ParseB1Payload(receipt, raw, experienceAnchored, out B1Choice? choice,
                out string optionalPaper, out bool revisesUnread, out IdleImpulsePlan? optionalIdleImpulse, out string? later))
                return Invalid();
            return new(envelope.RequestId, envelope.Response.AttemptId, 1, envelope.Response.Outcome, raw, choice, true,
                envelope.SelectionSnapshot?.Generation ?? 0, optionalPaper, revisesUnread, optionalIdleImpulse)
                { ForLater = later, OnOccasion = later == null ? null : ReadOccasion(raw) };
        }
        finally
        {
            // One transport attempt, independent of parsing and subsequent commit or recovery.
            // Never infer a send from a preallocated attempt ID. Keep model fields out of the trace.
            if (envelope.Response.HttpSendStartedMs.HasValue)
                ReflectionIntentTrace.Emit(() => new {
                    stage = "b1_response_checked", operation_id = operationId,
                    request_id = envelope.RequestId, attempt_id = envelope.Response.AttemptId,
                    mode = originalWordsOnly ? "paired" : experienceAnchored ? "experience" : "prior",
                    response_shape = receipt.Shape, parse_reason = receipt.Reason,
                    paper_filtered = receipt.PaperFiltered, later_filtered = receipt.LaterFiltered,
                    cancelled = cancellation.IsCancellationRequested,
                    body_complete = envelope.Response.BodyComplete
                });
        }
    }

    // Only capability flags and role presence vary the instructions. Nothing
    // from the user's words or a particular candidate is copied to system.
    private static string ReadingInvitation(BridgeConfig config, string material)
    {
        using var page = JsonDocument.Parse(material);
        var body = page.RootElement;
        string prompt = MemoryStore.B1ReconsiderationOwner.ExperienceAnchoredContract;
        if (body.TryGetProperty("prior_b1_lineage",out var rows) && rows.ValueKind == JsonValueKind.Array &&
            rows.EnumerateArray().Any(row => row.ValueKind == JsonValueKind.Object &&
                row.TryGetProperty("role",out var role) && role.ValueKind == JsonValueKind.String &&
                role.GetString() is "target_current" or "sibling_branch" or "related_current"))
        {
            prompt += MemoryStore.B1ReconsiderationOwner.ReconsiderationLinks;
            if (body.TryGetProperty("prior_source_anchor",out var anchor) && anchor.ValueKind == JsonValueKind.Object &&
                anchor.TryGetProperty("speaker",out var who) && who.ValueKind == JsonValueKind.String && who.GetString()=="user")
                prompt += "也能只凭旧话留问题，或试着只引旧想法和它当时直接引用的这句对方原话，另存一次猜想。";
        }
        if (config.ProactiveEnabled && config.EmbodiedVerbsEnabled && config.EmbodiedIdleLifeEnabled &&
            B1CapabilityOwner.ReflectionEnabled(config))
        {
            prompt += "\n另给自己留句私稿，可在 b1 同层加 \"for_later\":\"给自己的话\"，最多240字，空闲再看。b1 仍可为 null。";
            if (MemoryStore.ThreadsEnabled(config))
                prompt += "也可改成 \"for_later\":{\"when\":\"那种情形\",\"text\":\"给自己的话\"}。";
        }
        if (config.NoteSupplementEnabled)
        {
            prompt += "\n真想给对方留张桌角纸条时，另用 optional_paper 写25到90字正文，无需落款。";
            if (body.TryGetProperty("unopened_paper",out _))
                prompt += "若要补记 unopened_paper 那张未见打开记录的纸条，加 revises_unread_paper:true。";
        }
        return prompt;
    }

    // The invitation is to keep one impression beside the two excerpts.
    // Its scope and all references are bound here, never model-supplied.
    internal static bool ReadOriginalWords(string raw,string material,out B1Choice? choice)
        => ReadPairedChoice(raw,material,false,false,out choice,out _,out _);

    // The two supplied utterances remain the only possible note sources.
    // A line for another occasion is independent, including with b1:null.
    internal static bool ReadPairedChoice(string raw,string material,bool personal,bool situational,
        out B1Choice? choice,out string? later,out string? occasion)
    {
        return ParsePairedChoice(new ReadingReceipt(), raw, material, personal, situational,
            out choice, out later, out occasion);
    }

    private static bool ParsePairedChoice(ReadingReceipt receipt, string raw, string material,
        bool personal, bool situational, out B1Choice? choice, out string? later, out string? occasion)
    {
        choice=null; later=occasion=null;
        try
        {
            using var result=ReflectionInput.Parse(raw,out var form);
            var obj=result.RootElement;
            if(!obj.TryGetProperty("b1",out var note))return receipt.Reject("missing_slot");
            if(!(personal ? StrictFields(obj,"b1","for_later") : obj.EnumerateObject().Count()==1))
                return receipt.Reject("paired_fields");
            if(note.ValueKind==JsonValueKind.Null && !obj.TryGetProperty("for_later",out _))return receipt.Parsed(form,false,false);
            bool boxed=note.ValueKind==JsonValueKind.Object;
            string[]? claimed=null;
            if(boxed)
            {
                // The paired reader always binds BOTH labels in supplied order.
                // If a choice specifies its own sources they must match exactly.
                if(!StrictFields(note,"text","maybe","from","sources")
                    || note.TryGetProperty("text",out var words)==note.TryGetProperty("maybe",out var maybe))
                    return receipt.Reject("paired_fields");
                if(note.TryGetProperty("from",out var from) || note.TryGetProperty("sources",out from))
                {
                    if(note.TryGetProperty("from",out _) && note.TryGetProperty("sources",out _) ||
                        !ReadingReferences(from,out claimed,out _))return receipt.Reject("paired_sources");
                }
                note=words.ValueKind==JsonValueKind.Undefined ? maybe : words;
                if(note.ValueKind!=JsonValueKind.String)return receipt.Reject("paired_text");
            }
            string? text=note.ValueKind==JsonValueKind.String ? note.GetString()?.Trim() : null;
            if(note.ValueKind!=JsonValueKind.Null && text is not { Length:>0 and <=B1Continuity.MaxResultChars })return receipt.Reject("paired_text");
            using var page=JsonDocument.Parse(material);
            var body=page.RootElement;
            if(!body.TryGetProperty("original_words_only",out var only)||only.ValueKind!=JsonValueKind.True
                || !body.TryGetProperty("prior_source_anchor",out var old)
                || !body.TryGetProperty("recent_utterances",out var now) || now.ValueKind!=JsonValueKind.Array
                || now.GetArrayLength()!=1)return receipt.Reject("paired_material");
            var refs=new System.Collections.Generic.List<string>();
            foreach(var row in new[]{old}.Concat(now.EnumerateArray()))
            {
                if(row.ValueKind!=JsonValueKind.Object || !row.TryGetProperty("speaker",out var who)
                    || who.ValueKind!=JsonValueKind.String || who.GetString()!="user"
                    || !row.TryGetProperty("source_ref",out var key) || key.ValueKind!=JsonValueKind.String
                    || key.GetString() is not { Length:>0 } label || refs.Contains(label))return receipt.Reject("paired_material");
                refs.Add(label);
            }
            if(claimed!=null&&!claimed.SequenceEqual(refs))return receipt.Reject("paired_source_mismatch");
            if(LaterError(receipt,obj,situational,out later,out occasion,allowExchange:personal) is {} error)return receipt.Reject(error);
            if(text!=null)choice=new B1Choice {ProtocolVersion=3,Text=text,Scope="再读这两次提交记录时的想法",
                Nature="hypothesis",Sources=refs.ToArray(),About=Array.Empty<string>()};
            return receipt.Parsed(form,boxed,choice!=null);
        }
        catch(JsonException){return receipt.Reject("invalid_envelope");}
    }

    private static string? LaterError(ReadingReceipt receipt, JsonElement root, bool situational, out string? later,
        out string? occasion, bool allowExchange=false)
    {
        later = occasion = null;
        if (!root.TryGetProperty("for_later", out var line) || line.ValueKind == JsonValueKind.Null) return null;
        string? at = null;
        if (line.ValueKind == JsonValueKind.Object)
        {
            if (!StrictFields(line,"when","text")) return "later_fields";
            if (!line.TryGetProperty("when", out var when) || when.ValueKind != JsonValueKind.String) return "later_when";
            at = when.GetString()?.Trim();
            if (at == "next_exchange" ? !allowExchange : !situational) return "later_mode";
            if (at != "next_exchange" && !MemoryStore.IsOccasion(at)) return "later_when";
            if (!line.TryGetProperty("text", out line)) return "later_text";
        }
        if (line.ValueKind != JsonValueKind.String) return "later_text";
        var pending = (line.GetString() ?? "").Trim();
        if (pending.Length > 240) return "later_too_long";
        // Keep a valid reading independent of an empty optional line, as in 170.
        // Neither a destination nor a draft may survive without words.
        if (pending.Length == 0)
        {
            if (at != null) receipt.LaterFiltered = "blank_text";
            return null;
        }
        later = pending;
        occasion = at;
        return null;
    }

    internal static string? ReadOccasion(string raw)
    {
        using var parsed = ReflectionInput.Parse(raw,out _);
        return parsed.RootElement.TryGetProperty("for_later", out var line)
            && line.ValueKind == JsonValueKind.Object && line.TryGetProperty("when", out var when)
            && when.ValueKind == JsonValueKind.String ? when.GetString()?.Trim() : null;
    }

    // The short invitation has no concrete "about" binding. A role word
    // (maybe / inference / question), or the short "from" field plus explicit
    // nature, must identify it. Never infer v3's missing about, target or version.
    private static string? ShortReading(JsonElement obj, out B1Choice? choice, out bool adapted)
    {
        choice = null;
        adapted = false;
        string? Read(string key) => obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() : null;

        if (obj.TryGetProperty("settles", out _))
        {
            if (!StrictFields(obj,"settles","why") || Read("settles") is not {Length:>0} id
                || Read("why") is not {Length:>0} reason) return "settle_shape";
            choice = new B1Choice { ProtocolVersion = 3, About = Array.Empty<string>(), Relation = "settles", Target = id, Text = reason };
            return null;
        }
        // Validate one writer for each role BEFORE translating any field.
        string? wording = null, basis = null, link = null;
        foreach (var p in obj.EnumerateObject())
        {
            switch (p.Name)
            {
                case "maybe": case "inference": case "question": case "text":
                    if (wording != null) return "multiple_texts";
                    wording = p.Name; break;
                case "from": case "sources":
                    if (basis != null) return "multiple_sources";
                    basis = p.Name; break;
                case "compare": case "qualify": case "revises":
                    if (link != null) return "multiple_relations";
                    link = p.Name; break;
                case "relation": case "target": case "why": case "nature": break;
                case "scope": case "conditions":
                    if (Read(p.Name) == null) return "limit_shape";
                    break;
                default: return "unknown_field";
            }
        }
        if (wording == null || Read(wording) is not {Length:>0} text) return "text_required";
        if (basis == null) return "sources_required";
        if (!ReadingReferences(obj.GetProperty(basis), out var refs, out var reshaped)) return "source_shape";
        adapted = reshaped || basis == "sources";
        string relation = link ?? "", target = "";
        if (obj.TryGetProperty("relation", out _) || obj.TryGetProperty("target", out _))
        {
            if (link != null) return "multiple_relations";
            // Unlinked rows in prior_b1_lineage explicitly contain both
            // empty strings. Never infer that state from just one of them.
            if (obj.TryGetProperty("relation",out var rel) && rel.ValueKind==JsonValueKind.String && rel.GetString()==""
                && obj.TryGetProperty("target",out var tgt) && tgt.ValueKind==JsonValueKind.String && tgt.GetString()=="")
                adapted = true;
            else
            {
                string? normalized = Read("relation")?.ToLowerInvariant();
                if (normalized is not ("compare" or "qualify" or "revises")) return "bad_relation";
                adapted |= normalized != Read("relation");
                relation = normalized;
                link = "target";
            }
        }
        if (link != null)
        {
            if (Read(link) is not {Length:>0} selected) return "target_required";
            target = selected;
        }
        string nature = wording == "maybe" ? "hypothesis" : wording;
        if (obj.TryGetProperty("nature", out _))
        {
            string? typed = Read("nature")?.ToLowerInvariant();
            adapted |= typed != Read("nature");
            if (typed is not ("hypothesis" or "question" or "inference")) return "bad_nature";
            // Preserve the existing linked maybe + explicit nature spelling.
            if (wording != "text" && typed != nature && !(wording == "maybe" && link != null))
                return "conflicting_nature";
            nature = typed;
            adapted |= link != "target";
        }
        if (wording == "text")
        {
            if (basis != "from" || nature == "text") return "nature_required";
            adapted = true;
        }
        if (obj.TryGetProperty("why", out _))
        {
            if (link == null || Read("why") is not {Length:>0} why) return "unbound_reason";
            if (text.Length + 2L + why.Length > B1Continuity.MaxResultChars) return "reason_too_long";
            text += "\n\n" + why;
        }
        choice = new B1Choice
        {
            ProtocolVersion = 3, Text = text, Scope = Read("scope") ?? "这一次所引的材料",
            Conditions = Read("conditions") ?? "", Nature = nature, About = Array.Empty<string>(),
            Sources = refs, Relation = relation, Target = target
        };
        return null;
    }

    // Only an exact, solitary source_ref carries the same information as its
    // label. A pasted row with a speaker, text or second key cannot be trusted.
    private static bool ReadingReferences(JsonElement value, out string[] refs, out bool adapted)
    {
        adapted = value.ValueKind != JsonValueKind.Array;
        refs = Array.Empty<string>();
        if (!adapted && value.GetArrayLength() is < 1 or > B1Continuity.MaxSourceReferences) return false;
        var result = new System.Collections.Generic.List<string>();
        bool padded = false;
        foreach (var item in adapted ? new[] { value } : value.EnumerateArray().AsEnumerable())
        {
            JsonElement label = item;
            if (item.ValueKind == JsonValueKind.Object)
            {
                if (item.EnumerateObject().Count() != 1 || !item.TryGetProperty("source_ref", out label)) return false;
                adapted = true;
            }
            if (label.ValueKind != JsonValueKind.String || label.GetString() is not {} raw) return false;
            string exact = raw.Trim();
            if (exact.Length == 0) return false;
            padded |= exact.Length != raw.Length;
            result.Add(exact);
        }
        // Never turn differently spelled IDs into a repeated citation. The caller
        // still resolves each label against this exact packet, case-sensitively.
        if (padded && result.Distinct(StringComparer.Ordinal).Count() != result.Count) return false;
        adapted |= padded;
        refs = result.ToArray();
        return true;
    }

    // One instance per call. Standalone readers retain the existing local observer.
    private sealed class ReadingReceipt
    {
        internal string Shape = "not_parsed";
        internal string? Reason;
        internal bool PaperFiltered;
        internal string? LaterFiltered;

        internal bool Reject(string code)
        {
            Shape = "rejected";
            Reason = code;
            VisitDiagnostics.Emit("b1_parse",code);
            return false;
        }

        internal bool Parsed(string form, bool adapted, bool hasChoice)
        {
            Shape = hasChoice ? "choice_proposed" : "valid_explicit_null";
            Reason = !hasChoice ? "no_choice" : adapted || form != "direct" ? "aligned" : "as_written";
            if (form != "direct") VisitDiagnostics.Emit("b1_parse",form);
            VisitDiagnostics.Emit("b1_parse",Reason);
            return true;
        }
    }

    internal static bool TryParseB1ReflectionPayload(
        string raw,
        bool experienceAnchored,
        out B1Choice? choice,
        out string optionalPaper,
        out bool revisesUnread,
        out IdleImpulsePlan? optionalIdleImpulse,
        out string? later)
    {
        return ParseB1Payload(new ReadingReceipt(), raw, experienceAnchored, out choice, out optionalPaper,
            out revisesUnread, out optionalIdleImpulse, out later);
    }

    private static bool ParseB1Payload(ReadingReceipt receipt, string raw, bool experienceAnchored,
        out B1Choice? choice, out string optionalPaper, out bool revisesUnread,
        out IdleImpulsePlan? optionalIdleImpulse, out string? later)
    {
        later = null;
        choice = null;
        optionalPaper = "";
        revisesUnread = false;
        optionalIdleImpulse = null;
        try
        {
            using var document = ReflectionInput.Parse(raw,out var form);
            var root = document.RootElement;
            if (!root.TryGetProperty("b1", out var b1)) return receipt.Reject("missing_slot");
            if (b1.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) return receipt.Reject("slot_shape");
            var rootNames = root.EnumerateObject().Select(p => p.Name).ToArray();
            if (rootNames.Distinct(StringComparer.Ordinal).Count() != rootNames.Length)
                return receipt.Reject("duplicate_field");
            if (experienceAnchored ? rootNames.Any(n => n is not ("b1" or "optional_paper" or "revises_unread_paper" or "optional_idle_impulse" or "for_later"))
                : rootNames.Length != 1)
                return receipt.Reject("unknown_root");
            bool adapted = false;
            if (b1.ValueKind == JsonValueKind.Object)
            {
                var names = b1.EnumerateObject().Select(p => p.Name).ToArray();
                if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
                    return receipt.Reject("duplicate_field");
                if (experienceAnchored && names.Any(n => n is "maybe" or "inference" or "question" or "settles" or "from"))
                {
                    if (ShortReading(b1,out choice,out adapted) is {} error) return receipt.Reject(error);
                }
                else
                {
                    if (names.Any(n => n is not ("v" or "text" or "scope" or "conditions" or "nature" or "about" or "sources" or "relation" or "target" or "kind")))
                        return receipt.Reject("unknown_field");
                    if (b1.TryGetProperty("sources",out var sources) &&
                        sources.ValueKind is not JsonValueKind.Null &&
                        (sources.ValueKind != JsonValueKind.Array || sources.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.Object)))
                    {
                        // Source cardinality is flexible, but preserve v3's explicit
                        // version and about. No new spelling for a management action.
                        if (!b1.TryGetProperty("v",out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int version) || version != 3 ||
                            !b1.TryGetProperty("about",out var about) || about.ValueKind != JsonValueKind.Array ||
                            (b1.TryGetProperty("relation",out var action) && action.ValueKind == JsonValueKind.String && action.GetString()?.Trim() == "settles") ||
                            !ReadingReferences(sources,out var refs,out adapted))
                            return receipt.Reject("source_shape");
                        var fields = b1.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value);
                        fields["sources"] = JsonSerializer.SerializeToElement(refs);
                        b1 = JsonSerializer.SerializeToElement(fields);
                    }
                    try { choice = b1.Deserialize<B1Choice>(); }
                    catch (JsonException) { return receipt.Reject("v3_shape"); }
                    if (choice != null && b1.TryGetProperty("kind",out _) && choice.Kind !=
                        (choice.Nature?.Trim().ToLowerInvariant() == "question" ? "question" : "observation"))
                        return receipt.Reject("conflicting_kind");
                }
            }
            if (experienceAnchored && root.TryGetProperty("optional_paper", out var paperEl)
                && paperEl.ValueKind == JsonValueKind.String)
            {
                string candidate = MemoryStore.Clean(paperEl.GetString());
                if (candidate.Length >= 6 && candidate.Length <= 160
                    && !candidate.Contains('<') && !candidate.Contains('>'))
                {
                    optionalPaper = candidate;
                }
            }
            // Legacy desk paper is screened independently. Report an omitted proposal
            // without copying it, or changing paper permissions or private-line atomicity.
            receipt.PaperFiltered = experienceAnchored && root.TryGetProperty("optional_paper", out var proposed)
                && proposed.ValueKind != JsonValueKind.Null && optionalPaper.Length == 0;
            if (experienceAnchored && root.TryGetProperty("revises_unread_paper", out var revEl)
                && revEl.ValueKind == JsonValueKind.True)
            {
                revisesUnread = true;
            }
            if (experienceAnchored && LaterError(receipt,root,true,out later,out _) is {} laterError) return receipt.Reject(laterError);
            if (experienceAnchored && root.TryGetProperty("optional_idle_impulse", out var impulseEl))
            {
                // The shared impulse reader selects the last value. A B1 proposal
                // must never pick between two acts or destinations on that basis.
                if (impulseEl.ValueKind == JsonValueKind.Object
                    && impulseEl.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count()
                        != impulseEl.EnumerateObject().Count())
                    return receipt.Reject("duplicate_field");
                if (!IdleLifeDirector.TryParseImpulseElement(impulseEl, out optionalIdleImpulse)
                    || optionalIdleImpulse != null && later != null)
                    return receipt.Reject("impulse_conflict_or_shape");
            }
            return receipt.Parsed(form,adapted,choice!=null);
        }
        catch (JsonException)
        {
            return receipt.Reject("invalid_envelope");
        }
    }
}
