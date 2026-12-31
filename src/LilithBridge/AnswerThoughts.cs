using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LilithBridge;

// Only an exact B1 version and a seal of immutable fields. State/head and
// permissions can change. Neither a new head nor a neighbour may replace it.
internal sealed record SuppliedThought(string Version, string Seal, string? Mark)
{
    internal static string Identity(B1Material m) => MemoryStore.B1Hash(JsonSerializer.Serialize(new {
        m.Ref.Version, m.LogicalId, m.Revision, m.Text, m.Scope, m.Nature, m.Conditions,
        m.Origin, m.At, m.Relation, m.Target
    }));

    // Mirror only the two status labels printed by B1ReadableView.MetaOf.
    internal static string? PrintedState(B1Material m) =>
        m.State.Contains("settled",StringComparison.Ordinal) ? "曾收起" :
        m.State.StartsWith("historical_retained",StringComparison.Ordinal) ? "历史旧版" : null;
}

internal sealed partial class DialogueRequest
{
    private SuppliedThought[]? SentAnswerThoughts(ApiResult envelope,string wire)
    {
        if (!CanReadOwnReplies || !CanReadTrail || !PendingPayloadIncludesB1 || RequestConfig.IsOpenAI
            || RequestConfig.IsLocal || !SourceEnvelope || envelope.ReadableB1SentView is not {} view
            || !ReferenceEquals(view,ReadableB1) || B1Packet is not {} packet
            || !packet.Materials.Any(m => m.Ref.Kind == "b1")
            || !view.ValidatePayload(wire,packet)) return null;

        // Natural Item() renders B1 inline. RequestSourceBody.Match accepts
        // utterances only. Reject any run, fragment, omission or address alone.
        var lines = packet.Materials.Where(m => m.Ref.Kind == "b1" && m.ReplyRunFirst == null
                && m.Text.Length > 0 && Guid.TryParseExact(m.Ref.Version,"N",out _)
                && m.Ref.Sha256 == MemoryStore.B1Hash(m.Text)
                && (m.SuppliedRanges == null || m.SuppliedRanges.Count == 0
                    || m.SuppliedRanges.Count == 1 && m.SuppliedRanges[0].Offset == 0
                        && m.SuppliedRanges[0].TotalChars == m.Text.Length && m.SuppliedRanges[0].Chars == m.Text.Length)
                && view.Text.Contains(" " + m.Text + "\n",StringComparison.Ordinal))
            .GroupBy(m => m.Ref.Version,StringComparer.Ordinal).Where(g => g.Count() == 1)
            .Select(g => g.Single()).Take(24)
            .Select(m => new SuppliedThought(m.Ref.Version,SuppliedThought.Identity(m),SuppliedThought.PrintedState(m)))
            .ToArray();
        return lines.Length == 0 ? null : lines;
    }
}

internal sealed record AnswerThought(SuppliedThought Receipt, B1Material Body)
{
    internal static void Render(JsonObject row, AnswerThought[] thoughts)
    {
        row["随这次答话请求呈现的笔记"] = JsonSerializer.SerializeToNode(new {
            说明 = "只列当时送到的部分笔记，保留那一版。不能据此断定你主动查过、采用了或今天仍这样想。",
            笔记 = thoughts.Select(t => new {
                原版 = t.Body.Text, 记录于 = t.Body.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                当时标注 = t.Receipt.Mark, 性质 = t.Body.Nature, 范围 = t.Body.Scope,
                条件 = t.Body.Conditions, 再读 = new { scope="my_thoughts", @ref=t.Body.Ref.Key }
            })
        },ReviewContext.Json);
    }
}

internal sealed partial class MemoryStore
{
    private AnswerThought? ResolveAnswerThought(SuppliedThought? receipt, B1Document doc)
    {
        if (receipt == null || !Guid.TryParseExact(receipt.Version,"N",out _)
            || receipt.Mark is not (null or "曾收起" or "历史旧版")
            || TrailMaterial(doc,"b1",receipt.Version) is not {} m
            || m.Text.Length + m.Scope.Length + m.Conditions.Length > 800
            || SuppliedThought.Identity(m) != receipt.Seal) return null;
        return new(receipt,m);
    }

    // The focused answer may draw a maximum of two notes from the same
    // record budget as the adjacent pairs and any earlier utterance.
    private void AttachAnswerThoughts(DialogueRequest owner,BridgeConfig cfg,List<LogicalDialogueUnit> pairs,
        List<ReplySetting> settings,IReadOnlyList<GeneratedReplySnapshot> generated,int budget)
    {
        if (budget < 3 || owner.IsAutonomousImpulse || !owner.CanReadTrail
            || !TrailAllowed(cfg,owner.ReviewCurrentText,false)) return;
        for (int n=settings.Count-1; n>=0; --n)
        {
            var answer = pairs[2*n+1];
            if (MatchReplyUnit(answer,generated)?.ReadMetadata.Conditions?.Thoughts is not { Length: >0 and <=24 } receipts)
                continue;
            int room = budget - pairs.Count;
            bool release = room == 0 && n > 0 && settings[0].Before == null;
            if (room <= 0 && !release) return;
            using var session = BeginOrReuseB1ReadSession();
            BeginB1Read(borrowArchive:true);
            if (ReadB1Storage(true,initializeMissing:false) is not {} doc) return;
            var linked = receipts.Select(r => ResolveAnswerThought(r,doc)).OfType<AnswerThought>()
                .DistinctBy(t => t.Receipt.Version)
                .OrderByDescending(t => EchoStrength(answer.Text,t.Body.Text))
                .Take(release ? 2 : Math.Min(2,room)).ToArray();
            if (linked.Length == 0) continue;
            if (release)
            {
                pairs.RemoveRange(0,2);
                settings.RemoveAt(0);
                for (int j=0; j<settings.Count; j++)
                    if (settings[j].EarlierIndex is int i) settings[j] = settings[j] with { EarlierIndex=i-2 };
                n--;
            }
            settings[n] = settings[n] with { Thoughts=linked };
            return;
        }
    }

    private bool AnswerThoughtsCurrent(IReadOnlyList<ReplySetting> settings,int pages,string query,
        BridgeConfig cfg,bool program)
    {
        if (!settings.Any(s => s.Thoughts != null)) return true;
        if (program || !TrailAllowed(cfg,query,false)
            || pages + settings.Sum(s => s.Thoughts?.Length ?? 0) > cfg.ReviewMaxRecords) return false;
        using var session = BeginOrReuseB1ReadSession();
        BeginB1Read(borrowArchive:true);
        if (ReadB1Storage(true,initializeMissing:false) is not {} doc) return false;
        foreach (var row in settings)
            if (row.Thoughts is {} notes)
                foreach (var t in notes)
                    if (ResolveAnswerThought(t.Receipt,doc) is not {} now
                        || now.Body.VersionFingerprint != t.Body.VersionFingerprint) return false;
        return true;
    }
}
