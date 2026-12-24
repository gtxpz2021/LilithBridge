using System;
using System.Collections.Generic;
using System.Linq;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    private readonly Dictionary<string, SealedTextEnvelopeMeta> _openedLetters = new(StringComparer.Ordinal);
    private bool CanUseOpenedLetter => CanCompute && !IsAutonomousImpulse && CanUseEncounterText;
    internal string[] LetterKeys => CanUseOpenedLetter ? _openedLetters.Keys.ToArray() : Array.Empty<string>();

    internal string? OfferOpenedLetter(SealedEncounterWorkspace workspace, SealedTextEnvelopeMeta item)
    {
        if (!CanUseOpenedLetter || !item.Opened || !ReferenceEquals(EncounterWorkspace, workspace)) return null;
        foreach (var pair in _openedLetters)
            if (pair.Value == item) return pair.Key;
        string id = "#letter" + (_openedLetters.Count + 1);
        _openedLetters.Add(id, item);
        return id;
    }

    internal CellInput? OpenedLetter(string key) =>
        CanUseOpenedLetter && _openedLetters.TryGetValue(key, out var item) ? EncounterWorkspace?.ReopenForWork(item) : null;

    // The receipt, after clipping, is also a possible input. No second
    // search, new archive permission, generated summary or implicit action.
    private readonly Dictionary<string, (ReviewToolOutcome Proof, string? Answer)> _readings = new(StringComparer.Ordinal);
    private int _readingCount;
    internal string[] ReadingKeys => _readings.Keys.ToArray();
    internal string ReadingGuide => _readingCount == 0 ? "" : " " + string.Join("、", _readings.Keys)
        + " 为本轮回看材料。#seen 加编号是回执 JSON。"
        + (_readings.Values.Any(v => v.Proof.ThoughtRead != null)
            ? "单条想法的正文在 JSON.parse(files[i].text).records[0].text。" : "")
        + (_readingCount == _readings.Count ? "" : "带 .answer 的只有那次你已显示的气泡原文。")
        + "可用 save_as 和 note 留下程序和用法，日后用 list 找回，回看材料另选。";

    internal void OfferReading(ReviewToolOutcome outcome)
    {
        if (!CanCompute || outcome.SourceSnapshot == null || outcome.IsControlReceipt || outcome.InspectionBodiesOmitted
            || outcome.SuppliesPriorThought || outcome.Json.Length is 0 or > CellFiles.MaxInputBytes
            || _readings.Values.Any(v => v.Proof.Json == outcome.Json)) return;
        if (outcome.ThoughtRead is { } page)
        {
            // The packet keeps full turns even for a directory, a clipped body,
            // or a repeat pointer. Only the registered record itself is input.
            if (page.Status != "ok" || !ReviewToolEnabled || !ChatHistorySnapshots.Contains(outcome.SourceSnapshot)
                || ReviewSuppliedText.LastOrDefault() != outcome.Json || page.DataVersion != outcome.ReadDataVersion) return;
            if (page.Options.Scope == "focus" && Future?.Via == "try_once"
                && outcome.Json == DeepSeekClient.ThoughtReadJson(page, this)) _readingDirectory = outcome;
            if (page is not { Options.Scope: "record", Items.Count: 1 }) return;
            var item = page.Items[0];
            if (item.Material.Ref.Kind is not ("note" or "lesson" or "reading")
                || item.Material.Ref.Key != page.Options.Reference || item.Material.VersionFingerprint != page.RequestedVersion
                || item.Offset != 0 || item.NextOffset != null || item.Text.Length == 0 || item.Text != item.Turn.Text
                || outcome.Json != DeepSeekClient.ThoughtReadJson(page, this)) return;
            _readings.Add("#seen" + ++_readingCount, (outcome, null));
            if (CanLeaveLine)
            {
                var source = new PrivateLineDependency(item.Material.Ref.Kind, item.Turn.EventId, item.Material.VersionFingerprint);
                if (!PrivateLineToolDependencies.Contains(source)) PrivateLineToolDependencies.Add(source);
            }
            return;
        }
        var spoken = outcome.ExperienceTraversal?.ReadTurns().DistinctBy(t => t.EventId).ToArray()
            ?? outcome.LogicalMessage?.ActualSourceRecords ?? outcome.SourceRecords;
        if (spoken == null || spoken.Count == 0
            || (outcome.ExperienceTraversal == null && outcome.LogicalMessage == null
                && outcome.SourceViews?.Any(v => v.Text.Length > 0) != true)) return;
        KeepReadPoints(outcome, spoken);
        string key = "#seen" + ++_readingCount;
        _readings.Add(key, (outcome, null));
        // The same text-reading program can work on a displayed reply. Bind
        // it to the exact delivered receipt, never a trial or a repeat pointer.
        if (outcome.LogicalMessage is { Status: "ok", Then.Tried: false, Pages.Count: >= 2 } scene
            && scene.Pages[1] is { BodyIncluded: true, Offset: 0, NextOffset: null,
                Unit: { Role: "assistant", Origin: "model", IsMessage: true, HeadKnown: true, HasGaps: false } } reply
            && reply.Text == reply.Unit.Text && scene.Pages.All(p => p.BodyIncluded)
            && MemoryStore.SemanticTextHash(outcome.Json) == outcome.ReadDataVersion)
            _readings.Add(key + ".answer", (outcome, reply.Text));
    }

    // Two searches may have located both pieces, one still folded. Only
    // on the occasion she chose can the last step open that exact edition.
    // The directory never becomes a JS input, nor do we choose the record.
    private ReviewToolOutcome? _readingDirectory;
    internal string[] ReadingLocators()
    {
        if (_readingDirectory is not { ThoughtRead: { } page, SourceSnapshot: { } snapshot }
            || IsAutonomousImpulse || Future?.Via != "try_once" || !CanReadPreviousConversation
            || ReviewCalls != ReviewContext.MaxCallsPerTurn || (ReviewBudget?.Calls ?? ReviewCalls) != ReviewCalls
            || CanFinishPreviousReply || ReviewHttpLeft < 1 || !ChatHistorySnapshots.Contains(snapshot)
            || ReadingAtHand is not { NeedsReading: true } method || method.Resolve(this) == null
            || !ReviewSupplyPermitted() || !snapshot.IsPermitted()) return Array.Empty<string>();
        var missing = method.Inputs.Where(k => KeptReading.IsReview(k) && !ReadingKeys.Any(id => ReviewInputType(id) == k)).ToArray();
        if (missing.Length != 1 || method.Inputs.Count(KeptReading.IsReview) < 2) return Array.Empty<string>();
        return page.Items.Where(i => i.Material.Ref.Kind is "note" or "lesson" or "reading"
                && "#review." + i.Material.Ref.Kind == missing[0])
            .Select(i => _reviewAliasesByHandle.TryGetValue(new("thought", i.Material.Ref.Key, "", i.Material.VersionFingerprint),
                out var alias) ? alias : "").Where(alias => alias.Length > 0).ToArray();
    }

    internal bool CanFinishReading(ReviewToolArgs? step) =>
        step is { Mode: "thought", ThoughtDomain: "reflection", OperationId.Length: 0, Query.Length: 0,
            HistoryOptions: { Scope: "record", Offset: 0, Cursor.Length: 0 } read }
        && ReadingLocators().Any(alias => TryResolveReviewHandle(alias, out var handle)
            && handle?.HistoryRef == read.Reference && handle.VersionFingerprint == step.ThoughtVersion);

    internal CellInput? Reading(string key)
    {
        if (!CanCompute || !_readings.TryGetValue(key, out var read) || !ReviewSupplyPermitted()
            || read.Proof.SourceSnapshot?.IsPermitted() != true) return null;
        return new(key, read.Answer ?? read.Proof.Json);
    }
}
