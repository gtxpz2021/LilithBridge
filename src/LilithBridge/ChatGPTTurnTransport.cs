using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace LilithBridge;

// One native transcript owns this plan. Autonomous activity has no current
// player input and cannot borrow or leave a parked foreground connection.
// A child request, repair transaction or another client's attempt does not inherit it.
internal sealed partial class ApiResult
{
    internal ChatGPTTurnTransport? PlanTurn;
}

internal sealed partial class DialogueRequest
{
    // Only for sizing optional material. Actual route selection requires the
    // explicit per-packet reference on ApiResult, never a lookup by request id.
    internal ChatGPTTurnTransport? PlanPreview;
}

internal sealed class SocketPacket
{
    internal readonly string Mode;
    internal readonly int Number;
    internal long? HandshakeMs, SendStartedMs, SendCompletedMs;
    internal bool Ready;
    internal int Physical;
    internal string? IdleRoute;
    internal long? IdleMs, IdleAtWriteMs, AgeAtWriteMs;
    internal int BorrowBeforeMs;
    internal bool IdleEnabled;
    internal string IdleReason = "pending";
    internal SocketPacket(string mode, int number) { Mode = mode; Number = number; }
    internal object Evidence() => new
    {
        mode = Mode, connection_packet = Number, turn_packet = Number, physical_packet = Physical,
        idle_route = IdleRoute, idle_ms = IdleMs, handshake_ms = HandshakeMs, connection_ready = Ready,
        idle_enabled = IdleEnabled, idle_reason = IdleReason, idle_at_write_ms = IdleAtWriteMs,
        connection_age_at_write_ms = AgeAtWriteMs, connection_max_age_ms = ChatGPTIdleSlot.LifetimeMs,
        connection_borrow_before_ms = BorrowBeforeMs,
        send_started_ms = SendStartedMs, send_completed_ms = SendCompletedMs,
        send_state = SendCompletedMs.HasValue ? "local_send_complete" :
            SendStartedMs.HasValue ? "started_or_unknown" : "not_sent"
    };
}

internal sealed class ChatGPTTurnTransport : IDisposable
{
    private const string SwitchName = "LILITHBRIDGE_CHATGPT_TURN_WS";
    // Renderer-owned legend only, never a cached request or a lookup grant.
    // A native plan is disposed at the end of this tool transcript.
    internal TurnIndex? LastIndex;
    private readonly DialogueRequest _owner;
    private readonly MemoryStore _store;
    private readonly MemoryTurn? _input;
    private readonly RequestSendPermission _grant;
    private readonly string _mode, _session, _binding, _effort;
    private readonly HashSet<string> _calls = new(StringComparer.Ordinal);
    private ChatGPTTurnSocket? _socket;
    private ChatGPTIdleSlot? _idle;
    private readonly string _data, _root, _config;
    private int _before;
    private CancellationTokenRegistration _interrupted, _revoked;
    private bool _disabled;
    private int _main, _frames;
    private JsonElement _priorItems;
    private string? _priorResponse;

    private ChatGPTTurnTransport(DialogueRequest owner, MemoryStore store, MemoryTurn? input,
        RequestSendPermission grant, string mode)
    {
        _owner = owner; _store = store; _input = input?.Copy(); _grant = grant;
        _effort = owner.RequestConfig.OpenAIReasoningEffort;
        _data = owner.RequestConfig.DataDirectory; _root = owner.ReviewDataRoot; _config = owner.ReviewConfigRoot;
        _mode = mode; _session = store.ReviewSessionIdentity; _binding = owner.RequestConfig.ChatGPTBinding;
    }

    internal static ChatGPTTurnTransport? Begin(ApiResult envelope, string purpose,
        bool visible, IReadOnlyList<MemoryTurn>? history, ChatGPTIdleSlot? idle = null)
    {
        if (!visible || purpose is not ("dialogue" or "proactive")
            || envelope.DialogueRequest is not { } owner || envelope.RequestId != owner.Id
            || owner.RequestConfig is not { UsesChatGPT: true, ChatGPTSharing: true, OpenAIDataConsent: true,
                ChatGPTBinding.Length: > 0, OpenAIModel: "gpt-6.3-astra", OpenAIReasoningEffort: "high" or "xhigh",
                SendPermission: { Allowed: true } grant }) return null;
        string? mode = Environment.GetEnvironmentVariable(SwitchName);
        if (mode is not ("1" or "after_tool") || owner.ReviewStore is not { } store
            || owner.SharedTurn != null || owner.AtOldTurn != null
            || history == null || owner.IsCancelled) return null;
        MemoryTurn? input = null;
        if (purpose == "proactive")
        {
            // Only a standalone, bound participation request. Do not promote the
            // preceding player utterance into an input or an archive grant.
            if (!OwnScope(owner, store) || envelope.SharedSupply != null || envelope.SourceUserEventId.Length != 0
                || envelope.HistoryBoundary != RequestHistoryOwnership.Bound) return null;
        }
        else
        {
            if (owner.IsAutonomousImpulse || owner.IsOwnInquiry || owner.IsOrdinaryParticipation
                || owner.IsEmbodiedParticipation || owner.IsUnpromptedQuiet || owner.PersonalTime
                || envelope.IsProactiveTurn || owner.UserEventId.Length == 0
                || owner.UserEventId != envelope.SourceUserEventId) return null;
            // The caller already resolved the unambiguous, current user record.
            input = history.FirstOrDefault(t => t.EventId == owner.UserEventId);
            if (input is not { Kind: "chat", RequestKind: "input:direct" or "choice:input" or "page:comment" or "result:comment" }
                || input.SessionId.Length == 0 || input.SessionId != store.ReviewSessionIdentity) return null;
        }
        var turn = new ChatGPTTurnTransport(owner, store, input, grant, mode);
        if (input?.RequestKind == "input:direct" && mode == "1" && idle != null && ChatGPTIdleSlot.Enabled
            && idle.Current(owner) && owner.HttpAttempts == 0 && envelope.HistoryBoundary == RequestHistoryOwnership.Bound)
            turn._idle = idle;
        if (Interlocked.CompareExchange(ref owner.PlanPreview, turn, null) != null)
            throw new SemanticMaterialException("ws_turn_in_use");
        return turn;
    }

    private static bool OwnScope(DialogueRequest owner, MemoryStore store) =>
        owner.IsAutonomousImpulse && (owner.IsOrdinaryParticipation || owner.IsEmbodiedParticipation)
        && owner.UserEventId.Length == 0 && owner.SharedTurn == null && owner.AtOldTurn == null
        && owner.ReviewSessionIdentity.Length != 0 && owner.ReviewSessionIdentity == store.ReviewSessionIdentity
        && owner.ReviewDataRoot.Length != 0 && owner.ReviewConfigRoot == owner.RequestConfig.DataDirectory;

    internal void Check(ApiResult packet)
    {
        if (_disabled) return;
        _owner.Token.ThrowIfCancellationRequested();
        if (!_grant.Allowed) throw new OperationCanceledException(_grant.Token);
        var config = _owner.RequestConfig;
        if (!ReferenceEquals(packet.DialogueRequest, _owner) || packet.RequestId != _owner.Id
            || _owner.UserEventId != packet.SourceUserEventId || !ReferenceEquals(_owner.ReviewStore, _store)
            || _session != _store.ReviewSessionIdentity
            || (_input == null ? !OwnScope(_owner, _store) || !SameRoot() || packet.SharedSupply != null
                || packet.HistoryBoundary != RequestHistoryOwnership.Bound : !_store.IsCurrentRequestUserSource(_input)))
            throw new SemanticMaterialException("ws_turn_changed");
        if (_before > 0 && (!ChatGPTIdleSlot.Enabled || _idle?.Current(_owner) != true || !SameRoot()))
            throw new OpenAIProtocolException("ws_turn_changed", "ChatGPT 空闲连接的使用范围已变，本次请求未继续。");
        if (!ReferenceEquals(config.SendPermission, _grant) || !config.UsesChatGPT || !config.ChatGPTSharing
            || !config.OpenAIDataConsent || _binding != config.ChatGPTBinding
            || config.OpenAIModel != "gpt-6.3-astra" || config.OpenAIReasoningEffort != _effort)
            throw new OpenAIProtocolException("account_changed", "ChatGPT 连接已更换或断开，本轮未改用其他账户。");
    }

    // Keep pending public offers under the exact same input guard. Do not
    // capture the live socket, its identity sets or credentials in a receipt.
    internal void BindInput(ApiResult packet)
    {
        var store = _store;
        var input = _input;
        string session = _session;
        var previous = packet.RequestSourcePermission;
        Func<bool> guard = () => store.ReviewSessionIdentity == session
            && (input == null || store.IsCurrentRequestUserSource(input));
        packet.AttachExtraSourceGuard(guard, () => previous?.Invoke() != false && guard());
    }

    // Full input only. The canonical adapter above this boundary owns the
    // namespace, tool definitions, content, and all model parameters.
    internal void Project(JsonObject body, ApiResponseDiagnostic? actual)
    {
        if (_disabled) return;
        bool first = _main == 0;
        bool hasResult = body["input"]!.AsArray().Any(item => item?["type"]?.GetValue<string>() == "function_call_output");
        bool tools = body.Count == 8 && body["tools"] is JsonArray { Count: 1 } list
            && list[0]?["type"]?.GetValue<string>() == "namespace"
            && list[0]?["name"]?.GetValue<string>() == ChatGPTProtocol.ToolNamespace
            && body["parallel_tool_calls"] is JsonValue parallel && parallel.TryGetValue<bool>(out _)
            && (body["tool_choice"]?.GetValue<string>() == "auto"
                || !first && body["tool_choice"]?.GetValue<string>() == "none");
        bool shape = body["model"]?.GetValue<string>() == "gpt-6.3-astra"
            && body["reasoning"]?["effort"]?.GetValue<string>() == _effort
            && body["store"]?.GetValue<bool>() == false && body["stream"]?.GetValue<bool>() == true
            && body["input"]!.AsArray().Count > 0 && (tools || !first && body.Count == 5 && hasResult);
        if (!shape)
        {
            if (actual == null) return;
            if (_frames > 0) throw new OpenAIProtocolException("ws_shape_changed", "本轮请求格式已变更，已停止发送。");
            _disabled = true;
            actual.TurnRoute = "http_unsupported_shape";
            return;
        }
        if (actual != null) _main++;
        if (_mode == "after_tool" && (first || !hasResult))
        {
            if (_frames > 0 && actual != null) throw new OpenAIProtocolException("ws_missing_tool_result", "未找到本轮工具回执。");
            if (actual != null) actual.TurnRoute = "http_until_tool";
            return;
        }
        if (actual != null)
        {
            if (_frames == 0 && !ChatGPTTurnSocket.SupportedRuntime())
            {
                _disabled = true;
                actual.TurnRoute = "ws_runtime_or_proxy";
                return;
            }
            actual.TurnRoute = "websocket";
            bool enabled = ChatGPTIdleSlot.Enabled;
            actual.WebSocket = new SocketPacket(_mode, ++_frames)
            {
                IdleEnabled = enabled,
                BorrowBeforeMs = ChatGPTIdleSlot.BorrowLimit(_owner.RequestConfig.OpenAIRequestTimeoutSeconds),
                IdleReason = _frames > 1 ? "same_turn" : !enabled ? "disabled"
                    : _idle == null ? "unqualified" : "pending"
            };
        }
        body.Remove("stream");
        body["type"] = "response.create";
    }

    // Do not rely on uniqueness within one output alone. This includes the
    // initial HTTP call ids of an after_tool chain. No receipt is replayed.
    internal bool ClaimCalls(IEnumerable<string> ids) => _disabled || ids.All(_calls.Add);

    internal void RetainHttp(JsonElement response, PendingNativeCall pending)
    {
        // No socket or upgrade for the first HTTP in after_tool. Borrow only
        // the already-cloned accepted native transcript up to the next packet.
        if (_disabled || _mode != "after_tool" || _frames != 0) return;
        _priorResponse = response.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString() : null;
        _priorItems = pending.AssistantMessage.GetProperty("_openai_output");
    }

    private bool SameRoot() => _data == _owner.RequestConfig.DataDirectory && _root == _owner.ReviewDataRoot
        && _config == _owner.ReviewConfigRoot && (_owner.ReviewSessionIdentity.Length == 0 || _owner.ReviewSessionIdentity == _session);

    internal ChatGPTTurnSocket Socket(string accessToken, SocketPacket frame)
    {
        if (_socket != null)
        {
            frame.Physical = _before + frame.Number;
            return _socket;
        }
        if (SameRoot()) _socket = _idle?.Take(_owner, accessToken, frame);
        else if (_idle != null) frame.IdleReason = "scope_changed";
        _socket ??= new ChatGPTTurnSocket();
        _before = _socket.Attempts;
        frame.Physical = _before + frame.Number;
        if (_mode == "after_tool")
        {
            if (_priorItems.ValueKind != JsonValueKind.Array) throw new OpenAIProtocolException("ws_missing_tool_result", "未找到本轮工具回执。");
            _socket.RememberHttp(_priorResponse, _priorItems);
            _priorResponse = null;
            _priorItems = default;
        }
        _interrupted = _owner.Token.Register(_socket.Dispose);
        _revoked = _grant.Token.Register(_socket.Dispose);
        return _socket;
    }

    internal void Offer(ApiResult accepted)
    {
        if (_idle == null || _socket == null || _disabled || _frames != 1 || _main != 1 || _calls.Count != 0
            || accepted.Response is not { Outcome: "accepted", FinishReason: "stop", BodyComplete: true,
                TerminalEvent: "response.completed", WebSocket: { Number: 1, SendCompletedMs: not null } }
            || accepted.PendingNativeCall != null || _owner.HttpAttempts != 1 || _owner.IsCancelled
            || !_grant.Allowed || !ReferenceEquals(_owner.RequestConfig.SendPermission, _grant)
            || _session != _store.ReviewSessionIdentity || !SameRoot()) return;

        _interrupted.Dispose();
        _revoked.Dispose();
        _idle.Offer(_owner, accepted, _socket);
        _socket = null;
    }

    public void Dispose()
    {
        LastIndex = null;
        Interlocked.CompareExchange(ref _owner.PlanPreview, null, this);
        _interrupted.Dispose();
        _revoked.Dispose();
        _idle?.Release(_socket);
        _socket?.Dispose();
    }
}
