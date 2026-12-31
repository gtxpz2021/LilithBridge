using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

// Only enum codes and counts leave this class. The call id, page identity and
// digest live no longer than their request. No added payload or receipt fields.
internal sealed partial class DialogueRequest
{
    private sealed record ReadMark(string Digest, string Kind, string State, int Units, string? Page);
    private Dictionary<string, ReadMark>? _visitReads;
    private HashSet<string>? _visitDispatched;

    internal void MarkVisitRead(string call, ReviewToolArgs? args, ReviewToolOutcome result)
    {
        try
        {
            var packet = result.LogicalMessage;
            string kind = args?.ReplyPlace != null ? "pair"
                : args?.SourceRefs.Contains("my_replies") == true ? "answers"
                : args?.SourceRefs.Contains("my_trail") == true || result.OpenedTrail != null ? "trail"
                : args?.SourceRefs.Contains("previous_session") == true ? "previous"
                : args?.Mode switch {
                    "thought" => "thought", "discover" or "message" => "archive",
                    "read" => "read", "reconsider" => "reconsider", _ => "other"
                };
            using var doc = JsonDocument.Parse(result.Json);
            var root = doc.RootElement;
            string state = root.TryGetProperty("status",out var status) ? status.GetString() switch {
                "not_found" => "miss", "unavailable" => "unavailable", "not_executed" => "skipped",
                "limit_reached" => "limit", "already_supplied" => "pointer", "invalid_arguments" => "invalid",
                "body_omitted" => "omitted", "truncated" => "partial", "ok" => "ok", "candidate_page" => "directory", _ => "other"
            } : "other";
            int units = -1;
            string? page = null;
            if (result.InspectionBodiesOmitted || state == "omitted") { state = "omitted"; units = 0; }
            else if (state == "pointer" || result.IsControlReceipt) units = 0;
            else if (packet != null && result.Json == packet.Json)
            {
                units = packet.Pages.Count(p => p.BodyIncluded);
                if (units < packet.Pages.Count) state = units == 0 ? "omitted" : "partial";
                if (kind == "pair" && units > 0 && state == "ok" && packet.Pages.All(p => p.Text == p.Unit.Text))
                    page = MemoryStore.B1Hash(string.Join("\n", packet.Pages.Select(p => p.Unit.Key+"|"+p.Unit.VersionFingerprint)));
            }
            else if (root.TryGetProperty("records",out var rows) && rows.ValueKind == JsonValueKind.Array)
            {
                units = rows.GetArrayLength();
                if (units == 0 && state == "ok") state = "empty";
            }
            var mark = new ReadMark(MemoryStore.B1Hash(result.Json),kind,state,units,page);
            (_visitReads ??= new(StringComparer.Ordinal))[call] = mark;
            VisitDiagnostics.Emit("review","result_"+kind+"_"+state,Id,units);
        }
        catch (Exception) { /* An unknown result cannot veto its delivery. */ }
    }

    // Actual main HTTP dispatch. Only the bound, uniquely retained carrier
    // can attest to automatic material. User-typed labels have no standing.
    internal void ObserveVisitWire(string wire, AnswerConditions? conditions)
    {
        try
        {
            if (VisibleArchiveCarrier == null && _visitReads == null && conditions == null) return;
            using var document = JsonDocument.Parse(wire);
            if (!document.RootElement.TryGetProperty("messages",out var messages)
                || messages.ValueKind != JsonValueKind.Array) return;
            var carrier = VisibleArchiveCarrier;
            var verified = 0;
            var pages = new HashSet<string>(StringComparer.Ordinal);
            var calls = new HashSet<string>(StringComparer.Ordinal);
            foreach (var message in messages.EnumerateArray())
            {
                if (!message.TryGetProperty("role",out var role) || !message.TryGetProperty("content",out var body)
                    || body.ValueKind != JsonValueKind.String) continue;
                if (role.ValueEquals("user") && carrier is { Material.Length: > 0 }
                    && (body.ValueEquals(carrier.Material) || body.GetString()!.StartsWith(
                        carrier.Material + "\n[archive_search] ",StringComparison.Ordinal))) verified++;
                if (!role.ValueEquals("tool") || _visitReads == null ||
                    !message.TryGetProperty("tool_call_id",out var field) || field.GetString() is not {} id ||
                    !_visitReads.TryGetValue(id,out var mark) || calls.Contains(id)) continue;
                if (MemoryStore.B1Hash(body.GetString()!) != mark.Digest)
                {
                    VisitDiagnostics.Emit("review","wire_changed",Id);
                    continue;
                }
                calls.Add(id);
                bool repeat = mark.Page != null && !pages.Add(mark.Page);
                if (!(_visitDispatched ??= new(StringComparer.Ordinal)).Add(id)) continue;
                VisitDiagnostics.Emit("review","wire_"+mark.Kind+"_"+(repeat ? "same_page" : mark.State),
                    Id,offered:mark.Units);
            }
            if (carrier != null && verified == 1)
            {
                ExperienceBodyView[] views;
                lock (_b1Ownership) views = PresentViews(carrier.Material).ToArray();
                int total = 0;
                foreach (var view in views)
                {
                    string? source = view.ProgramBlockId switch {
                        "lexical" => "lexical", "semantic" => "semantic", "revision" => "revision", _ => null
                    };
                    if (source == null) continue;
                    total += view.Units.Count;
                    int direct = view.Units.Count(u => u.Members.Any(t => view.DirectEventIds.Contains(t.EventId)));
                    VisitDiagnostics.Emit("review","auto_"+source,Id,count:direct,offered:view.Units.Count);
                }
                VisitDiagnostics.Emit("review","wire_recall",Id,count:calls.Count,offered:total);
            }
            else VisitDiagnostics.Emit("review","wire_recall_unknown",Id,count:calls.Count);
            if (conditions?.Thoughts is { Length: > 0 } notes)
                VisitDiagnostics.Emit("review","wire_b1_complete",Id,offered:notes.Length);
        }
        catch (Exception) { /* Optional observation, no model-facing failures. */ }
    }
}