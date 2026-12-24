using System;
using System.Globalization;
using System.Linq;
using LilithBridge;
using System.Web.Script.Serialization;

namespace LilithStageHost;

// On the public WebView only. No persistent chat, raw document text, screen
// data, page-selected tools or grants enter this little return channel.
internal sealed partial class StageForm
{
    private readonly string _playKey = Guid.NewGuid().ToString("N");
    internal sealed class TurnCard
    {
        internal int Id;
        internal string Rules = "", State = "", Write = "";
        internal string[] Moves = Array.Empty<string>();
        internal bool Seen;
    }
    internal static TurnCard? DecodeTurn(JavaScriptSerializer json, string body, int id)
    {
        try
        {
            if (json.DeserializeObject(body) is object[] row && row.Length == 4
                && row[0] is string rules && rules.Length is >0 and <=300
                && row[1] is string state && state.Length is >0 and <=560
                && row[2] is object[] moves && moves.Length <= 12
                && moves.All(t => t is string m && m.Length is >0 and <=40 && m.Trim() == m)
                && moves.Distinct().Count() == moves.Length
                && row[3] is string write && write.Length <=160 && (write.Trim().Length > 0 || moves.Length != 0))
                return new TurnCard { Id=id, Rules=rules, State=state, Moves=moves.Cast<string>().ToArray(), Write=write.Trim() };
        }
        catch { }
        return null;
    }
    private TurnCard? _turnCard;
    private readonly JavaScriptSerializer _playJson = new() { MaxJsonLength = 4096, RecursionLimit = 6 };
    private bool AnswerGame(int id, object? answer)
    {
        try
        {
            _webView.CoreWebView2.PostWebMessageAsJson(_playJson.Serialize(new { kind = "play_result", id, answer }));
            return true;
        }
        catch { return false; }
    }
    private bool FinishGameTurn(object? answer)
    {
        if (_turnCard == null) return false;
        int id = _turnCard.Id;
        _turnCard = null;
        _toolTip.SetToolTip(_titleLabel, _savedTitle);
        return AnswerGame(id, answer);
    }
    private void ReceiveGameRequest(string raw)
    {
        string prefix = "!play:" + _playKey + ":";
        if (!raw.StartsWith(prefix, StringComparison.Ordinal)) return;
        int split = raw.IndexOf(':', prefix.Length);
        if (split < 0 || !int.TryParse(raw.Substring(prefix.Length, split - prefix.Length),
            NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0) return;
        try
        {
            if (_relay is { Play:true, Paused:false } && _turnCard == null && CanStartHandoff
                && (GameEdition()!="hunt" || _hunt!=null)
                && DecodeTurn(_playJson,raw.Substring(split+1),id) is { } parsed)
            {
                _lastGameAnswer = null;
                _turnCard = parsed;
                StartHandoff(new PlaySheet { Mode = "play" });
                _toolTip.SetToolTip(_titleLabel, parsed.Rules + "\n" + parsed.State + "\n" + string.Join("  ·  ",parsed.Moves) + "\n" + parsed.Write);
                return;
            }
        }
        catch { }
        AnswerGame(id,null);
    }

    // Use the handoff number as the version. The caller must have obtained
    // this exact immutable offer. No coordinates, hidden answer or screenshot.
    private object ReadGameTurn(TurnCard card)
    {
        card.Seen = true;
        RefreshHandoff();
        if (GameEdition()=="hunt" && _hunt is { } chart)
            return new
            {
                status="shared_observed", path=_presentedPath, loaded_bytes_sha256=_lastPresentedBytesSha256,
                frame_seq=_handoffNumber, input_dispatched=false, preview_captured=true,
                image_width=chart.Width, image_height=chart.Height, preview_png_base64=chart.Base64,
                a11y_snapshot=new { mode="play", rules=card.Rules, state=card.State, moves=card.Moves, write=card.Write,
                    picture=chart.Name, picture_hash=chart.Digest }
            };
        return new
        {
            status="shared_observed", path=_presentedPath, loaded_bytes_sha256=_lastPresentedBytesSha256,
            frame_seq=_handoffNumber, input_dispatched=false, preview_captured=false,
            a11y_snapshot=new { mode="play", rules=card.Rules, state=card.State, moves=card.Moves, write=card.Write }
        };
    }

    public object PlayFromModel(string grant,int frame,string move,string line,string rule,string samples)
    {
        if (!Current(grant) || _turnCard is not { Seen:true } card || frame != _handoffNumber)
            return new { status="handoff_expired", input_dispatched=false };
        if (card.Moves.Length != 0 ? !card.Moves.Contains(move) : move.Length != 0)
            return new { status="choice_unavailable", input_dispatched=false };
        line = line.Trim();
        if (line.Length > 180 || (card.Write.Length > 0) != (line.Length > 0))
            return new { status="line_unavailable", input_dispatched=false };
        RopePull? pull = null;
        if (GameEdition()=="tug" && move==RopePull.Invent)
        {
            pull = new RopePull { rule=rule, samples=samples };
            if (!pull.Valid())return new { status="bad_motion",input_dispatched=false };
        }
        else if (samples.Length!=0 || rule.Length!=0)return new { status="choice_unavailable", input_dispatched=false };
        var sent = FinishGameTurn(pull==null ? (object)new { move,line } : new { move,line,motion=pull.samples });
        if (sent) _lastGameAnswer = (move,line,new LilithBridge.CardMoment {
            rules=card.Rules, state=card.State, moves=card.Moves, write=card.Write
        },null,pull);
        ReleaseGrant("finished");
        return new
        {
            status=sent?"shared_moved":"execution_uncertain", path=_presentedPath, loaded_bytes_sha256=_lastPresentedBytesSha256,
            frame_seq=frame, input_dispatched=sent, input_mechanism="play", preview_captured=false
        };
    }
}
