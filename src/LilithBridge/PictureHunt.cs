using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    // Choosing a picture for a public game is limited to the pieces already
    // handed to the player. A desktop path, an inbox file, a private test or
    // even a result still in the author's hands isn't a handover.
    internal bool MayPlayInPicture => CanCompute && !IsAutonomousImpulse && !UsesQuietRoomTools
        && !ReturningToCraft && DeepSeekModels.AllowsImages(RequestConfig)
        && BridgeController.PaperEnabled(RequestConfig);

    internal CellInput? OldPicture(string key)
    {
        if(!CanCompute || !RequestConfig.EmbodiedRoomTrialEnabled || !StorySupplyPermitted()
            || !key.StartsWith("#map",StringComparison.Ordinal)
            || !HeldCards.TryGetValue("#card"+key.Substring(4),out var card))return null;
        return card.Picture?.Resolve(ReviewStore!);
    }

    internal CellInput? PictureToPlay(string choice)
    {
        if (!MayPlayInPicture || ReviewStore is not { } store) return null;
        string key = choice.Trim();
        if (key.Length == 0)
        {
            if (SubmittedFile is { DeliveredDigest:not null, Picture:not null }) key="#attachment";
            else if (_given.LastOrDefault(f => f.Name.EndsWith(".png",StringComparison.OrdinalIgnoreCase)) is {} recent)
                return recent.Resolve(store);
            else key=RecentWorks().LastOrDefault(f=>f.File.Name.EndsWith(".png",StringComparison.OrdinalIgnoreCase))?.Id ?? "";
        }
        if (key=="#attachment" && SubmittedFile is { DeliveredDigest:{} digest } held)
            return new DeliveryReference(held.Name,digest).Resolve(store);
        if (key.StartsWith("#made",StringComparison.Ordinal)) return GivenFile(key);
        if (key.StartsWith("#point",StringComparison.Ordinal)) return PriorResult(key);
        if (key.StartsWith("#map",StringComparison.Ordinal)) return OldPicture(key);
        if (key.StartsWith("out/",StringComparison.Ordinal)) key=key.Substring(4);
        if (key.StartsWith("#",StringComparison.Ordinal))return null;
        return new CellFiles(DataPaths.Root(),store.IsMentionTextAllowed).Delivered(key);
    }
}

internal sealed partial class LilithStageClient
{
    internal async Task<VisionImage?> ReprintAsync(CellInput file,CancellationToken token)
    {
        const string prefix="data:image/png;base64,";
        if (file.DeliveredDigest==null || file.Picture is not {} image
            || !image.DataUrl.StartsWith(prefix,StringComparison.Ordinal))return null;
        try
        {
            var (up,_)=await EnsureHostRunningAsync(token).ConfigureAwait(false);
            if (!up)return null;
            using var message=CreateAuthorizedRequest(HttpMethod.Post,"/hunt");
            message.Content=new StringContent(JsonSerializer.Serialize(new {
                op="reprint",name=file.Name,digest=file.DeliveredDigest,png=image.DataUrl.Substring(prefix.Length)
            },ReviewContext.Json),Encoding.UTF8,"application/json");
            using var reply=await _http.SendAsync(message,token).ConfigureAwait(false);
            if(!reply.IsSuccessStatusCode)return null;
            using var doc=JsonDocument.Parse(await reply.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            var root=doc.RootElement;
            if(root.GetProperty("status").GetString()!="chart")return null;
            int w=root.GetProperty("width").GetInt32(), h=root.GetProperty("height").GetInt32();
            return new VisionImage {
                Kind="game_chart", MimeType="image/png", Detail="high", Width=w, Height=h,
                SourceWidth=w, SourceHeight=h, DataUrl=prefix+root.GetProperty("png").GetString(),
                CapturedAt=DateTimeOffset.UtcNow, CaptureOutcome="game_chart_reprint"
            };
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(Exception){return null;}
    }

    internal async Task<bool> SetHuntAsync(string session,CellInput file,CancellationToken cancellation)
    {
        const string prefix="data:image/png;base64,";
        if (session.Length!=32 || file.DeliveredDigest==null || file.Picture is not {} image
            || !image.DataUrl.StartsWith(prefix,StringComparison.Ordinal)) return false;
        try
        {
            // No automatic restart: an invitation belongs to the exact
            // running public session that the player can already see.
            using var message=CreateAuthorizedRequest(HttpMethod.Post,"/hunt");
            message.Content=new StringContent(JsonSerializer.Serialize(new {
                session, name=file.Name, digest=file.DeliveredDigest, png=image.DataUrl.Substring(prefix.Length)
            },ReviewContext.Json),Encoding.UTF8,"application/json");
            using var reply=await _http.SendAsync(message,cancellation).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode) return false;
            using var doc=JsonDocument.Parse(await reply.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("status",out var s) && s.GetString()=="picture_shown";
        }
        catch (OperationCanceledException) when(cancellation.IsCancellationRequested){throw;}
        catch(Exception){return false;}
    }
}

internal sealed partial class BridgeController
{
    private static readonly Lazy<string> HuntHash = new(()=>RequestSourceBody.Hash(EmbeddedPage("PictureHunt")));
    internal static bool IsHunt(string hash) => hash.Length==64 && string.Equals(hash,HuntHash.Value,StringComparison.OrdinalIgnoreCase);
    private (string Session,DeliveryReference File)? _mapOnTable;

    private bool CanSeeBoard(DialogueRequest owner,StagePollResult turn)
    {
        if (!IsHunt(turn.EntryHash)) return true;
        if (_mapOnTable is not {} board || board.Session!=turn.Session || !_config.EmbodiedCodeEnabled
            || !owner.RequestConfig.EmbodiedCodeEnabled || !DeepSeekModels.AllowsImages(owner.RequestConfig)
            || !DeepSeekModels.AllowsImages(_config) || owner.ReviewStore!=_memory) return false;
        using var work=_memory.ForWorkIn(owner);
        return board.File.Resolve(_memory)?.Picture != null;
    }

    private async Task<(string,VisionImage?)> LookAtCardAsync(DialogueRequest owner,LilithRoomToolArgs args,CancellationToken token)
    {
        string text=await _memory.LookAtGameCardsAsync(owner,args.Content,
            () => owner.RequestConfig.SemanticRecallEnabled && _config.SemanticRecallEnabled
                && _config.EmbodiedRoomTrialEnabled ? _semanticWorker : null,token,
            args.Action=="again",args.Action=="front").ConfigureAwait(false);
        if (args.Action=="cards" || owner.AtOldTurn is not { Picture:{} pin } old)return (text,null);
        bool StillHere() => ReferenceEquals(owner,_activeDialogue) && ReferenceEquals(owner.AtOldTurn,old)
            && owner.CanCompute && DeepSeekModels.AllowsImages(_config) && DeepSeekModels.AllowsImages(owner.RequestConfig)
            && _config.EmbodiedCodeEnabled && _config.EmbodiedRoomTrialEnabled && owner.StorySupplyPermitted();
        VisionImage? plate=null;
        if (_stageClient is {} stage && StillHere())
        {
            CellInput? image;
            using(var context=_memory.ForWorkIn(owner))image=pin.Resolve(_memory);
            if(image?.Picture!=null)plate=await stage.ReprintAsync(image,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            using var work=_memory.ForWorkIn(owner);
            if(plate!=null && (!StillHere() || pin.Resolve(_memory)==null))plate=null;
        }
        if (System.Text.Json.Nodes.JsonNode.Parse(text) is System.Text.Json.Nodes.JsonObject view)
        {
            view["地图"]=plate==null?"原图这次不在手边。":"当时的画，格子和原来一样。";
            view["vision_attached"]=plate!=null;
            text=view.ToJsonString(ReviewContext.Json);
        }
        return (text,plate);
    }

    private bool ChartMatches(JsonElement table,StagePollResult turn) =>
        _mapOnTable is {} board && board.Session==turn.Session
        && table.TryGetProperty("picture_hash",out var hash) && table.TryGetProperty("picture",out var name)
        && hash.GetString()==board.File.Digest && name.GetString()==board.File.Name;
}