using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;
using LilithBridge;

namespace LilithStageHost;

internal sealed partial class StageForm
{
    private static readonly Lazy<string> HuntEdition = new(() => EditionOf("PictureHunt"));
    private sealed class Chart
    {
        public int Width, Height;
        public string Base64 = "", Name = "", Digest = "";
    }
    private Chart? _hunt;

    // Mark up the *original* once, before either player has placed anything.
    // No capture of the page: it can contain a private answer, clues in
    // progress, a loupe and keyboard/pointer hover, even before a click.
    private static Chart? PrintChart(string b64, string name, string digest)
    {
        if (b64.Length is < 36 or > 17000000 || !b64.StartsWith("iVBORw0KGgo",StringComparison.Ordinal)
            || name.Length is 0 or >80 || Path.GetFileName(name)!=name
            || !name.EndsWith(".png",StringComparison.OrdinalIgnoreCase)) return null;
        var data = Convert.FromBase64String(b64);
        if (!string.Equals(HostAssetAirlock.ComputeSha256Hex(data),digest,StringComparison.OrdinalIgnoreCase)) return null;
        using var bytes = new MemoryStream(data,false);
        using var art = new Bitmap(bytes);
        if (art.Width is 0 or > 1600 || art.Height is 0 or > 1600) return null;
        double scale = Math.Min(1128.0/art.Width,832.0/art.Height);
        int w = Math.Max(12,(int)Math.Round(art.Width*scale));
        int h = Math.Max(8,(int)Math.Round(art.Height*scale));
        int l=30, t=28;
        using var plate = new Bitmap(w+l*2,h+2*t,PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(plate);
        g.Clear(Color.FromArgb(248,246,231));
        g.InterpolationMode=InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode=PixelOffsetMode.Half;
        g.DrawImage(art,new Rectangle(l,t,w,h));
        g.PixelOffsetMode=PixelOffsetMode.Default;
        g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var ink = new SolidBrush(Color.FromArgb(20,52,61));
        using var hair = new Pen(Color.FromArgb(104,22,45,51),1f);
        using var chalk = new Pen(Color.FromArgb(112,255,255,245),1f);
        using var type = new Font("Segoe UI",17f,FontStyle.Bold,GraphicsUnit.Pixel);
        using var fmt = new StringFormat { Alignment=StringAlignment.Center, LineAlignment=StringAlignment.Center };
        for (int i=0;i<=12;i++)
        {
            int x=l+(int)Math.Round(w*i/12.0);
            if (i<12)
            {
                var tag=((char)('A'+i)).ToString();
                float cx=l+(i+.5f)*w/12;
                g.DrawString(tag,type,ink,cx,t*.5f,fmt);
                g.DrawString(tag,type,ink,cx,t+h+t*.5f,fmt);
            }
            g.DrawLine(chalk,x+1,t,x+1,t+h);
            g.DrawLine(hair,x,t,x,t+h);
        }
        for (int i=0;i<=8;i++)
        {
            int y=t+(int)Math.Round(h*i/8.0);
            if (i<8)
            {
                float cy=t+(i+.5f)*h/8;
                string tag=(i+1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                g.DrawString(tag,type,ink,l*.5f,cy,fmt);
                g.DrawString(tag,type,ink,w+l+l*.5f,cy,fmt);
            }
            g.DrawLine(chalk,l,y+1,l+w,y+1);
            g.DrawLine(hair,l,y,l+w,y);
        }
        using var output = new MemoryStream();
        plate.Save(output,ImageFormat.Png);
        return new Chart { Width=plate.Width, Height=plate.Height, Base64=Convert.ToBase64String(output.ToArray()),
            Name=name, Digest=digest };
    }

    // Replay the same plate on a deliberate return. This is a pure
    // conversion of supplied bytes, independent of any current public game.
    internal static object Reprint(string data,string name,string digest)
    {
        try
        {
            var p=PrintChart(data,name,digest);
            if(p!=null)return new {status="chart", width=p.Width,height=p.Height,png=p.Base64};
        }
        catch(Exception) { }
        return new {status="unavailable"};
    }

    public async Task<object> SetHuntAsync(string session,string data,string name,string digest)
    {
        bool Here() => session.Length==32 && session==_session && _windowVisiblyShown && !_renderInFlight
            && _relay is { Play:true } && HuntEdition.Value.Length==64 && GameEdition()=="hunt";
        if (!Here() || _hunt != null) return new { status="unavailable" };
        var sheet=await Task.Run(()=>PrintChart(data,name,digest));
        if (sheet==null || !Here() || _hunt != null) return new { status="image_unavailable" };
        // No file or directory is made available to the web page.
        data=Convert.ToBase64String(Convert.FromBase64String(data));
        _hunt=sheet;
        await _webView.CoreWebView2.ExecuteScriptAsync(
            "window.dispatchEvent(new CustomEvent('map-open',{detail:'data:image/png;base64,"+data+"'}));");
        return new { status=Here() && _hunt==sheet ? "picture_shown" : "retired" };
    }
}