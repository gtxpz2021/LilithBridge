using System;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

internal sealed partial class BridgeController
{
    [HideFromIl2Cpp]
    internal bool TryHandleMemoryCommand(MemoryTurn? input)
    {
        if (input == null)
            return false;
        NativeEventLog.Flush();
        string? priorWork = _reflectionWindow.Snapshot.Work?.Request.RequestId;
        UserMemoryOperationResult? outcome = _memory.TryApplyUserMemoryCommand(input);
        if (outcome == null)
            return false;
        _memory.CloseLocalManagementInput(input);
        if (_reflectionPreparation is { } owner
            && (priorWork != null && _reflectionWindow.Snapshot.Work == null
                || !_memory.ReflectionPreparationCurrent(owner)))
            CancelReflectionPreparation("memory_source_removed");
        // A local transaction has no generated utterance or delivery lifecycle.
        _saveStatus.ShowMemoryReceipt(outcome);
        if (outcome.RemovedTexts is { Length: > 0 } texts)
        {
            _sessionState.RecentEvents.RemoveAll(e => _memory.IsExperienceSuppressed(e.EventId)
                || Array.Exists(texts,t => t.Length >= 4 && e.Details.Contains(t,StringComparison.Ordinal)));
            _sessionState.LastUserText = "";
            _sessionState.LastAssistantText = "";
            _sessionState.ConversationTopic = "";
            _sessionState.Relationship.RemoveTextReferences(texts);
            RemoveInvalidPendingPapers();
        }
        // Ids and counters only: the matched text never enters the log (proposal §6).
        NativeEventLog.Trace("memory.explicit_result", "mod", "system", outcome.Reason,
            "match=" + (outcome.Match.Length > 0 ? outcome.Match : "direct")
            + ";candidates=" + outcome.Candidates
            + ";applied=" + (outcome.Succeeded ? "true" : "false")
            + (outcome.TargetId.Length > 0 ? ";target=" + outcome.TargetId : ""));
        return true;
    }

}
