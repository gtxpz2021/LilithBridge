using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime.Attributes;

namespace LilithBridge;

internal sealed partial class BridgeController
{
    // This optional example is materialized only when invited through dialogue. Use a
    // separate author and never replace a player's revision of a prior sample.
    private static string TideSource() => EmbeddedPage("TideRelay");
    internal static string EmbeddedPage(string name)
    {
        using var stream = typeof(BridgeController).Assembly.GetManifestResourceStream("LilithBridge." + name + ".html");
        if (stream == null) return "";
        using var reader = new StreamReader(stream);
        string text = reader.ReadToEnd();
        // Compose only our own templates at creation, never rewrite an
        // existing room file or change an already opened edition.
        if (name is not ("SunProof" or "TwoBars")) return text;
        // These static templates contain no multiline literals. Trim only
        // before any real data is inserted; the 26 frames use 234 kB.
        string source = EmbeddedPage("Interaction") + "\n" + EmbeddedPage("JointSheet");
        var page = new System.Text.StringBuilder();
        using var lines = new StringReader(text.Replace("/*JOINT_SHEET*/", source));
        while (lines.ReadLine() is { } line)
        {
            line = line.Trim();
            if (line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal)) page.Append(line).Append('\n');
        }
        return page.ToString();
    }

    private static readonly Lazy<string> PaperHash = new(() => RequestSourceBody.Hash(EmbeddedPage("SharedAtelier")));
    internal static bool IsPaper(string hash) => hash.Length == 64
        && string.Equals(hash, PaperHash.Value, StringComparison.OrdinalIgnoreCase);
    internal static string PrepareTideFile(LilithRoomSandbox room) => PrepareRoomPage(room, TideSource(), "tide");
    internal static string PreparePaperFile(LilithRoomSandbox room) => PrepareRoomPage(room, EmbeddedPage("SharedAtelier"), "paper");

    private static string PrepareRoomPage(LilithRoomSandbox room, string html, string kind)
    {
        if (html.Length == 0) return "";
        string hash = RequestSourceBody.Hash(html).ToLowerInvariant();
        string stem = "creations/bridge-" + kind + "-" + hash.Substring(0, 10);
        for (int i = 1; i <= 100; ++i)
        {
            string file = stem + (i == 1 ? "" : "-" + i) + ".html";
            RoomFileBaseline before = room.CaptureBaseline(file);
            if (before.Exists)
            {
                if (string.Equals(before.Sha256, hash, StringComparison.OrdinalIgnoreCase)) return file;
                continue;
            }
            var saved = room.WriteTextAvoidOverwrite(file, html, "bridge_example");
            return saved.Ok && string.Equals(saved.Sha256, hash, StringComparison.OrdinalIgnoreCase)
                ? saved.RelativePath : "";
        }
        return "";
    }

    [HideFromIl2Cpp]
    private async Task<(string Receipt, VisionImage? Image)> LookAtPaperAsync(
        DialogueRequest owner, LilithRoomSandbox room, bool returning, CancellationToken token)
    {
        var client = _stageClient;
        if (client != null && !owner.IsAutonomousImpulse && owner.SharedTurn == null && _publicSession.Length == 32)
        {
            var paper = await client.OpenPaperAsync(_publicSession, token).ConfigureAwait(false);
            if (CanAcceptSharedTurn(paper) && IsPaper(paper.EntryHash))
            {
                _lastSharedGrant = paper.Grant;
                _pendingSharedTurn = null;
                owner.SharedTurn = paper;
                owner.Token.Register(() => ReturnSharedTurn(owner));
                if (token.IsCancellationRequested || !ReferenceEquals(owner, _activeDialogue))
                {
                    ReturnSharedTurn(owner);
                    token.ThrowIfCancellationRequested();
                }
                else
                {
                    var view = await HandleSharedTurnAsync(owner, room,
                        new LilithRoomToolArgs("shared", "", "", "", "") { TrialOp = "observe" }, token).ConfigureAwait(false);
                    var state = System.Text.Json.Nodes.JsonNode.Parse(view.Receipt)!.AsObject();
                    state["action"] = "atelier";
                    state["window_shown"] = true;
                    state["shared"] = owner.PaperAtHand;
                    state["path"] = paper.PresentedPath;
                    state["opened"] = !returning;
                    if (owner.PaperAtHand) state["table"] = "《两支笔》这页已摊开。可以直接 draw，也可以留给对方先画。对方动笔后会自动收回，停笔时还可以接。";
                    return (ReviewContext.Serialize(state), view.Image);
                }
            }
        }
        return (ReviewContext.Serialize(new { action = "atelier", window_shown = _activePresentedStageVisible, shared = false,
            meaning = "暂时没有接到笔。对方还可以自己画，这次没有拿到画面。" }), null);
    }

    [HideFromIl2Cpp]
    private async Task<(string Receipt, VisionImage? Image)> OfferRoomPageAsync(
        DialogueRequest owner, LilithRoomSandbox room, CancellationToken token, string kind, string content = "")
    {
        bool paper = kind=="atelier", harbor = kind=="harbor", train = kind=="train", wind = kind=="wind", tug = kind=="tug", ferry = kind=="ferry", hunt = kind=="hunt";
        (string, VisionImage?) Decline(string reason, string meaning) =>
            (ReviewContext.Serialize(new { status = "not_executed", reason, window_shown = false, meaning }), null);

        token.ThrowIfCancellationRequested();
        bool Enabled() => kind!="tide" ? PaperEnabled(_config) : SharedEnabled(_config);
        if (!ReferenceEquals(owner, _activeDialogue) || owner.IsCancelled || _endingSession || !Enabled())
            return Decline("unavailable", "这次没能打开桌角。");
        if (_activePresentedStageVisible && paper && IsPaper(_activePresentedStageSha256))
            return await LookAtPaperAsync(owner, room, true, token).ConfigureAwait(false);
        if (_activePresentedStageVisible)
            return Decline("public_window_in_use", "桌角已经有作品在运行，保留了原来的进度。");
        if (_stageClient == null && StageRenderOverrideForTests == null)
            return Decline("host_missing", "暂时打不开桌角浮窗。");
        CellInput? landscape=null;
        if (hunt)
        {
            using var work=_memory.ForWorkIn(owner);
            landscape=owner.PictureToPlay(content);
            if (landscape is not { DeliveredDigest:not null, Picture:{ Width: <=1600, Height: <=1600 } } || !landscape.Name.EndsWith(".png",StringComparison.OrdinalIgnoreCase))
                return Decline("pick_delivered_picture","用那张已经交给对方的画就好。可填 #made 编号或 out/文件名，也可以在工作台先画一张交给他。");
        }
        var path = hunt ? PrepareRoomPage(room,EmbeddedPage("PictureHunt"),"hunt")
            : train ? PrepareRoomPage(room, EmbeddedPage("NightTrain"), "train")
            : ferry ? PrepareRoomPage(room, EmbeddedPage("LastFerry"), "ferry")
            : tug ? PrepareRoomPage(room, EmbeddedPage("CloudTug"), "tug")
            : wind ? PrepareRoomPage(room, EmbeddedPage("WindPost"), "wind")
            : harbor ? PrepareRoomPage(room,EmbeddedPage("MistHarbor"),"harbor") : paper ? PreparePaperFile(room) : PrepareTideFile(room);
        if (path.Length == 0)
            return Decline("save_failed", paper ? "没能放好画纸。" : "没能在小房间放好这件游戏，还没开局。");
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(owner, _activeDialogue) || owner.IsCancelled || _endingSession || _activePresentedStageVisible || !Enabled())
            return Decline("unavailable", "桌角的情况变了，这次没有开局。");
        var result = await HandleRoomStageToolCallAsync(room, path, hunt ? "画中捉迷藏" : ferry ? "末班船 · 失物招领处" : tug ? "云上拔河" : wind ? "风的邮局" : train ? "差不多到了" : harbor ? "雾港失物局" : paper ? "两支笔" : "潮汐接力",
            hunt ? 880 : train || harbor || wind || tug || ferry ? 760 : paper ? 820 : 640, hunt || ferry ? 660 : wind || train || tug ? 620 : harbor ? 680 : paper ? 620 : 540,
            true, token, false, playerExample: true, ferrySign: ferry ? content : "").ConfigureAwait(false);
        using var receipt = SafeParseJson(result.Receipt);
        bool shown = receipt.RootElement.TryGetProperty("window_shown", out var visible)
            && visible.ValueKind == System.Text.Json.JsonValueKind.True;
        bool ready = shown && receipt.RootElement.TryGetProperty("shared_control", out var info)
            && !string.IsNullOrEmpty(info.GetString());
        if (hunt)
        {
            string session=_publicSession;
            string resultCode="board_unavailable";
            if (ready && landscape?.DeliveredDigest is {} digest && _stageClient is {} client && IsHunt(_activePresentedStageSha256)
                && !owner.IsCancelled && ReferenceEquals(owner,_activeDialogue) && session.Length==32 && _config.EmbodiedCodeEnabled)
            {
                var pin=new DeliveryReference(landscape.Name,digest);
                bool current;
                using (var work=_memory.ForWorkIn(owner)) current=pin.Resolve(_memory)!=null;
                if (current && await client.SetHuntAsync(session,landscape,token).ConfigureAwait(false)
                    && session==_publicSession && _activePresentedStageVisible)
                {
                    _mapOnTable=(session,pin);
                    resultCode="picture_shown";
                }
            }
            return (ReviewContext.Serialize(new {
                status=resultCode, window_shown=shown, path, shared=resultCode=="picture_shown",
                meaning=resultCode=="picture_shown" ? "已经铺好《画中捉迷藏》。两个人轮流藏、猜，或者各自挑一处心仪的地方。等对方选好，你会拿到同一幅画。"
                    : shown ? "开了窗，画还没放好。" : "这次没能把地图摊开。"
            }),null);
        }
        if (paper && ready) return await LookAtPaperAsync(owner, room, false, token).ConfigureAwait(false);
        NativeEventLog.Trace("room.call", "mod", "lilith", kind, $"shown={shown};ready={ready}");
        return (ReviewContext.Serialize(new
        {
            window_shown = shown, path, shared = ready,
            夹在信边的招 = tug && ready && owner.RequestConfig.EmbodiedCodeEnabled && _config.EmbodiedCodeEnabled
                ? _memory.AtStartLine(owner,opening:true) : null,
            meaning = ferry ? ready ? "末班船的失物招领处已经开门。"
                    + (content.Length > 0 ? "招牌随开店一起递过去了。" : "用的是船上原有的招牌。")
                    + "等对方放好物件，客人和店规会自己过来。你们各拿一个主意。你给这一客写的话，对方还可以挂上门当新规矩。" : "这次没能一起开店。"
                : train ? ready ? "夜车《差不多到了》已经开了。隔窗各猜一个站，猜岔了就拿对方选的头、你选的尾拼个没去过的地方。四站后可以挑一站下车。开车前点车次可换到 004 线，窗边乌鸦还有半张地图，你藏邮戳，同伴来猜。" : "这次没接上夜车。"
                : tug ? ready ? "《云上拔河》开好了，还没出招。对方点「上场」才轮到你，玩法和出招的机会会自己递过来。对方拉左边，你拉右边，各自按住拉、松开回气，十秒分胜负。" : "这次没接上拔河。"
                : wind ? ready ? "《风的邮局》开张了。对方先把信投出去，落哪儿就捎上哪儿的特产。你会看见这一程飞得怎样，挑一股风帮忙或捣蛋，盖一句自己的邮戳。对方再把信投去收件人那儿。" : "这次没接上邮局。"
                : harbor ? ready ? "《雾港失物局》开张了。对方先悄悄挑件失物出谜，纸船漂来时你来猜，也写一个谜给对方猜。每猜中一次，港口亮一盏灯。这是房间里备好的游戏。" : "这次没接上雾港的共玩。"
                : paper ? shown ? "画桌开了，还没接上共同画册。" : "这次没能打开画桌。"
                : ready ? "《潮汐接力》已打开。这是房间自带的游戏。对方先走，八步内一起恰好走完二十四里。也可以切到实时，由你先选策略，对方接光。轮到你会收到邀请，窗口顶部可以暂停轮流。现在还不知道对方走了哪一步。"
                : shown ? "游戏打开了，但没有确认能一起操作。" : "这次没能打开游戏。"
        }), null);
    }
}
