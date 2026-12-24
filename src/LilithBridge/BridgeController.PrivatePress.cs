using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

internal sealed partial class BridgeController
{
    // Repetition only after a confirmed, local click on an unchanged button.
    // The label is untrusted page data. It is used for equality only.
    private sealed record TrialButton(int X, int Y, string Key)
    {
        internal static TrialButton? Match(string before, StageTrialResult step, LilithRoomToolArgs args)
        {
            if (args.TrialOp != "click" || !step.InputDispatched || step.InputUncertain || step.Reloaded
                || step.ViewportChanged || !step.DomTextChanged || step.JsErrors.Length > 0) return null;
            using var hit = SafeParseJson(step.HitTargetJson);
            var target = hit.RootElement;
            if (target.ValueKind != JsonValueKind.Object || !target.TryGetProperty("hit", out var found)
                || found.ValueKind != JsonValueKind.True || !target.TryGetProperty("tag", out var tag)
                || tag.ToString() != "button" || !target.TryGetProperty("disabled", out var disabled)
                || disabled.ValueKind != JsonValueKind.False) return null;
            int x = args.TrialX, y = args.TrialY;
            var key = ButtonAt(before, x, y);
            return key != null && key == ButtonAt(step.A11ySnapshotJson, x, y) ? new TrialButton(x, y, key) : null;
        }

        private static string? ButtonAt(string controls, int x, int y)
        {
            using var doc = SafeParseJson(controls);
            var page = doc.RootElement;
            if (page.ValueKind != JsonValueKind.Object || !page.TryGetProperty("controls", out var list)
                || list.ValueKind != JsonValueKind.Array) return null;
            string? match = null;
            foreach (var candidate in list.EnumerateArray())
            {
                if (candidate.ValueKind != JsonValueKind.Object || !candidate.TryGetProperty("tag", out var tag)
                    || tag.ToString() != "button" || !candidate.TryGetProperty("img_rect", out var rect)
                    || rect.ValueKind != JsonValueKind.Array || rect.GetArrayLength() != 4) continue;
                if (!Number(rect[0], out var left) || !Number(rect[1], out var top)
                    || !Number(rect[2], out var w) || !Number(rect[3], out var h)
                    || x < left || y < top || x >= left + w || y >= top + h) continue;
                if (match != null || !candidate.TryGetProperty("disabled", out var off)
                    || off.ValueKind != JsonValueKind.False || !candidate.TryGetProperty("label", out var label)
                    || label.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(label.GetString())) return null;
                match = rect.GetRawText() + "|" + label.GetString();
            }
            return match;
        }

        private static bool Number(JsonElement value, out double result)
        {
            result = 0;
            return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out result);
        }
    }

    [HideFromIl2Cpp]
    private async Task<(string Receipt, VisionImage? Preview)> RepeatPrivatePressAsync(DialogueRequest owner,
        ActivePrivateTrialSession session, LilithRoomSandbox room, LilithRoomToolArgs args,
        int width, int height, bool allowsImages, CancellationToken token)
    {
        var button = session.RepeatButton;
        if (button == null || !allowsImages || owner.SharedTurn != null || args.RepeatCount < 1
            || args.RepeatCount > owner.RepeatLimit || (args.TrialX >= 0 && args.TrialX != button.X)
            || (args.TrialY >= 0 && args.TrialY != button.Y))
            return (ReviewContext.Serialize(new { action = "trial", trial_op = "repeat",
                status = "not_executed", input_dispatched = false, window_shown = false,
                meaning = "只能重复上一步已实际点过、位置和文字都没变的私下按钮。" }), null);

        var single = args with { TrialOp = "click", RepeatCount = 0, InSequence = true,
            TrialX = button.X, TrialY = button.Y, TrialWaitMs = 0 };
        int count = 0;
        JsonObject? receipt = null;
        VisionImage? image = null;
        var sequence = new JsonArray();
        for (int n = 0; n < args.RepeatCount; n++)
        {
            token.ThrowIfCancellationRequested();
            // Each press still crosses the ordinary host boundary with its own
            // frame, disk revision and operation id. No retry on uncertainty.
            var result = await HandleRoomTrialToolCallAsync(owner, room, single, width, height, true, token).ConfigureAwait(false);
            receipt = JsonNode.Parse(result.Receipt)!.AsObject();
            image = result.Preview;
            if (receipt["input_dispatched"]?.GetValue<bool>() != true || receipt["status"]?.ToString() != "trial_step_ok") break;
            count++;
            owner.ExtraPrivatePresses++;
            sequence.Add(new JsonObject
            {
                ["frame"] = session.FrameSeq,
                ["untrusted_page_text"] = receipt["a11y_snapshot"]?["visible_text"]?.ToString()
            });
            if (button != session.RepeatButton || image == null) break;
            single = single with { TrialFrameSeq = session.FrameSeq };
        }
        if (count > 0 && image != null) owner.CreditTrialFrame("click");
        receipt!["trial_op"] = "repeat";
        receipt["confirmed_clicks"] = count;
        receipt["requested_clicks"] = args.RepeatCount;
        receipt["observations"] = sequence;
        receipt["repeat_same_button_max"] = owner.RepeatLimit;
        receipt["last_room_action_this_turn"] = owner.RoomBudgetSpent;
        return (receipt.ToJsonString(DialogueMaterialEnvelope.DataJson), image);
    }
}
