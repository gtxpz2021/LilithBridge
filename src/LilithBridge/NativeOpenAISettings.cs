using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace LilithBridge;

internal sealed partial class NativeOpenAISettings
{
    private readonly RectTransform _panel,_canvas;
    private readonly TMP_Text _font,_status,_provider,_model,_effort,_budget,_timeout,_backgroundModel,_backgroundEffort,_backgroundBudget,_backgroundEnabled,_keyState,_consent,_storyStatus,_storyConsent,_storyAuto,_temporaryExpressions,_visionToggle,_b1Toggle,_reviewToggle;
    private readonly TMP_InputField _key,_customModel,_storyPath;
    private readonly TMP_Text _modelCaption,_budgetCaption,_dialogueNote,_deepseekBackground;
    private readonly TMP_Text _subtitle,_normalUse,_effortCaption,_applyModel;
    private bool _localLayout;
    private readonly TMP_Text _deepseekReflection,_deepseekRepair;
    private readonly GameObject[] _openAIBackgroundWidgets;
    private readonly RectTransform[] _pages=new RectTransform[6];
    private readonly Image[] _tabs=new Image[6];
    private Transform? _building;
    private GameObject? _choices;
    private BridgeConfig _config=new();
    private Task<string[]>? _catalogTask;
    private Task<string>? _testTask;
    private CancellationTokenSource? _network;
    private bool Busy=>_catalogTask!=null||_testTask!=null;
    private string[]? _available;
    private BridgeConfig? _catalogSource;
    private readonly TMP_Text _mainRefresh, _backgroundRefresh;
    private DateTimeOffset _storyStatusAt=DateTimeOffset.MinValue;
    internal NativeOpenAISettings(Transform parent,TMP_Text font,Action close)
    {
        _font=font;_canvas=parent.GetComponent<RectTransform>();
        _panel=Box("OpenAISettings",parent,Vector2.zero,new Vector2(760,680));
        NativeMenuStyle.Paint(_panel.gameObject.AddComponent<Image>(),new Color(.045f,.065f,.09f,.995f));
        Text("模型与资料设置",new Vector2(-220,294),new Vector2(260,36),26,_panel);
        _subtitle=Text("",new Vector2(-140,259),new Vector2(420,28),16,_panel);_subtitle.color=Muted;
        _normalUse=Button("NormalUseSetup",new Vector2(258,257),new Vector2(210,32),()=>ShowNormalUseSetup(),_panel);_normalUse.text="推荐使用设置";
        Button("CloseSettings",new Vector2(329,292),new Vector2(42,36),close,_panel).text="×";
        string[] names={"对话模型","后台与费用","密钥与隐私","作品资料","对话过程","认证账户"};
        for(int i=0;i<_pages.Length;i++)
        {
            int tab=i;
            var label=Button("Tab"+i,new Vector2(-290+i*116,205),new Vector2(110,40),()=>ShowTab(tab),_panel);label.text=names[i];
            label.fontSize=16;
            _tabs[i]=label.transform.parent.GetComponent<Image>();
            _pages[i]=Box("Page"+i,_panel,Vector2.zero,new Vector2(700,360));
        }
        _building=_pages[0];
        Caption("提供方",-330,144);
        _provider=Button("ProviderSelect",new Vector2(113,144),new Vector2(440,38),ProviderChoices);
        _modelCaption=Caption("API 模型",-330,94);
        _model=Button("ModelSelect",new Vector2(113,94),new Vector2(440,38),()=>ModelChoices(false));
        _mainRefresh=Button("RefreshApiModels",new Vector2(276,94),new Vector2(114,38),FetchModels);
        _mainRefresh.fontSize=16;
        _effortCaption=Caption("思考强度",-330,44);
        _effort=Button("EffortSelect",new Vector2(113,44),new Vector2(440,38),EffortChoices);
        _budgetCaption=Caption("输出预算",-330,-6);
        _budget=Button("BudgetSelect",new Vector2(113,-6),new Vector2(440,38),BudgetChoices);
        Caption("等待上限",-330,-56);
        _timeout=Button("TimeoutSelect",new Vector2(113,-56),new Vector2(440,38),TimeoutChoices);
        _customModel=Input("CustomModel",new Vector2(-51,-110),new Vector2(562,34),false,"自定义 API 模型 ID（可选）",128);
        _applyModel=Button("ApplyModel",new Vector2(284,-110),new Vector2(98,34),()=>ChangeDialogue("model",_customModel.text.Trim(),_config.ModelProvider,_config.OpenAIAuthMode));_applyModel.text="应用 ID";
        _dialogueNote=Note("",new Vector2(0,-158),new Vector2(666,46),16);

        _building=_pages[1];
        Caption("后台任务",-330,144);
        _backgroundEnabled=Button("BackgroundEnabled",new Vector2(113,144),new Vector2(440,38),()=>Choose("BackgroundEnabled",new[]{"true","false"},_config.OpenAIBackgroundEnabled?"true":"false",v=>Change("background.enabled",v),v=>v=="true"?"开启":"关闭"));
        Caption("后台模型",-330,94);
        _backgroundModel=Button("BackgroundModel",new Vector2(113,94),new Vector2(440,38),()=>ModelChoices(true));
        _backgroundRefresh=Button("RefreshApiBackground",new Vector2(276,94),new Vector2(114,38),FetchModels);
        _backgroundRefresh.fontSize=16;
        Caption("反思强度",-330,44);
        _backgroundEffort=Button("BackgroundEffort",new Vector2(113,44),new Vector2(440,38),()=>
            Choose("BackgroundEffort",OpenAIProtocol.Efforts(_config.OpenAIBackgroundModel, _config.UsesChatGPT),
                _config.OpenAIBackgroundEffort,v=>Change("background.reasoning_effort",v),v=>DisplayEffort(_config,v)));
        Caption("后台预算",-330,-6);
        _backgroundBudget=Button("BackgroundBudget",new Vector2(113,-6),new Vector2(440,38),()=>Choose("BackgroundBudget",new[]{"1024","4096","8192","16384"},_config.OpenAIBackgroundMaxTokens.ToString(),v=>Change("background.max_output_tokens",v),v=>v+" token（含思考）"));
        _backgroundDetails=Note("默认 Terra / low，独立于对话模型。选择 Astra 不会再连带升级后台。\n后台任务使用本页预算。反思可在「推荐使用设置」单独关闭。\n后台等待上限默认 120 秒。失败后依次冷却 2、10、30 分钟，不自动加预算。\n关闭后台后会保留待处理材料；再次开启也不会把失败算成已经完成。",new Vector2(0,-103),new Vector2(666,126),17);

        _openAIBackgroundWidgets=_pages[1].GetComponentsInChildren<RectTransform>(true)
            .Where(t=>t.parent==_pages[1]).Select(t=>t.gameObject).ToArray();
        _deepseekReflection=Button("DeepSeekReflectionModel",new Vector2(0,133),new Vector2(666,40),()=>DeepSeekTaskChoices("reflection"));
        _deepseekRepair=Button("DeepSeekRepairModel",new Vector2(0,80),new Vector2(666,40),()=>DeepSeekTaskChoices("memory"));
        _deepseekBackground=Note("",new Vector2(0,-46),new Vector2(666,180),17);

        _building=_pages[2];
        _key=Input("OpenAIKey",new Vector2(-52,139),new Vector2(560,36),true,"粘贴 OpenAI API key（隐藏，不回显）",512);
        Button("SaveKey",new Vector2(284,139),new Vector2(98,36),SaveKey).text="加密保存";
        _keyState=Text("",new Vector2(-45,101),new Vector2(575,28),16);_keyState.color=Muted;
        Button("DeleteKey",new Vector2(284,101),new Vector2(98,30),DeleteKey).text="删除密钥";
        Button("AccountModels",new Vector2(-170,53),new Vector2(325,38),FetchModels).text="刷新 API 模型列表 · 不生成";
        Button("CheapProbe",new Vector2(170,53),new Vector2(325,38),TestConnection).text="所选模型极短试连 · 付费";
        Note("启用后，角色提示、输入、选中的对话/记忆/反思及获准回看的旧思考、笔记和工具结果会发送至 OpenAI（api.openai.com）。允许看图时还包括图片/截图。API 按量计费，思考也消耗输出预算。\n试连仅发送“Reply only OK.”，最多 32 输出 token，不发送相处资料。请求使用 store=false，这不等于零数据保留。",new Vector2(0,-35),new Vector2(666,116),16);
        _consent=Button("RuntimeDataPermission",new Vector2(0,-124),new Vector2(666,40),()=>Change("allow_runtime_data",_config.OpenAIDataConsent?"false":"true"));
        Note("密钥仅以 Windows 当前用户加密文件保存。关闭面板或切换页签会清空输入框。",new Vector2(0,-167),new Vector2(666,30),15);

        CaptureApiPrivacyWidgets();
        BuildDeepSeekKeyPage();
        _building=_pages[3];
        Note("私有作品资料 · 本地检索，有限供给",new Vector2(-120,143),new Vector2(420,32),18);
        Button("SelectLocalFirstGame",new Vector2(234,143),new Vector2(198,32),SelectLocalFirstGame).text="选择本地第一作库";
        _storyPath=Input("StoryPath",new Vector2(-52,97),new Vector2(560,36),false,"本地 .jsonl：短资料或第一作原文库",512);
        Button("ApplyStoryPath",new Vector2(284,97),new Vector2(98,36),()=>StoryChange("file",_storyPath.text)).text="保存路径";
        _storyStatus=Text("",new Vector2(0,57),new Vector2(666,30),15);_storyStatus.color=Muted;
        Note("检索在本地完成。获准的片段会提供给当前模型；切回云端后，片段也可发给所选云端提供方并按其计费。\n资料保留来源、说话人和分支记录，部分归属尚未核实；本库不包含本机玩家的路线选择。",new Vector2(0,-19),new Vector2(666,110),15);
        _storyConsent=Button("StoryDataPermission",new Vector2(0,-102),new Vector2(666,40),()=>StoryChange("allow_model_data",_config.StoryDataConsent?"false":"true"));
        _storyAuto=Button("StoryAutoRecall",new Vector2(0,-151),new Vector2(666,36),()=>StoryChange("auto_recall_enabled",_config.PreviousStoryAutoRecallEnabled?"false":"true"));

        _building=_pages[4];
        Note("日常能力（默认开启）",new Vector2(0,151),new Vector2(666,28),20);
        _visionToggle=Button("VisionEnabled",new Vector2(0,113),new Vector2(666,34),()=>ToggleDailyCapability("vision"));
        _b1Toggle=Button("B1Enabled",new Vector2(0,69),new Vector2(666,34),()=>ToggleDailyCapability("b1"));
        _reviewToggle=Button("ReviewContextEnabled",new Vector2(0,25),new Vector2(666,34),()=>ToggleDailyCapability("review"));
        Note("看屏只按需截图，交给当前模型处理。本机模式下截图留在本机；不会定时自动截屏，默认不落盘。\n理解保存会把她的理解存入本地 B1，允许反思与主动查阅。反思还受独立开关限制。\n按需回看由她决定是否查旧记录、笔记或作品，可能增加等待时间或云端费用。三个开关随时可关。",new Vector2(0,-53),new Vector2(666,100),15);
        _temporaryExpressions=Button("TemporaryExpressions",new Vector2(0,-132),new Vector2(666,32),ToggleTemporaryExpressions);
        Note("实验开关：工具调用前可先显示临时气泡，不并入长期历史。",new Vector2(0,-162),new Vector2(666,22),13);

        BuildChatGPTPage();
        _building=null;
        var divider=Box("Divider",_panel,new Vector2(0,-207),new Vector2(694,1));divider.gameObject.AddComponent<Image>().color=new Color(.17f,.23f,.28f,1);
        _status=Text("",new Vector2(0,-249),new Vector2(690,60),16,_panel);_status.enableWordWrapping=true;_status.color=Muted;
        Button("Back",new Vector2(0,-306),new Vector2(210,36),close,_panel).text="返回";
        ShowTab(0);_panel.gameObject.SetActive(false);
    }
    private static Color Muted=>new(.65f,.75f,.82f,1);
    private static string ModelLabel(string value) => value switch
    {
        "gpt-6.3-astra"=>"GPT-6.3 Astra", "gpt-6.2-astra"=>"GPT-6.2 Astra", "gpt-6.2-sol"=>"GPT-6.2 Sol",
        "gpt-6-astra"=>"GPT-6 Astra", "gpt-6-luna"=>"GPT-6 Luna", "gpt-6-sol"=>"GPT-6 Sol",
        "gpt-6.1-sol"=>"GPT-6.1 Sol", "gpt-6.1-terra"=>"GPT-6.1 Terra", _=>value
    };
    private void ModelChoices(bool background)
    {
        if(_config.IsLocal)return;
        if(_config.UsesChatGPT){BeginChatGPTModels(background);return;}
        if(ApiModelCatalog.IsApi(_config))
        {
            var bound=_config;
            string selected=background?bound.OpenAIBackgroundModel:bound.OpenAIModel;
            string[] models=ApiModelCatalog.Choices(_available,selected);
            int pageSize=24;
            void DrawPage(int offset)
            {
                var entries=models.Skip(offset).Take(pageSize).ToList();
                if(offset>0)entries.Insert(0,"<");
                if(offset+pageSize<models.Length)entries.Add(">");
                Choose(background?"BackgroundModel":"ModelSelect",entries.ToArray(),selected,value=>
                {
                    if(!ApiModelCatalog.SameAccount(bound,_config))return;
                    if(value=="<"||value==">"){DrawPage(offset+(value=="<"?-pageSize:pageSize));return;}
                    try
                    {
                        Refresh(ConfigStore.SetApiModel(bound,background,value));
                        _status.text=background?"后台模型已保存，对话模型保持原样。":"对话模型已保存，后台模型保持原样。";
                    }
                    catch{_status.text="账户或设置已变化，未保存。请重新选择。";}
                },value=>value=="<"?"上一页":value==">"?"下一页":ModelLabel(value)
                    +(_available!=null&&!_available.Contains(value)?" · 当前自选":""));
            }
            DrawPage(0);
            _status.text=_available==null?"当前为内置列表，点击「刷新列表」可读取 API 账户目录。"
                :"当前为 API 账户目录中的对话候选。模型可见不保证支持全部工具与参数。";
            return;
        }
        if(background)return;
        string provider=_config.ModelProvider;
        Choose("ModelSelect",DialogueProviderOptions.Models(_config),DeepSeekModels.SelectionId(_config.Model),
            v=>ChangeDialogue("model",v,provider),DeepSeekModels.Label);
    }
    private static string DisplayEffort(BridgeConfig config,string value) =>
        value=="api_default" ? (config.UsesChatGPT ? "跟随计划默认" : "API 默认") :
        DialogueProviderOptions.EffortLabel(config,value)+(config.IsLocal?"":" · "+value);
    private void EffortChoices()
    {
        string provider=_config.ModelProvider;string auth=_config.OpenAIAuthMode;
        Choose("EffortSelect",DialogueProviderOptions.Efforts(_config),DialogueProviderOptions.Effort(_config),
            v=>ChangeDialogue("reasoning_effort",v,provider,auth),v=>DisplayEffort(_config,v));
    }
    private void BudgetChoices()
    {
        if(_config.UsesChatGPT)return;
        if(_config.ModelProvider=="deepseek" && _config.DialogueAutoThinkingEnabled)return;
        string provider=_config.ModelProvider;string auth=_config.OpenAIAuthMode;string current=DialogueProviderOptions.Budget(_config).ToString();
        string[] choices=_config.IsLocal?new[]{"512","1024","2048","4096","8192"}
            :_config.IsOpenAI?new[]{"4096","8192","16384","32768"}
            :DialogueGeneration.Normalize(_config.DialogueThinkingMode)=="off"?new[]{"256","512","800","1024","2048"}:new[]{"1024","2048","4096","8192","16384","32768","65536"};
        Choose("BudgetSelect",choices.Concat(new[]{current}).Distinct().ToArray(),current,
            v=>ChangeDialogue("max_output_tokens",v,provider,auth),v=>v+" token");
    }
    private void TimeoutChoices()
    {
        string provider=_config.ModelProvider;string auth=_config.OpenAIAuthMode;string current=DialogueProviderOptions.Timeout(_config).ToString();
        string[] choices=_config.IsLocal?new[]{"60","120","180","240","360","600"}
            :_config.IsOpenAI?new[]{"120","240","360","600"}:new[]{"30","60","90","120","180","240","360"};
        Choose("TimeoutSelect",choices.Concat(new[]{current}).Distinct().ToArray(),current,
            v=>ChangeDialogue("timeout_seconds",v,provider,auth),v=>v+" 秒");
    }
    private void ChangeDialogue(string name,string value,string provider,string? auth=null)
    {
        if(_config.IsLocal && name=="model")return;
        try{_config=ConfigStore.SetDialogueProviderOption(provider,name,value,auth);_customModel.text="";
            _status.text="已保存到 "+DialogueProviderOptions.Provider(_config)+"；后续请求生效。";Refresh(_config);}
        catch{_status.text="未保存。提供方可能已变化，请重新选择；原配置保留。";Refresh(ConfigStore.Load());}
    }
    private static bool CloudTab(int index)=>index is 1 or 2 or 5;
    private void SetProviderLayout(bool local)
    {
        if(_localLayout==local)return;
        _localLayout=local;
        ShowTab(0);
        _normalUse.transform.parent.gameObject.SetActive(!local);
        _customModel.gameObject.SetActive(!local);
        _applyModel.transform.parent.gameObject.SetActive(!local);
        _model.transform.parent.GetComponent<Button>().interactable=!local;
        for(int i=0,slot=0;i<_tabs.Length;i++)
        {
            bool visible=!local||!CloudTab(i);
            _tabs[i].gameObject.SetActive(visible);
            if(visible)_tabs[i].rectTransform.anchoredPosition=new Vector2((local?-116:-290)+116*slot++,205);
        }
        if(!local && _status.text==LocalStatus)_status.text="已切换到 "+DialogueProviderOptions.Provider(_config)+"。";
        if(local)
        {
            if(ChatGPTBusy)CancelSettingsNetwork();
            _customModel.text="";
            _status.text=LocalStatus;
        }
    }
    private void ShowTab(int index)
    {
        if(_config.IsLocal && CloudTab(index))index=0;
        CloseChoices();ClearKeyInputs();
        for(int i=0;i<_pages.Length;i++){_pages[i].gameObject.SetActive(i==index);_tabs[i].color=i==index?new Color(.16f,.36f,.42f,1):new Color(.09f,.14f,.19f,1);}
    }
    private void ToggleTemporaryExpressions()
    {
        try
        {
            Refresh(ConfigStore.SetTemporaryExpressions(! _config.ExperimentalTemporaryExpressions));
            _status.text="已保存；下一轮生效。当前回复不会因此中断。";
        }
        catch { _status.text="保存失败，原设置未更改；请稍后重试。"; }
    }
    private void ToggleDailyCapability(string name)
    {
        try
        {
            bool next=name=="vision"?!_config.VisionEnabled:name=="b1"?!_config.B1ContinuityEnabled
                :ReviewContextModes.Normalize(_config.ReviewContextMode)!=ReviewContextModes.OnDemand;
            Refresh(ConfigStore.SetDailyCapability(name,next));
            _status.text=next
                ? name=="vision"?"看屏已开启；后续请求按需取当前屏幕，截图默认不落盘。"
                    :name=="b1"?"已开启理解保存和主动只读查阅。B1 反思仍需反思开关和后台许可。"
                    :"按需回看已开启；她会在需要时自行查阅旧记录。"
                :name=="vision"?"看屏已关闭；后续请求不会再取当前屏幕。"
                    :name=="b1"?"理解保存已关闭；已有理解、笔记和记忆保留，不再新增 B1 理解。"
                    :"按需回看已关闭；不会主动查阅旧记录或修订理解。";
        }
        catch { _status.text="保存失败，原设置未更改；请稍后重试。"; }
    }
    private void Choose(string control,string[] values,string selected,Action<string> choose,Func<string,string> label)
    {
        CloseChoices();
        _choices=Box("ChoiceDrawer",_panel,Vector2.zero,_panel.sizeDelta).gameObject;
        var shield=_choices.AddComponent<Image>();shield.color=new Color(0,0,0,.18f);
        var outside=_choices.AddComponent<Button>();outside.targetGraphic=shield;outside.onClick.AddListener((UnityEngine.Events.UnityAction)CloseChoices);
        float contentHeight=values.Length*42+12;
        float height=Math.Min(contentHeight,330);
        float top=Math.Min(170,Math.Max(-100,FindControl(control).anchoredPosition.y-22));
        float center=Math.Max(-194+height/2,top-height/2);
        var list=Box("Choices",_choices.transform,new Vector2(113,center),new Vector2(440,height));list.gameObject.AddComponent<Image>().color=new Color(.08f,.13f,.18f,1);
        var viewport=Box("ChoiceViewport",list,Vector2.zero,new Vector2(440,height-4));viewport.gameObject.AddComponent<RectMask2D>();
        var content=Box("ChoiceContent",viewport,Vector2.zero,new Vector2(440,contentHeight));content.anchorMin=content.anchorMax=new Vector2(.5f,1);content.pivot=new Vector2(.5f,1);
        var scroll=list.gameObject.AddComponent<ScrollRect>();scroll.viewport=viewport;scroll.content=content;scroll.horizontal=false;scroll.vertical=contentHeight>height;
        scroll.movementType=ScrollRect.MovementType.Clamped;scroll.scrollSensitivity=28;
        for(int i=0;i<values.Length;i++)
        {
            string value=values[i];
            var item=Button("Choice-"+value,new Vector2(0,contentHeight/2-27-i*42),new Vector2(426,38),()=>{CloseChoices();choose(value);},content);
            item.text=(value==selected?"✓  ":"    ")+label(value);
            item.alignment=TextAlignmentOptions.MidlineLeft;
            if(value==selected)item.transform.parent.GetComponent<Image>().color=new Color(.16f,.36f,.42f,1);
        }
    }
    private RectTransform FindControl(string name)
    {foreach(var page in _pages){var child=page.Find(name);if(child!=null)return child.GetComponent<RectTransform>();}throw new InvalidOperationException("Unknown setting control");}
    private void CloseChoices(){if(_choices!=null)UnityEngine.Object.Destroy(_choices);_choices=null;}
    private const string LocalStatus="本机模型按需启动，首轮可能较慢。可在“提供方”中手动切回云端，届时可继续使用获准的历史。";
    internal void Open()
    {
        _storyStatusAt=DateTimeOffset.MinValue;_config=ConfigStore.Load();ClearKeyInputs();_customModel.text="";_storyPath.text=_config.PreviousStoryFile;_status.text=_config.IsLocal?LocalStatus:"先选提供方和模型；API Key 在“密钥与隐私”页填写，ChatGPT 在“认证账户”页登录。";
        _panel.gameObject.SetActive(true);ShowTab(0);Refresh(_config);
    }
    internal void Close()
    {
        _signIn.ViewClosed();
        CloseChoices();ClearKeyInputs();_customModel.text="";_network?.Cancel();_network?.Dispose();_network=null;
        if(_catalogTask!=null)Observe(_catalogTask);if(_testTask!=null)Observe(_testTask);_catalogTask=null;_testTask=null;CloseChatGPTTasks();_panel.gameObject.SetActive(false);
    }
    private static void Observe(Task task)=>_=task.ContinueWith(t=>{_=t.Exception;},TaskContinuationOptions.OnlyOnFaulted);
    internal void Refresh(BridgeConfig config)
    {
        _signIn.CheckRoot(config.DataDirectory);
        if(!_panel.gameObject.activeSelf)return;_config=config;
        _panel.localScale=Vector3.one*Math.Min(1f,Math.Min((_canvas.rect.height-32)/680f,(_canvas.rect.width-24)/760f));
        SetProviderLayout(config.IsLocal);
        _subtitle.text=config.IsLocal?"后续请求生效 · 对话与后台共用本机模型":"后续请求生效 · 对话与后台分开设置";
        _provider.text=(config.IsLocal?"本机":DialogueProviderOptions.ProviderLabel(config.ModelProvider))+"  ▾";
        if(!config.IsLocal)RefreshChatGPTPage(config);
        RefreshDeepSeekKeyPage(config);
        _modelCaption.text=config.IsLocal?"本机模型":config.UsesChatGPT?"账户模型":DialogueProviderOptions.Provider(config)+" 模型";
        _model.text=config.IsLocal?DialogueProviderOptions.LocalModelLabel
            :(config.IsOpenAI?ModelLabel(config.OpenAIModel):DeepSeekModels.Label(config.Model))+"  ▾";
        _effortCaption.text=config.IsLocal?"本机思考":"思考强度";
        _effort.text=DisplayEffort(config,DialogueProviderOptions.Effort(config))+"  ▾";
        bool deepSeek=config.ModelProvider=="deepseek";
        bool autoBudget=deepSeek&&config.DialogueAutoThinkingEnabled;
        _budgetCaption.text=!deepSeek?"输出预算":DialogueGeneration.Normalize(config.DialogueThinkingMode)=="off"?"回复上限":"思考输出上限";
        _budget.text=autoBudget?"自动模式 · 按每句自动切换（无/低/高）":DialogueProviderOptions.Budget(config)+" token  ▾";
        _budget.transform.parent.GetComponent<Button>().interactable=!autoBudget;
        if(config.UsesChatGPT){_budgetCaption.text="输出上限";_budget.text="由 ChatGPT 计划决定";_budget.transform.parent.GetComponent<Button>().interactable=false;}
        _timeout.text=DialogueProviderOptions.Timeout(config)+" 秒  ▾";
        _dialogueNote.text=config.IsLocal?"对话和已开启的后台任务都在本机运行，断网可用。在线搜索已关闭。\n开启思考后，思考和回复共用输出预算。不会自动切换到云端。"
            :config.IsOpenAI?"本页只调整 OpenAI 对话；其他提供方与后台配置独立保留。\n未知模型使用 API 默认强度；等待时可按 Esc 取消。"
            :"本页只调整 DeepSeek 对话；OpenAI 设置保持不变。\nFlash 支持图像，Pro 仅文本；思考模式沿用原有预算。";
        if(config.UsesChatGPT)_dialogueNote.text="Using ChatGPT plan · 认证账户页可管理用量。\n模型来自此账户目录；不发送 API 输出上限参数。";
        foreach(var widget in _openAIBackgroundWidgets)widget.SetActive(config.IsOpenAI);
        RefreshApiCatalog(config);
        _deepseekBackground.gameObject.SetActive(deepSeek);
        _deepseekReflection.transform.parent.gameObject.SetActive(deepSeek);
        _deepseekRepair.transform.parent.gameObject.SetActive(deepSeek);
        _deepseekReflection.text="反思模型："+DeepSeekModels.Label(config.ReflectionModel)+"  ▾";
        _deepseekRepair.text="触摸部位纠错模型："+DeepSeekModels.Label(config.AuxModel)
            +(config.CoherenceGuardEnabled && config.TouchEventRepairEnabled ? "  ▾" : "（纠错已关闭）  ▾");
        _deepseekBackground.text="DeepSeek 后台模型独立于对话模型，选择只对后续请求生效。\n选择纠错模型不会自动开启纠错。\nFlash 支持图像，Pro 仅文本；账户权限与费用以提供方为准。\n旧 Flash / Vision ExP 配置仍可读取；不会自动改写。\nOpenAI 后台设置独立保留，切换提供方后可编辑。";
        _backgroundEnabled.text=(config.OpenAIBackgroundEnabled?"开启":"关闭")+"  ▾";_backgroundModel.text=ModelLabel(config.OpenAIBackgroundModel)+"  ▾";
        _backgroundEffort.text=DisplayEffort(config,config.OpenAIBackgroundEffort)+"  ▾";_backgroundBudget.text=config.UsesChatGPT?"由 ChatGPT 计划决定":config.OpenAIBackgroundMaxTokens+" token（含思考）  ▾";
        _backgroundBudget.transform.parent.GetComponent<Button>().interactable=!config.UsesChatGPT;
        if(DateTimeOffset.UtcNow-_storyStatusAt>TimeSpan.FromSeconds(1)){_storyStatus.text=PreviousStoryArchive.Status(config);_storyStatusAt=DateTimeOffset.UtcNow;}
        _storyConsent.text=config.StoryDataConsent?"已允许作品片段供给 · 点击停用":"我已了解外发范围 · 启用作品资料";
        _visionToggle.text=config.VisionEnabled?"看屏：开启 · 点击关闭":"看屏：关闭 · 点击开启";
        _b1Toggle.text=config.B1ContinuityEnabled
            ?(B1CapabilityOwner.Enabled(config)?"理解保存（B1）：开启 · 点击关闭":"理解保存（B1）：总开关开，但仍有记忆/归档关闭项 · 点击关闭")
            :"理解保存（B1）：关闭 · 点击开启";
        _reviewToggle.text=ReviewContextModes.Normalize(config.ReviewContextMode) switch
        {
            ReviewContextModes.OnDemand=>"按需回看：开启 · 点击关闭",
            ReviewContextModes.Request=>"按需回看：仅本轮授权 · 点击改为按需",
            _=>"按需回看：关闭 · 点击开启"
        };
        _temporaryExpressions.text=config.ExperimentalTemporaryExpressions?"临时表达：开启 · 点击关闭":"临时表达：关闭（默认）· 点击开启";
        _storyAuto.text=config.PreviousStoryAutoRecallEnabled?"当前作品问题自动查找：开 · 点击改为模型按需请求":"仅模型按需请求 · 点击开启当前问题自动查找";
        if(config.IsLocal)return;
        _keyState.text=OpenAICredentialStore.Exists(config.DataDirectory)?"密钥已加密保存 · 不回显":"尚未配置 OpenAI 密钥";
        _consent.text=config.OpenAIDataConsent?"已允许发送相处资料 · 点击停用":"我已了解费用与数据流 · 允许发送相处资料";
        if(_testTask is {IsCompleted:true}){try{_status.text=_testTask.GetAwaiter().GetResult();}catch(Exception e){ShowNetworkError(e);}_testTask=null;}
    }
    private void ShowNetworkError(Exception e)=>_status.text=e is InvalidOperationException?e.Message:e is OpenAIProtocolException p?p.Message:e is OperationCanceledException?"请求超时或已取消，没有自动重试。":"请求失败，请检查网络、密钥与账户权限。";
    private void Change(string name,string value)
    {
        if(_config.IsLocal&&name!="provider")return;
        try
        {
            if(name is "provider" or "auth_mode"){CancelSettingsNetwork();_customModel.text="";ClearKeyInputs();}
            _config=ConfigStore.SetOpenAIOption(name,value);
            _status.text="已保存。后续请求使用新设置；在途请求保持原设置。";
            Refresh(_config);
        }
        catch{_status.text="未保存，请检查模型 ID、参数或文件权限。";}
    }
    private void StoryChange(string name,string value)
    {try{_config=ConfigStore.SetStoryOption(name,value);if(name=="file")_storyPath.text=_config.PreviousStoryFile;_storyStatusAt=DateTimeOffset.MinValue;_status.text=name=="file"?"路径已保存。请核对上方状态，再单独启用资料供给；不会自动授权。":"已保存。后续请求使用新设置；在途请求保持原设置。";Refresh(_config);}catch{_status.text="未保存：请核对本地 JSONL 格式、路径及文件权限。";}}
    private void SelectLocalFirstGame()
    {
        string path=Path.Combine(_config.DataDirectory,"private-story","first-game.collection.jsonl");
        var preview=new BridgeConfig {DataDirectory=_config.DataDirectory,PreviousStoryFile=path};
        if(!PreviousStoryArchive.IsAvailable(preview)){_status.text="本地第一作库不可读，请检查资料安装；当前选择和许可未改动。";return;}
        StoryChange("file",path);
    }
    private void SaveKey(){if(!_config.IsOpenAI)return;try{OpenAICredentialStore.Save(_config.DataDirectory,_key.text);ClearApiCatalog();_config=ConfigStore.Refresh();_status.text="密钥已加密保存，可核对账户模型或进行极短试连。";}catch{_status.text="密钥未保存，请检查输入或 Windows 加密权限。";}finally{_key.text="";Refresh(_config);}}
    private void DeleteKey(){if(!_config.IsOpenAI)return;try{OpenAICredentialStore.Delete(_config.DataDirectory);ClearApiCatalog();ConfigStore.SetOpenAIOption("allow_runtime_data","false");_config=ConfigStore.Refresh();_status.text="密钥已删除，相处资料发送已停用。";Refresh(_config);}catch{_status.text="删除未完成，请检查文件权限。";}}
    private void StartNetwork(){_network?.Dispose();_network=new CancellationTokenSource(TimeSpan.FromSeconds(35));_status.text="正在请求 OpenAI，不发送相处资料…";}
    private void ClearApiCatalog()
    {
        if(_catalogTask!=null){_network?.Cancel();Observe(_catalogTask);_catalogTask=null;}
        _catalogSource=null;
        _available=null;
    }
    private void FetchModels()
    {
        if(!ApiModelCatalog.IsApi(_config))return;
        if(ChatGPTBusy){_status.text="正在处理另一项账户请求，请稍后再试。";return;}
        if(string.IsNullOrWhiteSpace(_config.ApiKey)){_status.text="请先在「密钥与隐私」保存 OpenAI API 密钥。";return;}
        var selected=_config;
        _catalogSource=selected;
        StartNetwork();
        var token=_network!.Token;
        _status.text="正在读取 API 模型目录，不生成内容，也不发送相处资料。";
        _catalogTask=Task.Run(()=>OpenAISettings.FetchApiCatalogAsync(selected.DataDirectory,token,selected),token);
    }
    private void RefreshApiCatalog(BridgeConfig config)
    {
        bool api=ApiModelCatalog.IsApi(config);
        if(_catalogSource!=null&&!ApiModelCatalog.SameAccount(_catalogSource,config))
        { ClearApiCatalog(); CloseChoices(); }
        if(_catalogTask is {IsCompleted:true})
        {
            try
            {
                var ids=_catalogTask.GetAwaiter().GetResult();
                var models=ApiModelCatalog.Candidates(ids);
                if(models.Length==0)_status.text="未找到通用对话候选，保留原列表与选择。";
                else
                {
                    _available=models;
                    _status.text="API 已刷新，共 "+models.Length+" 个对话候选。请点击对话或后台模型选择。"
                        +(ids.Contains(config.OpenAIModel)?"":"当前对话模型未在目录中。");
                }
            }
            catch(OperationCanceledException){_status.text="刷新已取消或超时，保留原列表与选择。";}
            catch{_status.text="刷新失败，请检查网络和 API 密钥。已保留原列表与选择。";}
            _catalogTask=null;
        }
        void Place(TMP_Text model,TMP_Text button)
        {
            var box=model.transform.parent.GetComponent<RectTransform>();
            var size=new Vector2(api?316:440,38);
            if(box.sizeDelta!=size)
            {
                box.anchoredPosition=new Vector2(api?51:113,94);
                box.sizeDelta=size;
                model.rectTransform.sizeDelta=size-new Vector2(24,0);
            }
            button.transform.parent.gameObject.SetActive(api);
            if(!api)return;
            button.text=_catalogTask==null?"刷新列表":"刷新中…";
            button.transform.parent.GetComponent<Button>().interactable=_catalogTask==null;
        }
        Place(_model,_mainRefresh);
        Place(_backgroundModel,_backgroundRefresh);
    }
    private void TestConnection(){if(_config.UsesChatGPT){BeginChatGPTModels(false);return;}if(!_config.IsOpenAI){_status.text="请先选择 OpenAI 提供方及模型；此按钮测试 OpenAI API。";return;}if(Busy)return;StartNetwork();_testTask=OpenAISettings.TestSelectedConnectionAsync(_config,_network!.Token);}
    private void DeepSeekTaskChoices(string task)
    {
        if(_config.ModelProvider!="deepseek")return;
        string control=task=="reflection"?"DeepSeekReflectionModel":"DeepSeekRepairModel";
        string selected=task=="reflection"?_config.ReflectionModel:_config.AuxModel;
        Choose(control,DeepSeekModels.Choices(_config),DeepSeekModels.SelectionId(selected),value=>
        {
            try{Refresh(ConfigStore.SetDeepSeekTaskModel(task,value));_status.text="DeepSeek 后台模型已保存；后续任务生效。";}
            catch{_status.text="未保存；提供方或配置可能已变化，原设置保留。";}
        },DeepSeekModels.Label);
    }
    private TMP_Text Caption(string text,float x,float y){var t=Text(text,new Vector2(x+71,y),new Vector2(142,30),17);t.color=Muted;return t;}
    private TMP_Text Note(string text,Vector2 at,Vector2 size,float font){var t=Text(text,at,size,font);t.enableWordWrapping=true;t.color=Muted;t.alignment=TextAlignmentOptions.MidlineLeft;return t;}
    private TMP_InputField Input(string name,Vector2 at,Vector2 size,bool password,string placeholder,int limit)
    {
        var field=Box(name,_building??_panel,at,size);var image=field.gameObject.AddComponent<Image>();image.color=new Color(.08f,.12f,.17f,1);
        var view=Box("Viewport",field,Vector2.zero,size-new Vector2(18,4));view.gameObject.AddComponent<RectMask2D>();
        var text=Text("",Vector2.zero,view.sizeDelta,17,view);var hint=Text(placeholder,Vector2.zero,view.sizeDelta,15,view);hint.color=Muted;
        var input=field.gameObject.AddComponent<TMP_InputField>();input.textViewport=view;input.textComponent=text;input.placeholder=hint;input.targetGraphic=image;
        input.lineType=TMP_InputField.LineType.SingleLine;input.contentType=password?TMP_InputField.ContentType.Password:TMP_InputField.ContentType.Standard;input.characterLimit=limit;input.onFocusSelectAll=false;input.richText=false;return input;
    }
    private TMP_Text Button(string name,Vector2 at,Vector2 size,Action action,Transform? parent=null)
    {
        var rect=Box(name,parent??_building??_panel,at,size);var image=rect.gameObject.AddComponent<Image>();NativeMenuStyle.Paint(image,new Color(.10f,.19f,.25f,1));
        var button=rect.gameObject.AddComponent<Button>();button.targetGraphic=image;var nav=button.navigation;nav.mode=Navigation.Mode.None;button.navigation=nav;
        button.onClick.AddListener((UnityEngine.Events.UnityAction)(()=>{NativeUiInputGate.ClaimPointer();action();}));
        var text=Text("",Vector2.zero,size-new Vector2(24,0),18,rect);text.alignment=TextAlignmentOptions.Center;return text;
    }
    private TMP_Text Text(string value,Vector2 at,Vector2 size,float fontSize,Transform? parent=null)
    {
        var rect=Box("Label",parent??_building??_panel,at,size);var text=rect.gameObject.AddComponent<TextMeshProUGUI>();text.font=_font.font;text.fontSize=fontSize;text.fontStyle=FontStyles.Normal;
        text.text=value;text.richText=false;text.raycastTarget=false;text.enableWordWrapping=false;text.overflowMode=TextOverflowModes.Ellipsis;text.color=new Color(.90f,.94f,.96f,1);text.alignment=TextAlignmentOptions.MidlineLeft;return text;
    }
    private static RectTransform Box(string name,Transform parent,Vector2 at,Vector2 size)
    {var go=new GameObject(name);go.AddComponent<RectTransform>();go.transform.SetParent(parent,false);var r=go.GetComponent<RectTransform>();r.anchorMin=r.anchorMax=new Vector2(.5f,.5f);r.anchoredPosition=at;r.sizeDelta=size;return r;}
}
