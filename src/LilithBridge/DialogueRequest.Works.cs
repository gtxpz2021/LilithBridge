using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    // The workbench has already made a verifiable delivery. A silent draft,
    // a run, a private shelf item or a promise in the text is not a delivery.
    private readonly List<DeliveryReference> _given = new();
    internal void WitnessDelivery(string name, string digest, CellCall call)
    {
        var file = new DeliveryReference(name,digest)
        {
            KeptFrom = call.Action == "keep" && call.Output == name && call.SaveAs.Length == 0 && !call.Listen
                && IsPrint(call.ResultRef) ? call.ResultRef : null
        };
        if (!_given.Contains(file)) _given.Add(file);
    }
    internal DeliveryReference[]? GivenWithReply() => _given.Count == 0 ? null : _given.TakeLast(6).ToArray();

    // Join the work to the particular reply actually displayed. Opaque
    // handles can only be resolved while that part of the conversation
    // is in hand. No directory lookup at prompt construction.
    private sealed record Given(string Id, MemoryTurn Reply, DeliveryReference File, ReviewToolOutcome? Reading);
    private readonly Dictionary<DeliveryReference, string> _givenKeys = new();
    private readonly Dictionary<string, Given> _baseWorks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Given> _rereadDeliveries = new(StringComparer.Ordinal);

    private void RememberWorks(IEnumerable<MemoryTurn> turns, ReviewToolOutcome? reading)
    {
        if (reading == null) _baseWorks.Clear();
        var shown = turns.Where(t => t is { Role: "assistant", Origin: "model", Kind: "chat", DeliveryState: "delivered",
                DeliveredWorks.Length: > 0, EventId.Length: > 0 })
            .SelectMany(t => t.DeliveredWorks!.Where(f => f is { Name.Length: > 0 and <= 80, Digest.Length: 64,
                Point: null, Selection: null }).Select(f => (Reply:t, File:f)))
            .GroupBy(p => p.File).Select(g => g.Last()).OrderBy(p => p.Reply.Timestamp).TakeLast(6);
        foreach (var p in shown)
        {
            if (!_givenKeys.TryGetValue(p.File, out string id))
                _givenKeys.Add(p.File, id = "#made" + (_givenKeys.Count + 1));
            var set = reading == null ? _baseWorks : _rereadDeliveries;
            set[id] = new Given(id,p.Reply.Copy(),p.File,reading);
        }
    }

    private bool HasGivenKey(string key) => _baseWorks.ContainsKey(key) || _rereadDeliveries.ContainsKey(key);

    private IEnumerable<Given> RecentWorks() => _baseWorks.Values.Concat(_rereadDeliveries.Values)
        .GroupBy(g => g.Id).Select(g => g.First()).OrderBy(g => g.Reply.Timestamp).TakeLast(6);

    private static bool IsPrint(string? key) => key is { Length: >= 3 and <= 7 }
        && key.StartsWith("#r",StringComparison.Ordinal) && key.Skip(2).All(ch=>ch is >= '0' and <= '9');

    // Local templates learn the shape of recent exchanges from their
    // assistant slots. Include the previously observed handover before
    // its spoken reply. This describes a past action. It is never parsed
    // as a pending call, and its temporary result id has no authority here.
    internal object SpokenWithWork(string words, IEnumerable<MemoryTurn> records)
    {
        var handovers = _baseWorks.Count == 0 || !RequestConfig.IsLocal || !CanResolvePoints ? Array.Empty<string>()
            : _baseWorks.Values.Where(p=>IsPrint(p.File.KeptFrom)
            && CellFiles.IsLabel(p.File.Name) && ReviewStore!.IsMentionTextAllowed(p.File.Name)
            && records.Any(t=>t.EventId == p.Reply.EventId && t.DeliveredWorks?.Contains(p.File) == true))
            .OrderBy(p=>p.Reply.Timestamp).Select(p=>p.Id).ToArray();
        // Keep the same one spoken slot until after source validation.
        if (handovers.Length == 0) return new { role = "assistant", content = words };
        return new { role = "assistant", content = words, handovers };
    }

    internal IEnumerable<object> LocalHandovers(string key)
    {
        if (!RequestConfig.IsLocal || !CanResolvePoints || !_baseWorks.TryGetValue(key,out var item)
            || !IsPrint(item.File.KeptFrom) || !CellFiles.IsLabel(item.File.Name)
            || !ReviewStore!.IsMentionTextAllowed(item.File.Name)) yield break;
        string id = "past_" + item.Id.Substring(1);
        string arguments = ReviewContext.Serialize(new { action = "keep", result_ref = item.File.KeptFrom, output = item.File.Name });
        object operation = new { id, type = "function", function = new { name = LilithCode.Name, arguments } };
        yield return new { role = "assistant", content = "", tool_calls = new[] { operation } };
        yield return new { role = "tool", tool_call_id = id,
            content = "当时已交出 " + item.File.Name + "。现在可用 " + item.Id + " 找原作。" };
    }

    internal string WorksInHand()
    {
        if (!CanResolvePoints || (_baseWorks.Count == 0 && _rereadDeliveries.Count == 0)) return "";
        string[] ids = RecentWorks().Select(p => p.Id).ToArray();
        return string.Join("、",ids)+" 是你在这几段对话里交出去的成品，按时间先后。read 能看原件，也可放进 inputs。";
    }

    private bool MayRead(Given item) => item.Reading == null
        || ReviewSupplyPermitted() && item.Reading.SourceSnapshot?.IsPermitted() == true;

    internal CellInput? GivenFile(string key)
    {
        if (!CanResolvePoints || (!_baseWorks.TryGetValue(key,out var item) && !_rereadDeliveries.TryGetValue(key,out item))
            || !MayRead(item) || ReviewStore!.RevalidateRequestHistory(new[] { item.Reply }).Count != 1) return null;
        return item.File.Resolve(ReviewStore);
    }

    internal object? WorksIndex()
    {
        if (!CanResolvePoints || (_baseWorks.Count == 0 && _rereadDeliveries.Count == 0)) return null;
        var recent = RecentWorks().Where(MayRead).ToArray();
        var permitted = ReviewStore!.RevalidateRequestHistory(recent.Select(p => p.Reply).ToArray());
        return recent.Where(p => permitted.Contains(p.Reply) && ReviewStore.IsMentionTextAllowed(p.File.Name))
            .Select(p => DeliveredWithReply(p) is {} link
                ? (object)new { id=p.Id, at=p.Reply.Timestamp, delivered=p.File.Name, delivered_with_reply=link }
                : new { id=p.Id, at=p.Reply.Timestamp, delivered=p.File.Name }).ToArray();
    }

    // List only. Point into a receipt already offered as a workbench input.
    // Several files can accompany one reply. No sentence-to-file attribution.
    private object? DeliveredWithReply(Given item)
    {
        if (!_rereadDeliveries.TryGetValue(item.Id, out var opened)
            || opened.Reading is not { SourceSnapshot: {} source } read
            || !ChatHistorySnapshots.Contains(source) || !ReviewSuppliedText.Contains(read.Json)
            || (item.Reading == null && !MayRead(opened)) // recent history can win the id
            || MemoryStore.SemanticTextHash(read.Json) != read.ReadDataVersion) return null;

        var full = read.ExperienceTraversal?.Returned
            .Where(r => r.Start == 0 && r.End == r.Node.Body.Length && r.Node.Unit != null)
            .Select(r => r.Node.Unit!)
            ?? read.LogicalMessage?.Pages
                .Where(p => p.BodyIncluded && p.Offset == 0 && p.NextOffset == null && p.Text == p.Unit.Text)
                .Select(p => p.Unit);
        var matches = full?.Where(u => u.IsMessage && u.SessionId == item.Reply.SessionId
            && u.SourceSpans.Any(s => s.EventId == item.Reply.EventId && s.Chars > 0)
            && CanLocateVisibleArchiveUnit(u) && u.Members.Any(t => t.EventId == item.Reply.EventId
                && t.DeliveredWorks?.Contains(item.File) == true
                && LogicalDialogueCatalog.RawFingerprint(t) == LogicalDialogueCatalog.RawFingerprint(item.Reply)))
            .Take(2).ToArray();
        if (matches is not { Length: 1 }) return null;
        var unit = matches[0];
        var keys = _readings.Where(pair => ReferenceEquals(pair.Value.Proof, read));
        if (read.LogicalMessage?.ExchangeReply?.Unit == unit)
            return keys.FirstOrDefault(pair => pair.Value.Answer == unit.Text).Key is {} answer
                ? new { reading = answer } : null;

        // The receipt can include links, omitted bodies or a private page.
        // Locate the actual complete row, never an ordinal in the catalog.
        string field = read.ExperienceTraversal == null ? "messages" : "entries";
        string id = read.ExperienceTraversal == null ? "message_ref" : "reference";
        string? key = keys.FirstOrDefault(pair => pair.Value.Answer == null).Key;
        if (key == null) return null;
        using var doc = JsonDocument.Parse(read.Json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty(field, out var rows)
            || rows.ValueKind != JsonValueKind.Array) return null;
        for (int i = 0; i < rows.GetArrayLength(); i++)
        {
            var row = rows[i];
            if (row.ValueKind == JsonValueKind.Object
                && row.TryGetProperty(id, out var name) && name.ValueKind == JsonValueKind.String && name.ValueEquals(unit.Key)
                && row.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String && text.ValueEquals(unit.Text))
                return new { reading = key, row = $"{field}[{i}]" };
        }
        return null;
    }
}
