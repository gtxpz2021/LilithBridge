using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Web.Script.Serialization;

namespace LilithStageHost;

internal sealed class TrialAnswer
{
    internal readonly int Question;
    internal readonly string Move,Line;
    internal TrialAnswer(int id,string move,string line) {Question=id;Move=move;Line=line.Trim();}
}

// A miniature loop inside the existing, isolated trial. Both hands belong to
// the author. No public grant, player event, inbox, cards or extra model job.
internal sealed partial class TrialForm
{
    private readonly string _rehearsalKey = Guid.NewGuid().ToString("N");
    private readonly JavaScriptSerializer _trialJson = new() { MaxJsonLength = 4096, RecursionLimit = 6 };
    private StageForm.TurnCard? _rehearsal;
    private DateTime _questionAt;
    private void ReceivePrivateTurn(string raw)
    {
        string prefix="!play:"+_rehearsalKey+":";
        if(!raw.StartsWith(prefix,StringComparison.Ordinal)) return;
        int split=raw.IndexOf(':',prefix.Length);
        if(split<0 || !int.TryParse(raw.Substring(prefix.Length,split-prefix.Length),NumberStyles.None,
            CultureInfo.InvariantCulture,out var id) || id<1) return;
        var card=StageForm.DecodeTurn(_trialJson,raw.Substring(split+1),id);
        if(card==null){PostPrivateAnswer(id,null);return;}
        _rehearsal=card;
        _questionAt=DateTime.UtcNow;
    }
    private void DescribePrivateTurn(Dictionary<string,object> a11y)
    {
        if(_rehearsal is not { } c) return;
        if((DateTime.UtcNow-_questionAt).TotalSeconds>=93){_rehearsal=null;return;}
        c.Seen=true;
        a11y["rehearsal"]=new {question=c.Id,rules=c.Rules,state=c.State,moves=c.Moves,write=c.Write};
    }
    private bool CanReplyToTrial(TrialAnswer? answer) =>
        answer!=null && _rehearsal is {Seen:true} c && c.Id==answer.Question
        && (DateTime.UtcNow-_questionAt).TotalSeconds<93
        && (c.Moves.Length==0 ? answer.Move.Length==0 : c.Moves.Contains(answer.Move))
        && answer.Line.Length<=180 && (answer.Line.Length>0)==(c.Write.Length>0);
    private void PostPrivateAnswer(int id, object? answer) =>
        _webView.CoreWebView2.PostWebMessageAsJson(_trialJson.Serialize(new{kind="play_result",id,answer}));
}
