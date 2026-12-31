using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace LilithBridge;
internal sealed partial class NativeOpenAISettings
{
    private BridgeConfig? _normalUseSelection;
    private void MarkPlanWelcome()
    {
        if (!_config.UsesChatGPT) return;
        try
        {
            using var locked = ChatGPTCredentials.Lock(_config.DataDirectory);
            var accounts = ChatGPTCredentials.Read(_config.DataDirectory);
            if (accounts.Active is { } p) { p.WelcomeShown = true; ChatGPTCredentials.Save(_config.DataDirectory, accounts); }
        }
        catch { _status.text = "首次使用提示状态未保存；原有连接保留。"; }
    }
    private RectTransform SetupCard(string name, string title, string note)
    {
        CloseChoices();
        _choices = Box(name, _panel, Vector2.zero, _panel.sizeDelta).gameObject;
        _choices.AddComponent<Image>().color = new Color(0, 0, 0, .7f);
        var card = Box("SetupCard", _choices.transform, Vector2.zero, new Vector2(680, 410));
        NativeMenuStyle.Paint(card.gameObject.AddComponent<Image>(), new Color(.07f, .13f, .18f, 1));
        Text(title, new Vector2(0, 166), new Vector2(620, 38), 23, card);
        var text = Text(note, new Vector2(0, 46), new Vector2(620, 172), 17, card);
        text.enableWordWrapping = true; text.alignment = TextAlignmentOptions.MidlineLeft;
        return card;
    }
    private void ShowNormalUseSetup(bool welcome = false)
    {
        if (_config.IsLocal) return;
        var selected = _config;
        string provider = DialogueProviderOptions.Provider(selected);
        var card = SetupCard("NormalUseChoice", welcome ? "You’re using your ChatGPT plan" : "推荐使用设置 · " + provider,
            "所选对话、历史、记忆、反思和按需作品片段会发给 " + provider + "。\n"
            + "不会整库上传。后台也会使用额度，API 按量计费。\n"
            + "补齐连续性、理解保存与回看缺项，保留已关闭项、模型与预算。\n"
            + "自动截图与主动性不变。ChatGPT 优先选账户可用的 Terra / low。\n"
            + "看屏默认按需取图，可在「对话过程」关闭看屏、理解保存或按需回看。\n"
            + "可在密钥与隐私、后台与费用、作品资料页关闭许可。\n"
            + (selected.ReflectionEnabled ? "反思开关已打开。" : "反思开关已关闭。")
            + (selected.IsOpenAI && !selected.OpenAIBackgroundEnabled ? "提供方后台任务仍关闭。" : ""));
        Button("UseRecommended", new Vector2(0, -71), new Vector2(430, 40), () =>
        {
            if (welcome) MarkPlanWelcome();
            CloseChoices();
            if (selected.UsesChatGPT)
            {
                if (ChatGPTBusy) { _status.text = "请等待当前账户操作完成后再采用推荐；原配置保留。"; return; }
                _normalUseSelection = selected;
                BeginChatGPTModels(false);
                if (_planModelsTask == null) _normalUseSelection = null;
            }
            else ApplyNormalUse(selected);
        }, card).text = "知情并采用推荐 · 保留已有关闭项";
        bool enable = !selected.ReflectionEnabled;
        Button("ToggleReflection", new Vector2(-112, -121), new Vector2(204, 38), () =>
        {
            if (welcome) MarkPlanWelcome();
            CloseChoices(); ApplyNormalUse(selected, reflection: enable);
        }, card).text = enable ? "开启反思" : "关闭反思";
        Button("ToggleOrdinaryMemory", new Vector2(112, -121), new Vector2(204, 38), () =>
        {
            if (welcome) MarkPlanWelcome();
            CloseChoices(); ApplyNormalUse(selected, ordinaryMemory: !selected.AutonomousMemoryEnabled);
        }, card).text = selected.AutonomousMemoryEnabled ? "关闭普通记忆" : "开启普通记忆";
        Button("KeepNormalUse", new Vector2(0, -169), new Vector2(250, 36), () =>
        { if (welcome) MarkPlanWelcome(); CloseChoices(); }, card).text = "保留设置 / 返回";
    }
    private void ApplyNormalUse(BridgeConfig selected, string? binding = null, string[]? catalog = null, bool? reflection = null, bool? ordinaryMemory = null)
    {
        try { var result = ConfigStore.SetNormalUse(selected, binding, catalog, reflection, ordinaryMemory); Refresh(result.Config); _status.text = result.Notice; }
        catch (Exception e) { _status.text = e is InvalidOperationException ? e.Message : "未更改推荐设置，请核对配置；原选择保留。"; }
    }
    private void ProviderChoices()
    {
        bool installed = LocalInference.Installed(_config.DataDirectory);
        Choose("ProviderSelect", new[] { "deepseek", "openai", "local" }, _config.ModelProvider,
            ConfirmProviderChange, v => DialogueProviderOptions.ProviderLabel(v)
                + (v == "local" && !installed ? " · 未安装" : ""));
    }
    private bool LocalReady()
    {
        if (LocalInference.Installed(_config.DataDirectory)) return true;
        _status.text = "未找到完整的本机模型包，当前提供方保持不变。";
        return false;
    }
    private void ConfirmProviderChange(string provider)
    {
        if (provider == _config.ModelProvider) return;
        bool local = provider == "local";
        if (local && !LocalReady()) return;
        string label = DialogueProviderOptions.ProviderLabel(provider);
        var card = SetupCard("ProviderDataChoice", "切换到 " + label, local
            ? "后续对话和已开启的后台任务都在本机运行，资料不发往云端。\n"
            + "断网可用，在线搜索关闭。模型按需启动，首轮可能需要多等一会儿。\n"
            + "本机不可用时不会自动切换。你可以随时手动切回云端，届时获准的历史仍可发给所选提供方。"
            : "切换后，获准的对话、历史、记忆、反思及作品片段将发送给 " + label + "。\n"
            + "会沿用该提供方已保存的认证、资料许可和后台选择；API 按量计费。\n"
            + "请确认这是你要使用的资料接收方。不会复制凭据或整库上传。\n"
            + "现有关闭项和模型预算保留；可在各设置页关闭许可。");
        Button("ConfirmProvider", new Vector2(0, -71), new Vector2(360, 40), () =>
        {
            CloseChoices();
            if (!local || LocalReady()) Change("provider", provider);
        }, card).text = local ? "切换到本机" : "确认资料接收方并切换";
        Button("CancelProvider", new Vector2(0, -135), new Vector2(250, 38), CloseChoices, card).text = "取消";
    }
}
