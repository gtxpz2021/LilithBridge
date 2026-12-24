using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace LilithStageHost;

internal sealed partial class StageForm
{
    // Markup alone never authorizes input. An offer number is only meaningful
    // to a separately authorized public relay, never a page or model command.
    private sealed class PlaySheet
    {
        internal int Offer, ViewportWidth, ViewportHeight, PageRevision;
        // Use CSS-space centers for grant identity. The WinForms control and a
        // capture can have different pixel dimensions under WebView2 scaling.
        internal readonly List<(string label, double x, double y)> Centers = new();
        internal bool SameOffer(PlaySheet? other)
        {
            if (other == null || Offer != other.Offer || Mode != other.Mode || Rules != other.Rules || State != other.State
                || ViewportWidth != other.ViewportWidth || ViewportHeight != other.ViewportHeight
                || Centers.Count != other.Centers.Count) return false;
            for (int i=0; i < Centers.Count; ++i)
                if (!Centers[i].Equals(other.Centers[i])) return false;
            return true;
        }
        internal string Mode = "", Rules = "", State = "";
        internal readonly List<(string label, int x, int y)> Choices = new();
        internal object View(string? clicked) => new {
            untrusted_page_material = true, mode = Mode, rules = Rules, state = State, clicked_label = clicked,
            choices = Choices.ConvertAll(c => new { label = c.label, x = c.x, y = c.y })
        };
        internal string? At(int x, int y) => Choices.Find(c => Math.Abs(c.x-x) <= 2 && Math.Abs(c.y-y) <= 2).label;
        internal bool Same(PlaySheet? other)
        {
            if (other == null || other.Mode != Mode || other.Rules != Rules || other.State != State
                || other.Choices.Count != Choices.Count) return false;
            for (int i=0; i < Choices.Count; ++i)
                if (!Choices[i].Equals(other.Choices[i])) return false;
            return true;
        }
    }
    private PlaySheet? _playBasis;
    // No document-wide text, input values, titles, hidden attributes as text,
    // page-defined action IDs or script bodies. Old unmarked works remain visual.
    private const string PlayHead = @"(()=>{
      const b=document.body;
      if(!b || !b.hasAttribute('data-lilith-play')) return null;
      const n=b.getAttribute('data-lilith-offer')||'';
      const offer=/^[1-9]\d{0,9}$/.test(n)&&Number(n)<=2147483647?Number(n):0;
    ";
    private const string PlayBody = @"
      const mode=b.getAttribute('data-lilith-play');
      if(!['turn','strategy'].includes(mode)||document.hidden||document.querySelector('input,textarea,select,[contenteditable],[role=textbox]'))return false;
      function item(el,limit){
        if(!el || el.closest('[hidden],[aria-hidden=true],template,script,style') || el.children.length) return null;
        const t=el.innerText.trim().replace(/\s+/g,' ');
        if(!t || t.length>limit) return null;
        const rect=el.getBoundingClientRect();
        let x=rect.left+rect.width/2, y=rect.top+rect.height/2;
        if(rect.width<4||rect.height<4||rect.left<-.5||rect.top<-.5||rect.right>innerWidth+.5||rect.bottom>innerHeight+.5)return null;
        for(let p=el;p;p=p.parentElement){
          const s=getComputedStyle(p);
          if(s.display==='none'||s.visibility!=='visible'||Number(s.opacity)<0.1) return null;
        }
        if(document.elementFromPoint(x,y)!==el)return null;
        return [t, x/innerWidth, y/innerHeight];
      }
      const rules=item(b.querySelector('[data-rules]'),220), state=item(b.querySelector('[data-state]'),130);
      if(!rules||!state)return false;
      let choices=[];
      for(const button of b.querySelectorAll('button[data-move]:enabled')){
        if(button.getAttribute('aria-disabled')==='true'||button.closest('[inert]'))continue;
        const row=item(button,30);
        if(row)choices.push(row);
        if(choices.length>12)return false;
      }
      return [mode,rules[0],state[0],choices,offer,innerWidth,innerHeight];
    })()";

    private async Task<PlaySheet?> ReadPlaySheetAsync(int width,int height, int afterOffer = -1)
    {
        // Idle polling returns before any selector or layout work. On a new
        // offer, snapshot its ID and all visible choices in one DOM operation.
        string script = afterOffer < 0 ? PlayHead + PlayBody : PlayHead + "if(offer<="
            + afterOffer.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")return null;" + PlayBody;
        string raw = await _webView.CoreWebView2.ExecuteScriptAsync(script);
        if (raw == "null") return null;
        if (raw.Length > 8192) return new PlaySheet();
        try
        {
            if (new JavaScriptSerializer { MaxJsonLength = 8192, RecursionLimit = 6 }.DeserializeObject(raw) is not object[] a
                || a.Length != 7 || a[4] is not int offer || offer < 0
                || a[5] is not int vw || vw <= 0 || a[6] is not int vh || vh <= 0
                || a[0] is not string mode || (mode != "turn" && mode != "strategy")
                || a[1] is not string rules || rules.Length is <1 or >220
                || a[2] is not string state || state.Length is <1 or >130
                || a[3] is not object[] moves || moves.Length>12) return new PlaySheet();
            var sheet = new PlaySheet { Mode=mode, Rules=rules, State=state, Offer=offer, ViewportWidth=vw, ViewportHeight=vh };
            foreach (var item in moves)
            {
                if (item is not object[] m || m.Length!=3 || m[0] is not string label || label.Length is <1 or >30)
                    return new PlaySheet();
                double u = Convert.ToDouble(m[1]), v = Convert.ToDouble(m[2]);
                int x=checked((int)Math.Round(u*width));
                int y=checked((int)Math.Round(v*height));
                if (x<0 || x>=width || y<0 || y>=height) return new PlaySheet();
                sheet.Choices.Add((label,x,y));
                sheet.Centers.Add((label,u*vw,v*vh));
            }
            return sheet;
        }
        catch { return new PlaySheet(); }
    }
}
