using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

// A user-visible result always comes from the ordinary run. Other versions
// and the small, invented inputs here are separate, private executions.
// Only the sample she typed and compact observations can travel with code.
// Never capture the contents of the current attachment, chat, or arguments.
internal sealed record CellWitness(string Sample, string Observed, string Earlier);
internal sealed record CellStudy(string ComparedWith, string EarlierProgram, string Actual,
    string EarlierActual, CellWitness[] Examples, DateTimeOffset TriedAt)
{
    internal bool Permitted(Func<string, bool> allows) => ComparedWith is { Length: <= 256 }
        && (ComparedWith.Length == 0 || allows(ComparedWith)) && EarlierProgram?.Length is 0 or 64
        && Valid(Actual) && Valid(EarlierActual) && TriedAt != default && Examples is { Length: <= 4 }
        && Examples.All(p => p is { Sample.Length: > 0 and <= 1200 } && allows(p.Sample) && Valid(p.Observed) && Valid(p.Earlier));
    private static bool Valid(string? result) => result is "" or "error" or "timeout" or "unavailable"
        || result is { Length: 64 } && result.All(Uri.IsHexDigit);
    internal static string Finding(string now, string then) => now.Length == 0 ? "没跑"
        : now.Length != 64 ? "这次没返回结果" : then.Length == 0 ? "只跑了这一版"
        : then.Length != 64 ? "旧版没返回结果" : now == then ? "结果相同" : "结果有别";
    internal object Describe(bool detail) => new
    {
        tried = TriedAt, other = ComparedWith.Length == 0 ? null : ComparedWith,
        material = Finding(Actual, EarlierActual),
        samples = Examples.Select(e => new { example = detail ? e.Sample : null, observed = Finding(e.Observed, e.Earlier) }),
        note = detail ? "样例是当时另拟的，没留实际输入。差异本身不分优劣。" : null
    };
}

// Keep a later experiment alongside the particular saved executable. An
// older record is never rewritten. A different import changes the key too.
internal sealed partial class CellFiles
{
    private static string Trials(string hash) => Path.Combine("试样", hash);
    private sealed record Trial(string Program, CellStudy Practice, string Digest);

    internal bool LeaveSamples(CellOrigin program)
    {
        try
        {
            if (program.Study is not { Examples.Length: > 0 } practice || !practice.Permitted(_allowed)) return false;
            string hash = CellSession.ProgramHash(program);
            var record = new Trial(hash, practice, PersonaSourceDiagnostics.ComputeSha256Hex(ReviewContext.Serialize(practice)));
            string data = ReviewContext.Serialize(record);
            if (!_allowed(data)) return false;
            Put(Trials(hash), practice.TriedAt.UtcDateTime.Ticks.ToString("D19"), ".json", Utf8.GetBytes(data));
            return true;
        }
        catch { return false; }
    }

    internal CellOrigin WithSamples(CellOrigin program)
    {
        try
        {
            string hash = CellSession.ProgramHash(program);
            string sub = Trials(hash);
            foreach (var f in Recent(sub).Where(f => f.Extension == ".json").Take(5))
            {
                try
                {
                    if (Read(sub, f.Name) is not { } raw) continue;
                    var record = JsonSerializer.Deserialize<Trial>(raw, ReviewContext.Json);
                    if (record?.Program == hash && record.Practice is { } page && page.Permitted(_allowed)
                        && page.TriedAt > (program.Study?.TriedAt ?? DateTimeOffset.MinValue)
                        && PersonaSourceDiagnostics.ComputeSha256Hex(ReviewContext.Serialize(page)) == record.Digest)
                        return program with { Study = page };
                }
                catch { }
            }
        }
        catch { }
        return program;
    }
}

internal sealed partial class CellSession
{
    private sealed record ContrastView(CellStudy Study, object Page);
    internal static string ProgramHash(CellOrigin p) => PersonaSourceDiagnostics.ComputeSha256Hex(CellModule.Body(p.Code, p.Modules));
    private static string Observation(CellResult r) => r.Returned
        ? PersonaSourceDiagnostics.ComputeSha256Hex(r.Kind + "\n" + (r.Sheets == null ? r.Body : string.Join("\n", r.Sheets)))
        : r.Kind is "error" or "timeout" ? r.Kind : "unavailable";
    private static string Slice(string s, int start)
    {
        if (start > 0 && start < s.Length && char.IsLowSurrogate(s[start])) start--;
        int end = Math.Min(s.Length, start + 290);
        if (end < s.Length && char.IsLowSurrogate(s[end])) end--;
        return (start > 0 ? "…" : "") + s.Substring(start, end - start) + (end < s.Length ? "…" : "");
    }
    private static object Difference(CellResult? earlier, CellResult current)
    {
        int at = 0;
        if (earlier != null && current.Kind != "png" && earlier.Kind != "png")
            while (at < current.Body.Length && at < earlier.Body.Length && current.Body[at] == earlier.Body[at]) at++;
        int start = Math.Max(0, at - 65);
        static object Preview(CellResult item, int offset) => new
        {
            kind = item.Kind, value = item.Kind == "png" ? null : Slice(item.Body, Math.Min(item.Body.Length, offset)),
            log = item.Log.Length == 0 ? null : Slice(item.Log, 0)
        };
        return new
        {
            earlier = earlier == null ? null : Preview(earlier, start), current = Preview(current, start),
            same = earlier == null ? (bool?)null : current.Kind == earlier.Kind && current.Body == earlier.Body
                && (current.Sheets ?? Array.Empty<string>()).SequenceEqual(earlier.Sheets ?? Array.Empty<string>())
        };
    }

    // When she tries two versions separately, surface the contrast without
    // another execution. Fingerprint the actual arguments and the full file
    // objects (including names and selections), not just a reference label.
    private Run? _lastMaterialRun;
    private string? _lastMaterialStamp;
    private object? PairedObservation(Run now, IReadOnlyList<CellInput> files, CellCall call)
    {
        if (files.Count == 0 || call.Inputs.Length == 0) return null;
        string stamp = PersonaSourceDiagnostics.ComputeSha256Hex(ReviewContext.Serialize(
            files.Select((f,i) => new { input = call.Inputs[i], f.Name, f.InputStamp, text = f.Picture == null ? "" :
                PersonaSourceDiagnostics.ComputeSha256Hex(f.Text) })));
        var prior = _lastMaterialRun;
        bool match = stamp == _lastMaterialStamp && prior != null
            && now.Origin.ArgumentsDigest == prior.Origin.ArgumentsDigest;
        _lastMaterialRun = now;
        _lastMaterialStamp = stamp;
        if (!match || prior == null || call.Against.Length > 0 || !StillReadable(prior)
            || ProgramHash(prior.Origin) == ProgramHash(now.Origin)) return null;
        return new
        {
            earlier_result = prior.Id, same_material = true, same_result = now.Origin.ResultKind == prior.Origin.ResultKind
                && now.Origin.ResultDigest == prior.Origin.ResultDigest,
            excerpt = prior.Png == null && now.Png == null ? Difference(prior.Result, now.Result) : null,
            note = "刚才另一个程序也跑过这份输入。两次各自得出的结果。"
        };
    }

    private string SourceKey(CellCall call, int i) => call.Inputs.Length > i
        ? _owner.ReviewInputType(call.Inputs[i]) ?? call.Inputs[i] : "#sample";

    private async Task<ContrastView?> TryExamples(CellCall call, CellOrigin? source, CellOrigin? other, string relative,
        string code, CellModule[]? modules, IReadOnlyList<CellInput> selected, CellResult actual, CancellationToken token)
    {
        if (call.Against.Length == 0 && call.Examples.Length == 0) return null;
        // Reuse the exact buffers selected by the main operation. The new
        // program can't observe or influence the reference run, or vice versa.
        string[] samples = call.Examples.Concat(other?.Study?.Examples.Select(e => e.Sample) ?? Array.Empty<string>())
            .Concat(source?.Study?.Examples.Select(e => e.Sample) ?? Array.Empty<string>())
            .Distinct(StringComparer.Ordinal).Take(4).ToArray();
        bool Check() => Available && _owner.ReviewSupplyPermitted()
            && (!call.Inputs.Any(UsesMix) || _owner.AvailableMix != null)
            && Allowed(code) && CellModule.Valid(modules, Allowed) && samples.All(Allowed)
            && (other == null || Allowed(other.Code) && CellModule.Valid(other.Modules, Allowed))
            && selected.All(s => Allowed(s.Name) && Allowed(s.Text));
        bool CanSee(CellResult r) => Allowed(r.Log) && (r.Kind == "png" || Allowed(r.Body));
        async Task<CellResult> Probe(string body, string? example)
        {
            token.ThrowIfCancellationRequested();
            using (var initial = _owner.ReviewStore?.ForWorkIn(_owner))
                if (!Check()) throw new InvalidOperationException("materials changed");
            string packet = example == null ? ProgramPacket(body, selected, call.Args)
                : ProgramPacket(body, new[] { new CellInput("sample.txt", example) }, null);
            if (System.Text.Encoding.UTF8.GetByteCount(packet) > 20 * 1024 * 1024)
                return new CellResult("unavailable", "packet_size");
            var result = await _stage.RunCellAsync(packet, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            using var guard = _owner.ReviewStore?.ForWorkIn(_owner);
            if (!Check() || !CanSee(result)) throw new InvalidOperationException("materials changed");
            return result;
        }

        var evidence = new List<CellWitness>();
        var views = new List<object>();
        var oldBody = other == null ? null : CellModule.Body(other.Code, other.Modules);
        var currentBody = CellModule.Body(code, modules);
        CellResult? previous = oldBody == null ? null : await Probe(oldBody, null).ConfigureAwait(false);
        // Limit the cost of ill-behaved code. A single timeout is already an
        // observation. Neither a timeout nor different bytes means "better".
        bool stopped = previous?.Kind is "timeout" or "failed" or "unavailable" || actual.Kind is "timeout";
        foreach (var sample in samples)
        {
            if (stopped) break;
            bool primary = call.Inputs.Length == 0 && call.Examples.FirstOrDefault() == sample && call.Args == null;
            var now = primary ? actual : await Probe(currentBody, sample).ConfigureAwait(false);
            var then = primary ? previous : oldBody == null || now.Kind is "timeout" or "failed" or "unavailable"
                ? null : await Probe(oldBody, sample).ConfigureAwait(false);
            stopped = now.Kind is "timeout" or "failed" or "unavailable" || then?.Kind is "timeout" or "failed" or "unavailable";
            var was = other?.Study?.Examples.FirstOrDefault(x => x.Sample == sample);
            string observed = Observation(now);
            evidence.Add(new CellWitness(sample, observed, then == null ? "" : Observation(then)));
            views.Add(new { sample, results = Difference(then, now),
                repeat_of_old_sample = was == null || then == null ? null : CellStudy.Finding(Observation(then), was.Observed) });
        }
        using var last = _owner.ReviewStore?.ForWorkIn(_owner);
        if (!Check() || !CanSee(actual)) throw new InvalidOperationException("materials changed");
        var study = new CellStudy(relative, other == null ? "" : ProgramHash(other), Observation(actual),
            previous == null ? "" : Observation(previous), evidence.ToArray(), DateTimeOffset.UtcNow);
        string? oldImage = null;
        object? priorPictures = null;
        if (previous is { Kind: "png" } && other != null)
        {
            var observed = other with { RanAt = study.TriedAt,
                Sources = selected.Select((f, i) => new CellSource(SourceKey(call, i), f.InputStamp)).ToArray(),
                ArgumentsDigest = call.Args is { } arg ? PersonaSourceDiagnostics.ComputeSha256Hex(ReviewContext.Serialize(arg)) : "",
                ResultKind = "png", Autonomous = _owner.IsAutonomousImpulse, Study = null };
            if (Prints(previous, observed, "#other", call.Inputs.Any(UsesMix)) is { } prints)
            {
                oldImage = prints[0].Id;
                priorPictures = prints[0].Pictures;
                foreach (var print in prints) PutOnDesk(print);
            }
        }
        return new(study, new
        {
            earlier_command = relative.Length == 0 ? null : relative, earlier_image_ref = oldImage, earlier_pictures = priorPictures,
            same_material = previous == null ? null : Difference(previous, actual),
            first_sample_as_input = call.Inputs.Length == 0 && call.Examples.Length != 0,
            tries = views, stopped, note = "同一份材料分别运行。小样另给一份文字，不带实际参数。图片可用 read 看先前版本。"
        });
    }

    internal static string ProgramPacket(string source, IEnumerable<CellInput> files, JsonElement? parameters) =>
        ReviewContext.Serialize(new { code = source, files = files.Select(v => new { name = v.Name, text = v.Text, image = v.Picture?.DataUrl,
            selection = v.Selection?.Project(v.Text), point = v.Mark is { } at ? new { x = at.X, y = at.Y, width = at.Width, height = at.Height } : null }),
            args = (object?)parameters ?? new { } });
}
