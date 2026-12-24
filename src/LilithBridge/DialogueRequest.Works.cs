using System;
using System.Collections.Generic;
using System.Linq;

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
            .Select(p => new { id=p.Id, at=p.Reply.Timestamp, delivered=p.File.Name }).ToArray();
    }
}
