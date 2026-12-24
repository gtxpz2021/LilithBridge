using System;
using System.Linq;

namespace LilithBridge;

internal sealed partial class CellSession
{
    // One computation can leave a handful of prints on the table.
    // The overview is only an aid to looking. Every reference, edit and
    // delivery below resolves to one of the original PNGs.
    private Run[]? Prints(CellResult result, CellOrigin recipe, string prefix, bool usesMix, CellOrigin? prior = null)
    {
        bool many = result.Sheets != null;
        var urls = result.Sheets ?? new[] { result.Body };
        var results = new Run[urls.Length];
        var trimmed = result with { Body = "", Preview = "", Sheets = null };
        for (int i = 0; i < urls.Length; i++)
        {
            var (bytes, image) = Image(urls[i], many ? "" : result.Preview);
            if (bytes == null || image == null) return null;
            var origin = recipe with { ResultDigest = CellOrigin.Digest(bytes, ""), PrintNumber = many ? i+1 : 0 };
            string id = prefix + (_runs.Count + i + 1);
            results[i] = new Run(id, origin, trimmed, bytes, image,
                prior?.RanAt != default(DateTimeOffset) ? prior?.Contrast(origin) : null) { UsesMix = usesMix };
        }
        if (many)
        {
            string preview = result.Preview;
            var jpeg = Convert.FromBase64String(preview.Substring(preview.IndexOf(',') + 1));
            if (!LilithRoomSandbox.TryValidateImageHeader(".jpg", jpeg, out var mime, out int w, out int h)
                || w <= 0 || h <= 0) return null;
            results[0] = results[0] with
            {
                Overview = new VisionImage
                {
                    Kind = "code_result", MimeType = mime, DataUrl = preview,
                    Width = w, Height = h, SourceWidth = w, SourceHeight = h,
                    CapturedAt = recipe.RanAt, CaptureOutcome = "code_result"
                },
                Pictures = results.Select(r => new { result_ref = r.Id,
                    width = r.Image!.SourceWidth, height = r.Image.SourceHeight }).ToArray()
            };
        }
        return results;
    }

    private void PutOnDesk(Run run)
    {
        _runs.Add(run.Id,run);
        _owner.CodeResults.Add(run.Id);
    }

    private static VisionImage? ToSee(Run run) =>
        run.Image is { DataUrl.Length: > 0 and <= 3000000 } ? run.Image : null;
}
