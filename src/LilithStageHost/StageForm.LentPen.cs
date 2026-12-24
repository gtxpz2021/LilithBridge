using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace LilithStageHost;

internal sealed partial class StageForm
{
    // The sheet receives a name and ordinary strokes, never source. The current
    // brush lives only in the host, until the public drawing table is retired.
    private string? _lentPen;
    private readonly SemaphoreSlim _dipping = new(1,1);

    private async Task<bool> LendPenAsync(AtelierBook book, string name, string source, int expected=-1)
    {
        if (name.Length is < 1 or > 96 || source.Length > 20000 ||
            !source.StartsWith("// Two Pens 1", StringComparison.Ordinal)) return false;
        try
        {
            string edition = HostAssetAirlock.ComputeSha256Hex(System.Text.Encoding.UTF8.GetBytes(source));
            if (await JsPaper("offerPen(" + PaperJson.Serialize(name) + "," + PaperJson.Serialize(edition) + ","
                + expected.ToString(CultureInfo.InvariantCulture) + ")") == "true" && Own(book))
            {
                _lentPen = source;
                return true;
            }
        }
        catch { } // Optional for a drawing, required for a pen-only handoff.
        return false;
    }

    private async Task BorrowAsync(AtelierBook book)
    {
        // Each request is consumed from a trusted pointer-up on the built-in
        // table. Run in a fresh isolated worker. No desk or room file is read.
        if (_lentPen is not { } source) return;
        bool Here() => Own(book) && ReferenceEquals(source, _lentPen);
        await _dipping.WaitAsync();
        try
        {
            if (!Here()) return;
            string raw = await JsPaper("nextDip()");
            if (!Here() || raw.Length > 16000 || PaperJson.DeserializeObject(raw) is not object[] parts ||
                parts.Length != 2 || parts[0] is not int id || parts[1] is not string ink) return;
            string strokes = "";
            try
            {
                var packet = PaperJson.Serialize(new {code=source, files=new[]{ new {name="#paper",text=ink} }, args=new object()});
                await RunCellAsync(packet, value => strokes=value);
            }
            catch { }
            if (Here()) await JsPaper("dropInk(" + id.ToString(CultureInfo.InvariantCulture) + "," + PaperJson.Serialize(strokes) + ")");
        }
        catch { } // A table or an outstanding stroke may have gone away.
        finally { _dipping.Release(); }
    }
}
