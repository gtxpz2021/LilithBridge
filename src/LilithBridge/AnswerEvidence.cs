using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LilithBridge;

// Only the identity of a complete, visible utterance and the channels present
// in this answer-producing request. No tool argument, payload, alias or quote.
internal sealed record AnswerLine(string Event, string Version, int Via)
{
    internal const int Auto = 1, Previous = 2;
    internal static bool Eligible(LogicalDialogueUnit u) =>
        DialogueRequest.CanLocateVisibleArchiveUnit(u) && u.AnchorEventId.Length > 0
        && u.Text.Length <= 1200 && u.Members.All(t => t.Kind == "chat"
            && ((t.Role == "user" && t.Origin == "user" && t.DeliveryState == "received")
             || (t.Role == "assistant" && t.Origin == "model" && t.DeliveryState == "delivered"))
            && UtteranceAttribution.GestureKind(t) == null);
}

internal sealed partial class DialogueRequest
{
    private VisibleArchiveCarrier? _answerCarrier;
    private sealed record ConversationProof(string Call, string Digest, LogicalDialogueUnit[] Units);
    private List<ConversationProof>? _answerReads;

    private void StageAnswerReading(string callId, ReviewToolOutcome result)
    {
        if (IsAutonomousImpulse || !CanReadOwnReplies || result.SourceSnapshot == null
            || result.IsControlReceipt || result.InspectionBodiesOmitted || string.IsNullOrEmpty(callId)
            || result.LogicalMessage is not { PreviousSession:true, Status:"ok", ProgramRead:false } packet
            || packet.Pages.Any(p => !p.BodyIncluded || p.Offset != 0 || p.Text != p.Unit.Text)
            || packet.Json != result.Json || result.ReadDataVersion != MemoryStore.SemanticTextHash(result.Json)) return;
        var rows = packet.Pages.Select(p => p.Unit).Where(AnswerLine.Eligible).ToArray();
        if (rows.Length == 0) return;
        (_answerReads ??= new()).Add(new(callId, result.ReadDataVersion, rows));
    }

    private static string? AnswerText(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var s)
            && s.ValueKind == JsonValueKind.String ? s.GetString() : null;

    // A matching tool label in pasted text or a repeated call ID is not evidence.
    private static bool PresentRead(JsonElement messages, bool chat, ConversationProof read)
    {
        bool called = false, supplied = false;
        foreach (var m in messages.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object) continue;
            if (chat && AnswerText(m, "role") == "assistant" && m.TryGetProperty("tool_calls",out var calls)
                && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in calls.EnumerateArray())
                    if (AnswerText(c, "id") == read.Call)
                    {
                        if (called || !c.TryGetProperty("function", out var f)
                            || AnswerText(f,"name") != ReviewContext.ToolName) return false;
                        called = true;
                    }
            }
            if (!chat && AnswerText(m,"type") == "function_call" && AnswerText(m,"call_id") == read.Call)
            {
                if (called || AnswerText(m,"name") != ReviewContext.ToolName) return false;
                called = true;
            }
            if (AnswerText(m, chat ? "role" : "type") != (chat ? "tool" : "function_call_output")
                || AnswerText(m, chat ? "tool_call_id" : "call_id") != read.Call) continue;
            if (!called || supplied || AnswerText(m,chat ? "content" : "output") is not {} output
                || MemoryStore.SemanticTextHash(output) != read.Digest) return false;
            supplied = true;
        }
        return supplied;
    }

    private AnswerLine[]? SentAnswerLines(string wire)
    {
        if (IsAutonomousImpulse || !CanReadOwnReplies || !VisibleArchiveAllowed
            || (_answerCarrier == null && _answerReads == null)) return null;
        try
        {
            using var doc = JsonDocument.Parse(wire);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            bool chat = root.TryGetProperty("messages",out var messages);
            if (chat == root.TryGetProperty("input", out var input)) return null;
            if (!chat) messages = input;
            if (messages.ValueKind != JsonValueKind.Array) return null;
            var matches = new List<(LogicalDialogueUnit Unit,int Via)>();
            if (_answerReads != null)
                foreach (var read in _answerReads)
                    if (_answerReads.Count(r => r.Call == read.Call) == 1 && PresentRead(messages,chat,read))
                        matches.AddRange(read.Units.Select(u => (u,AnswerLine.Previous)));
            if (_answerCarrier is { Material.Length:>0 } carrier
                && ReferenceEquals(VisibleArchiveCarrier,carrier) && carrier.Images is not { Count:>0 }
                && messages.EnumerateArray().Count(m => AnswerText(m,"role") == "user"
                    && AnswerText(m,"content") is {} body && (body == carrier.Material
                    || body.StartsWith(carrier.Material + "\n[archive_search] ",StringComparison.Ordinal))) == 1)
            {
                string rendered = carrier.Material;
                if (!rendered.EndsWith(Environment.NewLine,StringComparison.Ordinal)) rendered += Environment.NewLine;
                lock (_b1Ownership)
                {
                    var bodies = ContextSourceBodiesFor(rendered);
                    foreach (var view in PresentViews(_recallBase).Intersect(PresentViews(rendered))
                        .Where(v => v.ProgramBlockId is "lexical" or "semantic" or "revision"))
                    foreach (var unit in view.Units)
                        if (unit.AnchorEventId != UserEventId && AnswerLine.Eligible(unit)
                            && VisibleArchiveSource(view,unit,bodies) != null)
                            matches.Add((unit,AnswerLine.Auto));
                }
            }
            var lines = matches.GroupBy(x => x.Unit.AnchorEventId,StringComparer.Ordinal)
                .Where(g => g.All(x => x.Unit.VersionFingerprint == g.First().Unit.VersionFingerprint))
                .OrderByDescending(g => g.First().Unit.Timestamp).Take(24)
                .Select(g => new AnswerLine(g.Key,g.First().Unit.VersionFingerprint,g.Aggregate(0,(m,t) => m|t.Via)))
                .ToArray();
            return lines.Length == 0 ? null : lines;
        }
        catch (Exception) { return null; } // Observation must not prevent a send.
    }
}

internal sealed record AnswerSource(int Index, AnswerLine Line)
{
    internal static void Render(JsonObject row, LogicalMessageReadPacket packet, AnswerSource[] sources)
    {
        row["答前原话核对"] = JsonSerializer.SerializeToNode(new {
            范围 = "仅列随生成这句答话的请求发出的部分原话。未列出不表示缺失。无法证明你留意或采用了它。要定位别句，可再查同一答话，在 question 中用引号标出旧话原字。",
            原话 = sources.Select(s => {
                var page = packet.Pages[s.Index];
                return new {
                    时间 = page.Unit.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    说话人 = UtteranceAttribution.ArchiveSpeaker(page.Unit), 内容 = page.Text,
                    转述 = UtteranceAttribution.Reported(page.Unit.Role,page.Text),
                    随请求附入 = s.Line.Via == 3 ? "程序自动附上，且你翻上次交谈时也返回了这句"
                        : s.Line.Via == AnswerLine.Auto ? "程序自动附上" : "你翻上次交谈时返回的原话"
                };
            })
        },ReviewContext.Json);
    }
}

internal sealed partial class MemoryStore
{
    private bool CurrentAnswerLine(AnswerLine line, LogicalDialogueUnit u, LogicalDialogueUnit answer,
        HashSet<string> denied) => line.Via is 1 or 2 or 3 && line.Event == u.AnchorEventId
        && line.Version == u.VersionFingerprint && line.Event != answer.SourceEventId && u.Timestamp < answer.Timestamp
        && AnswerLine.Eligible(u) && u.Members.All(m => !IsLocalManagementInput(m)
            && NaturalMemoryContext(m).Length == 0 && IsRequestHistoryRecordAllowed(m,denied)
            && IsMentionAllowed(m) && IsNativeSupplyAllowed(m));

    // A lookup of one particular answer may use spare logical-message slots.
    // Keep adjacent replies, existing links and thought pages intact.
    private void AttachAnswerSources(string question, List<LogicalDialogueUnit> pairs, List<ReplySetting> settings,
        IReadOnlyList<GeneratedReplySnapshot> generated, LogicalDialogueCatalog catalog, int budget)
    {
        if (settings.Count != 1 || settings[0].Key == null || pairs.Count < 2) return;
        int room = Math.Min(2,budget-pairs.Count-(settings[0].Thoughts?.Length ?? 0));
        if (room < 1 || MatchReplyUnit(pairs[1],generated)?.ReadMetadata.Conditions?.AnswerLines
            is not { Length: >0 and <=24 } lines) return;
        var denied = SuppressedExperienceIds();
        var quotes = UtteranceAttribution.LiteralQuotes(question);
        var candidates = new List<(LogicalDialogueUnit Unit, AnswerLine Line)>();
        foreach (var line in lines)
            if (line != null && !string.IsNullOrEmpty(line.Event)
                && catalog.FindByEvent(line.Event) is {} u && !pairs.Any(x => x.Key == u.Key)
                && CurrentAnswerLine(line,u,pairs[1],denied))
                candidates.Add((u,line));
        var add = new List<AnswerSource>();
        foreach (var x in candidates.OrderByDescending(c => UtteranceAttribution.QuoteMatch(c.Unit.Text,quotes))
            .ThenByDescending(c => c.Line.Via == 3).ThenByDescending(c => c.Line.Via == AnswerLine.Previous)
            .ThenByDescending(c => c.Unit.Timestamp).DistinctBy(c => c.Unit.Key).Take(room))
        {
            add.Add(new(pairs.Count,x.Line));
            pairs.Add(x.Unit);
        }
        if (add.Count > 0) settings[0] = settings[0] with { AnswerSources = add.ToArray() };
    }

    private bool AnswerSourcesCurrent(IReadOnlyList<ReplySetting> settings, LogicalMessageReadPacket packet,
        string query, BridgeConfig config)
    {
        if (!settings.Any(s => s.AnswerSources != null)) return true;
        if (packet.ProgramRead || settings.Count != 1 || packet.Pages.Count < 3 || !config.PreviousSessionOnDemandEnabled
            || settings[0] is not { Key:{} key, AnswerSources:{ Length:>0 and <=2 } sources } row
            || GetExactGeneratedReply(key,query,config) is not {} snap || snap.VersionFingerprint != row.Version
            || snap.ReadMetadata.Conditions?.AnswerLines is not { Length:>0 and <=24 } lines) return false;
        var denied = SuppressedExperienceIds();
        return sources.All(s => s.Index >= 2 && s.Index < packet.Pages.Count && lines.Contains(s.Line)
            && CurrentAnswerLine(s.Line,packet.Pages[s.Index].Unit,packet.Pages[1].Unit,denied));
    }
}

