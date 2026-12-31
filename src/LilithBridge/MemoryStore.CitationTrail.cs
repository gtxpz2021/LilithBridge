using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LilithBridge;

// A reference locates a particular version. It conveys no permission or write
// authority. Store the set actually shown, not a permanent reverse index.
internal sealed record CitationLookup(string NoteVersion, string ExcludedEventId, bool Alone,
    string[]? Selected = null);

internal sealed record CitationPage(CitationLookup Lookup, string AnchorEventId, PersonalLink[] Notes,
    LogicalMessageReadPacket Words, IReadOnlyDictionary<string,string> Aliases);

internal sealed partial class DialogueRequest
{
    internal bool IsCitationReference(string reference) =>
        reference.StartsWith("b1:", StringComparison.Ordinal) && Guid.TryParseExact(reference[3..], "N", out _)
        || reference.StartsWith('#') && TryResolveReviewHandle(reference, out var handle)
            && handle is { Mode: "discover", VersionFingerprint.Length: > 0 }
            && !handle.HistoryRef.StartsWith("generated/", StringComparison.Ordinal);

    // Called only for an accepted tool result with visible content. A budget
    // omission or a receipt pointing back to an earlier page gets no new IDs.
    internal void BindCitationReferences(CitationPage page, string suppliedJson)
    {
        RegisterVisibleArchiveUnits(page.Words.Units.Where(u => page.Aliases.TryGetValue(u.Key, out var alias)
            && suppliedJson.Contains(alias, StringComparison.Ordinal)).Select(u => (u, page.Aliases[u.Key])));
    }
}

internal sealed partial class MemoryStore
{
    internal ThoughtTrail? ReadCitationTrail(DialogueRequest owner, string reference)
    {
        var cfg = owner.RequestConfig;
        string query = owner.ReviewCurrentText;
        bool alone = owner.IsAutonomousImpulse;
        if (!owner.CanReadTrail || !owner.IsCitationReference(reference)
            || !TrailAllowed(cfg, query, alone) || cfg.ReviewMaxRecords < 1) return null;
        lock (_experienceLock)
        {
            using var isolated = IsolatePlayerDirectedReadPoliciesIfDifferentQuery(query, requireConfig: true);
            using var mention = ForWorkIn(owner);
            using var native = BeginNativeDialogueRequest(query, !alone, cfg);
            var catalog = CurrentLogicalMessageCatalog();
            string note = "", eventId = "", anchor = "";
            if (reference.StartsWith('#'))
            {
                if (!owner.TryResolveReviewHandle(reference, out var h) || h == null
                    || catalog.FindByKey(h.HistoryRef) is not { } opened
                    || opened.VersionFingerprint != h.VersionFingerprint) return null;
                eventId = opened.AnchorEventId;
                anchor = opened.Key;
            }
            else note = reference[3..];

            int cap = Math.Min(ReviewContext.MaxRecordsLimit, cfg.ReviewMaxRecords);
            var lookup = new CitationLookup(note, owner.UserEventId, alone);
            var notes = ReadCitationNotes(eventId, query, cfg, Math.Min(cap, 4), lookup).ToArray();
            if (notes.Length == 0) return null;

            // A citation may name a reply spanning many bubbles. Render it once,
            // even if several notes cite it. No archive alias for a cut excerpt.
            var keys = notes.SelectMany(n => n.UnitKeys).Distinct(StringComparer.Ordinal)
                .OrderByDescending(key => key == anchor).Take(cap - notes.Length).ToArray();
            var units = keys.Select(catalog.FindByKey).OfType<LogicalDialogueUnit>().ToArray();
            if (units.Length != keys.Length) return null;
            var aliases = new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (var unit in units.Where(u => u.Text.Length <= ReviewContext.MaxRecordChars
                && DialogueRequest.CanLocateVisibleArchiveUnit(u)))
                aliases.Add(unit.Key, owner.ReserveVisibleArchiveAlias());
            var words = LogicalMessagePacket(units, crossSession: true, writable: false) with { ProgramRead = alone };
            var evidence = notes.Select(n => new PrivateLineDependency("trail_idea", n.NoteVersion, n.Fingerprint))
                .Concat(words.MemberVersions.Select(p => new PrivateLineDependency("utterance", p.Key, p.Value)))
                .ToArray();
            string Time(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            string Excerpt(string text, int limit) => text.Length <= limit ? text : ChatHistoryPrefix(text, limit) + "〔以下略〕";
            string json = ReviewContext.Serialize(new
            {
                status = "ok", scope = "my_trail", @ref = reference,
                直接引用 = notes.Select(n => new
                {
                    my_trail_ref = "b1:" + n.NoteVersion,
                    时间 = Time(n.At), 我的想法 = Excerpt(n.NoteText, note.Length > 0 ? B1Continuity.MaxResultChars : 240),
                    性质 = n.Nature, 范围 = n.Scope, 条件 = n.Conditions,
                    本页引文 = n.UnitKeys.Where(keys.Contains).Select(key => Array.IndexOf(keys, key) + 1).ToArray(),
                    略去引文数 = n.UnitKeys.Count(key => !keys.Contains(key))
                }).ToArray(),
                原话 = units.Select((u, i) => new
                {
                    编号 = i + 1, 时间 = Time(u.Timestamp), 来源 = UtteranceAttribution.ArchiveSpeaker(u),
                    文字 = Excerpt(u.Text, ReviewContext.MaxRecordChars),
                    archive_search_ref = aliases.GetValueOrDefault(u.Key)
                }).ToArray(),
                翻阅 = "只列可核的直接引用，可能有省略。用 my_trail_ref 单读一篇，用 archive_search_ref 翻到当时。"
            });
            if (Encoding.UTF8.GetByteCount(json) > ChatHistoryMaterialBytes) return null;
            var page = new CitationPage(lookup with { Selected = notes.Select(n => n.NoteVersion).ToArray() },
                eventId, notes, words, aliases);
            return new ThoughtTrail(json, evidence, alone) { Citations = page };
        }
    }

    // TryUseThoughtTrail owns the live capability and source checks. Recheck the
    // exact choices in addition to the text: revision, withdrawal and late
    // delivery can change an edge without altering an earlier quoted sentence.
    private bool TryUseCitations(CitationPage page, string query, BridgeConfig cfg, Func<bool> use)
    {
        if (page.Notes.Length + page.Words.Units.Count > cfg.ReviewMaxRecords) return false;
        var current = ReadCitationNotes(page.AnchorEventId, query, cfg, page.Notes.Length, page.Lookup);
        if (current.Count != page.Notes.Length) return false;
        foreach (var saved in page.Notes)
        {
            var now = current.FirstOrDefault(n => n.NoteVersion == saved.NoteVersion);
            if (now == null || now.Fingerprint != saved.Fingerprint
                || !now.EventIds.SequenceEqual(saved.EventIds) || !now.UnitKeys.SequenceEqual(saved.UnitKeys)) return false;
        }
        return TryUseLogicalMessageRead(page.Words, query, cfg, use);
    }
}
