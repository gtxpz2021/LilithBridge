using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection;
using System.Linq;
using System.Runtime.Loader;

public sealed class ObservationLoader : AssemblyLoadContext {
    readonly string shim;
    public ObservationLoader(string path) : base("offline-only-lilith") { shim=path; }
    protected override Assembly Load(AssemblyName name) =>
        name.Name=="mscorlib" ? LoadFromAssemblyPath(shim) : null;
}
// No HTTP client underneath this handler. Only synthetic frames leave the queue.
public sealed class ObservationWire : HttpMessageHandler {
    public List<string> Bodies=new List<string>();
    public Queue<string> Scopes=new Queue<string>();
    public string Question;
    public string Query;
    public string Note="我说够了会不会只笑一下？";
    public bool Slim=true;
    public int Sent;
    public bool Accept=true;
    public string Label;
    public bool Submit(string name) { ++Sent; Label=name; return Accept; }
    public string Result="刚刚我翻过了。";
    public string RetryText="";
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken t){
        var body=await r.Content.ReadAsStringAsync(t);
        Bodies.Add(body);
        if (Bodies.Count>18) throw new InvalidOperationException("Too many fixtures");
        object msg;
        string finish="stop";
        if(Scopes.Count>0){
            string scope=Scopes.Dequeue();
            bool inspection=scope=="inspect";
            var args=new Dictionary<string,object>();
            bool leave=scope=="keep" || scope=="drop";
            if(inspection) args["action"]="query_facts";
            else if(leave){
                args["when"]="after_reply";
                args["text"]=Note;
                if(scope=="drop")args["without"]="deepseek_conversation";
            }
            else {
                args["question"]=Question;
                if (scope=="before" || scope=="after") {
                    using var read=JsonDocument.Parse(body);
                    var messages=read.RootElement.GetProperty("messages");
                    using var prior=JsonDocument.Parse(messages[messages.GetArrayLength()-1].GetProperty("content").GetString());
                    var text=prior.RootElement.GetProperty(scope=="before"?"再往前翻":"再往后翻").GetString();
                    args["scope"]="archive_search";
                    args["ref"]=text.Split('=')[1];
                } else if(Slim) {
                    args["scope"]=scope=="retake"?"answer_again":"back_then";
                    if (scope=="search") args["query"]=Query;
                    else if (scope!="latest") args["ref"]="after_reply";
                    if (scope=="mixed") args["query"]="嘿";
                } else {
                    args["mode"]="read";
                    args["source_refs"]=new[]{"after_reply"};
                }
            }
            var tool=new { id="sim_"+Bodies.Count, type="function",
              function=new {name=inspection?"inspect_system_interventions":(leave?"leave_for_later":"review_context"),arguments=JsonSerializer.Serialize(args)} };
            msg=new {role="assistant",content="",reasoning_content="fixture",tool_calls=new[]{tool}};
            finish="tool_calls";
        }
        else {
            using var packet=JsonDocument.Parse(body);
            bool retry=packet.RootElement.GetProperty("messages").EnumerateArray()
              .Any(m=>m.GetProperty("content").ToString().Contains("本轮可见台词为空"));
            msg=new {role="assistant", content=retry && RetryText!="" ? RetryText : Result};
        }
        var reply=new { model="deepseek-flash",choices=new[]{new {index=0,finish_reason=finish,message=msg}},usage=new {prompt_tokens=1,completion_tokens=1,total_tokens=2}};
        return new HttpResponseMessage(HttpStatusCode.OK){ Content=new StringContent(JsonSerializer.Serialize(reply),Encoding.UTF8,"application/json") };
    }
}
