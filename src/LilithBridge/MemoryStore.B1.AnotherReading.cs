using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // An existing turn may be used differently. No follow-up job, countdown,
    // urgency, backfill of old entries, or extra HTTP request is created.
    internal const string AnotherReadingMode="two_occasions_original_words";
    internal const string AnotherReadingPrompt=
        "你是莉莉丝。这里有两次提交的记录。中间发生过的事未必在这里。现在读起来，你有什么想法？"
        +"愿意给自己留一两句话就写 {\"b1\":\"你的话\"}，两次记录会一起夹在旁边。想留个问题也好。"
        +"没什么要写，回 {\"b1\":null} 就好。只回这一行 JSON。";

    private static bool ReadingPairPermitted(B1Material earlier,IReadOnlyList<B1Material> later) =>
        earlier.Ref.Kind=="utterance" && earlier.Origin=="user" && earlier.Text.Length is >0 and <=600
        && earlier.DependencyRole is "prior_source_anchor" or "shared_origin"
        && later.Count==1 && later.All(m=>m.Ref.Kind=="utterance" && m.Origin=="user"
            && m.DependencyRole=="trigger" && m.At>earlier.At && m.Ref.Version!=earlier.Ref.Version);

    private static string OriginalWords(B1ReconsiderationOwner owner)
    {
        var p=owner.Packet;
        var names=p.ShortRefs.ToDictionary(kv=>kv.Value.Key,kv=>kv.Key,StringComparer.Ordinal);
        object Row(B1Material m, bool labelled) => labelled
            ? new { at = m.At, speaker = "user",
                speaker_label = m.SubmissionLabel ?? m.InputSource ?? "玩家（输入方式未记录）",
                text = m.Text, source_ref = names[m.Ref.Key] }
            : new { at = m.At, speaker = "user", text = m.Text, source_ref = names[m.Ref.Key] };
        string Render(bool labelled) => JsonSerializer.Serialize(new {
            work_kind="experience_anchored_b1_retrospective",original_words_only=true,
            prior_source_anchor=Row(p.Materials[0], labelled),
            recent_utterances=p.Materials.Skip(1).Select(m => Row(m, labelled))
        },DialogueMaterialEnvelope.DataJson);
        // A little extra metadata must not change which two records qualify.
        // Keep the complete original rows together at the existing size limit.
        string result = Render(true);
        return result.Length <= B1MaterialLimit ? result : Render(false);
    }

    // The older interpretation points to an occasion. It is a permission
    // dependency, not a quotation, visible premise, target, or source of the
    // new writing. The two sets of words were already independently resolved.
    private B1ReconsiderationOwner? FromOriginalWords(B1ReconsiderationOwner prior,B1Material earlier,
        IReadOnlyList<B1Material> later,CancellationToken token)
    {
        if(!prior.Live() || prior.TargetMaterial is not {} cue || !ReadingPairPermitted(earlier,later))return null;
        var pages=new[]{earlier with {DependencyRole="prior_source_anchor"}}.Concat(later).ToList();
        var packet=new B1Packet {
            Id=prior.StepId, SearchMode=AnotherReadingMode, FocusStatus="experience_anchored_formation",
            Materials=pages,
            Footprint=pages.Select(m=>m.Ref with {Purpose="permission"})
                .Concat(new[]{cue.Ref with {Purpose="permission"}}).ToList()
        };
        B1Continuity.AssignShortRefs(packet);
        var opened=new B1ReconsiderationOwner(this,prior.Config,prior.OpportunityId,packet,token){ReadingCue=cue};
        opened.StartLifetime();
        if(opened.Live() && opened.ControlGeneration==prior.ControlGeneration
            && OriginalWords(opened).Length<=B1MaterialLimit)return opened;
        opened.Dispose();
        return null;
    }

    // The purpose of a second reading is to set a recurring interpretation
    // aside. Inclusion in a saved packet is not endorsement. Count only
    // packets whose parent entry and source chain are still readable now.
    private bool RepeatedInReadableNotes(B1Document doc, B1Material head, BridgeConfig config)
    {
        var candidates = doc.Entries.Where(e => e.At > head.At && e.Packet.SearchMode != AnotherReadingMode
            && !IsB1ManagedInactiveState(B1ManagementState(doc, e.Version))
            && e.Packet.Materials.Any(m => m.Ref.Kind == "b1" && m.Ref.Version == head.Ref.Version && m.Text == head.Text));
        if (!candidates.Skip(1).Any()) return false;

        using var context = BeginB1ReadOnlyContext("", config);
        BeginB1Read(borrowArchive: true);
        // A failed dependency check must not mark it visited for a later candidate.
        return candidates.Where(e => SelectionTargetAvailable(doc, e.Version, new())).Skip(1).Any();
    }

    // Only for the automatic, experience-anchored path. A direct request to
    // revisit a thought or to read its history continues to show that thought.
    private B1ReconsiderationOwner? AnotherReading(B1Document doc,B1ReconsiderationOwner original,CancellationToken token)
    {
        var scene=original.Packet.Materials;
        // A pair omits the rest of the scene. Keep an independently retrieved
        // source and the reply together when the authorized packet already fits.
        // If it does not fit, the normal bounded pair is still available.
        if (scene.Any(m => m.DependencyRole == "latent_spark_candidate")
            && B1ReflectionMaterial(original).Length <= B1MaterialLimit) return null;
        var head=original.TargetMaterial;
        if(head==null || head.OriginKeys.Length==0)return null;
        var old=scene.Where(m=>m.Origin=="user" && m.DependencyRole is "prior_source_anchor" or "shared_origin").ToArray();
        if(old.Length==0)return null;
        var voices=scene.Where(m=>m.Ref.Kind=="utterance" && m.DependencyRole=="trigger").ToArray();
        if(voices.Length==0)return null;
        var shared=B1SourceRelations.InCommon(scene).ToHashSet(StringComparer.Ordinal);
        var roots=head.OriginKeys.Split('\u001f').ToHashSet(StringComparer.Ordinal);
        bool? recurring=null;
        foreach(var anchor in old.OrderByDescending(m=>shared.Contains(m.Ref.Version)))
        {
            if(!roots.Contains("u"+anchor.Ref.Version))continue;
            // A reading cannot be used to initiate another reading of its
            // own source. A newly written page cannot vote for itself.
            if(doc.Entries.Any(e=>e.Packet.SearchMode==AnotherReadingMode && e.Packet.Materials
                .Any(m=>m.DependencyRole=="prior_source_anchor" && m.Ref.Version==anchor.Ref.Version)))continue;
            if(!shared.Contains(anchor.Ref.Version))
            {
                recurring??=RepeatedInReadableNotes(doc,head,original.Config);
                if(!recurring.Value)continue;
            }
            var then=B1SearchTokens(anchor.Text).Where(B1DiscoveryContent).ToHashSet(StringComparer.Ordinal);
            // The selected thought alone cannot supply the match. There must
            // also be a bridge between two actual player utterances.
            // Bind the matching pair, never an unrelated third remark that
            // happened to sit between them in the same reflection window.
            var corrections=B1CorrectingUtterances(anchor.Ref.Version).ToHashSet(StringComparer.Ordinal);
            var later=voices.Where(m=>!roots.Contains("u"+m.Ref.Version) && m.Text.Trim()!=anchor.Text.Trim()
                    && m.At>anchor.At && !MemorySemantics.IsLowInfoGreetingOrFiller(m.Text))
                .Select(m=>(message:m, correction:corrections.Contains(m.Ref.Version),
                    hits:B1SearchTokens(m.Text).Where(B1DiscoveryContent).Distinct().Count(then.Contains)))
                .Where(v=>v.correction || v.hits>=2)
                .OrderByDescending(v=>v.correction).ThenByDescending(v=>v.message.At)
                .Select(v=>v.message).FirstOrDefault();
            if(later==null)continue;
            return FromOriginalWords(original,anchor,new[]{later},token);
        }
        return null;
    }
}
