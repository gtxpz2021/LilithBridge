# LilithBridge v0.5.3-beta · 2026-12-24

[**下载 Windows 一键安装器**](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/LilithBridge-Setup-0.5.3-beta-cn36-c07095aa.exe)　·　[三步开始](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.3-beta/QUICK-START.md)　·　[从旧版升级](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.3-beta/UPGRADE-COMPATIBILITY.zh-CN.md)

适用于 Steam《不/存在的莉莉丝》**Windows x64 · Mono**。从 [v0.5.2-beta](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.2-beta) 升级，先退出游戏和舞台，运行上面的安装器，核对目录后点「一键更新」。原有服务、记忆目录和语音包可以接着用。

---

## 留到下次见面

假如你们画了一条街，画到一半，你得走了。

下次打开画册，你画的街和她添的路灯还在。你可以接着画，也可以先问她，那块空地打算留给谁。

从上一版到今天，我们想让一次相处能留下更多东西。一幅可以接着画的画，一句后来想改口的话，甚至一种她自己试出来、下次还用得上的办法。

### 两个人都能动手

- **共同画桌与晒印窗**　你们可以轮流添笔，画册分开保存两人的图层。也可以在窗边放一枚钥匙或一片银杏叶，让光慢慢把轮廓留在纸上。
- **一起玩一局**　在《潮汐接力》里轮流开船，在《雾港失物局》里互相出谜。还有《星期八运动会》的影子跳远、《风的邮局》的半程投递，以及一趟可能坐错站的夜车《差不多到了》。
- **重试当时的那一手**　《风的邮局》结束后点「收信」，或在《云上拔河》里点「收下」。以后翻到信笺，她能从当时轮到自己的那一刻再试一次。同一封信，你的投法不变，她换一阵风，信会飞到哪里？

### 她递来的东西，去哪里找

| 想做的事 | 从输入框右侧「⋯」进入 |
| --- | --- |
| 接着读她留下的文字 | **历史记录与稿页 → 稿页**　按题名查找，点「聊这篇」，也可以只选几行点「聊选段」。互动稿还可以「打开作品」。 |
| 指给她看画里的一处细节 | **工作台 · 看结果**　放大图片，点一下你在意的地方，再点「聊这里」。旁边的「文件夹」可以找到原件。 |

如果输入框里出现「⋯ 里有新稿页」，说明有新东西等你翻。她还可以把送给你的画铺成地图，和你轮流在画里捉迷藏。

### 当那句话已经滚出了聊天窗口

**那句话是谁写的？**　回看有记录的对话时，她可以分清你点选了她写的选项，还是收起选项后自己另写了一句。回答被打断时，她也能核对当时显示到了哪里。

**如果今天再答一次呢？**　她可以只拿当年那一句话，暂时放下旧回复、聊天记录和检索材料，私下试写一个新回答，再与当年的答法对照。试写时也可以暂时不附角色设定。这一步按需发生，可能额外调用一次模型。

她还可以给以后的自己留个问题，回头核对当时收到了哪些提示和材料，或是先放下旧笔记里的解释，重新读你的原话。

独处时做好的东西可以先另存，等以后再拿出来。她写过的小程序也可以再用。比如，她可以拿上次写的比对程序，读一读这次新选的两段话。沿用的是做法，每次读哪些内容都要重新选择。

这些事取决于当下的情境、模型和你开启的功能。她有时会接着做，有时只回一个表情，也可以安静地把事情留在那里。

### 日常相处的小改动

改进了回车键的判断，减少中文输入法确认候选词、长按回车和切换窗口时的误发送。DeepSeek 和当前兼容服务的 Key 也可以在「模型与资料 → 密钥与隐私」里直接保存或清除。

日常对话结束后，辅助记忆请求会少一些。同一份草稿反复延期、独处任务没有进展、开场没有成功时，程序会限制连续重试。对话、反思、制作和部分后台活动仍可能消耗模型额度，长时间挂机请留意所用服务的用量。

### 安装也轻了一些

- 首屏只保留常用选择，下载量和所需空间放在主按钮旁。首次安装可以先不填 Key，进游戏再打开「模型与资料」。允许发送第一作资料片段需要单独勾选，升级沿用原许可。
- 优先复用本地文件与校验过的缓存。补齐检索组件时，部分依赖使用清华、上海交大镜像，模型文件优先尝试 ModelScope。遇到网络故障会切换来源，支持续传的下载可以接着下，文件仍逐项核对大小和 SHA-256。
- 去掉 Mono 游戏用不到的旧加载器归档，一键安装器约 **29 MB**。首次启用本地检索还需准备额外资源，弱网环境可展开「更多选项」指定[离线资源目录](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.3-beta/INSTALL-CHAIN.zh-CN.md)。

**安装遇到问题时**　游戏或舞台还开着，退出后可以继续。离线缺件时会列出缺少的数量和文件名，空间不足时会指出具体磁盘。暂时不装检索或语音，也能先安装主体。若其他程序改了配置，向导会保留新设置，等你重新核对。

> **关于「本机 · Qwen3.5 9B（试用）」**
>
> 「模型与资料 → 对话模型 → 提供方」里能看到这个试用入口。本次发行未附带本机对话模型包。显示「未安装」时，点选会保留当前服务，也不会自动下载。它和安装器里的本地记忆检索、语音包相互独立。

<details>
<summary><strong>语音包、兼容性与回退</strong></summary>

首次加装本地语音，把 [分卷 001](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.001) 和 [分卷 002](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.002) 放在安装器旁，无需解压。已装用户无需重下。[语音包校验值](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/VOICEPACK-SHA256SUMS.txt)

- **旧 IL2CPP 游戏**请继续用 [v0.5.1-beta](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.1-beta)。游戏已更新到 Mono 的玩家可直接运行本版 Setup。请先停用不兼容的第三方模组。
- 从上版安装器检查更新并切换到新窗口时，请再核对检索与语音选项。旧窗口没有传递的作品资料选项需重新选择，未保存的密钥不会传递。
- 升级前建议备份实际使用的资料目录。**回退插件不会回滚记忆和配置**。旧版可能丢失新草稿、反思或作品信息时，安装器会阻止降级。
- 双人活动需要开启主动行为和房间舞台，部分互动还需要模型能看图。查阅、制作和展示也受模型工具能力及资料许可影响。[安装与使用指南](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.3-beta/NORMAL-USE.zh-CN.md)

</details>

<details>
<summary><strong>其他下载与版本信息</strong></summary>

| 文件 | 用途 |
| --- | --- |
| [Setup.exe](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/LilithBridge-Setup-0.5.3-beta-cn36-c07095aa.exe) | 新装和升级都用它 |
| [更新 ZIP](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/LilithBridge-installer-0.5.3-beta-cn36-c07095aa.zip) | 供安装器检查更新和交接使用 |
| [源码与构建说明](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/LilithBridge-source-0.5.3-beta-cn36-c07095aa.zip) | 开发及二次构建，未附游戏本体 |
| [SHA256SUMS.txt](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/SHA256SUMS.txt) | 核对下载文件 |
| [许可与对应源码](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/LilithBridge-Licenses-0.5.3-beta.zip) | [第三方组件与待核实项](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.3-beta/LICENSE-STATUS.md) |
| [AGENTS.md](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/AGENTS.md) | 给协助排查和开发的 AI 助手 |

插件 `c07095aa` · 舞台 `0fc6d76c` · 安装器 `0.1.5.36` · BepInEx `5.4.23.6`

[完整代码变更](https://github.com/gtxpz2021/LilithBridge/compare/v0.5.2-beta...v0.5.3-beta)　·　[问题反馈与隐私提醒](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.3-beta/FEEDBACK.zh-CN.md)

</details>

---

[上一版的 Mono 迁移说明与校验记录](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.2-beta/RELEASE-NOTES.zh-CN.md)
