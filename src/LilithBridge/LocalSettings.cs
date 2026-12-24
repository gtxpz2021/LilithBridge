using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LilithBridge;

internal sealed partial class BridgeConfig
{
    public bool IsLocal => ModelProvider == "local";
    // This option has its own settings. Editing it never edits the account
    // profile that happened to be selected before it.
    internal bool HasModelConnection => IsLocal || !string.IsNullOrWhiteSpace(ApiKey);
    internal int LocalTokens { get; set; } = 4096;
    internal int LocalTimeout { get; set; } = 240;
    internal bool LocalThinking { get; set; } = true;
}

internal static partial class ConfigStore
{
    private static string ProviderName(string? id) => id is "local" or "openai" ? id : "deepseek";

    private static void ReadLocalSettings(BridgeConfig config, JsonElement root)
    {
        if (!root.TryGetProperty("local",out var settings) || settings.ValueKind != JsonValueKind.Object) return;
        if (settings.TryGetProperty("max_output_tokens",out var limit) && limit.ValueKind == JsonValueKind.Number
            && limit.TryGetInt32(out int n)) config.LocalTokens=Math.Clamp(n,512,8192);
        if (settings.TryGetProperty("timeout_seconds",out var timeout) && timeout.ValueKind == JsonValueKind.Number
            && timeout.TryGetInt32(out int s)) config.LocalTimeout=Math.Clamp(s,60,600);
        if (ReadString(settings,"reasoning_effort") is "off" or "low")
            config.LocalThinking = ReadString(settings,"reasoning_effort") == "low";
    }

    private static void ApplyLocalSettings(BridgeConfig config)
    {
        if (!config.IsLocal) return;
        config.ApiKey = "";
        config.DeepSeekCredentialIdentity = "";
        config.BaseUrl = "";
        config.Model = config.AuxModel = config.ReflectionModel = LocalInference.Model;
        config.ThinkingEnabled = config.LocalThinking;
        config.DialogueThinkingMode = config.LocalThinking ? "low" : "off";
        config.DialogueAutoThinkingEnabled = false;
        config.MaxTokens = config.DialogueThinkingMaxTokens = config.LocalTokens;
        config.RequestTimeoutSeconds = config.LocalTimeout;
        config.PromptDumpEnabled = false;
        config.ResponseObservationEnabled = false;
        config.EmbodiedWebForageEnabled = false;
    }

    private static void ChangeLocalSetting(JsonObject document, string name, string value)
    {
        if (document["local"] == null) document["local"] = new JsonObject();
        var local = document["local"] as JsonObject ?? throw new InvalidDataException("Invalid local model settings");
        if (name == "reasoning_effort" && value is "low" or "off") local[name] = value;
        else if (name == "timeout_seconds" && int.TryParse(value,out var seconds)) local[name] = Math.Clamp(seconds,60,600);
        else if (name == "max_output_tokens" && int.TryParse(value,out var tokens)) local[name] = Math.Clamp(tokens,512,8192);
        else throw new InvalidOperationException("本机模型固定为 Qwen3.5 9B，请在提供方菜单切换。");
    }
}
