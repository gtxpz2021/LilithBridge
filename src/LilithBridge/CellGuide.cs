using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class CellSession
{
    // A measurement of visible pixels, in the existing, isolated workbench.
    // No new scan of the inbox or screen, and no saved guesses about objects.
    private readonly Dictionary<string,string> _areas = new(StringComparer.Ordinal);
    private async Task<string> ReadWithGuide(string receipt,VisionImage original,CancellationToken token)
    {
        try
        {
            string stamp = PersonaSourceDiagnostics.ComputeSha256Hex(original.DataUrl);
            if (!_areas.TryGetValue(stamp,out var guide))
            {
                var file = new CellInput("picture","",original);
                var result = await _stage.RunCellAsync(ProgramPacket("return files[0].areas();", new[]{file}, null),token)
                    .ConfigureAwait(false);
                if (result.Kind != "json" || result.Body.Length > 4096) return receipt;
                using var doc = JsonDocument.Parse(result.Body);
                var notes = new List<string>();
                foreach (var a in doc.RootElement.EnumerateArray())
                {
                    if (notes.Count == 4) break;
                    string Point(string name)
                    {
                        var point = a.GetProperty(name);
                        return "(" + point[0].GetInt32() + "," + point[1].GetInt32() + ")";
                    }
                    var rgba = a.GetProperty("rgba");
                    string Color(int index) => rgba[index].GetByte().ToString("X2", CultureInfo.InvariantCulture);
                    notes.Add("#" + Color(0)+Color(1)+Color(2) + " 在" + Point("c") + "附近，上沿" + Point("t")
                        + "、下沿" + Point("b") + "、左端" + Point("l") + "、右端" + Point("r"));
                }
                guide = notes.Count == 0 ? "" : "原图左上(0,0)，向右下为正。相连色块的边缘取点，形状可能连在一起。"
                    + string.Join("。",notes) + "。";
                if (_areas.Count < 8) _areas[stamp] = guide;
            }
            if (guide.Length == 0 || JsonNode.Parse(receipt) is not JsonObject obj) return receipt;
            obj["ruler"] = guide;
            return obj.ToJsonString(ReviewContext.Json);
        }
        catch (OperationCanceledException) when(token.IsCancellationRequested) { throw; }
        catch (Exception) { return receipt; } // A missing ruler never costs the picture.
    }
}
