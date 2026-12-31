using System;
using System.Collections.Generic;
using System.IO;
using Clock = System.Diagnostics.Stopwatch;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

// One foreground turn at a time. One full create per attempt, never a
// retry, a reconnect or a server-side continuation. Retire on ANY ambiguity.
internal sealed class ChatGPTTurnSocket : IDisposable
{
    private const string Endpoint = "wss://api.openai.com/v1/responses";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly HashSet<string> _finished = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pastItems = new(StringComparer.Ordinal);
    private string _credential = "", _binding = "";
    // Keep optional BCL types out of fields, async state and public signatures.
    private IDisposable? _transport, _socket;
    private const int New=0, Connecting=1, Ready=2, Sending=3, Sent=4, Reading=5, Idle=6, Closed=7;
    private int _state, _attempts;
    private long _terminal, _sentAt;
    private Window? _last;
    internal bool ClockReady => _last != null;

    // A consistency check, NOT a request ID. Service timestamps are integral
    // seconds. Bound the new server creation using both prior events and the
    // local monotonic interval in which they could have occurred. We cannot
    // distinguish two plausible answers in the same window.
    private sealed class Window
    {
        private readonly long _sent, _seen, _start;
        private long _end;
        internal Window(long sent, long seen, long start) { _sent = sent; _seen = seen; _start = start; }
        private static long Minimum(long ticks) => Math.Max(0L, ticks - Clock.Frequency / 4) / Clock.Frequency;
        private static long Maximum(long ticks) => (ticks + Clock.Frequency / 4 + Clock.Frequency - 1) / Clock.Frequency;
        internal bool Follows(Window prior, long priorTerminal) =>
            prior._seen <= priorTerminal && priorTerminal <= _sent
            && _start - prior._start >= Minimum(_sent - prior._seen)
            && _start - prior._end >= Minimum(_sent - priorTerminal)
            && _start - prior._start <= Maximum(_seen - prior._sent);
        internal bool Close(long end, long now)
        {
            _end = end;
            return _end >= _start && now >= _seen && _end - _start <= Maximum(now - _sent);
        }
        internal bool Same(long start) => _start == start;
    }
    private bool _plain, _borrowed;
    private string? _route;
    private IdleRead? _watch;
    // Age starts before the first dial. Never reset on traffic, promotion,
    // response completion, or the next ConnectAsync on this transport.
    private long _openedAt;
    internal int AgeMs => (int)Math.Min(int.MaxValue,
        (Clock.GetTimestamp() - _openedAt) * 1000.0 / Clock.Frequency);
    internal int? LastAgeCheckMs { get; private set; }
    internal bool IdLimit => _pastItems.Count > 256 || _finished.Count > 256;
    internal int BorrowBeforeMs { get; set; } = ChatGPTIdleSlot.LifetimeMs;
    internal int? LastIdleCheckMs { get; private set; }
    internal int IdleMs => (int)Math.Min(int.MaxValue,
        (System.Diagnostics.Stopwatch.GetTimestamp() - _terminal) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

    // One pending receive, never a poll then a second reader. The first byte
    // returned while parked (including a partial message) poisons the socket.
    // The Task field deliberately avoids optional WebSocket types on HTTP.
    private sealed class IdleRead
    {
        internal readonly ArraySegment<byte> Buffer = new(new byte[16384]);
        internal readonly Task First;
        private int _phase;
        internal IdleRead(ChatGPTTurnSocket owner)
        {
            First = ((WebSocket)owner._socket!).ReceiveAsync(Buffer, CancellationToken.None);
            _ = First.ContinueWith(t =>
            {
                _ = t.Exception;
                if (Interlocked.CompareExchange(ref _phase, 2, 0) == 0) owner.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        internal bool Live => !First.IsCompleted && Volatile.Read(ref _phase) == 0;
        internal void Arm()
        {
            if (Interlocked.CompareExchange(ref _phase, 1, 0) != 0 || First.IsCompleted)
                throw Fault("ws_idle_event");
        }
    }

    internal bool WatchIdle()
    {
        if (!ClockReady || !_plain || IdLimit || Volatile.Read(ref _state) != Idle
            || _watch != null || AgeMs >= ChatGPTIdleSlot.LifetimeMs
            || (_socket as WebSocket)?.State != WebSocketState.Open) return false;
        _watch = new IdleRead(this);
        return _watch.Live;
    }

    internal bool CanBorrow(string accessToken, string binding)
    {
        try
        {
            return Volatile.Read(ref _state) == Idle && _watch?.Live == true
                && AgeMs < BorrowBeforeMs && _binding == binding
                && _credential == PortCompat.ToHexString(PortCompat.Sha256(Utf8.GetBytes(accessToken)))
                && (_socket as WebSocket)?.State == WebSocketState.Open;
        }
        catch { return false; }
    }
    internal int Attempts => Volatile.Read(ref _attempts);

    private static OpenAIProtocolException Fault(string code) => new(code, code switch
    {
        "ws_runtime" => "当前网络设置或游戏运行库不支持本轮连接，未改用其他通道。",
        "ws_auth_changed" => "本轮认证已变更，已停止使用原连接。",
        "ws_proxy" => "未能通过当前系统代理建立连接，本次未发送模型请求。",
        "ws_tls" => "无法验证 ChatGPT 安全连接，本次未发送模型请求。",
        "ws_handshake" => "ChatGPT 连接未能建立，本次未发送模型请求。",
        "ws_unknown_event" => "ChatGPT 返回未识别的事件，本轮已停止，未重发。",
        _ => "ChatGPT 本轮连接中断或事件不匹配，未重发或改用其他通道。"
    });

    // The game ships both a stripped System.dll and an overlay. Decide before
    // building the first frame. Never load a missing WebSocket type on HTTP.
    internal static bool SupportedRuntime()
    {
        try
        {
            var module = typeof(Uri).Module;
            if (module.ModuleVersionId != new Guid("6bb7fefc-aacb-438d-b896-4dbe54b13572")
                || module.GetType("System.Net.WebSockets.WebSocket")?.GetMethod("CreateFromStream") == null)
                return false;
            _ = Proxy();
            return true;
        }
        catch { return false; }
    }

    // Mono ClientWebSocket ignores Options.Proxy. Follow the desktop HTTPS
    // route or decline. Never send account data in CONNECT or answer a 407.
    private static Uri? Proxy()
    {
        var target = new Uri(OpenAISettings.ResponsesUrl);
        var current = WebRequest.DefaultWebProxy?.GetProxy(target) ?? target;
        var system = WebRequest.GetSystemWebProxy()?.GetProxy(target) ?? target;
        if (current != system || current.UserInfo.Length != 0 || system.UserInfo.Length != 0)
            throw Fault("ws_proxy");
        if (current == target)
        {
            foreach (var key in new[] { "HTTPS_PROXY", "ALL_PROXY", "HTTP_PROXY", "WSS_PROXY" })
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key))) throw Fault("ws_proxy");
            return null;
        }
        if (current.Scheme != "http" || current.Host.Length == 0 || current.Port < 1
            || current.PathAndQuery != "/" || current.Fragment.Length != 0) throw Fault("ws_proxy");
        return current;
    }

    internal void RememberHttp(string? responseId, JsonElement output)
    {
        if (Volatile.Read(ref _state) != New) throw Fault("ws_state");
        if (!string.IsNullOrWhiteSpace(responseId)) _finished.Add(responseId!);
        foreach (var item in output.EnumerateArray())
            if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                _pastItems.Add(id.GetString()!);
    }

    private void Move(int from, int to)
    {
        if (Interlocked.CompareExchange(ref _state, to, from) != from) throw Fault("ws_state");
    }

    private Exception Stop(Exception error, CancellationToken token, string category)
    {
        Dispose();
        if (token.IsCancellationRequested) return new OperationCanceledException(token);
        // No raw server data, exception messages, socket addresses or inner exceptions.
        return error as OpenAIProtocolException ?? Fault(category);
    }

    internal async Task ConnectAsync(string accessToken, string binding, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (!SupportedRuntime()) throw Fault("ws_runtime");
            if (string.IsNullOrWhiteSpace(binding) || string.IsNullOrWhiteSpace(accessToken)
                || accessToken.Length > 16384 || accessToken.Any(c => c <= ' ' || c > '~')) throw Fault("ws_auth_changed");
            string credential = PortCompat.ToHexString(PortCompat.Sha256(Utf8.GetBytes(accessToken)));
            if (Attempts != 0)
            {
                if (_binding != binding || _credential != credential) throw Fault("ws_auth_changed");
                if (_watch != null && _route != Proxy()?.AbsoluteUri) throw Fault("ws_proxy");
                Move(Idle, Ready);
                return;
            }
            Move(New, Connecting);
            _openedAt = Clock.GetTimestamp();
            _credential = credential;
            _binding = binding;
            using var cancel = token.Register(Dispose);
            await OpenAsync(accessToken, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Move(Connecting, Ready);
        }
        catch (Exception error) { throw Stop(error, token, "ws_handshake"); }
    }

    private async Task OpenAsync(string accessToken, CancellationToken token)
    {
        var endpoint = new Uri(Endpoint);
        Uri? proxy = Proxy();
        _route = proxy?.AbsoluteUri;
        var destination = proxy ?? endpoint;
        _transport = new TcpClient();
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _state) != Connecting) throw Fault("ws_state");
        await ((TcpClient)_transport).ConnectAsync(destination.DnsSafeHost, destination.Port)
            .WaitAsync(token).ConfigureAwait(false);
        Stream stream = ((TcpClient)_transport).GetStream();
        if (proxy != null)
        {
            string authority = endpoint.Host + ":" + endpoint.Port;
            await HeadersAsync(stream, "CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n\r\n",
                null, token).ConfigureAwait(false);
        }
        stream = await SecureAsync(stream, endpoint.Host, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var nonce = new byte[16];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
        string key = Convert.ToBase64String(nonce);
        using var sha = SHA1.Create(); // RFC 6455 §4.2.2, only for Upgrade validation.
        string accept = Convert.ToBase64String(sha.ComputeHash(
            Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        string request = "GET " + endpoint.PathAndQuery + " HTTP/1.1\r\nHost: " + endpoint.Authority
            + "\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: "
            + key + "\r\nAuthorization: Bearer " + accessToken + "\r\n\r\n";
        await HeadersAsync(stream, request, accept, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        _socket = WebSocket.CreateFromStream(stream, false, null, Timeout.InfiniteTimeSpan);
    }

    private static async Task<Stream> SecureAsync(Stream stream, string host, CancellationToken token)
    {
        try
        {
            var tls = new SslStream(stream, false, (_, certificate, _, errors) =>
                certificate != null && errors == SslPolicyErrors.None);
            await tls.AuthenticateAsClientAsync(host).WaitAsync(token).ConfigureAwait(false);
            if (!tls.IsAuthenticated || !tls.IsEncrypted || !tls.IsSigned || tls.SslProtocol != SslProtocols.Tls12
                && (int)tls.SslProtocol != 12288) throw Fault("ws_tls");
            return tls;
        }
        catch { token.ThrowIfCancellationRequested(); throw Fault("ws_tls"); }
    }

    // Read through CRLF CRLF, without consuming bytes from TLS or the first
    // WebSocket message. One response, bounded size, no redirect or auth retry.
    private static async Task HeadersAsync(Stream stream, string request, string? accept, CancellationToken token)
    {
        string code = accept == null ? "ws_proxy" : "ws_handshake";
        var bytes = Encoding.ASCII.GetBytes(request);
        try { await stream.WriteAsync(bytes, 0, bytes.Length, token).WaitAsync(token).ConfigureAwait(false); }
        finally { Array.Clear(bytes, 0, bytes.Length); }
        var data = new byte[32768];
        int n = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (n == data.Length || await stream.ReadAsync(data, n, 1, token).ConfigureAwait(false) != 1)
                throw Fault(code);
            n++;
            if (n >= 4 && data[n-4] == 13 && data[n-3] == 10 && data[n-2] == 13 && data[n-1] == 10) break;
        }
        string[] lines = Encoding.ASCII.GetString(data, 0, n - 4).Split(new[] { "\r\n" }, StringSplitOptions.None);
        string[] status = lines[0].Split(' ');
        if (status.Length < 2 || (status[0] != "HTTP/1.1" && !(accept == null && status[0] == "HTTP/1.0"))
            || status[1] != (accept == null ? "200" : "101")) throw Fault(code);
        bool upgrade = false, connection = false, matched = false;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0 || lines[i].Any(c => c < ' ' && c != '\t')) throw Fault(code);
            string name = lines[i].Substring(0, colon), value = lines[i].Substring(colon + 1).Trim(' ', '\t');
            if (name.Any(char.IsWhiteSpace)) throw Fault(code);
            switch (name.ToLowerInvariant())
            {
                case "location": case "transfer-encoding": case "sec-websocket-extensions":
                case "sec-websocket-protocol": throw Fault(code);
                case "content-length": if (value != "0") throw Fault(code); break;
                case "upgrade":
                    if (upgrade || !value.Equals("websocket", StringComparison.OrdinalIgnoreCase)) throw Fault(code);
                    upgrade = true; break;
                case "connection":
                    if (accept == null) break;
                    if (connection || !value.Split(',').Any(v => v.Trim().Equals("Upgrade", StringComparison.OrdinalIgnoreCase)))
                        throw Fault(code);
                    connection = true; break;
                case "sec-websocket-accept":
                    if (matched || value != accept) throw Fault(code);
                    matched = true; break;
            }
        }
        if (accept != null && !(upgrade && connection && matched)) throw Fault(code);
    }

    internal async Task SendAsync(string frame, CancellationToken token)
    {
        try
        {
            LastAgeCheckMs = LastIdleCheckMs = null;
            token.ThrowIfCancellationRequested();
            Move(Ready, Sending);
            using var cancel = token.Register(Dispose);
            var data = new ArraySegment<byte>(Utf8.GetBytes(frame));
            var ws = (WebSocket?)_socket;
            if (ws?.State != WebSocketState.Open) throw Fault("ws_closed");
            token.ThrowIfCancellationRequested();
            if (_watch != null) LastIdleCheckMs = IdleMs;
            LastAgeCheckMs = AgeMs;
            if (_watch != null)
            {
                // Restrict the loan only. Never truncate a reply or cut off
                // follow-up tool packets because of our local handoff policy.
                if (LastAgeCheckMs >= BorrowBeforeMs) throw Fault("ws_idle_expired");
                _watch.Arm();
            }
            Interlocked.Increment(ref _attempts);
            // The first await is AFTER initiating the write under the caller's source gates.
            _sentAt = Clock.GetTimestamp();
            await ws.SendAsync(data, WebSocketMessageType.Text, true, token).WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Move(Sending, Sent);
        }
        catch (Exception error) { throw Stop(error, token, "ws_send"); }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _state, Closed);
        // Closing TCP first interrupts a pending upgrade, TLS, read or write.
        try { Interlocked.Exchange(ref _transport, null)?.Dispose(); } catch { }
        try { Interlocked.Exchange(ref _socket, null)?.Dispose(); } catch { }
        _credential = _binding = "";
    }

    // Raw response IDs are compared in memory, never after log sanitization.
    // Only recognized control messages are excluded from the original parser.
    private sealed class Packet
    {
        private string? _id;
        private bool _created, _queued;
        private Window? _window;
        private readonly bool _resumed;
        internal Packet(bool resumed) => _resumed = resumed;
        private static long Seconds(JsonElement response, string name) =>
            response.ValueKind == JsonValueKind.Object && response.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n)
            && n > 0 && n <= 253402300799L ? n : 0;

        // A first answer remains deliverable if optional time evidence is
        // absent. Only an idle handoff needs this proof. A tool continuation
        // is still governed by the original per-item/per-response checks.
        private void CheckClock(string type, JsonElement response, ChatGPTTurnSocket owner)
        {
            long now = Clock.GetTimestamp();
            long start = Seconds(response, "created_at");
            if (type == "response.created")
            {
                if (start > 0 && owner._sentAt > 0 && now >= owner._sentAt)
                    _window = new Window(owner._sentAt, now, start);
                if (_resumed && (_window == null || owner._last == null
                    || !_window.Follows(owner._last, owner._terminal))) throw Fault("ws_clock");
            }
            else if (_window == null || !_window.Same(start) ||
                type == "response.completed" && !_window.Close(Seconds(response, "completed_at"), now))
            {
                _window = null;
                if (_resumed) throw Fault("ws_clock");
            }
            if (type == "response.completed") owner._last = _window;
        }
        private Dictionary<string, OutputSlot>? _slots;

        // Only for a packet on a borrowed connection. Contents die with this
        // read. Bind each added item to its exact output slot, including tools.
        // Fields such as annotation metadata and reasoning payloads may vary.
        private sealed class OutputSlot
        {
            private readonly int _index;
            private readonly string? _kind, _call, _name;
            private string? _phase;
            private bool _closed;
            private readonly Dictionary<int, StringBuilder> _parts = new();
            private readonly Dictionary<int, string> _done = new();
            private int? _partCount;
            internal OutputSlot(JsonElement item, int index)
            {
                _index = index;
                _kind = Kind(item);
                _call = Id(item, "call_id");
                _name = Id(item, "name");
                if (_kind is not ("function_call" or "message" or "reasoning")
                    || _kind == "function_call" && (_call == null || _name == null)) throw Fault("ws_binding");
                Identity(item);
            }

            private void Identity(JsonElement item)
            {
                if (Kind(item) != _kind || Id(item, "call_id") != _call || Id(item, "name") != _name
                    || Id(item, "role") is { } role && _kind == "message" && role != "assistant"
                    || Id(item, "namespace") is { } ns && _kind == "function_call" && ns != ChatGPTProtocol.ToolNamespace
                    || Id(item, "phase") is { } phase && (_phase ??= phase) != phase) throw Fault("ws_binding");
            }

            private void ClosePart(int index, string? value)
            {
                if (index < 0 || value == null || _parts.TryGetValue(index, out var deltas) && deltas.ToString() != value
                    || _done.TryGetValue(index, out var earlier) && earlier != value) throw Fault("ws_binding");
                _done[index] = value;
            }

            internal void Close(JsonElement item, int index, bool terminal)
            {
                if (index != _index || _closed && !terminal) throw Fault("ws_binding");
                Identity(item);
                if (_kind == "function_call") ClosePart(0, item.GetProperty("arguments").GetString());
                if (_kind == "message")
                {
                    int n = 0;
                    foreach (var part in item.GetProperty("content").EnumerateArray())
                    {
                        if (Kind(part) == "output_text") ClosePart(n, part.GetProperty("text").GetString());
                        else if (_parts.ContainsKey(n) || _done.ContainsKey(n)) throw Fault("ws_binding");
                        n++;
                    }
                    if ((_partCount ??= n) != n || _parts.Keys.Any(k => k >= n) || _done.Keys.Any(k => k >= n))
                        throw Fault("ws_binding");
                }
                _closed = true;
            }

            internal void Piece(string type, JsonElement obj, int index)
            {
                if (index != _index || _closed || Id(obj, "call_id") is { } call && call != _call
                    || Id(obj, "name") is { } name && name != _name) throw Fault("ws_binding");
                if (type is "response.output_text.delta" or "response.output_text.done"
                    or "response.function_call_arguments.delta" or "response.function_call_arguments.done")
                {
                    bool tool = type.StartsWith("response.function_call", StringComparison.Ordinal);
                    if (_kind != (tool ? "function_call" : "message")) throw Fault("ws_binding");
                    int part = tool ? 0 : obj.GetProperty("content_index").GetInt32();
                    if (part < 0 || _done.ContainsKey(part)) throw Fault("ws_binding");
                    if (type.EndsWith(".done", StringComparison.Ordinal))
                        ClosePart(part, obj.GetProperty(tool ? "arguments" : "text").GetString());
                    else
                    {
                        if (!_parts.TryGetValue(part, out var text)) _parts[part] = text = new StringBuilder();
                        text.Append(obj.GetProperty("delta").GetString() ?? throw Fault("ws_binding"));
                    }
                }
            }
        }

        private void CheckPiece(string type, JsonElement obj, JsonElement item, string? id, string? nested, string? rid)
        {
            if (type == "response.in_progress")
            {
                if (rid == null && Id(obj, "response_id") == null) throw Fault("ws_binding");
                return;
            }
            if (id != null && nested != null && id != nested) throw Fault("ws_binding");
            if ((id ?? nested) is not { } key || !Has(obj, "output_index")
                || !obj.GetProperty("output_index").TryGetInt32(out var index) || index < 0) throw Fault("ws_binding");
            var slots = _slots ??= new Dictionary<string, OutputSlot>(StringComparer.Ordinal);
            if (type == "response.output_item.added")
            {
                if (nested == null || slots.ContainsKey(nested) || index != slots.Count) throw Fault("ws_binding");
                slots[nested] = new OutputSlot(item, index);
            }
            else if (!slots.TryGetValue(key, out var slot)) throw Fault("ws_binding");
            else if (type == "response.output_item.done")
            {
                if (nested == null) throw Fault("ws_binding");
                slot.Close(item, index, false);
            }
            else slot.Piece(type, obj, index);
        }
        private bool _tool;
        private int _controls;
        private long _sequence = -1;
        internal readonly HashSet<string> Items = new(StringComparer.Ordinal);
        private static bool Has(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;
        private static string? Id(JsonElement obj, string key)
        {
            if (!Has(obj, key)) return null;
            string? value = obj.GetProperty(key).GetString();
            if (string.IsNullOrWhiteSpace(value) || value!.Length > 512) throw Fault("ws_binding");
            return value;
        }
        private static void Unique(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var child in element.EnumerateObject())
                {
                    if (!seen.Add(child.Name)) throw Fault("ws_duplicate");
                    Unique(child.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var child in element.EnumerateArray()) Unique(child);
        }
        private static string? Kind(JsonElement item) =>
            Has(item, "type") && item.GetProperty("type").ValueKind == JsonValueKind.String
                ? item.GetProperty("type").GetString() : null;
        private static bool Output(JsonElement o) => Has(o, "delta") || Has(o, "item") || Has(o, "output")
            || Has(o, "text") || Has(o, "part") || Has(o, "usage") || Has(o, "status") || Has(o, "arguments");
        private static bool Piece(string? type) => type is
            "response.in_progress" or "response.output_item.added" or "response.output_item.done"
            or "response.content_part.added" or "response.content_part.done" or "response.output_text.delta"
            or "response.output_text.done" or "response.output_text.annotation.added"
            or "response.function_call_arguments.delta" or "response.function_call_arguments.done"
            or "response.reasoning_summary_part.added" or "response.reasoning_summary_part.done"
            or "response.reasoning_summary_text.delta" or "response.reasoning_summary_text.done"
            or "response.reasoning_text.delta" or "response.reasoning_text.done"
            or "response.refusal.delta" or "response.refusal.done";
        internal string? Check(JsonElement obj, ChatGPTTurnSocket owner, string requestedModel)
        {
            Unique(obj);
            if (obj.ValueKind != JsonValueKind.Object || Has(obj, "stream_id")) throw Fault("ws_lane");
            string? type = obj.GetProperty("type").GetString();
            obj.TryGetProperty("response", out var response);
            if (response.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
                throw Fault("ws_binding");
            string? rid = Id(response, "id");
            void Bind(string? id)
            {
                if (id == null) return;
                if (owner._finished.Contains(id) || (_id ??= id) != id) throw Fault("ws_binding");
            }
            Bind(rid);
            Bind(Id(obj, "response_id"));
            if (type is "error" or "response.failed" or "response.incomplete" or "response.cancelled")
            {
                if (Has(response, "usage") && (!_created || rid == null)) throw Fault("ws_binding");
                return type;
            }
            if (Has(obj, "error") || Has(response, "error")) throw Fault("ws_error");
            if (type is "codex.response.metadata" or "response.metadata" or "codex.rate_limits"
                or "rate_limits.updated" or "responsesapi.websocket_timing")
            {
                if (++_controls > 64 || Output(obj) || Output(response)) throw Fault("ws_control");
                return null;
            }
            if (Has(obj, "sequence_number"))
            {
                long sequence = obj.GetProperty("sequence_number").GetInt64();
                if (sequence <= _sequence) throw Fault("ws_sequence");
                _sequence = sequence;
            }
            if (type == "response.created")
            {
                if (_created || rid == null) throw Fault("ws_order");
                _created = true;
            }
            else if (type == "response.queued")
            {
                if (_queued) throw Fault("ws_order");
                _queued = true;
            }
            else if (type == "response.completed")
            {
                if (!_created || rid == null || Id(response, "status") != "completed") throw Fault("ws_terminal");
                if (requestedModel.Length != 0 && Id(response, "model") != requestedModel) throw Fault("ws_model");
            }
            else if (!Piece(type)) throw Fault("ws_unknown_event");
            else if (!_created) throw Fault("ws_order");

            if (type is "response.created" or "response.completed"
                || type == "response.in_progress" && response.ValueKind == JsonValueKind.Object)
                CheckClock(type!, response, owner);

            void Item(string? id)
            {
                if (id == null) return;
                if (owner._pastItems.Contains(id)) throw Fault("ws_binding");
                Items.Add(id);
            }
            string? itemId = Id(obj, "item_id");
            obj.TryGetProperty("item", out var item);
            string? nested = Id(item, "id");
            if (owner._borrowed && Piece(type)) CheckPiece(type!, obj, item, itemId, nested, rid);
            if (Has(obj, "call_id") || Has(item, "call_id") || Kind(item) == "function_call"
                || type is "response.function_call_arguments.delta" or "response.function_call_arguments.done") _tool = true;
            Item(itemId);
            Item(nested);
            if (type == "response.completed")
            {
                bool plain = !_tool;
                var unique = new HashSet<string>(StringComparer.Ordinal);
                foreach (var output in response.GetProperty("output").EnumerateArray())
                {
                    string? id = Id(output, "id");
                    if (id != null && !unique.Add(id)) throw Fault("ws_duplicate");
                    if (owner._borrowed)
                    {
                        if (id == null || _slots == null || !_slots.TryGetValue(id, out var slot))
                            throw Fault("ws_binding");
                        slot.Close(output, unique.Count - 1, true);
                    }
                    Item(id);
                    if (id == null || Has(output, "call_id") || Kind(output) is not ("message" or "reasoning"))
                        plain = false;
                }
                if (owner._borrowed && (_slots?.Count != unique.Count || !Items.SetEquals(unique)))
                    throw Fault("ws_binding");
                owner._plain = plain && unique.Count > 0 && Items.IsSubsetOf(unique);
                owner._finished.Add(rid!);
                owner._pastItems.UnionWith(Items);
            }
            return type;
        }
    }

    internal async Task<string> ReadAsync(ApiResult envelope, RequestWaitStatus? wait, Func<long> elapsed,
        OpenAIPublicItemStream? publicStream, CancellationToken token)
    {
        string category = "ws_read";
        try
        {
            token.ThrowIfCancellationRequested();
            Move(Sent, Reading);
            using var cancel = token.Register(Dispose);
            var d = envelope.Response;
            d.OpenAICache = null;
            d.ResponseBodyFormat = "websocket";
            d.ResponseMediaType = "application/json";
            d.ResponseContentEncoding = "identity";
            var parked = _watch;
            _watch = null;
            if (parked != null) _borrowed = true;
            var buffer = parked?.Buffer ?? new ArraySegment<byte>(new byte[16384]);
            using var data = new MemoryStream();
            int total = 0, chunks = 0;
            var packet = new Packet(parked != null);
            for (int i = 0; i < 16384; i++)
            {
                category = "ws_read";
                data.SetLength(0);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var receive = parked == null ? ((WebSocket)_socket!).ReceiveAsync(buffer, token)
                        : (Task<WebSocketReceiveResult>)parked.First;
                    parked = null;
                    var part = await receive.WaitAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (part.MessageType == WebSocketMessageType.Close) throw Fault("ws_closed");
                    if (part.MessageType != WebSocketMessageType.Text) throw Fault("ws_binary");
                    d.BodyUtf8Bytes = total += part.Count;
                    if (++chunks > 32768 || total > 16 * 1024 * 1024 || data.Length + part.Count > 1024 * 1024)
                        throw Fault("ws_limit");
                    data.Write(buffer.Array!, 0, part.Count);
                    if (part.EndOfMessage) break;
                }
                category = "ws_invalid_event";
                string text = Utf8.GetString(data.GetBuffer(), 0, (int)data.Length);
                using var doc = JsonDocument.Parse(text);
                string? type = packet.Check(doc.RootElement, this, d.RequestedModel);
                if (type == null) continue;
                token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _state) != Reading || envelope.SendPermission?.Allowed == false
                    || envelope.DialogueRequest?.IsCancelled == true) throw Fault("ws_stale");
                if (type == "response.completed") _terminal = System.Diagnostics.Stopwatch.GetTimestamp();
                string? result = OpenAIProtocol.Event(text, envelope, wait, elapsed, publicStream);
                token.ThrowIfCancellationRequested();
                if (result == null) continue;
                if (type != "response.completed" || !d.BodyComplete || d.TerminalEvent != type)
                    throw Fault("ws_terminal");
                Move(Reading, Idle);
                return result;
            }
            throw Fault("ws_limit");
        }
        catch (Exception error) { throw Stop(error, token, category); }
    }
}
