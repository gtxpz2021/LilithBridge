using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Collections.Generic;

namespace LilithSetup
{
    public sealed partial class WizardForm : Form
    {
        readonly string package;
        readonly TextBox root = new TextBox(), key = new TextBox(), endpoint = new TextBox(), status = new TextBox(), offline = new TextBox();
        readonly ComboBox games = new ComboBox(), provider = new ComboBox(), model = new ComboBox(), source = new ComboBox();
        readonly CheckBox story = new CheckBox(), storyGrant = new CheckBox(), storySwitch = new CheckBox();
        readonly CheckBox plugin = new CheckBox(), loader = new CheckBox(), recall = new CheckBox(), voice = new CheckBox(), configure = new CheckBox(), network = new CheckBox(), confirm = new CheckBox();
        readonly Button browse = new Button(), inspect = new Button(), start = new Button(), stop = new Button(), update = new Button(), advanced = new Button(), offlineBrowse = new Button(), voiceBrowse = new Button(), recover = new Button(), rollback = new Button(), serviceOnly = new Button();
        readonly Label data = new Label(), keyState = new Label(), providerNote = new Label(), plan = new Label();
        readonly ProgressBar progress = new ProgressBar(); readonly ListView stages = new ListView();
        CancellationTokenSource cancellation; bool busy, loading, providerEdited, prepared; string expectedDigest = "MISSING", planSummary = "", activeDataRoot = ""; ReleaseUpdate release; RecoveryPlan recovery;
        readonly System.Windows.Forms.Timer planTimer = new System.Windows.Forms.Timer { Interval = 450 };
        volatile bool commitInProgress, pluginReady;
        bool hasExistingApiKey, reloadRequired;
        string ActionCaption { get { return installed && !plugin.Checked && !loader.Checked ? "应用设置" : installed ? "一键更新" : "一键安装"; } }
        public string LastState { get; private set; }
        public string LastError { get; private set; }
        public WizardForm(string packageRoot, string initialRoot) : this(packageRoot, initialRoot, null) { }
        public WizardForm(string packageRoot, string initialRoot, WizardOptions resume)
        {
            package = packageRoot; Text = BuildInfo.Caption; Name = "LilithBridgeUnifiedWizard";
            BuildLayout();
            story.CheckedChanged += (s, e) => { if (!loading) { if (story.Checked) configure.Checked = true; else { storyGrant.Checked = storySwitch.Checked = false; } Changed(true); } };
            storyGrant.CheckedChanged += (s, e) => { if (!loading) Changed(true); }; storySwitch.CheckedChanged += (s, e) => { if (!loading) Changed(true); };
            browse.Click += async (s, e) => { using (var dialog = new FolderBrowserDialog { Description = "选择包含 Lilith.exe 的游戏目录", ShowNewFolderButton = false }) if (dialog.ShowDialog(this) == DialogResult.OK) await SelectRoot(dialog.SelectedPath); };
            games.SelectedIndexChanged += async (s, e) => { if (!loading && games.SelectedIndex > 0) await SelectRoot((string)games.SelectedItem); };
            inspect.Click += async (s, e) => { if (root.Text.Length != 0) await Recheck(); };
            start.Click += async (s, e) => {
                if (complete) Close();
                else if (reloadRequired || !prepared) await Recheck();
                else await BeginInstall();
            };
            stop.Click += (s, e) => { if (commitInProgress) { status.Text = "已进入最终配置提交，此短步骤完成前不能取消。"; return; } if (cancellation != null) { cancellation.Cancel(); status.Text = "正在停止。下载会立即停止；环境安装将完成当前操作后停止，避免留下仍在写文件的子进程。"; } };
            offlineBrowse.Click += async (s, e) => { using (var dialog = new FolderBrowserDialog { Description = "选择资源包或语音包所在文件夹", ShowNewFolderButton = false }) if (dialog.ShowDialog(this) == DialogResult.OK) { offline.Text = dialog.SelectedPath; SyncAutoVoiceCheck(); await RefreshPlan(); } };
            voiceBrowse.Click += async (s, e) => { if (PromptVoicePackLocation()) await RefreshPlan(); };
            voice.CheckedChanged += async (s, e) =>
            {
                if (loading) return;
                if (voice.Checked)
                {
                    configure.Checked = true;
                    Snapshot snap = ReadCurrentSnapshotSafe();
                    if (!VoicePackProvisioning.CanAutoEnable(package, offline.Text, activeDataRoot, snap))
                    {
                        if (!PromptVoicePackLocation())
                        {
                            loading = true; voice.Checked = false; loading = false;
                            status.Text = "尚未选择语音包位置。您可以把 LilithBridge-VoicePack 分卷（.zip.001/.002）放在安装器同一文件夹，或点“选语音包…”指定后再勾选。";
                            return;
                        }
                    }
                }
                Changed(true);
                await Task.FromResult(0);
            };
            provider.SelectedIndexChanged += (s, e) => { if (loading) return; providerEdited = true; key.Clear(); if (provider.SelectedIndex == 1) { loading = true; endpoint.Text = ProviderPresets.DeepSeekUrl; model.Items.Clear(); model.Items.AddRange(ProviderPresets.Models); model.Text = ProviderPresets.DefaultModel; loading = false; } ProviderNote(); Changed(); };
            serviceOnly.Click += async (s, e) => {
                serviceOpen = true; loading = true; plugin.Checked = loader.Checked = recall.Checked = voice.Checked = false; configure.Checked = true;
                story.Checked = storyGrant.Checked = storySwitch.Checked = false; source.SelectedIndex = 0; loading = false;
                prepared = false; Changed(); await RefreshPlan();
                if (prepared) status.Text = "当前仅修改所选服务配置，不重新安装插件、加载器、召回或语音组件。\r\n" + planSummary;
            };
            model.TextChanged += (s, e) => { if (!loading) { providerEdited = true; ProviderNote(); Changed(); } };
            endpoint.TextChanged += (s, e) => { if (!loading) { key.Clear(); providerEdited = true; Changed(); } };
            key.TextChanged += (s, e) => { if (!loading) Changed(); };
            foreach (var box in new[] { plugin, loader, recall, configure, network }) box.CheckedChanged += (s, e) => { if (!loading) { if (recall.Checked || voice.Checked || story.Checked) configure.Checked = true; Changed(true); } };
            source.SelectedIndexChanged += (s, e) => { if (!loading) Changed(true); };
            planTimer.Tick += async (s, e) => { planTimer.Stop(); if (!busy) await RefreshPlan(); };
            confirm.CheckedChanged += (s, e) => SetButtons(); update.Click += async (s, e) => await CheckUpdate();
            recover.Click += (s, e) => Recovery(true); rollback.Click += (s, e) => Recovery(false);
            FormClosing += (s, e) => { if (busy) { e.Cancel = true; if (commitInProgress) status.Text = "正在完成最终配置提交，结束后即可关闭。"; else { if (cancellation != null) cancellation.Cancel(); status.Text = "正在结束当前操作。完成后即可关闭；已完成的组件会保留。"; } } else key.Clear(); };
            FormClosed += (s, e) => planTimer.Dispose();
            loading = true; provider.SelectedIndex = 0; loading = false; ProviderNote(); keyState.Text = "已有 Key 不回显；新安装请填写自己的 Key。"; SetButtons();
            Shown += async (s, e) =>
            {
                string targetRoot = initialRoot;
                if (String.IsNullOrEmpty(targetRoot) && games.Items.Count > 1)
                {
                    loading = true; games.SelectedIndex = 1; loading = false;
                    targetRoot = (string)games.Items[1];
                }
                if (String.IsNullOrEmpty(targetRoot))
                {
                    status.Text = "未能自动定位 Steam 游戏目录，请点上方“选择游戏…”找到包含 Lilith.exe 的文件夹。";
                    return;
                }
                await SelectRoot(targetRoot);
                if (resume == null || String.IsNullOrEmpty(activeDataRoot)) return;
                loading = true;
                provider.SelectedIndex = resume.KeepService ? 0 : ProviderPresets.Matches(endpoint.Text, model.Text) ? 1 : 2;
                plugin.Checked = resume.Plugin; loader.Checked = resume.Loader;
                recall.Checked = resume.Runtime; voice.Checked = resume.VoicePack;
                story.Checked = resume.ConfigureBundledStory; storyGrant.Checked = resume.AllowStoryModelData;
                storySwitch.Checked = resume.SwitchExistingStory; configure.Checked = resume.Configure;
                network.Checked = resume.Network; offline.Text = resume.OfflineRoot;
                // A stale cache from an older installer must not silently select a downgrade.
                release = resume.FromHandoff || !resume.LegacyChoices ? resume.Update : null;
                source.SelectedIndex = resume.DownloadPlugin && release != null ? 1 : 0;
                loading = false;
                await RefreshPlan();
                if (!prepared) return;
                if (resume.LegacyChoices || resume.LostHandoffDraft)
                {
                    serviceOpen = resume.LostHandoffDraft;
                    important = (resume.LegacyChoices ? "沿用了旧窗口的组件选择，请核对检索和语音选项。第一作资料需另选。" : "")
                        + (resume.LostHandoffDraft ? "未保存的服务和密钥不会传递，请重新填写。" : "") + important;
                    start.Text = "确认并继续"; ArrangePage();
                }
                else if (resume.FromHandoff) await BeginInstall();
            };
        }
        Snapshot ReadCurrentSnapshotSafe()
        {
            if (String.IsNullOrEmpty(activeDataRoot)) return null;
            try { return SetupCore.ReadSnapshot(Path.Combine(activeDataRoot, "config.json")); }
            catch { return null; }
        }
        void SyncAutoVoiceCheck()
        {
            if (!existing && VoicePackProvisioning.CanAutoEnable(package, offline.Text, activeDataRoot, ReadCurrentSnapshotSafe()))
            {
                loading = true; voice.Checked = true; configure.Checked = true; loading = false;
            }
        }
        bool PromptVoicePackLocation()
        {
            using (var dialog = new OpenFileDialog
            {
                Title = "选择莉莉丝语音包（支持 .zip.001 分卷、单个 .zip 或 voice-pack-manifest.json）",
                Filter = "莉莉丝语音包 (*.001;*.zip;voice-pack-manifest.json)|*LilithBridge-VoicePack*.zip.001;*LilithBridge-VoicePack*.zip;voice-pack-manifest.json|所有文件 (*.*)|*.*",
                CheckFileExists = true
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return false;
                string folder = Path.GetDirectoryName(dialog.FileName);
                offline.Text = folder;
                Snapshot snap = ReadCurrentSnapshotSafe();
                if (VoicePackProvisioning.CanAutoEnable(package, offline.Text, activeDataRoot, snap))
                {
                    loading = true; voice.Checked = true; configure.Checked = true; loading = false;
                    return true;
                }
                MessageBox.Show(this, "所选目录未包含完整的莉莉丝语音包（若是分卷包，请确认 .zip.001、.zip.002 等分卷在同一文件夹内）。", "未检测到完整语音包", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
        }
        void ProviderNote()
        {
            bool preserve = provider.SelectedIndex == 0;
            model.Enabled = key.Enabled = !busy && !preserve; endpoint.ReadOnly = provider.SelectedIndex != 2;
            providerNote.Text = preserve ? (existing ? "沿用原服务和密钥" : "可在游戏里登录 ChatGPT 或配置 API") :
                provider.SelectedIndex == 1 ? ProviderPresets.ModelNote(model.Text) : "服务需兼容 OpenAI Chat Completions 格式。";
            keyState.Text = hasExistingApiKey ? "API Key（沿用同一服务可留空，换服务请填写新密钥）" : "API Key（仅用于所选服务）";
        }
        void ReviewExistingRoot(string game)
        {
            var review = ExistingDataRoot.Review(game);
            if (review.NeedsConfirmation) {
                bool yes = MessageBox.Show(this, review.Summary + "\r\n\r\n请先核对旧插件实际资料根；无法确认时选否，原文件保持不变。是否确认继续原位使用？", "核对旧资料根", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
                ExistingDataRoot.Approve(review, yes);
            }
        }
        void Changed(bool replan = false)
        {
            bool needsCheck = !prepared && failed && !replan;
            recovery = null; complete = paused = false; failed = needsCheck;
            confirm.Checked = true;
            confirm.Text = "安全保护已就绪：自动备份旧版插件与配置，游戏运行中绝不强行覆盖文件。";
            recover.Text = "中断恢复";
            rollback.Text = "回退上次安装";
            start.Text = ActionCaption;
            if (prepared) status.Text = planSummary;
            if (reloadRequired) failed = true;
            if (replan) { prepared = false; planTimer.Stop(); planTimer.Start(); }
            SetButtons();
        }
        void SetButtons()
        {
            foreach (Control control in new Control[] { browse, inspect, games, plugin, loader, recall, voice, voiceBrowse, configure, story, storyGrant, storySwitch, network, source, provider, model, key, endpoint, offlineBrowse, update, recover, rollback, confirm, advanced, serviceOnly }) control.Enabled = !busy;
            configure.Enabled = !busy && !recall.Checked && !voice.Checked && !story.Checked;
            update.Enabled = !busy && network.Checked && root.Text.Length != 0;
            serviceOnly.Enabled = !busy && root.Text.Length != 0 && File.Exists(Path.Combine(root.Text, InstallManifest.Plugin));
            change.Enabled = !busy;
            bool canRecheck = recovery == null && root.Text.Length != 0 && (reloadRequired || failed && !prepared);
            if (canRecheck && !complete) start.Text = reloadRequired ? "重新读取设置" : "重新检查";
            start.Enabled = !busy && (complete || canRecheck || prepared && confirm.Checked);
            stop.Enabled = busy && !commitInProgress; storyGrant.Enabled = storySwitch.Enabled = !busy && story.Checked; ProviderNote(); ArrangePage();
        }
        async Task Recheck()
        {
            if (busy || recovery != null) return;
            if (reloadRequired || String.IsNullOrEmpty(activeDataRoot))
            {
                var prior = CaptureOptions(); prior.ApiKey = "";
                await InspectRoot(root.Text, prior);
                if (prepared)
                {
                    important = "已重新读取当前配置，请核对组件选择。需要更改服务时，请重新填写密钥。" + important;
                    start.Text = "确认并继续"; ArrangePage(); viewport.AutoScrollPosition = Point.Empty;
                }
            }
            else await RefreshPlan();
        }
        Task SelectRoot(string path) { return InspectRoot(path, null); }
        async Task InspectRoot(string path, WizardOptions prior)
        {
            planTimer.Stop(); viewport.AutoScrollPosition = Point.Empty; loading = true; reloadRequired = false;
            complete = existing = installed = serviceOpen = failed = paused = false;
            hasExistingApiKey = prepared = providerEdited = false; recovery = null; release = null;
            data.Text = activeDataRoot = downloadSummary = important = ""; LastError = null;
            root.Text = path; key.Clear(); expectedDigest = "MISSING"; confirm.Checked = true;
            story.Checked = storyGrant.Checked = storySwitch.Checked = voice.Checked = false;
            plugin.Checked = loader.Checked = configure.Checked = recall.Checked = true;
            provider.Items[0] = "进游戏后设置"; provider.SelectedIndex = source.SelectedIndex = 0;
            model.Text = ProviderPresets.DefaultModel; endpoint.Text = ProviderPresets.DeepSeekUrl;
            loading = false;
            try
            {
                string absolute = SetupCore.SafePath(path, null); SetupCore.NoReparse(absolute); root.Text = absolute; ReviewExistingRoot(absolute);
                bool hasPluginAlready = File.Exists(Path.Combine(absolute, InstallManifest.Plugin));
                CopyContext selectedContext = hasPluginAlready ? SetupCore.Inspect(absolute) : null;
                string retainedRoot = selectedContext == null ? InstallerCore.FindRetainedDataRoot(absolute) : null;
                installed = hasPluginAlready; existing = installed || retainedRoot != null;
                if (existing)
                {
                    string selectedData = selectedContext == null ? retainedRoot : selectedContext.DataRoot; activeDataRoot = selectedData;
                    var snapshot = SetupCore.ReadSnapshot(Path.Combine(selectedData, "config.json")); expectedDigest = snapshot.Digest;
                    var current = DataJson.EffectiveProvider(snapshot.Document); hasExistingApiKey = !String.IsNullOrWhiteSpace(DataJson.String(current, "api_key", ""));
                    loading = true;
                    recall.Checked = voice.Checked = false;
                    if (snapshot.Exists)
                    {
                        provider.Items[0] = "保留当前服务";
                        endpoint.Text = DataJson.String(current, "base_url", ProviderPresets.DeepSeekUrl);
                        model.Text = DataJson.String(current, "model", ProviderPresets.DefaultModel);
                    }
                    loading = false;
                    data.Text = "配置与记忆目录：" + selectedData;
                }
                else
                {
                    activeDataRoot = Path.Combine(absolute, "LilithBridgeData");
                    loading = true;
                    story.Checked = true;
                    storyGrant.Checked = false;
                    voice.Checked = VoicePackProvisioning.CanAutoEnable(package, offline.Text, activeDataRoot, null);
                    provider.SelectedIndex = 0;
                    loading = false;
                    data.Text = "配置与记忆目录：" + activeDataRoot;
                }
                if (prior != null)
                {
                    // Re-read the current service and digest, never reapply a stale credential or permission.
                    loading = true;
                    plugin.Checked = prior.Plugin; loader.Checked = prior.Loader;
                    recall.Checked = prior.Runtime; voice.Checked = prior.VoicePack;
                    story.Checked = prior.ConfigureBundledStory; configure.Checked = prior.Configure;
                    release = prior.Update; source.SelectedIndex = prior.DownloadPlugin ? 1 : 0;
                    loading = false; prior.ApiKey = "";
                }
                start.Text = ActionCaption;
                ProviderNote(); await RefreshPlan();
            }
            catch (Exception error) { loading = false; failed = reloadRequired = true; LastError = WizardCore.Explain(error); status.Text = LastError; SetButtons(); }
        }
        WizardOptions CaptureOptions()
        { return new WizardOptions { PackageRoot = package, GameRoot = root.Text, OfflineRoot = offline.Text, ExpectedConfigDigest = expectedDigest, KeepService = provider.SelectedIndex == 0, ConfigureBundledStory = story.Checked, AllowStoryModelData = story.Checked && storyGrant.Checked, SwitchExistingStory = story.Checked && storySwitch.Checked, Plugin = plugin.Checked, Loader = loader.Checked, Runtime = recall.Checked, Model = recall.Checked, EnableRecall = recall.Checked, VoicePack = voice.Checked, Configure = configure.Checked, Network = network.Checked, DownloadPlugin = source.SelectedIndex == 1, Update = release, BaseUrl = endpoint.Text, ApiModel = model.Text, ApiKey = key.Text, ProviderEdited = providerEdited, Confirm = confirm.Checked }; }
        async Task RefreshPlan()
        {
            planTimer.Stop();
            if (busy || root.Text.Length == 0 || recovery != null) return;
            if (reloadRequired) { failed = true; SetButtons(); return; }
            prepared = failed = paused = false; busy = true; start.Text = ActionCaption; SetButtons(); var options = CaptureOptions();
            status.Text = "正在检查已有文件与本地组件包…"; LastError = null;
            string size = "", warning = "";
            try
            {
                planSummary = await Task.Run(() => WizardPlanning.Preview(options,
                    text => ShowProgress(new WizardProgress("check", "working", text, 0)),
                    (estimate, note) => { size = estimate; warning = note; }));
                prepared = true; reloadRequired = false; status.Text = planSummary; downloadSummary = size; important = warning;
            }
            catch (Exception error)
            {
                reloadRequired = error.Message == "LBSETUP_CONFIG_CHANGED_RECHECK";
                failed = true; LastError = WizardCore.Explain(error); MarkInterrupted(stages,LastError,false);
                status.Text = "检查失败，请根据提示更正后重新检查。\r\n" + LastError;
            }
            finally { busy = false; SetButtons(); if (failed) viewport.ScrollControlIntoView(status); }
        }
        static internal void MarkInterrupted(ListView list, string reason, bool cancelled)
        {
            foreach (ListViewItem row in list.Items)
                if (row.SubItems.Count >= 3 && row.SubItems[1].Text == "进行中")
                {
                    row.SubItems[1].Text = cancelled ? "已停止" : "失败";
                    row.SubItems[2].Text = reason;
                }
        }
        void ShowProgress(WizardProgress item)
        {
            if (item.State == "committing") commitInProgress = true;
            if (item.Step == "plugin" && item.State == "installed") pluginReady = true;
            if (IsDisposed) return; if (InvokeRequired) { BeginInvoke(new Action<WizardProgress>(ShowProgress), item); return; }
            progress.Value = Math.Max(0, Math.Min(100, item.Percent)); stop.Enabled = busy && !commitInProgress;
            string[] keys = { "check", "loader", "plugin", "runtime", "model", "voice", "verify", "config" }; int at = Array.IndexOf(keys, item.Step);
            if (at >= 0) { stages.Items[at].SubItems[1].Text = (item.State == "done" || item.State == "installed") ? "已完成" : item.State == "waiting" ? "等待操作" : "进行中"; stages.Items[at].SubItems[2].Text = item.Message; }
            status.Text = item.Message;
        }
        async Task BeginInstall()
        {
            if (busy || !prepared) return;
            if (recovery != null) { Recovery(recovery.PendingOnly); return; }
            if (configure.Checked && provider.SelectedIndex != 0 && String.IsNullOrWhiteSpace(key.Text) && !hasExistingApiKey)
            {
                failed = true; LastError = "请填写所选服务的 API Key，也可选择第一项，稍后在游戏内配置。";
                status.Text = LastError; ArrangePage(); key.Focus(); return;
            }
            applying = true; pluginReady = failed = paused = false; viewport.AutoScrollPosition = Point.Empty;
            planTimer.Stop();
            var options = CaptureOptions(); bool switchInstaller = false; commitInProgress = false; busy = true; cancellation = new CancellationTokenSource(); SetButtons(); LastError = null;
            foreach (ListViewItem item in stages.Items) { item.SubItems[1].Text = "等待"; item.SubItems[2].Text = ""; }
            if (!options.Runtime) foreach (int at in new[] { 3, 4 }) { stages.Items[at].SubItems[1].Text = "保持现状"; stages.Items[at].SubItems[2].Text = "未选择变更本地召回"; }
            if (!options.VoicePack) { stages.Items[5].SubItems[1].Text = "保持现状"; stages.Items[5].SubItems[2].Text = "未选择变更语音包"; }
            if (!options.Runtime && !options.VoicePack) { stages.Items[6].SubItems[1].Text = "保持现状"; stages.Items[6].SubItems[2].Text = "未选择本地环境验证项"; }
            if (!options.Configure) { stages.Items[7].SubItems[1].Text = "保持现状"; stages.Items[7].SubItems[2].Text = "未选择保存服务设置"; }
            try
            {
                WizardSession.Save(options, "Applying");
                await Task.Run(() => WizardPlanning.Preview(options, text => ShowProgress(new WizardProgress("check", "working", text, 0))));
                WizardResult result = await Task.Run(() => WizardCore.Execute(options, ShowProgress, cancellation.Token)); LastState = result.State; status.Text = result.Message;
                WizardSession.Save(options, result.State);
                if (result.State == "InstallerHandoffReady") { InstallerHandoff.LaunchHelper(package, result.HandoffPlanPath); loading = true; key.Clear(); loading = false; switchInstaller = true; }
                else if (result.State == "WaitingForGame" || result.State == "WaitingForExit") { paused = true; start.Text = "继续安装"; }
                else { SetupCore.Require(result.State == "Complete", "LBWIZ_UNEXPECTED_STATE"); complete = true; start.Text = "完成"; loading = true; key.Clear(); loading = false; if (result.DataRoot != null) { activeDataRoot = result.DataRoot; var savedSnapshot = SetupCore.ReadSnapshot(Path.Combine(result.DataRoot, "config.json")); expectedDigest = savedSnapshot.Digest; hasExistingApiKey = !String.IsNullOrWhiteSpace(DataJson.String(DataJson.EffectiveProvider(savedSnapshot.Document), "api_key", "")); } providerEdited = false; progress.Value = 100; }
            }
            catch (Exception error)
            {
                failed = true; LastState = "Incomplete";
                reloadRequired = error.Message == "LBSETUP_CONFIG_CHANGED_RECHECK";
                if (reloadRequired) prepared = false;
                LastError = WizardCore.Explain(error);
                MarkInterrupted(stages, LastError, error is OperationCanceledException);
                string outcome = pluginReady ? "插件文件已就绪，后续步骤未完成。" : "所选流程尚未完成。";
                status.Text = outcome + "\r\n" + LastError
                    + (reloadRequired ? "" : "\r\n重试时会复用已校验资源。可在「更多选项」查看恢复和回退入口。");
                start.Text = "重新检查并继续";
                try { WizardSession.Save(options, "Incomplete"); } catch { }
            }
            finally { options.ApiKey = ""; cancellation.Dispose(); cancellation = null; applying = busy = false; commitInProgress = false; SetButtons(); }
            if (failed || paused) viewport.ScrollControlIntoView(status);
            if (switchInstaller) Close();
        }
        async Task CheckUpdate()
        {
            if (!network.Checked) { failed = true; status.Text = "离线模式下无法检查更新。请允许联网后重试。"; ArrangePage(); return; }
            planTimer.Stop(); failed = false; busy = true; cancellation = new CancellationTokenSource(); SetButtons(); status.Text = "正在检查官方项目发行…";
            try
            {
                release = await Task.Run(() => WizardCore.CheckUpdate(cancellation.Token));
                loading = true; source.SelectedIndex = 1; plugin.Checked = true; loading = false; confirm.Checked = true;
            }
            catch (Exception error) { failed = true; status.Text = WizardCore.Explain(error); }
            finally { cancellation.Dispose(); cancellation = null; busy = false; SetButtons(); }
            if (!failed) await RefreshPlan(); else viewport.ScrollControlIntoView(status);
        }
        void Recovery(bool pending)
        {
            planTimer.Stop(); failed = false; viewport.AutoScrollPosition = Point.Empty;
            try
            {
                if (recovery == null || recovery.PendingOnly != pending) { recovery = InstallerCore.PreviewRecovery(root.Text, pending); confirm.Checked = false; confirm.Text = "我已核对上方恢复清单，允许执行这次恢复。"; status.Text = String.Join("\r\n", recovery.Changes); start.Text = "应用已预览恢复"; prepared = true; }
                else { SetupCore.Require(confirm.Checked, "LBWIZ_CONFIRM_SELECTION_FIRST"); int count = InstallerCore.ExecuteRecovery(recovery, true); recovery = null; confirm.Checked = true; confirm.Text = "安全保护已就绪：自动备份旧版插件与配置，游戏运行中绝不强行覆盖文件。"; start.Text = "一键安装"; status.Text = "已按预览恢复 " + count + " 项（插件/Mono 加载器迁移；旧运行时逐文件校验恢复）。配置和记忆保留。"; prepared = false; complete = true; start.Text = "完成"; }
            }
            catch (Exception error) { recovery = null; prepared = false; failed = true; status.Text = WizardCore.Explain(error); }
            SetButtons();
        }
    }
}
