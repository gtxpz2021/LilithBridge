using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LilithBridge;

// One automatic, complete, single-player utterance. The key alone never
// authorizes a read. No prompt, dynamic UI alias, draft or quote is persisted.
internal sealed record SuppliedLine(string Event, string Version,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CopyId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LabelDay = null)
{
    internal const string Note = "按措辞相近选出。这是程序自动附的材料，无法据此判断你是否另行翻查或采用。";
    internal static bool DirectCopy(MemoryTurn t) =>
        t.Origin == "authority_mapping" && t.Kind == "autonomous" && t.EventId.Length > 0
        && t.Validity == "user_reported" && t.Revision == 1 && t.Evidence == t.Text
        && t.NaturalMemoryReadContext.Length == 0 && t.SourceEventIds is { Length: 1 }
        && t.SourceEventIds[0] == t.SourceEventId && t.SourceEventId.Length > 0 && t.Timestamp != default;
    internal static bool Player(LogicalDialogueUnit u) =>
        u.Role == "user" && u.Origin == "user" && u.Members.Count == 1
        && u.Members[0] is { Kind: "chat", DeliveryState: "received", Validity: "confirmed" }
        && u.Text.Length is > 0 and <= 500 && u.Members[0].Text == u.Text
        && DialogueRequest.CanLocateVisibleArchiveUnit(u);
}

internal sealed partial class DialogueRequest
{
    private readonly List<ExperienceBodyView> _mappedBlocks = new();
    private (string Digest, SuppliedLine[] Lines)? _sentOldWords;

    private void BindMappedCopies(ExperienceBodyView view)
    {
        lock (_b1Ownership)
            if (!_disposed && view.Block.Length > 0 && !_mappedBlocks.Any(v => v.Block == view.Block
                && v.MappedCopies!.Select(t => t.EventId).SequenceEqual(view.MappedCopies!.Select(t => t.EventId))))
                _mappedBlocks.Add(view);
    }

    internal void ClearEarlierWords() { _sentOldWords = null; _answerCarrier = null; }
    private SuppliedLine[]? SentEarlierWords(string wire) =>
        _sentOldWords is { } sent && sent.Digest == MemoryStore.SemanticTextHash(wire) ? sent.Lines : null;

    // Called only for the renderer-owned carrier in the final chosen array.
    // The wire must still be identical at the actual answer-producing send.
    internal void StageEarlierWords(VisibleArchiveCarrier carrier, VisibleArchiveEntry[] entries, string adapted)
    {
        _answerCarrier = carrier;
        if (!VisibleArchiveAllowed || !CanInspectInterventions || !CanReadOwnReplies || IsAutonomousImpulse
            || !ReferenceEquals(VisibleArchiveCarrier,carrier) || carrier.Images is { Count: > 0 }
            || carrier.Material.Length == 0 || RequestConfig.IsOpenAI || RequestConfig.IsLocal) return;
        lock (_b1Ownership)
            if (entries.Length == 0 && _mappedBlocks.Count == 0) return;
        using var parsed = JsonDocument.Parse(adapted);
        if (!parsed.RootElement.TryGetProperty("messages", out var messages)
            || messages.ValueKind != JsonValueKind.Array
            || messages.EnumerateArray().Count(m =>
                m.ValueKind == JsonValueKind.Object && m.TryGetProperty("role",out var role) && role.ValueEquals("user")
                && m.TryGetProperty("content",out var body) && body.ValueKind == JsonValueKind.String
                && (body.ValueEquals(carrier.Material) || body.GetString()!.StartsWith(
                    carrier.Material + "\n[archive_search] ", StringComparison.Ordinal))) != 1) return;
        var result = new List<SuppliedLine>();
        void Add(LogicalDialogueUnit u, MemoryTurn? copy = null)
        {
            if (!SuppliedLine.Player(u) || u.AnchorEventId == UserEventId || result.Count >= 32
                || result.Any(x => x.Event == u.AnchorEventId)) return;
            result.Add(new(u.AnchorEventId, u.VersionFingerprint, copy?.EventId,
                copy?.Timestamp.LocalDateTime.ToString("yyyy-MM-dd")));
        }
        MemoryTurn[] mapped;
        lock (_b1Ownership)
        {
            var blocks = _mappedBlocks.Where(x => carrier.Material.Contains(x.Block, StringComparison.Ordinal)
                && x.Block.Length > 0 && carrier.Material.IndexOf(x.Block,StringComparison.Ordinal)
                == carrier.Material.LastIndexOf(x.Block,StringComparison.Ordinal)
                && _recallBase.Contains(x.Block, StringComparison.Ordinal)).ToArray();
            mapped = blocks.Length == 1 ? blocks[0].MappedCopies! : Array.Empty<MemoryTurn>();
            var verified = PresentViews(_recallBase).Where(v => v.ProgramBlockId is "lexical" or "semantic" or "revision")
                .SelectMany(v => v.Units).ToArray();
            foreach (var e in entries)
                if (verified.Any(u => u.Key == e.Pointer.Unit.Key && u.VersionFingerprint == e.Pointer.Unit.VersionFingerprint))
                    Add(e.Pointer.Unit);
        }
        if (mapped.Length > 0)
            foreach (var row in ReviewStore!.MappedPlayerWords(mapped, ReviewCurrentText, RequestConfig))
                Add(row.Unit, row.Copy);
        if (result.Count > 0) _sentOldWords = (MemoryStore.SemanticTextHash(adapted),result.ToArray());
    }
}

internal sealed partial class MemoryStore
{
    private bool CopyStillReadable(SuppliedLine line, LogicalDialogueUnit u)
    {
        if (line.CopyId == null) return line.LabelDay == null;
        var matches = _autonomous.Where(t => t.EventId == line.CopyId).Take(2).ToArray();
        return matches.Length == 1 && matches[0] is {} copy && SuppliedLine.DirectCopy(copy)
            && copy.SourceEventId == u.AnchorEventId && copy.Text == u.Text
            && copy.Timestamp.LocalDateTime.ToString("yyyy-MM-dd") == line.LabelDay
            && IsActiveLifecycle(copy) && IsDerivedMemoryVisible(copy) && NaturalMemoryContext(copy).Length == 0;
    }

    private bool OldWordsCurrent(SuppliedLine line, LogicalDialogueUnit u) =>
        u.VersionFingerprint == line.Version && u.AnchorEventId == line.Event && SuppliedLine.Player(u)
            && CopyStillReadable(line,u) && NaturalMemoryContext(u.Members[0]).Length == 0
            && IsRequestHistoryRecordAllowed(u.Members[0],SuppressedExperienceIds()) && !IsLocalManagementInput(u.Members[0]);

    internal (LogicalDialogueUnit Unit, MemoryTurn Copy)[] MappedPlayerWords(MemoryTurn[] copies, string query, BridgeConfig cfg)
    {
        lock (_experienceLock)
        {
            if (!LogicalMessageReadAllowed(query,cfg,true)) return Array.Empty<(LogicalDialogueUnit,MemoryTurn)>();
            using var mention = BeginMentionRequest(query,true);
            using var native = BeginNativeDialogueRequest(query,true,cfg);
            var catalog = CurrentLogicalMessageCatalog();
            var found = new List<(LogicalDialogueUnit,MemoryTurn)>();
            foreach (var copy in copies)
                if (catalog.FindByEvent(copy.SourceEventId) is {} u && SuppliedLine.Player(u)
                    && u.Text == copy.Text && u.AnchorEventId == copy.SourceEventId
                    && CopyStillReadable(new(u.AnchorEventId,u.VersionFingerprint,copy.EventId,
                        copy.Timestamp.LocalDateTime.ToString("yyyy-MM-dd")),u)) found.Add((u,copy));
            return found.ToArray();
        }
    }

    internal string OldWordsHint(IReadOnlyList<ProjectedHistoryTurn> sent, string query, BridgeConfig config,
        IReadOnlyList<RequestSourceBody> current, B1Packet? supplied)
    {
        var last = sent.LastOrDefault(t => t.Role == "assistant")?.Records.LastOrDefault();
        if (last?.OldWordsReceipt is not {} key || config.ReviewMaxRecords < 3
            || MemorySemantics.SkipAutomaticRecall(query) || MemorySemantics.IsLowInfoGreetingOrFiller(query)
            || !config.InterventionInquiryEnabled || !ExchangeReadAllowed(query,config,false)) return "";
        lock (_experienceLock)
        {
            using var mention = BeginMentionRequest(query,true);
            using var native = BeginNativeDialogueRequest(query,true,config);
            if (GetExactGeneratedReply(key,query,config) is not {} g) return "";
            var catalog = CurrentLogicalMessageCatalog();
            // A matching quote already present in full needs no extra nudge.
            // A copy dated differently still has a distinction worth checking.
            bool Here(LogicalDialogueUnit u, SuppliedLine line) =>
                (line.LabelDay == null || line.LabelDay == u.Timestamp.LocalDateTime.ToString("yyyy-MM-dd"))
                && (current.Any(b => b.Qualified && b.EventId == u.AnchorEventId && b.Text == u.Text)
                    || supplied?.Materials.Any(m => m.Ref.Kind == "utterance" && m.Ref.Version == u.AnchorEventId
                        && m.SuppliedRanges == null && m.Text == u.Text) == true);
            if (catalog.FindByEvent(last.EventId) is not {} answer
                || MatchReplyUnit(answer,new[]{g}) == null
                || !WordsBeforeAnswer(answer,g,catalog).Any(x => x.Score > 0 && !Here(x.Unit,x.Receipt))) return "";
            return "上次答话前程序附过措辞相近的旧话，my_replies 可对照。";
        }
    }

    // Ranking only. A shared stretch of wording does not establish use.
    // Two matching trigrams can straddle an insertion in a remembered phrase.
    private static int EchoStrength(string answer, string line)
    {
        if (line.Length < 5 || answer.Length < 5 || MemorySemantics.IsLowInfoGreetingOrFiller(line)) return 0;
        int run = 0, longest = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i=0; i+3<=line.Length; i++)
        {
            if (!char.IsLetterOrDigit(line[i]) || !char.IsLetterOrDigit(line[i+1]) || !char.IsLetterOrDigit(line[i+2]))
            { run = 0; continue; }
            string key = line.Substring(i,3);
            if (answer.IndexOf(key,StringComparison.OrdinalIgnoreCase) < 0) {run = 0; continue;}
            seen.Add(key);
            longest = Math.Max(longest,++run);
        }
        return longest >= 2 && seen.Count >= 3 ? seen.Count + longest : 0;
    }

    private IEnumerable<(LogicalDialogueUnit Unit,int Score,SuppliedLine Receipt)> WordsBeforeAnswer(
        LogicalDialogueUnit answer, GeneratedReplySnapshot? generation, LogicalDialogueCatalog catalog)
    {
        if (generation == null || generation.ReadMetadata.Conditions?.EarlierWords is not { Length: >0 and <=32 } lines
            || answer.Origin != "model" || answer.HasGaps || !answer.HeadKnown) yield break;
        foreach (var item in lines)
        {
            if (item == null || string.IsNullOrEmpty(item.Event) || item.Event == answer.SourceEventId
                || catalog.FindByEvent(item.Event) is not {} u || u.Timestamp >= answer.Timestamp
                || !OldWordsCurrent(item,u)) continue;
            yield return (u,EchoStrength(answer.Text,u.Text),item);
        }
    }
}
