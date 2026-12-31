using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LilithBridge;

internal sealed record UserMemoryOperationResult(bool Succeeded, string Reason, string Notice, string TargetId = "", int Revision = 0, string[]? RemovedTexts = null, string Match = "", int Candidates = 0);

internal sealed record UserMemoryCommand(string Kind, string Target, string Text,
    bool AllMatches = false);

internal enum MemoryCommandMatch { None, Contains, Exact }

/// <summary>
/// One candidate group: every record that carries the same text (the proposal's
/// "identical text is one candidate, suppress them together and report ×N").
/// </summary>
internal sealed record MemoryCommandCandidate(string Text, DateTimeOffset Timestamp,
    List<MemoryTurn> Targets, MemoryCommandMatch Match);

internal sealed partial class MemoryStore
{
    internal bool IsTextSuppressedAt(string text, DateTimeOffset? candidateTimeUtc = null)
    {
        lock (_experienceLock) return SuppressedTextMatches(text, candidateTimeUtc);
    }

    private void InitializeMemoryOperationIdentities()
    {
        bool changed = false;
        for (int i = 0; i < _autonomous.Count; i++)
        {
            MemoryTurn turn = _autonomous[i];
            if (turn.RecallId.Length == 0)
            {
                // Deterministic fallback also remains stable if the migration save fails.
                byte[] key = PortCompat.Sha256(Encoding.UTF8.GetBytes(
                    i + "|" + turn.Timestamp.ToString("O") + "|" + turn.Text));
                turn.RecallId = "legacy-" + PortCompat.ToHexString(key)[..24];
                changed = true;
            }
            if (turn.EventId.Length == 0) { turn.EventId = turn.RecallId + ":" + turn.Revision; changed = true; }
        }
        if (changed) SaveList("v4-native-autonomous-memory.json", _autonomous);
    }

    private HashSet<string> SuppressedExperienceIds() => new(_autonomous
        .Where(t => t.LifecycleState is "forgotten" or "deleting" or "deleted")
        .SelectMany(t => t.SourceEventIds), StringComparer.Ordinal);

    public bool IsExperienceSuppressed(string eventId) => SuppressedExperienceIds().Contains(eventId);

    private bool IsDerivedMemoryVisible(MemoryTurn turn)
    {
        if (!IsMentionAllowed(turn)) return false;
        if (turn.Kind == DayReceiptKind)
            return false; // Operational progress must never enter a model context.
        if (turn.Kind is DayConsolidationKind or DayDreamKind)
            return IsDayArtifactCurrent(turn);
        HashSet<string> ids = SuppressedExperienceIds();
        if (ids.Contains(turn.EventId) || ids.Contains(turn.SourceEventId) || turn.SourceEventIds.Any(ids.Contains))
            return false;
        return !SuppressedTextMatches(turn.Text, turn.Timestamp) && !SuppressedTextMatches(turn.Evidence, turn.Timestamp);
    }

    private bool SuppressedTextMatches(string text) => SuppressedTextMatches(text, null);

    private bool SuppressedTextMatches(string text, DateTimeOffset? candidateTimeUtc)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (MemoryTurn t in _autonomous)
        {
            if (t.LifecycleState is not ("forgotten" or "deleting")) continue;
            if (candidateTimeUtc.HasValue && candidateTimeUtc.Value > DateTimeOffset.MinValue)
            {
                DateTimeOffset cutoff = t.SettledAt.HasValue && t.SettledAt.Value > t.Timestamp
                    ? t.SettledAt.Value
                    : t.Timestamp;
                if (cutoff > DateTimeOffset.MinValue && candidateTimeUtc.Value > cutoff)
                    continue;
            }
            if ((t.Text.Length > 0 && (text == t.Text || t.Text.Length >= 4 && text.Contains(t.Text, StringComparison.Ordinal)))
                || (t.Evidence.Length > 0 && (text == t.Evidence || t.Evidence.Length >= 4 && text.Contains(t.Evidence, StringComparison.Ordinal))))
                return true;
        }
        return false;
    }

    public IReadOnlyList<MemoryTurn> GetUserRequestedMemories(string? query, int max)
    {
        var corrections = ActiveCorrectionList();
        var available = _autonomous.Where(t => IsActiveLifecycle(t) && t.Source == "explicit_user"
            && CurrentRecallFact(t, corrections) && IsDerivedMemoryVisible(t)).ToList();
        return available.Where(IsExplicitMentionRecall).OrderByDescending(t => t.Timestamp)
            .Concat(RankWithNaturalRevisions(available, query, max))
            .GroupBy(t => t.EventId).Select(g => g.First()).Take(Math.Max(0, max)).Select(WithNaturalMemoryContext).ToList();
    }

    // Only player-entered, explicitly labelled operations have local write authority.
    // This path has no knowledge of the auxiliary model or its availability.
    public UserMemoryOperationResult? TryApplyUserMemoryCommand(MemoryTurn input)
    {
        if (!IsManagementInput(input)) return null;
        var legacy = TryApplyLegacyArchiveCommand(input);
        if (legacy != null) return legacy;
        var judgment = TryApplyB1ManagementCommand(input, null, explicitOnly: true);
        if (judgment != null) return judgment;
        UserMemoryCommand? parsed = ParseUserMemoryCommand(input.Text);
        if (parsed == null) return null;
        if (parsed.Kind == "invalid")
            return new(false, "invalid_management_command",
                "还没有改动。请写完整目标。更正格式为 更正原话：“完整旧句”→“新句” 或 更正记忆：“完整旧记录”→“新记录”。");
        if (parsed.Kind == "profile") return ApplyProfileField(input, parsed);
        if (parsed.Kind == "source_correction")
            return ApplyRawSourceCorrection(input, parsed.Target);
        if (parsed.AllMatches && NormalizeForCommandMatch(parsed.Target).Length < 2)
            return new(false, "target_required", "请写出要批量收起的片段，至少两个字。");
        MemoryTurn? receipt = _autonomous.LastOrDefault(t => input.EventId.Length > 0 && t.OperationId == input.EventId);
        if (receipt != null)
            return new(receipt.LifecycleState != "deleting", "already_applied", "这条操作已经处理过了。", receipt.RecallId, receipt.Revision);
        if (parsed.Kind is "mention_limit" or "mention_allow")
            return ApplyMentionBoundary(input, parsed);
        return parsed.Kind == "remember"
            ? ApplyUserMemoryOperation(input, parsed.Kind, "", 0, parsed.Text)
                with { Match = "explicit", Candidates = 1 }
            : ResolveUserOperation(input, parsed);
    }

    // Check original layout before Clean can join CR/LF separated words.
    private static bool SingleLine(string text) =>
        !text.Contains('\r') && !text.Contains('\n') && !text.Contains('\u2028') && !text.Contains('\u2029');

    private static bool IsManagementInput(MemoryTurn input) =>
        input is { Role: "user", Origin: "user", Kind: "chat", DeliveryState: "received",
            RequestKind: "input:direct" or "choice:input", PageReference: null } && SingleLine(input.Text);

    private static UserMemoryCommand? ParseUserMemoryCommand(string text)
    {
        // A reserved field name, then a delimiter. The payload is data, never
        // another command. Ordinary quotes, imperatives and questions stay in chat.
        if (!SingleLine(text)) return null;
        string line = text.Trim();
        int colon = line.IndexOfAny(new[] { ':', '：' });
        if (colon <= 0) return null;
        string key = line[..colon];
        string payload = line[(colon + 1)..].Trim();
        UserMemoryCommand invalid = new("invalid", "", "");
        if (key is "更正原话" or "更正记忆")
        {
            var pair = Regex.Match(payload, @"^“([^”]+)”\s*→\s*“([^”]+)”\z");
            if (!pair.Success || string.IsNullOrWhiteSpace(pair.Groups[1].Value)
                || string.IsNullOrWhiteSpace(pair.Groups[2].Value)) return invalid;
            return new(key == "更正原话" ? "source_correction" : "correct",
                pair.Groups[1].Value.Trim(), pair.Groups[2].Value.Trim());
        }
        UserMemoryCommand? operation = key switch
        {
            "档案称呼" => new("profile", "name", payload),
            "档案习惯" => new("profile", "habit", payload),
            "档案偏好" => new("profile", "preference", payload),
            "记住" or "请记住" => new("remember", "", payload),
            "限制提及" => new("mention_limit", payload, ""),
            "允许提及" => new("mention_allow", payload, ""),
            "收起记忆" => new("suppress", payload, ""),
            "收起包含" => new("suppress", payload, "", AllMatches: true),
            "删除记忆" => new("delete", payload, ""),
            _ => null
        };
        return operation != null && payload.Length == 0
            ? invalid : operation;
    }

    private UserMemoryOperationResult? ResolveUserOperation(MemoryTurn input, UserMemoryCommand parsed)
    {
        UserMemoryOperationResult? b1 = TryApplyB1ManagementCommand(input, parsed);
        if (b1 != null) return b1;
        List<MemoryCommandCandidate> candidates = FindCommandCandidates(input, parsed);
        if (candidates.Count == 0)
            return new(false, "target_not_found", "没有匹配的完整记录，未改动。");
        if (candidates.Count > 1 && !parsed.AllMatches)
            return new(false, "target_ambiguous", DescribeCommandCandidates(candidates),
                Match: MatchName(candidates[0].Match), Candidates: candidates.Count);
        if (parsed.AllMatches)
            return ApplyUserMemoryOperationToGroup(input, parsed.Kind,
                candidates.SelectMany(c => c.Targets).ToList())
                with { Match = "all_literal", Candidates = candidates.Count };
        MemoryCommandCandidate chosen = candidates[0];
        if (parsed.Kind == "correct" && chosen.Targets.Count != 1)
            return new(false, "target_ambiguous", "多条记录的文字完全相同，未更正。", Candidates: chosen.Targets.Count);
        UserMemoryOperationResult result = parsed.Kind == "correct"
            ? ApplyUserMemoryOperation(input, "correct", chosen.Targets[0].RecallId,
                chosen.Targets[0].Revision, parsed.Text)
            : ApplyUserMemoryOperationToGroup(input, parsed.Kind, chosen.Targets);
        return result with { Match = MatchName(chosen.Match), Candidates = 1 };
    }

    private static string MatchName(MemoryCommandMatch match) => match.ToString().ToLowerInvariant();

    private List<MemoryCommandCandidate> FindCommandCandidates(MemoryTurn input, UserMemoryCommand parsed)
    {
        var found = new List<(MemoryCommandMatch Level, MemoryTurn Turn)>();
        void Examine(MemoryTurn turn)
        {
            var match = CommandMatchLevel(turn.Text, parsed.Target, parsed.AllMatches);
            if (match != MemoryCommandMatch.None) found.Add((match, turn));
        }
        // "删除" keeps reaching records that were already suppressed (the shipped
        // semantics: suppression then physical deletion); every other kind only
        // sees the live record set.
        foreach (MemoryTurn turn in _autonomous.Where(t => t.Kind != MentionBoundaryKind
                     && (IsActiveLifecycle(t) || parsed.Kind == "delete" && t.LifecycleState == "forgotten")))
            Examine(turn);
        // Command lines themselves are not memory targets: "记住：…" would otherwise
        // compete with the record it created and make every fragment ambiguous.
        foreach (MemoryTurn turn in ReadExperiences()
                     .Where(t => t.EventId != input.EventId && t.Role == "user"
                          && ParseUserMemoryCommand(t.Text) == null
                          && ParseB1ManagementCommand(t.Text) == null))
            Examine(AsOperationTarget(turn));
        var winners = found
            .GroupBy(item => item.Turn.RecallId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(item => item.Turn.Revision).First())
            .ToList();
        return winners
            .GroupBy(item => item.Turn.Text, StringComparer.Ordinal)
            .Select(group => new MemoryCommandCandidate(group.Key,
                group.Max(item => item.Turn.Timestamp), group.Select(item => item.Turn).ToList(),
                group.Max(item => item.Level)))
            .OrderByDescending(candidate => candidate.Timestamp)
            .ToList();
    }

    private static MemoryCommandMatch CommandMatchLevel(string record, string fragment, bool bulk)
    {
        if (fragment.Length == 0) return MemoryCommandMatch.None;
        if (SameTarget(record, fragment)) return MemoryCommandMatch.Exact;
        return bulk && record.Contains(fragment, StringComparison.Ordinal)
            ? MemoryCommandMatch.Contains : MemoryCommandMatch.None;
    }

    private static string NormalizeForCommandMatch(string value) =>
        Regex.Replace(Clean(value), @"[\s，。！？、；：“”‘’（）()\[\]【】…—\-·,\.!\?;:'""]", "");

    private static string DescribeCommandCandidates(List<MemoryCommandCandidate> candidates)
        => "匹配到 " + candidates.Count + " 组记录，未改动。请写出唯一匹配的完整原文。";

    private static MemoryTurn AsOperationTarget(MemoryTurn source)
    {
        MemoryTurn target = source.Copy();
        target.RecallId = "experience-" + source.EventId;
        target.SourceEventIds = new[]{source.EventId};
        return target;
    }

    private UserMemoryOperationResult ApplyUserMemoryOperation(MemoryTurn input, string kind, string targetId, int expectedRevision, string text)
    {
        lock (_experienceLock)
        {
            if (!IsManagementInput(input)) return new(false, "not_explicit", "未收到管理命令。");
            MemoryTurn? receipt = _autonomous.LastOrDefault(t => t.OperationId == input.EventId && input.EventId.Length > 0);
            if (receipt != null)
                return new(receipt.LifecycleState != "deleting", "already_applied", "这条操作已经处理过了。", receipt.RecallId, receipt.Revision);
            if (!_longTermEnabled || !VerifyUserEvidence(input.EventId, input.Text))
                return new(false, "source_unavailable", "操作来源未保存，长期记录未改动。");
            text = Clean(text);
            string source = input.Text;
            UserMemoryCommand? parsed = ParseUserMemoryCommand(source);
            bool explicitRequest = parsed != null && parsed.Kind == kind && string.Equals(parsed.Text,text,StringComparison.Ordinal)
                && (kind is "delete" or "suppress" || text.Length > 0);
            if (!explicitRequest)
                return new(false, "not_explicit", "无法确定目标记录，未改动。");
            MemoryTurn? target = kind == "remember" ? null : _autonomous.Where(t => t.Kind != MentionBoundaryKind && t.RecallId == targetId
                && (IsActiveLifecycle(t) || kind == "delete" && t.LifecycleState == "forgotten"))
                .OrderByDescending(t=>t.Revision).FirstOrDefault();
            if (kind == "remember")
                target = _autonomous.Where(t => t.Kind != MentionBoundaryKind && IsActiveLifecycle(t) && string.Equals(t.Text,text,StringComparison.Ordinal))
                    .OrderByDescending(t => t.Revision).FirstOrDefault();
            if (target == null && kind != "remember")
                target = ReadExperiences().Where(t => t.Role == "user" && "experience-" + t.EventId == targetId)
                    .Select(AsOperationTarget).SingleOrDefault();
            if (kind != "remember" && (target == null || target.Revision != expectedRevision))
                return new(false, "stale_or_missing_target", "那条记录已经发生变化，这次操作没有覆盖它。");
            if (target != null && kind != "remember"
                && !SameTarget(target.Text, parsed!.Target))
                return new(false, "target_not_in_command", "无法确定目标记录，未改动。");
            var backup = _autonomous.Select(t => t.Copy()).ToList();
            if (target != null)
                target.LifecycleState = kind is "correct" or "remember" ? "superseded" : "forgotten";
            string id = target?.RecallId ?? Guid.NewGuid().ToString("N");
            string[] ids = (target?.SourceEventIds ?? Array.Empty<string>())
                .Concat(target?.SourceEventId.Length > 0 ? new[]{target.SourceEventId} : Array.Empty<string>())
                .Append(input.EventId).Distinct(StringComparer.Ordinal).ToArray();
            if (kind is "suppress" or "delete")
            {
                var sourceIds = new HashSet<string>(ids, StringComparer.Ordinal);
                foreach (MemoryTurn turn in ReadExperiences(true))
                    if (sourceIds.Contains(turn.SourceEventId)) sourceIds.Add(turn.EventId);
                ids = sourceIds.ToArray();
            }
            DateTimeOffset opTime = input.Timestamp > DateTimeOffset.MinValue ? input.Timestamp : DateTimeOffset.UtcNow;
            var changed = new MemoryTurn
            {
                EventId=Guid.NewGuid().ToString("N"), RecallId=id, Revision=(target?.Revision ?? 0)+1,
                Timestamp=opTime, CreatedAt=opTime, UpdatedAt=opTime,
                OperationId=input.EventId, SourceEventId=input.EventId, SourceEventIds=ids,
                RequestKind=kind,
                Role="user", Kind="autonomous", Origin="user", Source="explicit_user",
                LastDecayAt=opTime,
                Text=kind is "remember" or "correct" ? text : target!.Text,
                Evidence=input.Text, Validity="user_reported", Tier="archival",
                LifecycleState=kind == "suppress" ? "forgotten" : kind == "delete" ? "deleting" : "active"
            };
            _autonomous.Add(changed);
            _b1ResolutionMemo.Clear();
            _b1FoundMemo.Clear();
            if (!SaveList("v4-native-autonomous-memory.json",_autonomous))
            {
                _autonomous.Clear(); _autonomous.AddRange(backup);
                return new(false,"persistence_failed","这次没有保存成功，还没有改动原记录。");
            }
            if (kind == "delete" && !PurgeMemoryRecord(changed))
                return new(false,"purge_incomplete","已停止使用该记录，清除尚未完成。",id,changed.Revision);
            return new(true,"applied",kind switch
            {
                "remember" => "已保存一条记录。",
                "correct" => "更正已保存，旧版本保留。",
                "suppress" => "记录已收起。",
                _ => "记录已删除。"
            },id,changed.Revision,kind is "suppress" or "delete"
                ? backup.Where(t=>t.RecallId==id).SelectMany(t=>new[]{t.Text,t.Evidence}).Append(target?.Text ?? "").Append(input.Text).Where(s=>s.Length>0).Distinct().ToArray()
                : null);
        }
    }

    /// <summary>
    /// Suppress / delete one identical-text group, or suppress the literal target
    /// groups explicitly authorized by a single-turn AllMatches command. One
    /// receipt covers the targets; persistence, revision and replay guards apply.
    /// </summary>
    private UserMemoryOperationResult ApplyUserMemoryOperationToGroup(MemoryTurn input, string kind,
        List<MemoryTurn> targets)
    {
        lock (_experienceLock)
        {
            MemoryTurn? receipt = _autonomous.LastOrDefault(t =>
                input.EventId.Length > 0 && t.OperationId == input.EventId);
            if (receipt != null)
                return new(receipt.LifecycleState != "deleting", "already_applied",
                    "这条操作已经处理过了。", receipt.RecallId, receipt.Revision);
            if (!_longTermEnabled || !VerifyUserEvidence(input.EventId, input.Text))
                return new(false, "source_unavailable", "操作来源未保存，长期记录未改动。");
            UserMemoryCommand? parsed = ParseUserMemoryCommand(input.Text);
            if (!IsManagementInput(input) || parsed == null || parsed.Kind != kind)
                return new(false, "not_explicit", "无法确定目标记录，未改动。");
            // Same stale-target guard as the single-target path: resolution happened
            // outside the lock, so every target is re-checked against the live set
            // before anything is written.
            foreach (MemoryTurn target in targets)
            {
                MemoryTurn? live = _autonomous.Where(t => t.RecallId == target.RecallId
                        && (IsActiveLifecycle(t) || kind == "delete" && t.LifecycleState == "forgotten"))
                    .OrderByDescending(t => t.Revision).FirstOrDefault();
                // A plain sentence that never became a long-term record is addressed
                // through its own experience identity ("experience-<EventId>").
                live ??= ReadExperiences(true).Where(t => "experience-" + t.EventId == target.RecallId)
                    .Select(AsOperationTarget).LastOrDefault();
                if (live == null || CommandMatchLevel(live.Text, parsed.Target, parsed.AllMatches) == MemoryCommandMatch.None
                    || live.Revision != target.Revision
                    || !SameTarget(live.Text, target.Text))
                    return new(false, "stale_or_missing_target",
                        "那条记录已经发生变化，这次操作没有覆盖它。");
            }
            var backup = _autonomous.Select(t => t.Copy()).ToList();
            var ids = new HashSet<string>(StringComparer.Ordinal) { input.EventId };
            foreach (MemoryTurn target in targets)
            {
                if (target.EventId.Length > 0) ids.Add(target.EventId);
                foreach (string id in target.SourceEventIds) ids.Add(id);
                if (target.SourceEventId.Length > 0) ids.Add(target.SourceEventId);
                // The target is withdrawn first; only the receipt carries the
                // "deleting" state that the restart recovery resumes from.
                target.LifecycleState = "forgotten";
            }
            // A bound correction quotes the full original. Withdrawing the source
            // also withholds that specific quotation and replies that depend on it.
            foreach (var link in RecordedSourceLinks())
                if (ids.Contains(link.Old)) ids.Add(link.Later);
            // One-hop expansion over records that cite the withdrawn sources, so the
            // cascade does not depend on the reader having seen the raw target.
            foreach (MemoryTurn turn in ReadExperiences(true))
                if (ids.Contains(turn.SourceEventId)) ids.Add(turn.EventId);
            string text = targets[0].Text;
            DateTimeOffset groupOpTime = input.Timestamp > DateTimeOffset.MinValue ? input.Timestamp : DateTimeOffset.UtcNow;
            var changed = new MemoryTurn
            {
                EventId = Guid.NewGuid().ToString("N"),
                RecallId = targets[0].RecallId,
                Revision = targets[0].Revision + 1,
                Timestamp = groupOpTime,
                CreatedAt = groupOpTime,
                UpdatedAt = groupOpTime,
                OperationId = input.EventId,
                SourceEventId = input.EventId,
                SourceEventIds = ids.ToArray(),
                RequestKind = kind,
                Role = "user",
                Kind = "autonomous",
                LastDecayAt = groupOpTime,
                Origin = "user",
                Source = "explicit_user",
                Text = text,
                Evidence = input.Text,
                Validity = "user_reported",
                Tier = "archival",
                LifecycleState = kind == "delete" ? "deleting" : "forgotten"
            };
            _autonomous.Add(changed);
            _b1ResolutionMemo.Clear();
            _b1FoundMemo.Clear();
            if (!SaveList("v4-native-autonomous-memory.json", _autonomous))
            {
                _autonomous.Clear();
                _autonomous.AddRange(backup);
                return new(false, "persistence_failed", "这次没有保存成功，还没有改动原记录。");
            }
            if (kind == "delete" && !PurgeMemoryRecord(changed))
                return new(false, "purge_incomplete", "已停止使用该记录，清除尚未完成。",
                    changed.RecallId, changed.Revision);
            int copies = targets.Count;
            string reply = kind == "delete"
                ? copies > 1 ? "已删除 " + copies + " 条记录。"
                             : "记录已删除。"
                : copies > 1 ? "已收起 " + copies + " 条记录。"
                             : "记录已收起。";
            string[] removed = backup.Where(t => ids.Contains(t.EventId))
                .SelectMany(t => new[] { t.Text, t.Evidence })
                .Concat(targets.Select(t => t.Text)).Append(input.Text)
                .Where(s => s.Length > 0).Distinct().ToArray();
            return new(true, "applied", reply, changed.RecallId, changed.Revision, removed);
        }
    }

    private void RecoverPendingMemoryDeletes()
    {
        foreach (MemoryTurn receipt in _autonomous.Where(t=>t.LifecycleState == "deleting").ToList())
            PurgeMemoryRecord(receipt);
    }

    private bool PurgeMemoryRecord(MemoryTurn receipt)
    {
        lock (_experienceLock)
        {
            try
            {
                var ids = new HashSet<string>(receipt.SourceEventIds,StringComparer.Ordinal);
                // Follow recorded derivation identities as well as raw source
                // IDs. A thought may have re-read a day whose other sources
                // were not its own explicitly cited exchange.
                var derived = _reflectionNotes.Concat(_reflectionLessons).Concat(_relationshipReadings)
                    .Concat(_dreams).Concat(_summaries)
                    .Concat(_autonomous.Where(t => t.Kind is MentionBoundaryKind or "source.full_correction")).ToList();
                bool added;
                do
                {
                    added = false;
                    foreach (MemoryTurn t in derived.Where(t => t.Kind != DayReceiptKind))
                        if (ids.Contains(t.SourceEventId) || t.SourceEventIds.Any(ids.Contains)
                            || t.SourceNoteIds.Any(ids.Contains) || t.SourceDayIds.Any(ids.Contains)
                            || t.SourceDependencies.Concat(t.ContextDependencies).Any(d => ids.Contains(d.EventId)))
                        {
                            if (t.EventId.Length > 0) added |= ids.Add(t.EventId);
                            // These commands repeat the source. Follow the bound
                            // command ID, never its other independent source IDs.
                            if ((t.Kind is MentionBoundaryKind or "source.full_correction") && t.SourceEventId.Length > 0)
                                added |= ids.Add(t.SourceEventId);
                        }
                    foreach (MemoryTurn t in ReadExperiences(true).Where(t => ids.Contains(t.SourceEventId)))
                        added |= ids.Add(t.EventId);
                } while (added);
                // Retain the expanded identity closure in the existing delete
                // receipt, so old captured Work cannot restore purged bodies.
                if (!PurgePublicExpressions(ids,delete:false)) return false;
                receipt.SourceEventIds = ids.ToArray();
                if (!SaveList("v4-native-autonomous-memory.json", _autonomous)) return false;
                if (!PurgePublicExpressions(ids)) return false;
                // Collect link identities before removing their proofs. A line
                // may depend on a source only through the submitted purpose.
                var withdrawnVisits = LoadReflectionWindow() is {} journal
                    ? RevisitProofs(journal).Where(c => RevisitCompletionReferences(c, ids))
                        .Select(c => c.OperationId).ToArray()
                    : Array.Empty<string>();
                if (!PurgeReflectionWork(ids)) return false;
                var lineSources = new HashSet<string>(ids, StringComparer.Ordinal);
                if (!PurgeB1Sources(lineSources)) return false;
                lineSources.UnionWith(withdrawnVisits);
                var quotes = _autonomous.Where(t=>t.RecallId == receipt.RecallId)
                    .SelectMany(t=>new[]{t.Text,t.Evidence}).Where(s=>s.Length > 0).ToHashSet(StringComparer.Ordinal);
                foreach (MemoryTurn turn in ReadExperiences(true).Where(t=>ids.Contains(t.EventId)))
                    quotes.Add(turn.Text);
                foreach (MemoryTurn turn in derived.Where(t => ids.Contains(t.EventId) && t.Kind != MentionBoundaryKind))
                    if (turn.Text.Length > 0) quotes.Add(turn.Text);
                _selfLines?.DropLines(slot => PersistedSelfDraftStore.Withdrawn(slot.Value!, lineSources, quotes));
                bool draftsPurged = PersistedSelfDraftStore.PurgeForDeletedSources(_root, lineSources, quotes);
                bool BoundSource(MemoryTurn t) => ids.Contains(t.EventId) || ids.Contains(t.SourceEventId)
                    || t.SourceEventIds.Any(ids.Contains) || t.SourceNoteIds.Any(ids.Contains)
                    || t.SourceDayIds.Any(ids.Contains);
                bool Matches(MemoryTurn t) => BoundSource(t) || t.DeliveryState == "legacy_unknown"
                    && t.SourceEventIds.Length == 0 && t.SourceEventId.Length == 0
                    && quotes.Any(q=>t.Text.Contains(q,StringComparison.Ordinal) || t.Evidence.Contains(q,StringComparison.Ordinal));
                if (Directory.Exists(ExperienceDirectory))
                {
                    foreach (string path in Directory.EnumerateFiles(ExperienceDirectory,"*.jsonl"))
                    {
                        var retained = new List<string>();
                        foreach (string line in File.ReadLines(path))
                        {
                            // Do not declare success while an unreadable record may contain the target.
                            MemoryTurn? turn = JsonSerializer.Deserialize<MemoryTurn>(line);
                            if (turn != null && !(turn.DeliveryState == "legacy_unknown" ? Matches(turn) : BoundSource(turn))) retained.Add(line);
                        }
                        ReplaceLines(path,retained);
                    }
                }
                _experienceCache = null;
                InvalidateExperienceValidationView();
                foreach (var pair in new[]{("sessions\\v4-native-chat.json",_history),("v4-native-context.json",_native),
                             ("v4-native-events.json",_events),("v4-native-profile.json",_profile),("v4-native-summaries.json",_summaries),
                             ("v4-native-dreams.json",_dreams),("v4-native-recall-ledger.json",_recallLog),
                             ("v4-reflection-notes.json",_reflectionNotes),
                             ("v4-reflection-lessons.json",_reflectionLessons),
                             ("v4-relationship-readings.json",_relationshipReadings)})
                {
                    if (ReferenceEquals(pair.Item2, _native) || ReferenceEquals(pair.Item2, _events))
                    {
                        lock (pair.Item2) pair.Item2.RemoveAll(t=>Matches(t));
                    }
                    else pair.Item2.RemoveAll(t=>Matches(t));
                    if (!SaveList(pair.Item1,pair.Item2)) return false;
                }
                // Debug copies are generated by this plugin and may contain the
                // same original text, escaped inside nested JSON prompt dumps.
                string telemetry = Path.Combine(_root,"telemetry");
                if (Directory.Exists(telemetry))
                {
                    foreach (string path in Directory.EnumerateFiles(telemetry,"*",SearchOption.AllDirectories)
                                 .Where(p=>p.EndsWith(".json") || p.EndsWith(".jsonl") || p.EndsWith(".txt") || p.EndsWith(".old")))
                    {
                        string content=File.ReadAllText(path);
                        string replaced=ScrubDiagnosticText(content,quotes,allOccurrences:true);
                        if (content != replaced)
                        {
                            string temp=path+".tmp";
                            File.WriteAllText(temp,replaced,new UTF8Encoding(false));
                            PortCompat.MoveFile(temp, path, true);
                        }
                    }
                }
                foreach (string name in new[]{"v4-native-last-scene.json","v4-native-persona.json"})
                {
                    string path = Path.Combine(_root,name);
                    if (!File.Exists(path)) continue;
                    string content = File.ReadAllText(path);
                    string scrubbed = ScrubDiagnosticText(content,quotes);
                    if (name == "v4-native-last-scene.json" && _lastSceneSummary != null && _lastSceneSummary.SourceEventIds.Any(ids.Contains))
                    {
                        _lastSceneSummary.NotableEvent = "";
                        _lastSceneSummary.UnfinishedTopic = "";
                    _lastSceneSummary.RecentTopic = "";
                    _lastSceneSummary.UserText = "";
                    _lastSceneSummary.AssistantText = "";
                    _lastSceneSummary.AssistantTimestamp = null;
                        _lastSceneSummary.SourceEventIds = Array.Empty<string>();
                        scrubbed = JsonSerializer.Serialize(_lastSceneSummary);
                    }
                    if (scrubbed == content) continue;
                    File.WriteAllText(path + ".tmp",scrubbed,new UTF8Encoding(false));
                    PortCompat.MoveFile(path + ".tmp", path, true);
                }
                _lastSceneSummary = null;
                LoadLastSceneSummary();
                LoadPersonaState();
                // Preserve the pending delete receipt if an unfamiliar or
                // unwritable draft file needs attention. Still purge history.
                if (!draftsPurged) return false;
                _autonomous.RemoveAll(t=>!ReferenceEquals(t,receipt) && (t.RecallId == receipt.RecallId || Matches(t)));
                string oldText=receipt.Text, oldEvidence=receipt.Evidence;
                receipt.Text=""; receipt.Evidence=""; receipt.LifecycleState="deleted";
                if (!SaveList("v4-native-autonomous-memory.json",_autonomous))
                {
                    receipt.LifecycleState="deleting";
                    receipt.Text=oldText; receipt.Evidence=oldEvidence;
                    return false;
                }
                return true;
            }
            catch (Exception error)
            {
                _experienceCache = null;
                InvalidateExperienceValidationView();
                NativeEventLog.Trace("memory.delete_incomplete","mod","system","memory purge needs retry",error.GetType().Name);
                return false;
            }
        }
    }

    private static void ReplaceLines(string path,IEnumerable<string> lines)
    {
        string temp=path+".tmp";
        File.WriteAllLines(temp,lines,new UTF8Encoding(false));
        PortCompat.MoveFile(temp, path, true);
    }
    private static string ScrubDiagnosticText(string content,HashSet<string> quotes,bool allOccurrences=false)
    {
        bool changed = false;
        string ScrubString(string value, int depth)
        {
            string original = value;
            if (quotes.Contains(value)) { changed = true; return "[removed]"; }
            if (depth < 8 && (value.TrimStart().StartsWith('{') || value.TrimStart().StartsWith('[')))
            {
                try
                {
                    bool before = changed;
                    changed = false;
                    JsonNode? nested = ScrubNode(JsonNode.Parse(value), depth + 1);
                    bool nestedChanged = changed;
                    changed |= before;
                    if (nestedChanged) return nested?.ToJsonString() ?? value;
                    return value;
                }
                catch (JsonException) { }
            }
            foreach (string quote in quotes.OrderByDescending(q=>q.Length))
                if (allOccurrences || quote.Length >= 4 || value == quote)
                    value=value.Replace(quote,"[removed]",StringComparison.Ordinal);
            changed |= value != original;
            return value;
        }
        JsonNode? ScrubNode(JsonNode? node, int depth)
        {
            if (node is JsonObject obj)
            {
                var copy = new JsonObject();
                foreach (var pair in obj) copy[pair.Key] = ScrubNode(pair.Value, depth);
                return copy;
            }
            if (node is JsonArray array)
                return new JsonArray(array.Select(item => ScrubNode(item, depth)).ToArray());
            if (node is JsonValue value && value.TryGetValue<string>(out string? s))
                return JsonValue.Create(ScrubString(s, depth));
            return node == null ? null : JsonNode.Parse(node.ToJsonString());
        }
        string ScrubJsonOrLine(string line)
        {
            changed = false;
            try
            {
                JsonNode? node = ScrubNode(JsonNode.Parse(line), 0);
                return changed ? node?.ToJsonString() ?? line : line;
            }
            catch (JsonException) { return ScrubString(line, 0); }
        }
        try
        {
            JsonNode? node = ScrubNode(JsonNode.Parse(content), 0);
            return changed ? node?.ToJsonString() ?? content : content;
        }
        catch (JsonException)
        {
            return string.Join("\n",content.Split('\n').Select(ScrubJsonOrLine));
        }
    }
    private static string Unquote(string text) => Clean(text).Trim('“','”','"');
    private static bool SameTarget(string left,string right) => string.Equals(left, right, StringComparison.Ordinal);

    // Read with the same key used by B1TurnMap, including legacy_unknown
    // autonomous/profile records. Pin the supplied edition, not a newer
    // same-ID edition that may have arrived before the tool was invoked.
    internal static string PrivateLineTurnKind(MemoryTurn turn) => B1Kind(turn);

    internal string PrivateLineSuppliedVersion(string kind, MemoryTurn supplied)
    {
        lock (_experienceLock) return SourceVersion(kind, supplied).Fingerprint;
    }

    internal string ComputePrivateLineEntityFingerprint(string kind, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        lock (_experienceLock)
        {
            if (kind == "paper")
            {
                var pStore = ResolvePaperStoreForRead(null);
                var p = pStore?.GetDeliveredSnapshot().FirstOrDefault(x => x.Id == id);
                return p == null ? "" : B1Hash(p.Text + "|" + p.RevisesPaperId);
            }
            using var _ = BeginBorrowedB1BooleanRead();
            BeginB1Read(borrowArchive: true);
            var turn = B1Turn(kind, id);
            return turn == null ? "" : SourceVersion(kind, turn).Fingerprint;
        }
    }

    internal bool AllowsOwnDraft(string name, string body, DateTimeOffset at)
    {
        lock (_experienceLock)
            return IsMentionTextAllowed(name) && IsMentionTextAllowed(body)
                && !SuppressedTextMatches(name, at) && !SuppressedTextMatches(body, at);
    }

    internal PrivateLineGuardOutcome EvaluatePrivateLineDependency(PrivateLineDependency dep)
        => EvaluatePrivateLineDependencies(new[] { dep });

    // Keep the whole decision on one version of the archive. Rebuilding the
    // borrowed validation map once per bubble penalizes the longest exchanges.
    internal PrivateLineGuardOutcome EvaluatePrivateLineDependencies(IReadOnlyList<PrivateLineDependency> dependencies)
    {
        lock (_experienceLock)
        {
            var suppressed = SuppressedExperienceIds();
            using var scope = BeginBorrowedB1BooleanRead();
            bool prepared = false;
            PrivateLineGuardOutcome result = new(PrivateLineValidity.Valid, "ok");
            foreach (var dep in dependencies)
            {
                if (dep.Kind == "room_file") continue;
                if (!prepared && dep.Kind is not ("paper" or "generated" or "encounter_draft" or "draft_clip" or "game_card"))
                {
                    BeginB1Read(borrowArchive: true);
                    prepared = true;
                }
                var status = CheckLineSource(dep, suppressed);
                if (status.Validity == PrivateLineValidity.PermanentlyInvalidated) return status;
                if (status.Validity == PrivateLineValidity.TemporarilyWithheld) result = status;
            }
            return result;
        }
    }

    private PrivateLineGuardOutcome CheckLineSource(PrivateLineDependency dep, HashSet<string> suppressed)
    {
        if (dep.Kind == "game_card") return CheckCard(dep);
        if (dep.Kind == "revisit_purpose") return CheckRevisitPurpose(dep);
        if (dep.Kind is "encounter_draft" or "draft_clip")
        {
            if (dep.Id.Length != 64 || dep.Fingerprint.Length != 64)
                return new(PrivateLineValidity.PermanentlyInvalidated, "invalid_draft_reference");
            try
            {
                var workspace = new SealedEncounterWorkspace(_root);
                var source = workspace.ResolveDraftSource(dep);
                if (source == null) return new(PrivateLineValidity.PermanentlyInvalidated, "draft_changed_or_withdrawn");
                var (meta, text) = source.Value;
                if (dep.Kind == "draft_clip")
                {
                    if (workspace.ReadClipping(meta) is not { } clip
                        || clip.Results.Any(r => SuppressedTextMatches(r.Material(), r.ObservedAt)))
                        return new(PrivateLineValidity.PermanentlyInvalidated, "draft_clipping_withdrawn");
                    if (clip.Results.Any(r => !IsMentionTextAllowed(r.Material())))
                        return new(PrivateLineValidity.TemporarilyWithheld, "clipping_mention_paused");
                }
                if (SuppressedTextMatches(text, meta.SavedAtUtc) || SuppressedTextMatches(meta.Name, meta.SavedAtUtc))
                    return new(PrivateLineValidity.PermanentlyInvalidated, "draft_withdrawn");
                return IsMentionTextAllowed(meta.Name) && IsMentionTextAllowed(text)
                    ? new(PrivateLineValidity.Valid, "ok")
                    : new(PrivateLineValidity.TemporarilyWithheld, "draft_mention_paused");
            }
            catch { return new(PrivateLineValidity.TemporarilyWithheld, "draft_unavailable"); }
        }
        if (dep.Kind == "generated")
        {
            if (!ValidGeneratedKey(dep.Id))
                return new(PrivateLineValidity.PermanentlyInvalidated, "generated_invalid");
            lock (_generatedRepliesLock)
            {
                try
                {
                    var source = LoadGenerated(dep.Id);
                    if (source == null || source.VersionFingerprint != dep.Fingerprint)
                        return new(PrivateLineValidity.PermanentlyInvalidated, "generated_missing_or_changed");
                    return QualifyGeneratedReply(source).Permitted
                        ? new(PrivateLineValidity.Valid, "ok")
                        : new(PrivateLineValidity.TemporarilyWithheld, "generated_unavailable");
                }
                catch { return new(PrivateLineValidity.TemporarilyWithheld, "generated_read_failed"); }
            }
        }
        if (suppressed.Contains(dep.Id))
            return new(PrivateLineValidity.PermanentlyInvalidated, "source_withdrawn:" + dep.Kind);

        if (dep.Kind == "paper")
        {
            var pStore = ResolvePaperStoreForRead(null);
            var p = pStore?.GetDeliveredSnapshot().FirstOrDefault(x => x.Id == dep.Id);
            if (p == null)
                return new(PrivateLineValidity.PermanentlyInvalidated, "paper_missing");
            if (dep.Fingerprint.Length > 0 && B1Hash(p.Text + "|" + p.RevisesPaperId) != dep.Fingerprint)
                return new(PrivateLineValidity.PermanentlyInvalidated, "paper_version_changed");
            return IsMentionTextAllowed(p.Text)
                ? new(PrivateLineValidity.Valid, "ok")
                : new(PrivateLineValidity.TemporarilyWithheld, "paper_mention_paused");
        }

        if (dep.Kind is "b1" or "trail_idea")
        {
            var doc = LoadB1();
            if (doc == null) return new(PrivateLineValidity.TemporarilyWithheld, "b1_unavailable");
            string mgmt = B1ManagementState(doc, dep.Id);
            if (doc.DeletedVersions.Contains(dep.Id) || mgmt is "withdrawn" or "deleting" or "deleted" or "suppressed")
                return new(PrivateLineValidity.PermanentlyInvalidated, "b1_withdrawn");
            var entry = FindB1(doc, dep.Id);
            if (entry == null)
                return new(PrivateLineValidity.PermanentlyInvalidated, "b1_missing");
            if (dep.Kind == "trail_idea" && TrailMaterial(doc, "b1", dep.Id)?.VersionFingerprint != dep.Fingerprint)
                return new(PrivateLineValidity.TemporarilyWithheld, "trail_source_changed");
            return IsMentionTextAllowed(entry.Text)
                ? new(PrivateLineValidity.Valid, "ok")
                : new(PrivateLineValidity.TemporarilyWithheld, "b1_mention_paused");
        }

        var turn = B1Turn(dep.Kind, dep.Id);
        if (turn == null)
            return new(PrivateLineValidity.PermanentlyInvalidated, "source_deleted_or_missing:" + dep.Kind);
        if (turn.SourceEventIds.Any(suppressed.Contains) || (turn.SourceEventId.Length > 0 && suppressed.Contains(turn.SourceEventId)))
            return new(PrivateLineValidity.PermanentlyInvalidated, "parent_source_withdrawn:" + dep.Kind);
        if (dep.Fingerprint.Length > 0 && SourceVersion(dep.Kind, turn).Fingerprint != dep.Fingerprint)
            return new(PrivateLineValidity.PermanentlyInvalidated, "source_version_changed:" + dep.Kind);
        if (!IsMentionAllowed(turn))
            return new(PrivateLineValidity.TemporarilyWithheld, "source_mention_paused:" + dep.Kind);
        if (dep.Kind is "day" or "record" && (!IsActiveLifecycle(turn) || !IsNativeSupplyAllowed(turn)
            || SuppressedTextMatches(turn.Text, turn.Timestamp) || turn.ContextDependencies.Any(d => !_b1Permission(d))
            || dep.Kind == "day" && (!_dreamsEnabled || !IsDayArtifactCurrent(turn))))
            return new(PrivateLineValidity.TemporarilyWithheld, "source_unavailable:" + dep.Kind);
        return new(PrivateLineValidity.Valid, "ok");
    }

    internal bool ParaphrasesPermanentlyRetractedSource(string draftText)
    {
        if (string.IsNullOrWhiteSpace(draftText)) return false;
        lock (_experienceLock)
        {
            var retractedTexts = _autonomous
                .Where(t => IsActiveLifecycle(t) && t.RequestKind is "forget" or "retract" or "delete")
                .SelectMany(t => new[] { t.Text, t.Evidence })
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToArray();
            if (retractedTexts.Length == 0) return false;
            var draftTokens = MemorySemantics.MatchingTokens(draftText);
            foreach (string r in retractedTexts)
            {
                if (draftText.Contains(r, StringComparison.Ordinal)) return true;
                var rTokens = MemorySemantics.MatchingTokens(r);
                if (rTokens.Count >= 2 && rTokens.Count(draftTokens.Contains) >= Math.Min(2, rTokens.Count))
                    return true;
            }
            return false;
        }
    }
}
