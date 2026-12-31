using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Runtime only. No authority to read a note. Selection resolves current
    // versions and permissions from the ordinary store every time.
    private readonly List<string> _recentReflectionIds = new();

    // Under _experienceLock, strictly after the journal write succeeded.
    private void TrackRecentReflection(ReflectionRequestSnapshot request, MemoryTurn? note, MemoryTurn? settled)
    {
        if (settled != null) _recentReflectionIds.Remove(settled.EventId);
        if (note == null) return;
        if (note.SourceEventId.Length > 0) _recentReflectionIds.Remove(note.SourceEventId);
        // A recovered work also saves with today's SessionId. Its original
        // capture must have been made by this instance, before serialization.
        if (request.CapturedInSession == _sessionId && note.SessionId == _sessionId)
            _recentReflectionIds.Insert(0, note.EventId);
    }

    internal string[] RecentReflectionIds()
    {
        lock (_experienceLock)
            return _recentReflectionIds.Count == 0 ? Array.Empty<string>() : _recentReflectionIds.ToArray();
    }

    internal void CompleteRecentReflections(DialogueRequest owner)
    {
        if (owner.AcceptedRecentReflections is not { Count: > 0 } accepted) return;
        lock (_experienceLock)
        {
            if (owner.IsCancelled || !ReferenceEquals(owner.ReviewStore, this)) return;
            _recentReflectionIds.RemoveAll(accepted.Contains);
        }
    }
}

internal sealed partial class DialogueRequest
{
    // Only per-attempt identities from successful transmissions, never a body
    // or a permission to replay one. Failed/cancelled owners discard this set.
    internal HashSet<string>? AcceptedRecentReflections { get; private set; }

    internal void ObserveRecentReflections(string outcome, string wire)
    {
        if (outcome is not ("accepted" or "accepted_without_finish_reason")
            || IsCancelled || IsAutonomousImpulse || UserEventId.Length == 0 || ReviewStore == null) return;
        var pending = ReviewStore.RecentReflectionIds();
        if (pending.Length == 0) return;
        var notes = B1HostFootprint.Where(t => t.Kind == "reflection.note"
            && pending.Contains(t.EventId) && AcceptedRecentReflections?.Contains(t.EventId) != true
            && t.Text.Length > 0 && t.ProjectedThoughtLine.Contains("] " + t.Text, StringComparison.Ordinal)).ToArray();
        if (notes.Length == 0) return;
        try
        {
            using var doc = JsonDocument.Parse(wire);
            if (!(doc.RootElement.TryGetProperty("input", out var messages)
                || doc.RootElement.TryGetProperty("messages", out messages))
                || messages.ValueKind != JsonValueKind.Array) return;
            int count = messages.GetArrayLength();
            if (count < 2 || Role(0) is not ("system" or "developer")) return;
            int slot = 1, offset = 0;
            if (SourceEnvelope)
            {
                // Host data precede the trail and the separate current user.
                if (count < 3 || Role(slot) != "user") return;
            }
            else
            {
                // The last live user before the tool transcript is the only
                // possible player slot. Never search quotes or earlier turns.
                int current = -1;
                for (int i = 1; i < count; ++i)
                {
                    string? role = Role(i);
                    if (role is null or "tool" || messages[i].TryGetProperty("tool_calls", out _)) break;
                    if (role == "user") current = i;
                }
                if (current < 1 || ReviewCurrentText.Length == 0 || TextAt(current) is not {} user) return;
                if (RequestConfig.RuntimeContextSeparateMessage)
                {
                    slot = current + (RequestConfig.RuntimeContextAfterPlayer ? 1 : -1);
                    if (user != ReviewCurrentText || slot < 1 || slot >= count
                        || Role(slot) is not ("system" or "developer")) return;
                }
                else
                {
                    string prefix = ReviewCurrentText + Environment.NewLine + Environment.NewLine;
                    if (!user.StartsWith(prefix, StringComparison.Ordinal)) return;
                    slot = current;
                    offset = prefix.Length;
                }
            }
            if (TextAt(slot) is not {} text) return;
            foreach (var note in notes)
                if (text.IndexOf(note.ProjectedThoughtLine, offset, StringComparison.Ordinal) >= 0)
                    (AcceptedRecentReflections ??= new(StringComparer.Ordinal)).Add(note.EventId);

            string? Role(int i) => messages[i].TryGetProperty("role", out var role) ? role.GetString() : null;
            string? TextAt(int i)
            {
                if (!messages[i].TryGetProperty("content", out var content)) return null;
                if (content.ValueKind == JsonValueKind.Array && (content.GetArrayLength() == 0
                    || !content[0].TryGetProperty("text", out content))) return null;
                return content.ValueKind == JsonValueKind.String ? content.GetString() : null;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Unknown carriers cannot prove supply.
        }
    }
}
