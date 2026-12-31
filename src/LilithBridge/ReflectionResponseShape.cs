using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

// Only the rejection bit survives in the existing pending response. No raw
// failed field, bogus reference, substitute text or writable proposal.
[Flags]
internal enum RejectedReflectionPart { None = 0, Note = 1, Lesson = 2, Reading = 4 }

internal static class ReflectionResponseShape
{
    private static readonly HashSet<string> KnownFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "note", "lesson", "relationship", "reflection", "thought", "memories", "defer_ordinary",
        "text", "revises", "settles", "settle_reason", "source_event_ids", "source_day_ids", "source_note_ids"
    };

    // A single flat note is unambiguous only in a closed envelope. Never
    // relocate evidence across proposals, into an existing object, or past
    // another field (including a mutation, refusal or an unknown spelling).
    private static JsonElement? SingleFlatNote(JsonElement root)
    {
        if (!root.TryGetProperty("note", out var note) || note.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(note.GetString())
            || !root.TryGetProperty("source_event_ids", out var ids)
            || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in root.EnumerateObject())
        {
            if (!seen.Add(p.Name)) return null;
            if (p.Name is "note" or "source_event_ids") continue;
            if (p.Name is not ("lesson" or "relationship") || p.Value.ValueKind != JsonValueKind.Null)
                return null;
        }
        // Preserve token types for Check, pending and normal citation validation.
        return JsonSerializer.SerializeToElement(new { note = new { text = note, source_event_ids = ids } });
    }

    // Keep the envelope atomic. In particular, never select the last of two
    // answers or attach floating evidence to a plausible-looking sibling.
    internal static string? Read(JsonElement root, ReflectionResult result)
    {
        if (SingleFlatNote(root) is JsonElement wrapped)
        {
            root = wrapped;
            VisitDiagnostics.Emit("ordinary", "note_flat_envelope");
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in root.EnumerateObject())
        {
            if (!seen.Add(p.Name)) return "schema_duplicate_field";
            if (p.Name == "defer_ordinary")
            {
                if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return "schema_type_error";
                result.DeferOrdinary = p.Value.GetBoolean();
            }
            else if (p.Name is not ("note" or "lesson" or "relationship" or "reflection" or "thought" or "memories")
                && (KnownFields.Contains(p.Name) || p.Name.Equals("refusal", StringComparison.OrdinalIgnoreCase)))
                return "schema_unknown_field";
        }

        string? failure = null;
        bool uncertainBasis = false;
        void Part(string name, RejectedReflectionPart part)
        {
            if (!root.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null) return;
            bool single = item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 1;
            if (single) item = item[0];
            string? cause = item.ValueKind == JsonValueKind.Object ? Check(item, name) : "schema_type_error";
            if (cause != null)
            {
                failure ??= cause;
                result.Rejected |= part;
                VisitDiagnostics.Emit("ordinary",name + "_" + cause);
                if (part == RejectedReflectionPart.Note)
                    uncertainBasis = item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Any(p =>
                        p.Name switch {
                            "text" or "source_event_ids" or "source_day_ids" or "settle_reason" => false,
                            "revises" or "settles" => p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() != "",
                            _ => true
                        });
                return;
            }
            // Both downstream products can name the OLD short id to mean
            // the same-pass NEW version. A malformed change cannot safely
            // be read as permission to cite the old version instead.
            if (uncertainBasis)
            {
                VisitDiagnostics.Emit("ordinary",name + "_basis_unclear");
                result.Rejected |= part;
                return;
            }
            if (single) VisitDiagnostics.Emit("ordinary",name+"_single_object");
            string Value(string key) => item.TryGetProperty(key,out var v) ? v.GetString() ?? "" : "";
            string[] Ids(string key)
            {
                if (!item.TryGetProperty(key,out var refs)) return Array.Empty<string>();
                if (refs.ValueKind == JsonValueKind.Array) return refs.EnumerateArray().Select(id => id.GetString()!).ToArray();
                VisitDiagnostics.Emit("ordinary",name+"_single_ref");
                return new[] { refs.GetString()! };
            }
            string text = MemoryStore.Clean(Value("text")), revises = Value("revises");
            if (part == RejectedReflectionPart.Note)
                result.Note = new() { Text = text, Revises = revises, SourceEventIds = Ids("source_event_ids"),
                    SourceDayIds = Ids("source_day_ids"), Settles = Value("settles"), SettleReason = MemoryStore.Clean(Value("settle_reason")) };
            else if (part == RejectedReflectionPart.Lesson)
                result.Lesson = new() { Text = text, Revises = revises, SourceNoteIds = Ids("source_note_ids"),
                    Settles = Value("settles"), SettleReason = MemoryStore.Clean(Value("settle_reason")) };
            else result.Relationship = new() { Text = text, Revises = revises, SourceNoteIds = Ids("source_note_ids") };
        }
        Part("note",RejectedReflectionPart.Note);
        Part("lesson",RejectedReflectionPart.Lesson);
        Part("relationship",RejectedReflectionPart.Reading);
        // A broken reply with no surviving proposal is never an abstention.
        return result.Note == null && result.Lesson == null && result.Relationship == null ? failure : null;
    }

    private static string? Check(JsonElement proposal, string kind)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in proposal.EnumerateObject())
        {
            if (!seen.Add(p.Name)) return "schema_duplicate_field";
            bool scalar = p.Name is "text" or "revises"
                || (kind is "note" or "lesson" && p.Name is ("settles" or "settle_reason"));
            bool ids = kind == "note" ? p.Name is "source_event_ids" or "source_day_ids" : p.Name == "source_note_ids";
            if (scalar)
            {
                if (p.Value.ValueKind != JsonValueKind.String) return "schema_type_error";
            }
            else if (ids)
            {
                if (ReflectionInput.SingleReference(p.Value)) continue;
                if (p.Value.ValueKind != JsonValueKind.Array || p.Value.EnumerateArray().Any(id =>
                    id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())))
                    return "schema_type_error";
            }
            // Within a proposed mutation an unrecognised field may be
            // another target or citation. Never discard it and write the rest.
            else return "schema_unknown_field";
        }
        return null;
    }
}
