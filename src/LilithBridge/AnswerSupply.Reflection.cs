using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    internal sealed record AnswerProof(string Key, string Version, string ReplyRef, SuppliedLine Old);

    // A single optional cross-window source. Prior sources, the whole window
    // and the semantic spark have already received their places. Never displace
    // one to make a provenance claim.
    private B1ReconsiderationOwner WithAnswerSupply(B1ReconsiderationOwner owner, B1Document doc,
        LogicalDialogueCatalog catalog, Func<string,bool> allowed, CancellationToken cancellation)
    {
        var packet = owner.Packet;
        var cfg = owner.Config;
        if (!cfg.InterventionInquiryEnabled || !GeneratedConfigAllows(cfg) || !ExchangeReadAllowed("",cfg,false)
            || packet.Materials.Any(m => m.DependencyRole == "trigger" && MemorySemantics.SkipAutomaticRecall(m.Text)))
            return owner;

        var answers = packet.Materials.Where(m => m.DependencyRole == "context" && m.Origin == "model"
                && m.Ref.Kind == "utterance").Select(m => catalog.FindByEvent(m.Ref.Version))
            .OfType<LogicalDialogueUnit>().Where(u => u.RequestId.Length > 0)
            .DistinctBy(u => u.Key).Reverse().ToArray();
        if (answers.Length == 0) return owner;
        var generations = ReadGeneratedReplyGroups(new HashSet<string>(),
            answers.Select(u => u.RequestId).ToHashSet(StringComparer.Ordinal), cancellation);
        foreach (var answer in answers)
        {
            if (MatchReplyUnit(answer,generations) is not {} gen) continue;
            var reply = packet.Materials.First(m => m.Ref.Kind == "utterance" && m.Ref.Version == answer.AnchorEventId);
            foreach (var old in WordsBeforeAnswer(answer,gen,catalog).Where(x => x.Score > 0).OrderByDescending(x => x.Score))
            {
                if (packet.Materials.Any(m => m.Ref.Kind == "utterance" && m.Ref.Version == old.Unit.AnchorEventId)
                    || ReflectionWords(doc,old.Unit,"answer_supply",allowed) is not { Length: 1 } parts) continue;
                var extended = new B1Packet {
                    Id = packet.Id, FocusStatus = packet.FocusStatus, SearchMode = packet.SearchMode,
                    Materials = packet.Materials.Concat(parts).ToList(),
                    Footprint = packet.Footprint.Append(parts[0].Ref with { Purpose = "permission" }).ToList()
                };
                AssignReflectionRefs(extended);
                var result = new B1ReconsiderationOwner(this, cfg, owner.OpportunityId, extended, cancellation) {
                    Overlap = owner.Overlap,
                    BeforeReply = new(gen.Key,gen.VersionFingerprint,ReflectionUnitKey(reply),old.Receipt)
                };
                return B1ReflectionMaterial(result).Length <= B1MaterialLimit ? result : owner;
            }
        }
        return owner;
    }

    private bool AnswerProofCurrent(B1ReconsiderationOwner owner)
    {
        if (owner.BeforeReply is not {} proof) return true;
        using var context = BeginB1ReadOnlyContext("",owner.Config);
        return owner.Config.InterventionInquiryEnabled && ExchangeReadAllowed("",owner.Config,false)
            && GetExactGeneratedReply(proof.Key,"",owner.Config)?.VersionFingerprint == proof.Version
            && CurrentLogicalMessageCatalog().FindByEvent(proof.Old.Event) is {} old && OldWordsCurrent(proof.Old,old);
    }
}
