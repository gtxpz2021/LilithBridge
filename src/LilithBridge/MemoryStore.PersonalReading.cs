using System;
using System.Linq;
using System.Text;

namespace LilithBridge;

// One optional margin note beside an explicitly opened exchange. An idea
// stays dated and distinct from its cited speech. No storage or write alias.
internal sealed record PersonalReading(PersonalLink Note, LogicalMessageReadPacket Other,
    string ExcludedEventId)
{
    internal object Projection() => new
    {
        entry_kind = "personal_link",
        my_trail_ref = "b1:" + Note.NoteVersion,
        当时你把几处旧话写在了一起 = new {
            时间 = Note.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            你的想法 = Note.NoteText, 性质 = Note.Nature, 范围 = Note.Scope, 条件 = Note.Conditions
        },
        另引的原话 = Other.Pages.Select(p => new {
            speaker = UtteranceAttribution.ArchiveSpeaker(p.Unit),
            time = p.Unit.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            text = p.Text, archive_search_ref = p.Unit.Key
        }).ToArray()
    };
}

internal sealed partial class MemoryStore
{
    internal ExperienceTraversalPage WithPersonalLink(ExperienceTraversalPage page,
        string text, BridgeConfig config, string excludedEventId)
    {
        if (page.Graph.Scope != "exchange" || page.EntryStart != 0 || page.OffsetStart != 0
            || page.NextCursor.Length != 0 || page.PersonalReading != null
            || page.Graph.PermissionQuery != text || !ChatHistoryReadAllowed(text, config, out _)
            || page.Returned.FirstOrDefault(r => r.Node.Reference == page.Graph.Anchor)?.Node.Unit is not {} opened
            || opened.SourceSpans.Any(s => s.EventId == excludedEventId)) return page;
        lock (_experienceLock)
        {
            var notes = ReadPersonalLinks(opened.AnchorEventId, text, config);
            if (notes.Count == 0) return page;
            using var mention = BeginMentionRequest(text, true);
            using var native = BeginNativeDialogueRequest(text, true, config);
            var catalog = CurrentLogicalMessageCatalog();
            foreach (var note in notes)
            {
                if (note.EventIds.Contains(excludedEventId) || !note.UnitKeys.Contains(opened.Key)) continue;
                var cited = note.UnitKeys.Select(catalog.FindByKey).OfType<LogicalDialogueUnit>().ToArray();
                if (cited.Length != note.UnitKeys.Length) continue;
                var units = cited.Where(u => !page.Returned.Any(r => r.Node.Reference == u.Key))
                    .OrderBy(u => u.Timestamp).ThenBy(u => u.FirstSequence).ToArray();
                // A bubble citation doesn't authorize supplying the whole
                // surrounding answer. Omit optional material if incomplete.
                if (units.Length == 0 || units.Length + page.Returned.Length > config.ReviewMaxRecords
                    || units.Any(u => u.HasGaps || u.Text.Length > ReviewContext.MaxRecordChars
                        || u.SourceSpans.Any(s => !note.EventIds.Contains(s.EventId))
                        || u.Members.Any(m => NaturalMemoryContext(m).Length > 0))) continue;
                var other = LogicalMessagePacket(units, crossSession: true, writable: false);
                var linked = page with { PersonalReading = new(note, other, excludedEventId) };
                if (Encoding.UTF8.GetByteCount(linked.Json) <= page.PageBytes) return linked;
            }
            return page;
        }
    }
}
