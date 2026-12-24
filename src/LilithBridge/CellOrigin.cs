using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LilithBridge;

internal sealed record CellSource(string Input, string Digest);
internal sealed record CellOrigin(
    string Code, string Note, CellSource[] Sources, string ArgumentsDigest, string ResultDigest,
    string ResultKind, DateTimeOffset RanAt, bool Autonomous)
{
    // Absent on older v2 records, whose serialized hash must remain identical.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CellModule[]? Modules { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CellStudy? Study { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PageCardSource[]? EarlierCards { get; init; }

    // Only a program kept with a particular private edition carries this proof.
    // A copy in the room still needs the original edition's read permission.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrivateLineDependency? DraftEdition { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int PrintNumber { get; init; }
    internal int? Number => PrintNumber == 0 ? null : PrintNumber;
    internal static string Digest(byte[]? png, string text) => png == null
        ? PersonaSourceDiagnostics.ComputeSha256Hex(text) : PortCompat.ToHexString(PortCompat.Sha256(png));

    internal string[]? ReviewInputs => Sources.Any(s => KeptReading.IsReview(s.Input))
        ? Sources.Select(s => KeptReading.Describe(s.Input)).ToArray() : null;

    internal object Describe(int? offset = null)
    {
        var preview = CellPreview.Of(Code, offset);
        return new
        {
            code = preview.Text, code_window = preview.Window, note = Note, practice = Study?.Describe(true), imports = Modules?.Select(p => p.Reference), inputs_then = Sources.Select(s => s.Input).ToArray(),
            print_number = Number, had_args = ArgumentsDigest.Length != 0, previous_kind = ResultKind,
            ran_at = RanAt == default ? (DateTimeOffset?)null : RanAt, then_autonomous = RanAt == default ? (bool?)null : Autonomous
        };
    }

    internal object Contrast(CellOrigin other) => new
    {
        reference = "一次真实运行间的差别。输入按顺序比对，未评价优劣。",
        same_code = Code == other.Code && (Modules ?? Array.Empty<CellModule>()).SequenceEqual(other.Modules ?? Array.Empty<CellModule>()),
        same_files = Sources.SequenceEqual(other.Sources),
        same_args = ArgumentsDigest == other.ArgumentsDigest,
        same_result = ResultKind == other.ResultKind && ResultDigest == other.ResultDigest
    };
}

internal sealed partial class CellFiles
{
    private const string Origins = "制作记录", Reference = "参考";

    internal Func<CellOrigin, bool>? CanReadEdition { get; init; }

    private byte[] Pack(CellOrigin recipe)
    {
        var raw = ReviewContext.Serialize(recipe);
        if (!_allowed(raw) || !_allowed(recipe.Code)) throw new InvalidDataException();
        var bytes = Utf8.GetBytes(ReviewContext.Serialize(new
        {
            version = 2, recipe, sha256 = PersonaSourceDiagnostics.ComputeSha256Hex(raw)
        }));
        if (bytes.Length > MaxInputBytes) throw new InvalidDataException();
        return bytes;
    }

    private CellOrigin? Unpack(string? data, bool includeSamples = true)
    {
        if (data == null) return null;
        try
        {
            using var doc = JsonDocument.Parse(data);
            var o = doc.RootElement;
            int version = o.GetProperty("version").GetInt32();
            if (version == 1)
            {
                string code = o.GetProperty("code").GetString() ?? "";
                if (code.Length is 0 or > 60000 || !_allowed(code)
                    || o.GetProperty("source_sha256").GetString() != PersonaSourceDiagnostics.ComputeSha256Hex(code)) return null;
                return includeSamples ? WithSamples(new(code, "", Array.Empty<CellSource>(), "", "", "", default, false)) : null;
            }
            if (version != 2) return null;
            var obj = o.GetProperty("recipe");
            var saved = JsonSerializer.Deserialize<CellOrigin>(obj.GetRawText(), ReviewContext.Json);
            if (saved is not { Code.Length: > 0 and <= 60000, Sources.Length: <= 8, Note.Length: <= 480 }
                || !saved.Sources.All(s => s is { Input.Length: > 0 and <= 256, Digest.Length: 64 } && _allowed(s.Input))
                || saved.PrintNumber is < 0 or > 4 || saved.ResultDigest?.Length != 64 || saved.ArgumentsDigest?.Length is not (0 or 64)
                || saved.Study?.Permitted(_allowed) == false
                || saved.EarlierCards != null && (saved.EarlierCards.Length > 4
                    || saved.EarlierCards.Any(e => e == null || !GameCardBook.IsId(e.Id) || !GameCardBook.IsEdition(e.Fingerprint)))
                || !(_allowed(saved.Code) && _allowed(saved.Note)) || !CellModule.Valid(saved.Modules, _allowed)
                || o.GetProperty("sha256").GetString() != PersonaSourceDiagnostics.ComputeSha256Hex(ReviewContext.Serialize(saved))
                || saved.DraftEdition != null && CanReadEdition?.Invoke(saved) != true) return null;
            return includeSamples ? WithSamples(saved) : saved;
        }
        catch { return null; }
    }

    // The record is discoverable only via the matching output. No copies of
    // the inputs, user messages, arguments, or returned values are written.
    private static string OriginKey(string filename, string digest) =>
        PersonaSourceDiagnostics.ComputeSha256Hex(filename.ToUpperInvariant() + "\n" + digest);
    // The key separates equal text written on different occasions. The proof
    // inside the verified recipe also prevents swapping two of those files.
    private static string DraftKey(PrivateLineDependency edition) =>
        OriginKey("encounter_draft/" + edition.Id, edition.Fingerprint);

    internal bool LinkDraft(PrivateLineDependency edition, CellOrigin recipe)
    {
        var bound = recipe with { DraftEdition = edition };
        if (CanReadEdition?.Invoke(bound) != true) return false;
        string key = DraftKey(edition);
        return Put(Origins, key, ".json", Pack(bound)) == key + ".json";
    }

    internal CellOrigin? DraftProgram(PrivateLineDependency edition, bool includeSamples = true)
    {
        var saved = Unpack(Read(Origins, DraftKey(edition) + ".json"), includeSamples);
        return saved?.DraftEdition == edition ? saved : null;
    }

    internal bool Link(string delivered, CellOrigin recipe)
    {
        try
        {
            string key = OriginKey(delivered.StartsWith("creations/", StringComparison.OrdinalIgnoreCase)
                ? delivered : delivered.StartsWith(Shelf + "/", StringComparison.Ordinal)
                    ? ReferenceFor(delivered) : Path.GetFileName(delivered), recipe.ResultDigest);
            return Put(Origins, key, ".json", Pack(recipe)) == key + ".json";
        }
        catch { return false; }
    }

    internal CellOrigin? OriginFor(CellInput file)
    {
        string digest = file.Picture is { } image
            ? CellOrigin.Digest(Convert.FromBase64String(image.DataUrl.Substring(image.DataUrl.IndexOf(',') + 1)), "")
            : file.Stamp;
        string key = OriginKey(file.Name, digest);
        var origin = Unpack(Read(Origins, key + ".json"));
        return origin != null && origin.ResultDigest == digest ? origin : null;
    }

    internal CellOrigin? Command(string key)
    {
        if (key.StartsWith("out/", StringComparison.Ordinal) || key.StartsWith("shelf/", StringComparison.Ordinal))
            return Input(key) is { } file ? OriginFor(file) : null;
        return IsLabel(key) && !key.StartsWith("#", StringComparison.Ordinal)
            ? Unpack(Read(Library, key + ".json")) : null;
    }

    internal string Save(string name, CellOrigin recipe)
    {
        if (!IsLabel(name) || name.StartsWith("#", StringComparison.Ordinal) || !_allowed(name)) throw new InvalidDataException();
        return Path.GetFileNameWithoutExtension(Put(Library, name, ".json", Pack(recipe)));
    }
}
