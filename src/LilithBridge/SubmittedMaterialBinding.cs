namespace LilithBridge;

// Final binding after the client may have refreshed its request materials.
internal static class SubmittedMaterialBinding
{
    internal static void Apply(ApiResult result, DialogueRequest? request,
        PaperSourceSnapshot initialSources, NativeMemoTarget? initialTarget,
        RoomDeliverySnapshot? initialRoom = null)
    {
        result.PaperSources = request?.SemanticMaterial?.PaperSourcesForReply(initialSources) ?? initialSources;
        if (request?.PendingNotes is { Presented: true } notes)
            result.PaperSources = notes.BindSources(result.PaperSources);
        if (request != null) result.PaperSources = request.BindPaperReads(result.PaperSources);
        // A present request owns its final target, including an intentional null.
        result.MemoAnnotationTarget = request == null ? initialTarget : request.MemoAnnotationTarget;
        RoomDeliverySnapshot? finalRoom = request?.SemanticMaterial != null
            ? request.SemanticMaterial.RoomSnapshotForReply(initialRoom)
            : (result.Response.Outcome != "cancelled" && result.Error.Length == 0 ? initialRoom : null);
        if (finalRoom != null)
        {
            result.PendingRoomChanges = finalRoom.PendingRoomChanges;
            result.ConsumedStageInteractionLine = finalRoom.StageInteractionLine;
            result.ConsumedStageInteractionSeq = finalRoom.StageInteractionSeq;
            result.ConsumedPocketDiscovery = finalRoom.PocketDiscovery;
            result.ConsumedCraftReveal = finalRoom.CraftReveal;
        }
        else if (request?.SemanticMaterial != null || initialRoom != null)
        {
            result.PendingRoomChanges = null;
            result.ConsumedStageInteractionLine = "";
            result.ConsumedStageInteractionSeq = 0;
            result.ConsumedPocketDiscovery = null;
            result.ConsumedCraftReveal = null;
        }
    }
}
