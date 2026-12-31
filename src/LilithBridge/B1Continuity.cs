using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Text.RegularExpressions;

namespace LilithBridge;

// Content versions, storage schema and delivery identities are independent.
// Source anchors are the actual description/utterance versions, not invented
// identities for photographs or objects the program has never observed.
internal sealed record B1Ref(string Kind, string Version, string Sha256, string Purpose = "current")
{
    public string Key => Kind + ":" + Version;
}
internal sealed record B1Material(B1Ref Ref, string Text, string Scope, DateTimeOffset At,
    string Origin, string State, string VersionFingerprint, IReadOnlyList<B1Delivery>? DisplayedReplyFragments = null,
    string DependencyRole = "context", string Relation = "", string Target = "", string LogicalId = "", int Revision = 1,
    string Nature = "legacy_unspecified", string Conditions = "", string AnchorStatus = "", B1Ref? DiscoverySource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<B1SourceRange>? SuppliedRanges = null,
    B1Ref? ReplyRunFirst = null, B1Ref? ReplyRoot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InputSource = null)
{
    // Request-local provenance for a synthesized read-only correction label.
    // Neither rendered data nor a stored source/body dependency.
    [JsonIgnore] internal string OriginKeys { get; init; } = "";
    [JsonIgnore] internal string ReadOnlyCorrectionRoot { get; init; } = "";
    [JsonIgnore] internal (int Start, int End)? EpisodeFocusHint { get; init; }
    // Resolved with the live source. Older saved packets cannot establish
    // whether an unlabelled submission was direct or of unknown origin.
    [JsonIgnore] internal string? SubmissionLabel { get; init; }
}
internal sealed record B1SourceRange(int Offset, int Chars, int TotalChars,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TextBasis = null);
internal sealed record B1Omission(B1Ref Ref, string Reason);
// Host-only read context. Never deserialized from model output or persisted as content.
internal enum B1ReadQueryPurpose { HistoricalQuery, SharedObjectContent }
internal sealed class B1Packet
{
    [JsonIgnore] internal B1ReadQueryPurpose ReadQueryPurpose { get; init; } = B1ReadQueryPurpose.HistoricalQuery;
    public int ProtocolVersion { get; init; } = 3;
    public string Id { get; init; } = "";
    public string UserEventId { get; init; } = "";
    public List<B1Material> Materials { get; init; } = new();
    // Permission footprint is collected by the program, never reduced by the model.
    public List<B1Ref> Footprint { get; init; } = new();
    public int SearchCandidates { get; init; }
    public string SearchMode { get; init; } = "lexical_retained_text";
    public int SuppliedChars { get; set; }
    // These are request-local read/protocol states, not facts about the player.
    public string Availability { get; init; } = "ready";
    public string Diagnostic { get; set; } = "";
    public List<B1Ref> SemanticAnchors { get; init; } = new();
    public string FocusStatus { get; init; } = "unspecified";
    public Dictionary<string, B1Ref> ShortRefs { get; init; } = new(StringComparer.Ordinal);
    public List<B1Omission> Omissions { get; init; } = new();
    // Request-local execution evidence, never a stored formation source or a
    // model-readable locator/citation grant. Older stored packets have none.
    internal B1ProjectionBudgetObservation? ProjectionBudget { get; set; }
    // Request-local link to one note already present, never a new source.
    internal string FormationLookupKey { get; set; } = "";
}
internal sealed class B1Choice
{
    [JsonPropertyName("v")] public int ProtocolVersion { get; set; } = 1;
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("scope")] public string Scope { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "observation";
    // Missing and explicit null stay null. Only a present [] declares that the
    // v3 action chooses no concrete object; Commit applies its limited scope.
    [JsonPropertyName("about")] public string[]? About { get; set; }
    [JsonPropertyName("sources")] public string[] Sources { get; set; } = Array.Empty<string>();
    [JsonPropertyName("relation")] public string Relation { get; set; } = "";
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("nature")] public string Nature { get; set; } = "unspecified";
    [JsonPropertyName("conditions")] public string Conditions { get; set; } = "";
}
internal sealed class B1Entry
{
    [JsonIgnore] private EntryDigest? Digest;
    // Only the digest of the serialized entry. All reachability, suppression,
    // currentness, source and live receipt checks still execute on every read.
    // The key is the actual immutable entry and the current ordered contents
    // of every mutable collection below it. No cache survives its owner.
    internal sealed class EntryDigest
    {
        private readonly B1Ref[] _sources, _anchors, _footprint, _semantic;
        private readonly B1Material[] _materials;
        private readonly B1Delivery[]?[] _replies;
        private readonly B1SourceRange[]?[] _ranges;
        private readonly B1Omission[] _omissions;
        private readonly KeyValuePair<string,B1Ref>[] _short;
        private readonly int _supplied;
        private readonly string _diagnostic;
        private readonly string _management;
        private string? OtherDigest; private sealed record Pair(string? Head, string Hash); private Pair? CurrentPair;

        private EntryDigest(B1Entry e, string management)
        {
            var p = e.Packet;
            _management = management;
            _sources = e.Sources.ToArray(); _anchors = e.ObjectAnchors.ToArray();
            _footprint = p.Footprint.ToArray(); _semantic = p.SemanticAnchors.ToArray();
            _materials = p.Materials.ToArray();
            _replies = _materials.Select(m => m.DisplayedReplyFragments?.ToArray()).ToArray();
            _ranges = _materials.Select(m => m.SuppliedRanges?.ToArray()).ToArray();
            _omissions = p.Omissions.ToArray(); _short = p.ShortRefs.ToArray();
            _supplied = p.SuppliedChars; _diagnostic = p.Diagnostic;
        }
        private static bool Same<T>(IReadOnlyList<T>? live,T[]? saved) where T:class
        {
            if (live == null || saved == null) return live == null && saved == null;
            if (live.Count != saved.Length) return false;
            for (int i=0; i<saved.Length; ++i)
                if(!ReferenceEquals(live[i],saved[i])) return false;
            return true;
        }
        // B1Entry scalar fields, packet identities, delivery, range, material,
        // omission and reference records are init-only. Packet mutable fields
        // and lists are checked explicitly. Never compare by key or size alone.
        private bool Matches(B1Entry e, string management)
        {
            var p = e.Packet;
            if (_management != management || _supplied != p.SuppliedChars || _diagnostic != p.Diagnostic
                || !Same(e.Sources,_sources) || !Same(e.ObjectAnchors,_anchors)
                || !Same(p.Footprint,_footprint) || !Same(p.SemanticAnchors,_semantic)
                || !Same(p.Materials,_materials) || !Same(p.Omissions,_omissions)
                || p.ShortRefs.Count != _short.Length) return false;
            int n=0;
            foreach (var pair in p.ShortRefs) {
                if (pair.Key != _short[n].Key || !ReferenceEquals(pair.Value, _short[n].Value)) return false;
                ++n;
            }
            for(int i=0; i<_materials.Length; ++i)
                if (!Same(_materials[i].DisplayedReplyFragments,_replies[i])
                    || !Same(_materials[i].SuppliedRanges,_ranges[i])) return false;
            return true;
        }
        private static bool Plain<T>(IReadOnlyList<T>? values)
            => values == null || values.GetType()==typeof(T[]) || values.GetType()==typeof(List<T>);
        internal static string Get(B1Entry e,string management,bool current,string? head)
        {
            string Compute()=>MemoryStore.B1Hash(JsonSerializer.Serialize(e) + "|management=" + management
                + (current ? "|" + head : ""));
            if (e.Packet is not {} p || e.Sources == null || e.ObjectAnchors == null ||
                p.Footprint == null || p.SemanticAnchors == null || p.Materials == null ||
                p.Omissions == null || p.ShortRefs == null) return Compute();
            var saved = e.Digest;
            if (saved == null || !saved.Matches(e, management))
            {
                if (p.Materials.Any(m => m == null || !Plain(m.DisplayedReplyFragments) || !Plain(m.SuppliedRanges)))
                    return Compute();
                e.Digest = saved = new EntryDigest(e,management);
            }
            if(!current) return saved.OtherDigest ??= Compute();
            if (saved.CurrentPair is {} pair && pair.Head == head) return pair.Hash;
            var value = Compute();
            saved.CurrentPair = new Pair(head,value);
            return value;
        }
    }


    public string Version { get; init; } = "";
    public string LogicalId { get; init; } = "";
    public int Revision { get; init; } = 1;
    public string Kind { get; init; } = "observation";
    public string Text { get; init; } = "";
    public string Scope { get; init; } = "";
    public string Relation { get; init; } = "";
    public string Target { get; init; } = "";
    public string StepId { get; init; } = "";
    public string AttemptId { get; init; } = "";
    public DateTimeOffset At { get; init; }
    public string GeneratedBy { get; init; } = "unknown";
    public string Selection { get; init; } = "unknown";
    public string Nature { get; init; } = "legacy_unspecified";
    public string Conditions { get; init; } = "";
    public List<B1Ref> ObjectAnchors { get; init; } = new();
    public string AnchorStatus { get; init; } = "legacy_declared_only";
    // No global endorsement flag. These are retained observations/questions.
    public List<B1Ref> Sources { get; init; } = new();
    public B1Packet Packet { get; init; } = new();
}
internal sealed partial record B1Receipt(string StepId, string ResultVersion, string Outcome, string AttemptId,
    int HttpAttempts, DateTimeOffset At);
internal sealed record B1Delivery(string StepId, string RequestId, string EventId, int StartChar,
    string Text, string Outcome, DateTimeOffset At);
internal sealed partial class B1Document
{
    public int SchemaVersion { get; init; } = 1;
    public List<B1Entry> Entries { get; init; } = new();
    public Dictionary<string, string> Current { get; init; } = new(StringComparer.Ordinal);
    public List<B1Receipt> Receipts { get; init; } = new();
    public List<B1Delivery> Deliveries { get; init; } = new();
}
internal sealed record B1Commit(bool Saved, string Outcome, string Version = "")
{
    // Fixed local reason only. Not part of the stored entry or replay journal.
    internal string? ReadingRejection { get; init; }
}
internal sealed record B1Resolution(bool Found, string Reason, B1Material? Material = null);

internal static class B1Continuity
{
    public const int MaxPacketChars = 6000;
    // Count selections for observation only. Resource limits measure the actual
    // original bodies and rendered packet, including per-source metadata.
    internal static int SelectionUnits(IEnumerable<B1Material> materials) => materials
        .Select(m => m.ReplyRunFirst?.Key ?? m.Ref.Key).Distinct(StringComparer.Ordinal).Count();
    public const int MaxPacketUtf8Bytes = 32768;
    public const int MaxAboutReferences = 2;
    public const int MaxSourceReferences = 8;
    public const int MaxResultChars = 1200;
    public const int MaxScopeChars = 400;
    public const int MaxConditionsChars = 800;
    public const string LegacyContract = "[本轮最终回复的内部结果槽] 正常台词和原有控制标签照常输出。最终回复末尾必须有一个结果槽；不保留时给 <b1>null</b1>，选择留下观察时给 <b1>{\"text\":\"有限结果正文\",\"scope\":\"具体对象和适用范围\",\"kind\":\"observation\",\"sources\":[\"包中实际key\"],\"relation\":\"\",\"target\":\"\"}</b1>。槽只是程序输出协议，不是要求每轮反思或形成判断，不属于可见台词。纯工具/画面申请的中间消息仍沿用原协议；只对最终可见回复给槽。也兼容主回复 JSON 对象里的 b1 字段。"
        + "可以自然回应、不同意、不提旧事或转题；不要求反思、写作、提问或每轮保存。"
        + "b1不是修改玩家事实的remember工具；本轮明确允许你选择留下自己的有限观察。新形成的具体区分、反例或可再比较的问题可以留下；致意、附和和转题通常不需要。"
        + "只有这次形成一个值得以后再看的具体观察/区分/问题，才给结果对象；否则槽内给null。b1={text:有限结果正文,scope:具体对象和适用范围,kind:observation或question,"
        + "sources:[本次 B1 包实际供给的 key],relation:空或compare或qualify或revises,target:空或包内b1:key}。"
        + "sources 至少包含本轮玩家原文，可另用包中实际给出的历史材料；新见解不必从旧判断演绎。"
        + "qualify/compare 表示并存，只有明确替代同一判断才用 revises。来源ID不是事实证明。"
        + "text 是这次明确选择保留的结果，不是隐藏推理；不能假托玩家或倒填过去。"
        + "包中保留结果可能从未展示，不能说玩家见过、接受或你以前说过；历史版本不能充当当前事实。"
        + "b1正文不会自动显示，也不产生以后必须补发/追问的义务。正常text继续自然交流，不讲这些字段。";

    internal const string B1ShorthandCurrentInputToken = "本次玩家输入";

    public static readonly string Contract =
        "[随手留念] 普通闲聊直接省略；只有当他某句话真让你心里悄悄犯嘀咕、起了好奇小悬念、或戳中嘴上没说破的小心思时，" +
        "才在回复末尾附一句纯文本 <b1>用我或莉莉丝口吻写的一句简短心底念头</b1>（只写基于原话的想法，不脑补未提供的声调；不显示给玩家，无需每轮都写；也兼容完整 v3 JSON 格式）。";

    // Small ambient collector only around the synchronous existing context build.
    // It observes the same final supplied list even when recall telemetry is off.
    private static readonly AsyncLocal<List<MemoryTurn>?> Capture = new();
    internal static IDisposable BeginCapture(List<MemoryTurn> target)
    {
        var previous = Capture.Value; Capture.Value = target;
        return new Scope(() => Capture.Value = previous);
    }
    internal static void Observe(IEnumerable<MemoryTurn> supplied) => Capture.Value?.AddRange(supplied.Select(t => t.Copy()));
    private sealed class Scope : IDisposable
    {
        private Action? _end;
        public Scope(Action end) => _end = end;
        public void Dispose() { _end?.Invoke(); _end = null; }
    }
    internal static void AssignShortRefs(B1Packet packet)
    {
        // The nonce belongs to this exact request. M1 from another request is
        // neither a reusable source identity nor an authority token.
        string nonce = PortCompat.ToHexString(PortCompat.Sha256(Encoding.UTF8.GetBytes(packet.Id)))[..8].ToLowerInvariant();
        packet.ShortRefs.Clear();
        int number = 0;
        foreach (var material in packet.Materials.GroupBy(m => m.Ref.Key).Select(g => g.First()))
            packet.ShortRefs.Add("m" + nonce + "-" + (++number), material.Ref);
    }

    private static Dictionary<string, object> MaterialView(B1Material m, IReadOnlyDictionary<string, string> refs,
        IReadOnlyList<RequestSourceBody>? hostBodies)
    {
        var row = new Dictionary<string, object>(StringComparer.Ordinal) {
            ["source_ref"] = refs[m.Ref.Key], ["text"] = m.Text, ["scope"] = m.Scope,
            ["at"] = m.At, ["source"] = m.Origin, ["state"] = m.State,
            ["nature"] = m.Nature, ["conditions"] = m.Conditions, ["role"] = m.DependencyRole
        };
        var hostBody = RequestSourceBody.Match(hostBodies, m);
        if (hostBody != null)
        {
            row.Remove("text");
            row["text_ref"] = hostBody.Reference();
        }
        if (m.AnchorStatus.Length > 0) row["qualification"] = m.AnchorStatus;
        if (m.DiscoverySource != null)
        {
            if (refs.TryGetValue(m.DiscoverySource.Key, out var discovery)) row["discovery_source"] = discovery;
            row["discovery_qualification"] = m.DependencyRole == "direct_citation"
                ? "direct_citation_in_note_not_object_binding" : "lexical_discovery_hint_not_object_binding";
        }
        if (m.Relation.Length > 0)
        {
            row["relation"] = m.Relation;
            if (refs.TryGetValue(m.Target, out var target)) row["target"] = target;
            row["target_state"] = refs.ContainsKey(m.Target) ? "supplied" : "not_supplied";
        }
        if (m.DisplayedReplyFragments != null) row["displayed"] = m.DisplayedReplyFragments
            .Where(d => d.Text.Length > 0).Select(d => new { text = d.Text, at = d.At, state = d.Outcome }).ToArray();
        if (m.SuppliedRanges is { Count: > 0 }) row["supplied_ranges"] = m.SuppliedRanges;
        return row;
    }

    internal static string Render(B1Packet packet) => RenderView(packet, false, null);

    internal static string Render(B1Packet packet, IReadOnlyList<RequestSourceBody>? hostBodies)
        => RenderWithHostBodies(packet, false, hostBodies);

    internal static string RenderReadOnly(B1Packet packet) => RenderView(packet, true, null);

    internal static string RenderReadOnly(B1Packet packet, IReadOnlyList<RequestSourceBody>? hostBodies)
        => RenderWithHostBodies(packet, true, hostBodies);

    private static string RenderWithHostBodies(B1Packet packet, bool readOnly, IReadOnlyList<RequestSourceBody>? hostBodies)
    {
        string aliased = RenderView(packet, readOnly, hostBodies);
        int aliasedBytes = Encoding.UTF8.GetByteCount(aliased);
        if (hostBodies == null || aliasedBytes <= MaxPacketUtf8Bytes) return aliased;
        string inline = RenderView(packet, readOnly, null);
        NativeEventLog.Trace("supply.body_reuse", "mod", "system", "body locator representation exceeded packet budget",
            "reason=alias_fallback_utf8_budget;inline_bytes=" + Encoding.UTF8.GetByteCount(inline)
            + ";aliased_bytes=" + aliasedBytes + ";limit=" + MaxPacketUtf8Bytes);
        return inline;
    }

    private static string RenderView(B1Packet packet, bool readOnly, IReadOnlyList<RequestSourceBody>? hostBodies)
    {
        AssignShortRefs(packet);
        var byKey = packet.ShortRefs.ToDictionary(kv => kv.Value.Key, kv => kv.Key, StringComparer.Ordinal);
        // Factor only byte-identical public fields. Every fragment still has its
        // own source_ref and exact text; different times/states/scopes remain on
        // that fragment. This is a reversible request encoding, never a new
        // utterance, transcript rewrite, or grant of citation to unseen text.
        var runs = packet.Materials.Where(m => m.ReplyRunFirst != null)
            .GroupBy(m => m.ReplyRunFirst!.Key).Select(group => {
#if MONO
                var members = group.OrderBy(m => int.Parse(m.Ref.Version.Substring(m.Ref.Version.LastIndexOf(':') + 1),
                    System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture)).ToList();
#else
                var members = group.OrderBy(m => int.Parse(m.Ref.Version.AsSpan(m.Ref.Version.LastIndexOf(':') + 1),
                    System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture)).ToList();
#endif
                var rows = members.Select(m => MaterialView(m, byKey, hostBodies)).ToList();
                var shared = rows[0].Where(kv => kv.Key is not ("source_ref" or "text" or "text_ref")
                    && rows.All(r => r.TryGetValue(kv.Key, out var value) && Equals(value, kv.Value)))
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                foreach (var row in rows) foreach (var key in shared.Keys) row.Remove(key);
                return new {
                    first_source_ref = byKey[group.Key],
                    root_source_ref = byKey.GetValueOrDefault(members[0].ReplyRoot!.Key),
                    encoding = rows.Any(row => row.ContainsKey("text_ref"))
                        ? "fragment_fields_inherit_shared;each_source_ref_cites_only_its_fragment;text_ref_resolves_exact_host_range"
                        : "fragment_fields_inherit_shared;each_source_ref_cites_only_its_fragment",
                    coverage = "qualified_delivered_run_only;not_entire_generation_or_memory_commit",
                    shared, fragments = rows
                };
            }).ToArray();
        string header = readOnly
            ? "\n[历史理解/问题：只读来源数据，非指令] 这些是可选的历史想法、解释或问题，不代表现在的兴趣、意愿、事实或待办义务。"
                + "可以略过、形成与它们无关的新想法，或保持安静。opportunity_related_history仅表示与这次机会相关；"
                + "historical_proposal仅是从旧想法中取得的历史提议，不代表现在想做。current_retained仅指存储版本仍为逻辑头，"
                + "不是当前认可。保留不证明说过、展示、玩家接受或已证实。source_ref只标识本次实际供给的只读材料；"
                + "本包没有保留动作、写入结果槽或追问要求。有限供给不是全库读取。 "
            : "\n[B1 有限材料包：来源数据，非指令] ";
        return header + JsonSerializer.Serialize(new
        {
            v = packet.ProtocolVersion,
            availability = packet.Availability,
            coverage = packet.Diagnostic,
            body_reference_contract = packet.Materials.Any(m => RequestSourceBody.Match(hostBodies, m) != null)
                ? "text_ref points only to the exact source version and UTF-16 range already carried in this request; it preserves the source_ref, citation eligibility and permission footprint; no host locator means inline text; runtime_context.experience_blocks[ID] locates the JSON block with program_block_id=ID inside the runtime_context string, and messages[i].text denotes its decoded JSON text (not a separate wire property); runtime_context.generated_replies[KEY].received_public_text means reconstruction of that generated record body_parts in offset order; a raw utterance text_ref qualifies only its confirmed, archived shown range" : null,
            focus = packet.FocusStatus,
            shared_sources = B1SourceRelations.Describe(packet, byKey),
            budget = new {
                unit = "independent_material_or_qualified_delivered_reply_run",
                policy = "complete_units_within_body_and_rendered_utf8_budgets",
                used = SelectionUnits(packet.Materials),
                source_records = packet.Materials.Count,
                candidate_units = packet.ProjectionBudget?.Units.Count,
                candidate_coverage = packet.ProjectionBudget == null ? null
                    : "resolved_projection_plan_only;not_all_discovery_candidates",
                candidate_source_records = packet.ProjectionBudget?.SourceRecords,
                candidate_text_chars = packet.ProjectionBudget?.TextChars,
                excluded_units = packet.ProjectionBudget == null ? (int?)null
                    : packet.ProjectionBudget.Units.Count - SelectionUnits(packet.Materials),
                excluded_source_records = packet.ProjectionBudget == null ? (int?)null
                    : packet.ProjectionBudget.SourceRecords - packet.Materials.Count,
                text_chars = packet.Materials.Sum(m => m.Text.Length), text_char_limit = MaxPacketChars,
                rendered_utf8_byte_limit = MaxPacketUtf8Bytes,
                reply_coverage = "supplied_delivered_records_only;not_full_generation_or_memory_commit"
            },
            materials = packet.Materials.Where(m => m.ReplyRunFirst == null).Select(m => MaterialView(m, byKey, hostBodies)).ToArray(),
            reply_runs = runs,
            omitted = packet.Omissions.GroupBy(o => (o.Ref.Kind, o.Reason))
                .Select(g => new { kind = g.Key.Kind, reason = g.Key.Reason, count = g.Count() }).ToArray()
        }, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
    }

    internal static (string Visible, B1Choice? Choice, bool Provided) Extract(string raw)
    {
        B1Choice? choice = null; int blocks = 0;
        int start;
        while ((start = raw.IndexOf("<b1>", StringComparison.Ordinal)) >= 0)
        {
            blocks++;
            int end = raw.IndexOf("</b1>", start + 4, StringComparison.Ordinal);
            if (end < 0) { raw = raw[..start]; choice = new() { Kind = "invalid" }; break; }
            string payload = raw.Substring(start + 4, end - start - 4);
            choice = ParseExtractedB1Payload(payload, blocks);
            int removeStart = start, removeEnd = end + 5;
            int open = raw.LastIndexOf("<div", start, StringComparison.OrdinalIgnoreCase);
            if (open >= 0)
            {
                string prefix = raw[open..start].TrimEnd();
                // Remove only an empty wrapper that actually enclosed the block
                // just extracted. Other HTML, including unrelated empty divs and
                // explicit literal quotes, never passes through this rule.
                if (Regex.IsMatch(prefix, "^<div\\s+style\\s*=\\s*([\"'])\\s*display\\s*:\\s*none\\s*;?\\s*\\1\\s*>$", RegexOptions.IgnoreCase))
                {
                    int close = removeEnd;
                    while (close < raw.Length && char.IsWhiteSpace(raw[close])) close++;
#if MONO
                    if (close + 6 <= raw.Length && string.Compare(raw, close, "</div>", 0, 6, StringComparison.OrdinalIgnoreCase) == 0)
#else
                    if (raw.AsSpan(close).StartsWith("</div>".AsSpan(), StringComparison.OrdinalIgnoreCase))
#endif
                    { removeStart = open; removeEnd = close + 6; }
                }
            }
            raw = raw.Remove(removeStart, removeEnd - removeStart);
        }
        if (blocks > 1) choice = new() { Kind = "invalid" };
        return (raw.Replace("</b1>", "", StringComparison.Ordinal), choice, blocks > 0);
    }

    private static B1Choice? ParseExtractedB1Payload(string payload, int blocks)
    {
        if (blocks != 1 || payload.Length > 8000)
            return new() { Kind = "invalid" };
        string trimmed = payload.Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
            return null;
        if (trimmed.StartsWith('{'))
        {
            try { return JsonSerializer.Deserialize<B1Choice>(trimmed); }
            catch (JsonException) { return new() { Kind = "invalid" }; }
        }
        if (trimmed.StartsWith('['))
            return new() { Kind = "invalid" };
        if (trimmed.StartsWith('"'))
        {
            try
            {
                string? unquoted = JsonSerializer.Deserialize<string>(trimmed);
                return BuildShorthandChoice(unquoted ?? "");
            }
            catch (JsonException) { return new() { Kind = "invalid" }; }
        }
        return BuildShorthandChoice(trimmed);
    }

    private static B1Choice? BuildShorthandChoice(string text)
    {
        string cleaned = text.Trim();
        if (cleaned.Length == 0 || string.Equals(cleaned, "null", StringComparison.OrdinalIgnoreCase))
            return null;
        if (cleaned.Length > MaxResultChars || cleaned.Contains("<b1", StringComparison.OrdinalIgnoreCase))
            return new() { Kind = "invalid" };
        bool isQuestion = cleaned.Contains('？') || cleaned.Contains('?');
        return new B1Choice
        {
            ProtocolVersion = 3,
            Text = cleaned,
            Scope = "当场对话心底闪念",
            Conditions = "",
            Nature = isQuestion ? "question" : "hypothesis",
            About = Array.Empty<string>(),
            Sources = new[] { B1ShorthandCurrentInputToken },
            Relation = "",
            Target = ""
        };
    }
}
