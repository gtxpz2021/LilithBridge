using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LilithStageHost;

internal sealed partial class StageForm
{
    private readonly SemaphoreSlim _cellGate = new(1, 1);
    private volatile bool _cellInFlight;

    // An empty, private document owns one dedicated Worker. Only the fixed
    // broker has access to the webview channel. No assets, room mapping, user
    // profile, tool bridge or shared scene handlers are installed here.
    private const string CellPage = @"<!doctype html><meta charset=utf-8>
<meta http-equiv='Content-Security-Policy' content=""default-src 'none'; base-uri 'none'; object-src 'none'; connect-src 'none'; worker-src blob:; script-src 'nonce-lbLocalRunner'; form-action 'none'"">
<script nonce='lbLocalRunner'>
'use strict';
const before = '""use strict"";\nself.onmessage = async ({data}) => {\n'
 + ' const send = self.postMessage.bind(self), stringify = JSON.stringify.bind(JSON), lines = [];\n'
 + ' const print = (...v)=>{ if (lines.length < 40) lines.push(v.map(x => typeof x === ""string"" ? x : stringify(x)).join("" "").slice(0,900)); };\n'
 + ' console.log = print;\n'
 + ' try {\n'
 + '  let readMoments=false; for(const f of data.files){if(f.name===""#moments""){let text=f.text;Object.defineProperty(f,""text"",{enumerable:true,configurable:true,get(){readMoments=true;return text},set(v){text=v}})}if(f.image){const [meta,s]=f.image.split("","");const bytes=Uint8Array.from(atob(s),c=>c.charCodeAt(0));f.image=await createImageBitmap(new Blob([bytes],{type:meta.slice(5,-7)}));f.width=f.image.width;f.height=f.image.height;}}\n'
 + `" + Landmarks + @"`
 + '  for(const f of data.files) if(f.image) Object.defineProperty(f,""paint"",{value:()=>{const c=new OffscreenCanvas(f.width,f.height),p=c.getContext(""2d"");p.drawImage(f.image,0,0);Object.defineProperties(p,{width:{get:()=>c.width},height:{get:()=>c.height},getContext:{value:type=>c.getContext(type)}});return p;}});\n'
 + '  for(const f of data.files)if(f.image)Object.defineProperty(f,""square"",{value:key=>{if(!/^[A-La-l][1-8]$/.test(String(key)))return null;const col=String(key).toUpperCase().charCodeAt(0)-65,row=Number(String(key)[1])-1,w=f.width/12,h=f.height/8;return {x:(col+.5)*w,y:(row+.5)*h,left:col*w,top:row*h,w,h};}});\n'
 + '  for(const f of data.files)if(f.image)Object.defineProperty(f,""areas"",{value:()=>{if(f.width>1600||f.height>1600)return [];const data=f.paint().getImageData(0,0,f.width,f.height).data;return landmarks(data,f.width,f.height);}});\n'
 + '  const ret = await (async function(files, args, print) {\n';
const after = '\n  })(data.files, data.args, print);\n'
 + '  const paper=c=>c instanceof OffscreenCanvasRenderingContext2D?c.canvas:c;\n'
 + '  const canvases=paper(ret) instanceof OffscreenCanvas?[paper(ret)]:Array.isArray(ret)&&ret.some(c=>paper(c) instanceof OffscreenCanvas)?ret.map(paper):null;\n'
 + '  if (canvases) {\n'
 + '   if(canvases.length>4) throw new Error(""Return at most 4 canvases"");\n'
 + '   const pixels=[];\n'
 + '   for(const c of canvases){\n'
 + '    if(!(c instanceof OffscreenCanvas)) throw new Error(""Return only OffscreenCanvas objects in a picture array"");\n'
 + '    if(c.width<1 || c.height<1 || c.width>1600 || c.height>1600) throw new Error(""Canvas dimensions must be 1..1600"");\n'
 + '    pixels.push(await createImageBitmap(c));\n'
 + '   }\n'
 + '   send({kind:""pixels"",pixels,readMoments,log:lines.join(""\\n"")},pixels);\n'
 + '  }else{\n'
 + '   const result = ret===undefined?"""":typeof ret===""string""?ret:stringify(ret);\n'
 + '   send({kind:typeof ret===""string""||ret===undefined?""text"":""json"",body:result,readMoments,log:lines.join(""\\n"")});\n'
 + '  }\n'
 + ' } catch(e) { send({kind:""error"",body:String(e).slice(0,1200),log:lines.join(""\\n"")}); }\n'
 + '};';
window.chrome.webview.addEventListener('message', e=>{
 let m=JSON.parse(e.data), url, worker, timer, closed=false;
 function finish(kind, body, log='', preview='', readMoments=false) {
    if(closed)return;
    closed=true;
    if(worker)worker.terminate();
    if(url)URL.revokeObjectURL(url);
    clearTimeout(timer);
    const picture=kind==='png'||kind==='pictures';
    if((!picture&&!['text','json','error','timeout'].includes(kind))||typeof body!=='string'||body.length>(picture?15000000:130000)){
       kind='error';body='Invalid result or result too large';
    }
    window.chrome.webview.postMessage(JSON.stringify({kind,body,readMoments,preview:picture&&kind!=='error'&&typeof preview==='string'&&preview.length<=3000000?preview:'',log:typeof log==='string'?log.slice(0,4000):''}));
 }
 try{
    url=URL.createObjectURL(new Blob([before,m.code,after],{type:'text/javascript'}));
    worker=new Worker(url);
    timer=setTimeout(()=>finish('timeout','Stopped after 5 seconds'),5000);
    // The broker derives both copies from the same decoded pixels. Only
    // transferable bitmap objects can be a picture, never a string from JS.
    worker.onmessage=async({data})=>{
       if(closed)return;
       worker.onmessage=null;
       worker.terminate();
       if(data?.kind!=='pixels'){
          if(!['text','json','error'].includes(data?.kind))return finish('error','Invalid result type');
          return finish(data.kind,data.body,data.log,'',data.readMoments===true);
       }
       const images=Array.isArray(data.pixels)?data.pixels:[data.pixels];
       if(images.length<1||images.length>4)return finish('error','Expected 1 to 4 pictures');
       for(const image of images){
          if(!(image instanceof ImageBitmap)||image.width<1||image.height<1||image.width>1600||image.height>1600)
             return finish('error','Expected bitmap pixels with dimensions 1..1600');
       }
       const read=blob=>new Promise((resolve,reject)=>{
          const reader=new FileReader();
          reader.onload=()=>resolve(reader.result);
          reader.onerror=()=>reject(new Error('Picture encoding failed'));
          reader.readAsDataURL(blob);
       });
       try{
          const sheets=[];
          let total=0;
          for(const image of images){
             const canvas=new OffscreenCanvas(image.width,image.height);
             canvas.getContext('2d').drawImage(image,0,0);
             const b=await canvas.convertToBlob({type:'image/png'});
             total+=b.size;
             if(total>11000000)throw new Error(images.length===1?'PNG exceeds 11 MB':'Combined PNGs exceed 11 MB. Return fewer or smaller canvases.');
             sheets.push(await read(b));
          }
          if(images.length>1){
             const rows=Math.ceil(images.length/2), cellW=500, cellH=800/rows;
             const c=new OffscreenCanvas(1000,800), g=c.getContext('2d');
             g.fillStyle='white';g.fillRect(0,0,c.width,c.height);
             images.forEach((image,i)=>{
                const r=Math.min(cellW/image.width,cellH/image.height);
                const w=image.width*r,h=image.height*r;
                g.drawImage(image,(i%2)*cellW+(cellW-w)/2,Math.floor(i/2)*cellH+(cellH-h)/2,w,h);
             });
             const jpeg=await read(await c.convertToBlob({type:'image/jpeg',quality:0.9}));
             if(jpeg.length>3000000)throw new Error('JPEG overview exceeds 3000000 characters');
             return finish('pictures',JSON.stringify(sheets),data.log,jpeg,data.readMoments===true);
          }
          const image=images[0];
          let preview='';
          if(total>750000 || m.sunprint===true){
             const r=Math.min(1,(m.sunprint===true?480:1280)/Math.max(image.width,image.height));
             const c=new OffscreenCanvas(Math.round(image.width*r)||1,Math.round(image.height*r)||1);
             const g=c.getContext('2d');
             g.fillStyle='white';g.fillRect(0,0,c.width,c.height);g.drawImage(image,0,0,c.width,c.height);
             preview=await read(await c.convertToBlob({type:'image/jpeg',quality:0.9}));
          }
          finish('png',sheets[0],data.log,preview,data.readMoments===true);
       }catch(err){finish('error',String(err).slice(0,900),data.log,'',data.readMoments===true);}
       finally{for(const image of images)image.close();}
    };
    worker.onmessageerror=()=>finish('error','Unserializable result');
    worker.onerror=e=>{ e.preventDefault();finish('error',String(e.message||'Script error').slice(0,900)+' (line '+Math.max(1,e.lineno-before.split('\n').length+1)+')'); };
    worker.postMessage({files:m.files,args:m.args});
 }catch(err){finish('error',String(err).slice(0,900));}
},{once:true});
</script>";

    internal async Task<object> RunCellAsync(string packet, Action<string>? penOutput = null)
    {
        if (!_cellGate.Wait(0)) return new { status = "busy" };
        _cellInFlight = true;
        TouchActivity();
        try
        {
            var env = await EnsureEnvironmentAsync();
            var options = env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            options.ProfileName = "work_cell";
            using var shell = new Form { ShowInTaskbar = false, Width = 24, Height = 24 };
            var view = new WebView2 { Dock = DockStyle.Fill };
            shell.Controls.Add(view);
            _ = shell.Handle;
            await view.EnsureCoreWebView2Async(env, options);
            var core = view.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsWebMessageEnabled = true;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            // NavigateToString can report a data: URI for the initial navigation.
            // The committed document and incoming messages must both be about:blank.
            bool initial = true;
            core.NavigationStarting += (_, e) =>
            {
                if (!initial || (e.Uri != "about:blank" && !e.Uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase)))
                    e.Cancel = true;
                initial = false;
            };
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                string uri = e.Request.Uri;
                if (uri != "about:blank" && !uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
                    e.Response = env.CreateWebResourceResponse(null, 403, "Forbidden", "Cache-Control: no-store");
            };
            var result = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Fail(string reason) => result.TrySetResult(new { status = "failed", reason });
            bool sent = false;
            core.ProcessFailed += (_, _) => Fail("renderer_closed");
            core.WebMessageReceived += (_, e) =>
            {
                try
                {
                    if (!sent || e.Source != "about:blank" || core.Source != "about:blank")
                    { Fail("unexpected_source"); return; }
                    string value = e.TryGetWebMessageAsString();
                    if (string.IsNullOrEmpty(value) || value.Length > 18500000) { Fail("result_size"); return; }
                    var json = new JavaScriptSerializer { MaxJsonLength = 18500000, RecursionLimit = 4 };
                    var o = json.DeserializeObject(value) as Dictionary<string, object>;
                    if (o == null || !o.TryGetValue("kind", out var k) || k is not string kind
                        || kind is not ("text" or "json" or "png" or "pictures" or "error" or "timeout")
                        || !o.TryGetValue("body", out var b) || b is not string body
                        || body.Length > (kind is "png" or "pictures" ? 15000000 : 130000)
                        || !o.TryGetValue("preview", out var q) || q is not string preview || preview.Length > 3000000
                        || !o.TryGetValue("log", out var l) || l is not string log || log.Length > 4000)
                    { Fail("result_shape"); return; }
                    if (kind == "pictures")
                    {
                        if (!preview.StartsWith("data:image/jpeg;base64,/9j/", StringComparison.Ordinal)
                            || json.DeserializeObject(body) is not object[] sheets || sheets.Length is < 2 or > 4)
                        { Fail("picture_group_shape"); return; }
                        foreach (var sheet in sheets)
                            if (sheet is not string png || !png.StartsWith("data:image/png;base64,iVBORw0KGgo", StringComparison.Ordinal))
                            { Fail("picture_group_png"); return; }
                    }
                    if (kind == "text" && body.Length <= 6144 && !result.Task.IsCompleted) penOutput?.Invoke(body);
                    result.TrySetResult(new { status = "returned", kind, body, log, preview,
                        moments_read = o.TryGetValue("readMoments",out var m) && m is true });
                }
                catch { Fail("result_read"); }
            };
            core.NavigationCompleted += (_, e) =>
            {
                try
                {
                    if (sent || !e.IsSuccess || core.Source != "about:blank") { Fail(!e.IsSuccess ? "initialize_" + e.WebErrorStatus : "initial_source"); return; }
                    sent = true;
                    core.PostWebMessageAsString(packet);
                }
                catch { Fail("dispatch"); }
            };
            core.NavigateToString(CellPage);
            return await Task.WhenAny(result.Task, Task.Delay(9000)) == result.Task
                ? await result.Task : new { status = "failed", reason = "worker_deadline" };
        }
        catch (Exception ex) { return new { status = "failed", reason = ex.GetType().Name }; }
        finally
        {
            _cellInFlight = false;
            TouchActivity();
            _cellGate.Release();
        }
    }
}
