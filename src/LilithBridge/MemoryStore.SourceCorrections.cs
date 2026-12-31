using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    private Dictionary<string, List<string>> _readSourceCorrections = new(StringComparer.Ordinal);
    private static bool IsAuthoritativeStoredCorrection(MemoryTurn c) => c.Kind != "source.correction";

    private UserMemoryOperationResult ApplyRawSourceCorrection(MemoryTurn input, string original)
    {
        lock (_experienceLock)
        {
            if (!_longTermEnabled || !_experienceArchiveEnabled || !VerifyUserEvidence(input.EventId, input.Text))
                return new(false, "source_unavailable", "更正尚未可靠记录。");
            if (_autonomous.Any(t => t.OperationId == input.EventId && t.RequestKind == "correct"
                    && IsAuthoritativeStoredCorrection(t)))
                return new(true, "already_applied", "这条来源更正已记录，仍按现存版本读取。");
            var targets = ReadExperiences().Where(t => t.Role == "user" && t.Origin == "user"
                && t.DeliveryState == "received" && t.EventId != input.EventId && t.Timestamp < input.Timestamp
                && t.Text == original && ParseUserMemoryCommand(t.Text) == null && ParseB1ManagementCommand(t.Text) == null)
                .GroupBy(t => t.EventId, StringComparer.Ordinal).Select(g => g.First()).ToList();
            if (targets.Count != 1)
                return new(false, targets.Count > 1 ? "source_target_ambiguous" : "source_target_not_found",
                    "没有找到唯一匹配的完整旧原话，未建立更正关系。", Candidates: targets.Count);
            var target = targets[0];
            if (!IsMentionAllowed(target) || !IsNativeSupplyAllowed(target) || SuppressedExperienceIds().Contains(target.EventId))
                return new(false, "source_unavailable", "旧来源当前不可用。");
            var link = new MemoryTurn
            {
                EventId = Guid.NewGuid().ToString("N"), RecallId = "source-" + target.EventId, Revision = 1,
                OperationId = input.EventId, SourceEventId = input.EventId, SourceEventIds = new[] { target.EventId, input.EventId },
                RequestKind = "correct", Kind = "source.full_correction", Role = "user", Origin = "user",
                Source = "explicit_user", Text = input.Text, Evidence = input.Text, Validity = "user_reported",
                LifecycleState = "active", Tier = "archival", Timestamp = input.Timestamp
            };
            _autonomous.Add(link);
            if (!SaveList("v4-native-autonomous-memory.json", _autonomous))
            {
                _autonomous.Remove(link);
                return new(false, "persistence_failed", "来源关系未保存，原话未改。");
            }
            return new(true, "source_corrected", "已将这次更正和原话相连，原文保留。", link.RecallId,
                link.Revision, Match: "exact_complete_utterance", Candidates: 1);
        }
    }

    // Read durable bindings, including those written by earlier builds. Re-parsing
    // chat here used to turn a quoted line or a failed write into a correction.
    private IEnumerable<(string Old, string Later)> RecordedSourceLinks()
    {
        foreach (var receipt in _autonomous)
        {
            if (receipt.Kind != "source.full_correction" || receipt.RequestKind != "correct"
                || !IsActiveLifecycle(receipt) || receipt.SourceEventId.Length == 0
                || receipt.SourceEventId != receipt.OperationId || receipt.SourceEventIds.Length != 2
                || receipt.SourceEventIds[1] != receipt.SourceEventId || receipt.SourceEventIds[0] == receipt.SourceEventId)
                continue;
            yield return (receipt.SourceEventIds[0], receipt.SourceEventId);
        }
    }

    private void BuildRawSourceCorrectionReadView()
    {
        _readSourceCorrections = RecordedSourceLinks().Where(link =>
            B1Turn("utterance", link.Old) is { Role: "user", Origin: "user", DeliveryState: "received" }
            && B1Turn("utterance", link.Later) is { Role: "user", Origin: "user", DeliveryState: "received" })
            .GroupBy(link => link.Old, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(link => link.Later).Distinct().ToList(), StringComparer.Ordinal);
    }

    private bool HasRawSourceCorrection(string id) => RecordedSourceLinks().Any(link => link.Old == id);
    private bool IsExactReadCorrection(string old, string later) =>
        _readSourceCorrections.TryGetValue(old, out var ids) && ids.Contains(later);
}
