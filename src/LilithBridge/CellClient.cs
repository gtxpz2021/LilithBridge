using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed record CellResult(string Kind, string Body, string Log = "", string Preview = "")
{
    internal bool MomentsRead { get; init; }
    internal string[]? Sheets { get; init; }
    internal bool Returned => Kind is "text" or "json" or "png";
}

internal sealed partial class LilithStageClient
{
    // One request, no retry. Even a lost reply must not be reported as a run.
    internal async Task<CellResult> RunCellAsync(string packet, CancellationToken token)
    {
        var (ready, failure) = await EnsureHostRunningAsync(token).ConfigureAwait(false);
        if (!ready) return new("unavailable", failure);
        using var request = CreateAuthorizedRequest(HttpMethod.Post, "/cell");
        request.Content = new StringContent(packet, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return new("unavailable", "update_stage_host");
        if (!response.IsSuccessStatusCode) return new("failed", "http_" + (int)response.StatusCode);
        string data = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        string Field(string key) => root.TryGetProperty(key, out var v) ? v.GetString() ?? "" : "";
        if (Field("status") != "returned") return new("failed", Field("reason") + " " + Field("status"));
        var result = new CellResult(Field("kind"), Field("body"), Field("log"), Field("preview"))
            { MomentsRead = root.TryGetProperty("moments_read", out var m) && m.ValueKind == JsonValueKind.True };
        if (result.Kind != "pictures") return result;

        CellResult InvalidGroup() => result with { Kind = "failed", Body = "invalid_picture_group", Preview = "" };
        if (result.Body.Length > 15000000 || result.Preview.Length > 3000000
            || !result.Preview.StartsWith("data:image/jpeg;base64,/9j/", StringComparison.Ordinal))
            return InvalidGroup();
        try
        {
            using var group = JsonDocument.Parse(result.Body);
            var array = group.RootElement;
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 2 or > 4)
                return InvalidGroup();
            var sheets = new string[array.GetArrayLength()];
            for (int i = 0; i < sheets.Length; i++)
            {
                if (array[i].ValueKind != JsonValueKind.String || array[i].GetString() is not string png
                    || !png.StartsWith("data:image/png;base64,iVBORw0KGgo", StringComparison.Ordinal))
                    return InvalidGroup();
                sheets[i] = png;
            }
            return result with { Kind = "png", Body = sheets[0], Sheets = sheets };
        }
        catch (JsonException) { return InvalidGroup(); }
    }
}
