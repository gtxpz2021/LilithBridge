using System;
using System.Linq;

namespace LilithBridge;

internal sealed partial class MemoryStore
{
    // Only a live, automatically selected conversation can look one record
    // beyond its accounting window. Explicit readings and original-word pairs
    // keep their own scope. The extra input never selects a topic or a family.
    private const int B1SceneLimit = 3600;
    // This input can next appear in a complete exchange alongside a thought
    // written later than the exchange. Bind only matching supplied versions;
    // a citation by itself can't prove the bounds of the earlier scene.
    internal sealed record ReadingOverlap(string ThoughtKey,string InputKey,bool Cited);

    private static ReadingOverlap? SameFollowingInput(B1Entry? target, B1Packet now)
    {
        if (target == null || !HasTrailWindow(target) || B1Following(target.Packet) is not {} old
            || old.Origin != "user" || old.Ref.Kind != "utterance" || old.SuppliedRanges != null
            || !now.Materials.Any(m => m.DependencyRole == "trigger" && m.Ref == old.Ref
                && m.At == old.At && m.VersionFingerprint == old.VersionFingerprint && m.Text == old.Text))
            return null;
        bool cited = target.Sources.Any(r => r.Key == old.Ref.Key && r.Sha256 == old.Ref.Sha256);
        return new("b1:" + target.Version,old.Ref.Key,cited);
    }

    private const string FollowingRole = "following_input";

    private static B1Material? B1Following(B1Packet packet) =>
        packet.Materials.FirstOrDefault(m => m.DependencyRole == FollowingRole);

    private NextLine? B1NextLine(B1Packet packet, string end)
    {
        if (NextReflectionLine(end) is not {} pair) return null;
        // The 3600-character cut may have omitted part of this exchange.
        // A trigger or an answer elsewhere in the footprint isn't enough.
        var scene = packet.Materials.Where(m => m.Ref.Kind == "utterance"
            && m.DependencyRole is "trigger" or "context").ToArray();
        if (scene.Sum(m => (long)m.Text.Length) + pair.Input.Text.Length > B1SceneLimit) return null;
        return scene.Select(m => m.Ref.Version).TakeLast(pair.Group.EventIds.Length)
            .SequenceEqual(pair.Group.EventIds) ? pair : null;
    }

    private bool B1FollowingCurrent(B1Packet packet)
    {
        if (B1Following(packet) is not {} line) return true;
        var end = packet.Materials.LastOrDefault(m => m.DependencyRole == "context" && m.Ref.Kind == "utterance");
        return end != null && B1NextLine(packet,end.Ref.Version)?.Input.EventId == line.Ref.Version;
    }

    private B1ReconsiderationOwner WithFollowingLine(B1ReconsiderationOwner selected,
        ReflectionPreparation preparation, B1ReflectionWork? recovery = null)
    {
        var window = preparation.Window;
        if (selected.OriginalWordsOnly || !selected.ExperienceAnchored
            || window.LastOrDefault() is not { Role: "assistant", Origin: "model" } end
            || end.SessionId != (recovery?.OriginalSession ?? _sessionId)
            || recovery != null && recovery.FollowingInput == null) return selected;
        var enriched = selected.Boundary(() =>
        {
            lock (_experienceLock)
            {
                using var context = BeginB1ReadOnlyContext("", selected.Config);
                var packet = selected.Packet;
                if (!selected.Live() || B1NextLine(packet,end.EventId) is not {} pair
                    || recovery != null && recovery.FollowingInput != pair.Input.EventId
                    || packet.Materials.Any(m => m.Ref.Kind == "utterance" && m.Ref.Version == pair.Input.EventId))
                    return selected;
                BeginB1Read();
                var doc = ReadB1Storage(true,initializeMissing:false);
                if (doc == null || CurrentLogicalMessageCatalog().FindByEvent(pair.Input.EventId) is not {} unit
                    || ReflectionWords(doc,unit,FollowingRole,B1ReplyPermission(doc)) is not { Length: 1 } words
                    || words[0].Ref.Version != pair.Input.EventId || words[0].Text != pair.Input.Text) return selected;
                var extended = new B1Packet {
                    Id = packet.Id, FocusStatus = packet.FocusStatus, SearchMode = packet.SearchMode,
                    Materials = packet.Materials.Concat(words).ToList(),
                    Footprint = packet.Footprint.Append(words[0].Ref with { Purpose = "permission" }).ToList()
                };
                AssignReflectionRefs(extended);
                var result = new B1ReconsiderationOwner(this,selected.Config,selected.OpportunityId,extended,preparation.Token)
                    { BeforeReply = selected.BeforeReply, Overlap = selected.Overlap };
                if (result.ControlGeneration != selected.ControlGeneration
                    || B1ReflectionMaterial(result).Length > B1MaterialLimit)
                {
                    result.Dispose();
                    return selected;
                }
                result.StartLifetime();
                if (result.Live()) return result;
                result.Dispose();
                return selected;
            }
        });
        if (!ReferenceEquals(selected,enriched)) selected.Dispose();
        return enriched;
    }
}
