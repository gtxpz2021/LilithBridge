using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

// The model is an optional, opt-in installation. Merely opening the menu,
// refreshing a config or starting a cloud session never starts an engine.
internal static class LocalInference
{
    internal const string Model = "qwen3.5-9b-local";
    internal const string Folder = "local-qwen-v1";
    private const string Weights = "Qwen3.5-9B-Q4_K_M.gguf";
    private const string Vision = "mmproj-F16.gguf";
    private static readonly object Gate = new();
    private static readonly SemaphoreSlim Startup = new(1,1);
    private static Engine? _engine;

    internal static bool Installed(string root)
    {
        try
        {
            string dir=Path.Combine(root,Folder);
            return File.Exists(Path.Combine(dir,"bin","llama-server.exe"))
                && new FileInfo(Path.Combine(dir,Weights)).Length == 5680522464L
                && new FileInfo(Path.Combine(dir,Vision)).Length == 918166080L;
        }
        catch (Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    // A dedicated client for the process we started. No system proxy, cookies,
    // redirects, external URL, or credential from a configured provider.
    internal sealed class Engine : IDisposable
    {
        private readonly Process _server;
        private readonly ChildProcessJobObject? _job;
        private readonly CancellationTokenRegistration _listener;
        private readonly string _token;
        private readonly Uri _root;
        internal readonly RequestSendPermission Grant;
        private readonly HttpClient _http;
        internal bool Ready { get; private set; }
        internal bool Alive => Grant.Allowed && !_server.HasExited;
        internal string Endpoint => new Uri(_root,"v1/chat/completions").AbsoluteUri;
        private int _retired;

        internal Engine(string dir, RequestSendPermission permission)
        {
            Grant=permission;
            var socket=new TcpListener(IPAddress.Loopback,0);
            int port;
            try { socket.Start(); port=((IPEndPoint)socket.LocalEndpoint).Port; }
            finally { socket.Stop(); }
            _token=Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N");
            _root=new Uri("http://127.0.0.1:"+port+"/");
            var start=new ProcessStartInfo(Path.Combine(dir,"bin","llama-server.exe"))
            {
                CreateNoWindow=true, UseShellExecute=false, WorkingDirectory=Path.Combine(dir,"bin")
            };
            // Pass only Windows paths needed by the video driver, plus a
            // one-use local secret. No inherited provider credentials.
            start.EnvironmentVariables.Clear();
            foreach(var name in new[] {"SystemRoot","windir","TEMP","TMP","LOCALAPPDATA","APPDATA","USERPROFILE","ProgramData"})
                if(Environment.GetEnvironmentVariable(name) is { Length: > 0 } dirValue)
                    start.EnvironmentVariables[name]=dirValue;
            start.EnvironmentVariables["PATH"]=Environment.SystemDirectory;
            start.EnvironmentVariables["LLAMA_API_KEY"]=_token;
            foreach (var item in new[] {"--offline","--host","127.0.0.1","--port",port.ToString(),
                "--no-webui","--no-slots","--log-disable","--alias",Model,
                "-m",Path.Combine(dir,Weights),"--mmproj",Path.Combine(dir,Vision),
                "--jinja","--reasoning","auto","--reasoning-format","deepseek",
                "--parallel","1","--cache-ram","768","--image-max-tokens","512",
                "--ctx-checkpoints","12","--checkpoint-min-step","1024",
                "-c","81920","-ngl","all","-fa","on","-t","4"}) start.AddArgument(item);
            _server=Process.Start(start) ?? throw new IOException("model start");
            _job=ChildProcessJobObject.TryAttach(_server);
            _http=new HttpClient(new HttpClientHandler{UseProxy=false,UseCookies=false,AllowAutoRedirect=false})
                {Timeout=Timeout.InfiniteTimeSpan};
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",_token);
            _listener=permission.Token.Register(()=>Retire(this));
        }

        internal async Task WaitAsync(CancellationToken ct)
        {
            // Startup is shared. A cancelled turn does not pin a failed
            // launch or get to submit anything after a provider switch.
            var watch=Stopwatch.StartNew();
            while (watch.Elapsed.TotalSeconds < 90 && Alive)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var response=await _http.GetAsync(new Uri(_root,"v1/models"),ct).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        string info=await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        if (info.Contains(Model,StringComparison.Ordinal) && Alive) { Ready=true;return; }
                        break;
                    }
                }
                catch(HttpRequestException) { }
                await Task.Delay(200,ct).ConfigureAwait(false);
            }
            throw new IOException("local model unavailable");
        }

        internal Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            if (!Ready || !Alive || request.RequestUri?.AbsoluteUri != Endpoint
                || request.Headers.Authorization != null)
                throw new InvalidOperationException("Local model changed");
            return _http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
        }

        public void Dispose()
        {
            if(Interlocked.Exchange(ref _retired,1)!=0)return;
            _listener.Dispose();
            _http.Dispose();
            try { if (!_server.HasExited) PortCompat.KillProcessTree(_server); } catch { }
            _job?.Dispose();
            _server.Dispose();
        }
    }

    internal static async Task<Engine> ConnectAsync(BridgeConfig config,CancellationToken ct)
    {
        if (!config.IsLocal || config.SendPermission is not { Allowed:true } permission)
            throw new InvalidOperationException("No local session");
        await Startup.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock(Gate) if (_engine is { Ready:true,Alive:true } live && live.Grant==permission)return live;
            Stop();
            if (!Installed(config.DataDirectory))throw new FileNotFoundException("Local model missing");
            var engine=await Task.Run(()=>new Engine(Path.GetFullPath(Path.Combine(config.DataDirectory,Folder)),permission),ct)
                .ConfigureAwait(false);
            try
            {
                lock(Gate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!permission.Allowed)throw new OperationCanceledException(ct);
                    _engine=engine;
                }
                await engine.WaitAsync(ct).ConfigureAwait(false);
                return engine;
            }
            catch { Retire(engine); throw; }
        }
        finally { Startup.Release(); }
    }

    private static void Retire(Engine engine)
    {
        lock(Gate) if (_engine==engine) _engine=null;
        engine.Dispose();
    }

    internal static void Stop()
    {
        Engine? last;
        lock(Gate){last=_engine;_engine=null;}
        last?.Dispose();
    }
}
