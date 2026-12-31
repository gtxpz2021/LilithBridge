using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

// One note with its own citations, not pairwise claims about the events.
// Neither the raw event IDs nor this validation fingerprint are wire handles.
internal sealed record PersonalLink(string NoteVersion, string NoteText, DateTimeOffset At,
    string[] EventIds, string Fingerprint, string Nature, string Relation, string Scope, string Conditions,
    string[] UnitKeys);

internal sealed partial class MemoryStore
{
    // For an opened archive message only. The caller owns CanReadTrail and the
    // live B1 capability check, in that order before taking _experienceLock.
    // Re-read at dispatch. Nothing is materialized in storage or promoted to fact.
    internal IReadOnlyList<PersonalLink> ReadPersonalLinks(string eventId, string permissionQuery,
        BridgeConfig config, int max = 3)
        => ReadCitationNotes(eventId, permissionQuery, config, max, null);

    // A margin note connects at least two distinct utterances. An explicit
    // lookup can also visit a thought written about just one utterance.
    private IReadOnlyList<PersonalLink> ReadCitationNotes(string eventId, string permissionQuery,
        BridgeConfig config, int max, CitationLookup? lookup)
    {
        bool alone = lookup?.Alone == true;
        bool byNote = lookup?.NoteVersion.Length > 0;
        if (max <= 0 || !byNote && string.IsNullOrEmpty(eventId) || !B1CapabilityOwner.Enabled(config)
            || config.B1CapabilityOwner == null) return Array.Empty<PersonalLink>();
        lock (_experienceLock)
        {
            if (!ConversationReadAllowed(permissionQuery, config, programRead: alone)
                || ReadB1Storage(initializeMissing: false) is not { } doc || doc.Entries.Count == 0)
                return Array.Empty<PersonalLink>();
            using var isolated = IsolatePlayerDirectedReadPoliciesIfDifferentQuery(permissionQuery, requireConfig: true);
            using var mention = MentionScopeFor(permissionQuery, !alone && _mentionReadPolicy.Value?.PlayerDirected != false, refresh: true);
            using var native = BeginNativeDialogueRequest(permissionQuery, !alone, config);
            var catalog = CurrentLogicalMessageCatalog();
            var opened = byNote ? null : catalog.FindByEvent(eventId);
            if (!byNote && opened == null) return Array.Empty<PersonalLink>();
            var ids = opened?.SourceSpans.Select(s => s.EventId).ToHashSet(StringComparer.Ordinal);
            // A paired rereading attaches both records to any free-text answer
            // automatically. Neither it, a tool log, nor a permission footprint
            // tells us which records she chose to cite. Do not infer via ancestors.
            var candidates = doc.Entries.Where(e => e.Packet.SearchMode != AnotherReadingMode
                && (lookup?.Selected == null || lookup.Selected.Contains(e.Version))
                && (byNote ? e.Version == lookup!.NoteVersion
                    : e.Sources.Any(r => r.Kind == "utterance" && ids!.Contains(r.Version)))
                && doc.Current.GetValueOrDefault(e.LogicalId) == e.Version
                && !IsB1ManagedInactiveState(B1ManagementState(doc, e.Version)))
                .OrderByDescending(e => e.At).ThenBy(e => e.Version, StringComparer.Ordinal).ToArray();
            if (candidates.Length == 0) return Array.Empty<PersonalLink>();

            using var session = BeginOrReuseB1ReadSession();
            // Nested use may have an outer session for another permission
            // query. Never reuse its positive resolutions for this check.
            using var outer = session == null ? BeginBorrowedB1BooleanRead() : null;
            using var clear = session == null ? new MentionScope(_b1FoundMemo.Clear) : null;
            BeginB1Read(borrowArchive: true);
            var denied = SuppressedExperienceIds();
            var replyAllowed = B1ReplyPermission(doc);
            bool Verified(B1Entry entry, B1Ref source)
            {
                // A correction preserves the historical utterance, but this
                // shortcut must not present stale writing beside its replacement.
                var hit = ResolveB1(source with { Purpose = "current" }, doc, new());
                if (hit.Material is not { } raw || !B1ReadOnlyMaterialAllowed(raw)
                    || source.Sha256.Length == 0 || !replyAllowed(source.Version)
                    || !entry.Packet.Materials.Any(m => m.Ref == source && m.Text == raw.Text
                        && m.VersionFingerprint == raw.VersionFingerprint)
                    || catalog.FindByEvent(source.Version) is not { } unit || !ReflectionUnitAllowed(unit)) return false;
                return unit.Members.All(t => IsConversationRecord(t) && IsRequestHistoryRecordAllowed(t, denied));
            }
            var links = new List<PersonalLink>();
            foreach (var e in candidates)
            {
                var quotes = e.Sources.Where(r => r.Kind == "utterance").ToArray();
                var units = CitationUnitKeys(quotes, catalog);
                if (units.Length < (lookup == null ? 2 : 1) || units.Length > B1Continuity.MaxSourceReferences
                    // Free-text main-reply shorthand binds the current input
                    // automatically. It cannot prove a choice of citation.
                    || units.Length == 1 && e.GeneratedBy == "main_reply"
                        && quotes.Any(q => q.Version == e.Packet.UserEventId)
                    || lookup != null && (quotes.Any(q => q.Version == lookup.ExcludedEventId)
                        || units.Any(key => catalog.FindByKey(key) is not { } unit
                            || unit.SourceSpans.Any(s => !quotes.Any(q => q.Version == s.EventId))
                            || unit.Members.Any(t => NaturalMemoryContext(t).Length > 0)))
                    || e.Sources.Any(r => r.Kind == "b1" && IsB1ManagedInactiveState(B1ManagementState(doc, r.Version)))
                    || !quotes.All(r => Verified(e, r))
                    || !SelectionTargetAvailable(doc, e.Version, new())) continue;
                // History purpose admits her own tentative, unbound thoughts.
                // The head and management checks above exclude superseded or
                // withdrawn versions without erasing the old historical record.
                var note = TrailMaterial(doc, "b1", e.Version);
                if (note == null) continue;
                // Keep the exact trail_idea version so a private line can
                // depend on this note through the existing validation path.
                links.Add(new(e.Version, note.Text, note.At, quotes.Select(r => r.Version).ToArray(),
                    note.VersionFingerprint, note.Nature, note.Relation, note.Scope, note.Conditions, units));
                if (links.Count >= max) break;
            }
            return links;
        }
    }
}
