using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace LilithSetup
{
    public sealed partial class WizardForm
    {
        readonly Panel viewport = new Panel(), page = new Panel(), footer = new Panel();
        readonly Label heading = new Label(), intro = new Label(), summary = new Label(), selected = new Label(), location = new Label();
        readonly Button details = new Button(), change = new Button();
        bool advancedOpen, showDetails, serviceOpen, existing, installed, complete, arranging;
        bool applying, paused, failed;
        string downloadSummary = "", important = "";
        readonly Color accent = Color.FromArgb(98, 67, 143);
        readonly Color muted = Color.FromArgb(88, 82, 100);

        void BuildLayout()
        {
            Font = new Font("Microsoft YaHei UI", 9.5F);
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.White;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(600, 420);
            ClientSize = new Size(760, 466);
            var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
            Size = new Size(Math.Min(screen.Width, ScalePx(Width)), Math.Min(screen.Height, ScalePx(Height)));
            viewport.AutoScroll = true;
            viewport.Controls.Add(page);
            Controls.Add(viewport);
            Controls.Add(footer);
            footer.BackColor = Color.FromArgb(247, 246, 250);
            page.Controls.AddRange(new Control[] { heading, intro, games, location, root, browse, inspect, provider,
                model, key, keyState, endpoint, providerNote, plugin, loader, recall, voice, voiceBrowse, configure,
                source, story, storyGrant, storySwitch, network, offline, offlineBrowse, data, update, recover, rollback,
                serviceOnly, summary, selected, progress, stages, status, confirm, details, change });
            footer.Controls.AddRange(new Control[] { advanced, plan, start, stop });
            foreach (Control c in page.Controls)
            {
                c.Visible = false;
                if (c is Label) { ((Label)c).TextAlign = ContentAlignment.MiddleLeft; c.ForeColor = muted; }
                if (c is ComboBox) ((ComboBox)c).DropDownStyle = ComboBoxStyle.DropDownList;
                if (c is Button) ((Button)c).FlatStyle = FlatStyle.System;
            }
            foreach (var t in new[]{root,offline,status}) { t.ReadOnly = true; t.BackColor = Color.White; }
            root.Name = "GameRoot"; games.Name = "DiscoveredGames"; offline.Name = "OfflineCache";
            games.Items.Add("选择一份游戏"); foreach(var item in InstallerCore.Discover(package)) games.Items.Add(item);
            games.SelectedIndex = 0;
            heading.Font = new Font(Font.FontFamily, 17F, FontStyle.Bold);
            heading.ForeColor = Color.FromArgb(40, 34, 50);
            summary.ForeColor = Color.FromArgb(123, 77, 25);
            location.Text = "游戏位置";
            browse.Text = "更换位置…"; inspect.Text = "重新检查";
            provider.Name = "Provider"; provider.Items.AddRange(new object[]{"进游戏后设置","DeepSeek 官方","自定义服务"});
            model.Name = "ApiModel"; model.DropDownStyle = ComboBoxStyle.DropDown;
            model.Items.AddRange(ProviderPresets.Models); model.Text = ProviderPresets.DefaultModel;
            key.Name = "ApiKey"; key.UseSystemPasswordChar = true; key.MaxLength = 4096;
            endpoint.Name = "CustomEndpoint"; endpoint.Text = ProviderPresets.DeepSeekUrl;
            change.Text = "修改服务"; details.Text = "查看明细";
            plugin.Name = "SelectPlugin"; loader.Name = "SelectLoader"; recall.Name = "SelectRecall";
            voice.Name = "SelectVoicePack"; configure.Name = "SelectConfiguration";
            plugin.Text = "安装或更新插件与舞台"; loader.Text = "自动补全或迁移游戏加载器";
            recall.Text = "准备并启用本地记忆检索（含模型）";
            voice.Text = "启用本地语音（播报和 F8 输入）"; voiceBrowse.Text = "选语音包…";
            configure.Text = "保存所选设置"; network.Text = "缺少资源时允许联网补齐（优先国内镜像）";
            plugin.Checked = loader.Checked = recall.Checked = configure.Checked = network.Checked = true;
            source.Name = "PluginSource"; source.Items.AddRange(new object[]{"使用安装包内的插件","使用在线检查到的版本"}); source.SelectedIndex = 0;
            story.Name = "ConfigureBundledStory"; storyGrant.Name = "AllowStoryModelData"; storySwitch.Name = "SwitchExistingStory";
            story.Text = "安装并启用随包第一作资料库";
            storyGrant.Text = "允许向对话服务发送按需选取的第一作资料片段";
            storySwitch.Text = "将已有作品资料来源切换到随包库";
            offlineBrowse.Text = "离线资源目录…";
            update.Text = "检查项目更新"; recover.Text = "中断恢复"; rollback.Text = "回退上次安装";
            serviceOnly.Name = "ServiceConfigurationOnly"; serviceOnly.Text = "仅修改服务";
            stages.Name = "InstallationStages"; stages.View = View.Details; stages.FullRowSelect = true;
            stages.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            stages.Columns.Add("组件",100); stages.Columns.Add("状态",90); stages.Columns.Add("进度",420);
            foreach (string name in new[]{"游戏检查","游戏加载器","插件","召回环境","本地模型","语音包","离线验证","配置"})
                stages.Items.Add(new ListViewItem(new[]{name,"等待",""}));
            status.Name = "Status"; status.Multiline = true; status.ScrollBars = ScrollBars.Vertical; status.BorderStyle = BorderStyle.None;
            status.Text = "正在查找游戏与本地资源…";
            data.AutoEllipsis = plan.AutoEllipsis = true;
            plan.Name = "PlanSummary"; plan.TextAlign = ContentAlignment.MiddleLeft;
            confirm.Name = "ConfirmSelection"; confirm.Checked = true;
            start.Name = "StartInstallation"; start.Text = "一键安装"; start.BackColor = accent;
            start.ForeColor = Color.White; start.FlatStyle = FlatStyle.Flat; start.FlatAppearance.BorderSize = 0;
            start.Font = new Font(Font,FontStyle.Bold); stop.Text = "停止"; advanced.Text = "更多选项";
            advanced.Click += async (s,e) => {
                if(recovery != null || complete)
                {
                    advancedOpen = false; showDetails = false;
                    await SelectRoot(root.Text); return;
                }
                advancedOpen = !advancedOpen; ArrangePage();
                if(advancedOpen) viewport.ScrollControlIntoView(plugin); else viewport.AutoScrollPosition=Point.Empty;
            };
            change.Click += (s,e) => { serviceOpen = !serviceOpen; ArrangePage(); };
            details.Click += (s,e) => { showDetails = !showDetails; ArrangePage(); if(showDetails) viewport.ScrollControlIntoView(status); };
            SizeChanged += (s,e) => ArrangePage();
            ArrangePage();
        }

        int ScalePx(int value) { return (int)Math.Round(value * Math.Max(1.0, Font.Height / 18.0)); }

        void ArrangePage()
        {
            if (arranging || IsDisposed) return;
            arranging = true;
            viewport.SuspendLayout(); page.SuspendLayout(); footer.SuspendLayout();
            try
            {
                int foot = Math.Min(ScalePx(72),ClientSize.Height/4), pad = ScalePx(24);
                footer.SetBounds(0,ClientSize.Height-foot,ClientSize.Width,foot);
                viewport.SetBounds(0,0,ClientSize.Width,ClientSize.Height-foot);
                int width = viewport.Width - SystemInformation.VerticalScrollBarWidth - 2*pad;
                int y = ScalePx(16), order = 0;
                var seen = new System.Collections.Generic.HashSet<Control>();
                Action<Control,int,int,int> place = (c,x,w,h) => {
                    c.SetBounds(pad+x,y,w,ScalePx(h)); c.TabIndex = order++; seen.Add(c); c.Visible=true;
                };
                Action<Control,int> line = (c,height) => { place(c,0,width,height); y += ScalePx(height+4); };
                Action<Control,Control,int> pair = (one,two,right) => {
                    int w=ScalePx(right); place(one,0,width-w-ScalePx(10),30); place(two,width-w,w,30); y+=ScalePx(36);
                };
                bool repair = recovery != null;
                bool editing = !applying && !complete && !repair;
                bool service = editing && (!existing || serviceOpen || advancedOpen || provider.SelectedIndex>0);
                bool configuring = service && provider.SelectedIndex>0;
                string verb = installed ? "更新" : "安装";
                bool serviceOnlyMode = installed && !plugin.Checked && !loader.Checked && configure.Checked && !recall.Checked && !voice.Checked && !story.Checked;
                if(serviceOnlyMode) verb = "配置";
                heading.Text = repair ? "核对恢复清单" : complete ? "操作完成" : applying ? "正在处理" : paused ? "等待游戏和舞台退出" : failed ? "需要处理" : verb+" LilithBridge";
                intro.Text = repair ? "请确认下方列出的改动。未确认时不会执行恢复。" :
                    complete ? "可以关闭此窗口了。启动游戏后，可在「模型与资料设置」中连接服务，按 Enter 聊天。" :
                    applying ? "正在校验并准备所选组件，请暂时不要打开游戏。" :
                    existing ? "检测到原有资料。默认保留模型服务、密钥、登录状态与记忆目录。" :
                    "插件和舞台随包提供。可以进游戏后再设置服务，也可以现在填写密钥。";
                line(heading,38); line(intro,36);
                if(editing)
                {
                    if(games.Items.Count>2)line(games,28);
                    browse.Text = root.Text.Length==0 ? "选择游戏…" : "更换位置…";
                    int button = ScalePx(100), left = ScalePx(72);
                    place(location,0,left,29); place(root,left,width-left-button-ScalePx(8),29); place(browse,width-button,button,29);y+=ScalePx(39);
                    if(existing && !service)pair(data,change,100);
                    if(service)
                    {
                        if (configuring) pair(provider,model,(int)(width*0.49*18/Math.Max(18,Font.Height)));
                        else pair(provider,providerNote,Math.Min(375,(int)(width*0.54*18/Math.Max(18,Font.Height))));
                        if(configuring)
                        {
                            if(provider.SelectedIndex==2)line(endpoint,29);
                            line(keyState,24);line(key,28);line(providerNote,38);
                        }
                    }
                    if(!existing || advancedOpen || recall.Checked || voice.Checked)
                    {
                        if((advancedOpen || voice.Checked) && width>ScalePx(545)){
                            place(recall,0,width/2,29);place(voice,width/2,width/2,29);y+=ScalePx(32);
                        }
                        else {line(recall,26);if(advancedOpen || voice.Checked)line(voice,26);}
                    }
                    else {selected.Text="已装的检索与语音组件沿用原开关。需要加装时展开「更多选项」。";line(selected,36);}
                    if(story.Checked)line(storyGrant,30);
                    if(advancedOpen)
                    {
                        pair(plugin,loader,Math.Min(280,(int)(width*0.50*18/Math.Max(18,Font.Height))));
                        pair(configure,network,Math.Min(400,(int)(width*0.62*18/Math.Max(18,Font.Height))));
                        line(story,26);if(existing && story.Checked)line(storySwitch,28);
                        pair(offline,offlineBrowse,150);pair(source,update,150);line(data,25);
                        int w=(width-4*ScalePx(6))/5, pos=0;
                        foreach(var c in new[]{inspect,voiceBrowse,serviceOnly,recover,rollback}){place(c,pos,w,30);pos+=w+ScalePx(6);}
                        y+=ScalePx(43);
                    }
                    if(important.Length!=0 && prepared && !failed){summary.Text=important;line(summary,Math.Max(36,TextRenderer.MeasureText(important,Font,new Size(width,0),TextFormatFlags.WordBreak).Height*18/Math.Max(Font.Height,18)+10));}
                }
                if(applying || complete || paused){line(progress,10);y+=ScalePx(8);}
                if(failed || paused) line(status,88);
                if(!repair){details.Text=showDetails?"收起明细":"查看明细";place(details,0,ScalePx(102),28);y+=ScalePx(35);}
                if(!failed && !paused && (showDetails || !prepared || applying || complete || repair || cancellation!=null))
                    line(status,repair ? 172 : (showDetails ? 146 : 74));
                if(repair)line(confirm,38);
                if(showDetails && !repair)
                {
                    line(stages,192);stages.Columns[0].Width=ScalePx(100);stages.Columns[1].Width=ScalePx(80);
                    stages.Columns[2].Width=Math.Max(120,width-ScalePx(205));
                }
                foreach(Control c in page.Controls) if(!seen.Contains(c))c.Visible=false;
                page.Size = new Size(width+pad*2,y+ScalePx(14));
                int bx = footer.Width-pad-ScalePx(157), by=(foot-ScalePx(39))/2;
                start.SetBounds(bx,by,ScalePx(157),ScalePx(39));
                stop.SetBounds(bx,by,ScalePx(157),ScalePx(39));
                bool cancellable=busy && cancellation!=null;
                stop.Visible=cancellable;start.Visible=!cancellable;
                advanced.SetBounds(bx-ScalePx(120),by,ScalePx(108),ScalePx(39));
                advanced.Text=repair?"取消恢复":complete?"返回设置":advancedOpen?"收起选项":"更多选项";
                advanced.Visible=!applying;
                plan.SetBounds(pad,0,Math.Max(80,bx-pad-ScalePx(133)),foot);
                plan.Text=repair?"等待确认":complete?"已完成":paused?"退出游戏和舞台后继续":busy?(applying?"正在处理…":"正在检查…"):failed?"请根据提示重试":prepared?downloadSummary:"等待检查";
            }
            finally{page.ResumeLayout(false);footer.ResumeLayout(false);viewport.ResumeLayout(true);arranging=false;}
        }
    }
}
