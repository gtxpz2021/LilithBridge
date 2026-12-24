using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LilithBridge;

// One transcript, one desk. Once an identical image has been posted in this
// exchange the model can see it above. It is expensive to encode it again.
// This never substitutes for checking the current file and its permissions.
internal sealed class LocalWorkbench
{
    private readonly HashSet<string> _views = new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> _deliveries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stalls = new(StringComparer.Ordinal);
    private int _unchanged;
    internal bool AtRest => _unchanged >= 2;

    internal bool AlreadyGiven(CellCall call, out string answer)
    {
        answer = "";
        if (call.Action != "keep" || call.Output.Length == 0 || call.SaveAs.Length != 0 || call.Listen) return false;
        if (!_deliveries.TryGetValue(ReviewContext.Serialize(call),out var known)) return false;
        answer = known;
        _unchanged++;
        return true;
    }

    internal (string Receipt, VisionImage? Image) Observe(CellCall? call, string receipt, VisionImage? image)
    {
        try
        {
            if (JsonNode.Parse(receipt) is not JsonObject result) return (receipt,image);
            string status = result["status"]?.ToString() ?? "";
            if (image != null && !_views.Add(image.DataUrl))
            {
                image = null;
                result["vision_attached"] = false;
                result["already_shown"] = "同一张原图还在上文。直接用它的编号就能继续画。";
                receipt = result.ToJsonString(ReviewContext.Json);
            }
            if (status is "error" or "not_executed" or "not_saved" or "unavailable" or "timeout" or "failed"
                || result["errors"] is JsonArray { Count: > 0 })
            {
                string why = status + ":" + result["reason"] + ":" + result["errors"];
                if (!_stalls.Add(why)) _unchanged++;
            }
            else if (status is "returned" or "previous_result")
            {
                _unchanged = 0;
                _stalls.Clear();
                if (call is { Action: "keep", Output.Length: > 0 } && result["delivered_file"] != null)
                {
                    result["already_given"] = "本轮已交过同一件。这次没再另存。";
                    _deliveries[ReviewContext.Serialize(call)] = result.ToJsonString(ReviewContext.Json);
                }
            }
            else if (call is { Action: "read" } && result["already_shown"] != null)
                _unchanged++;
            else if (image != null)
            {
                _unchanged=0;
                _stalls.Clear();
            }
        }
        catch (JsonException) { }
        return (receipt,image);
    }
}
