# LilithBridge

> To call up a demon, you must learn its name.

[![Version](https://img.shields.io/badge/Version-v0.5.4--beta%20%C2%B7%203f8c282c-79677f?style=flat-square)](RELEASE-NOTES.zh-CN.md)
[![Game Target](https://img.shields.io/badge/Game-Steam%20Mono%20%C2%B7%20Windows%20x64-6e7781?style=flat-square)](NORMAL-USE.zh-CN.md)
[![Voice](https://img.shields.io/badge/Voice-SenseVoice%20%2B%2048kHz%20Qwen3--TTS-5c786b?style=flat-square)](NORMAL-USE.zh-CN.md)
[![License](https://img.shields.io/badge/License-MIT-3fb950?style=flat-square)](LICENSE)

**有些话，要等你后来又说了一句，才知道当初是什么意思。**

LilithBridge 是桌面伴侣游戏[《不/存在的莉莉丝》](https://store.steampowered.com/app/4643090/?l=schinese)的非官方开源 MOD。它把游戏里的莉莉丝接到你选择的对话模型上。你们可以打字、说话、一起画画，也可以各忙各的，过几天再接着聊。

[**下载 Windows 一键安装器**](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/LilithBridge-Setup-0.5.4-beta-cn37-3f8c282c.exe)　·　[三步开始](QUICK-START.md)　·　[从旧版升级](UPGRADE-COMPATIBILITY.zh-CN.md)　·　[游戏内操作](docs/PLAYER-GUIDE.md)　·　[架构图](ARCHITECTURE.md)

适用于 **Steam Mono · Windows x64**。文字聊天需要对话服务。本机记忆检索和语音都可以晚些再装。使用云端服务前，请先看看[哪些资料可能发出去](NORMAL-USE.zh-CN.md#privacy)。

## v0.5.4-beta · 后来，你又说了一句

> 「你以前为什么每周六都往那家旧书店跑？」<br>
> 「因为那里的书便宜。」
>
> 隔了几天，你又说了一句。<br>
> 「其实，店里的猫一到四点就会在门口等我。」

假如那天她写下了「他喜欢淘旧书」，这句话要不要改？

这次我们把功夫花在了第二段话上。她有机会从当年的问答往后翻，找到你补充的细节，也能沿着自己那条笔记，回去读读当初为什么会这样想。她可以改口，保留两种猜测，或者先不下结论。

也许下次路过书店，她只问了一句，**「现在谁去喂它？」**

这是一个设想。能找回哪些往事，取决于留下的记录、资料许可和当时的线索。她愿不愿意问，留给她。

[这次具体改了什么 →](RELEASE-NOTES.zh-CN.md)　·　[一句话怎样连到另一段往事 →](ARCHITECTURE.md#从一句原话往后翻)

## 从输入框开始

| 今天想做什么 | 可以从这里试起 |
| --- | --- |
| 说两句，或者听她说 | 在桌面主场景按 **Enter**。装好本机语音后按 **F8** 听写。她说到一半，你也能插话。没显示出来的后半句会和已经聊过的话分开。 |
| 翻出上次那一稿 | **⋯ → 历史记录与稿页 → 稿页**。选几行点「聊选段」。有记录时，她也可以回看写下这一版时的谈话。 |
| 指给她看画里的猫 | **⋯ → 工作台 · 看结果**。放大图片，点一下那个角落，选「聊这里」。你们也可以在共同画桌上轮流添笔。 |
| 把一件事留给以后 | 支持合玩的互动页可以「收下这一版」，以后再翻信笺。她也可以把一张纸条先放下，把一份底稿留给自己。 |
| 确定地记下一句话 | 单独输入一行 `记住：猫的名字叫豆包。`，看程序状态栏。日常聊天按设置归档，单独保存、修订或收起记录有[专门写法](NORMAL-USE.zh-CN.md#memory)。 |

在房间里，她可以试晒一张还没定影的纸，也可以拿《窗边的两小节》改出一份能一起接着写的曲谱。这些活动需要相应的房间、工作台、舞台和模型工具能力。平常一句问候也可以只换来一个小动作，或者一会儿安静。

## 我们想做一个怎样的角色

我们想知道，和一个文学角色相处久了，两个人能怎样改变彼此。莉莉丝有她的来处、趣味和偏心。你可以认真参与她手上的事，也可以说今天没心情。这里没有要刷满的好感度，也没有规定好的关系结局。这是我们说的 **Anti-Galgame**。

为此，程序给几件事留了各自的位置。

- [**当时发生了什么**](ARCHITECTURE.md#一次对话)　谁写下选项，谁点了它，气泡说到哪里，作品有没有送到，分别看实际记录。
- [**她后来怎样理解**](ARCHITECTURE.md#旧话与新的理解)　原话和她带着出处写下的想法分开。后来有了新经历，她可以修订自己的解释。
- [**眼前这句话牵起什么**](docs/TECHNICAL-NOTES.md#为什么旧话没出现)　词面线索和可选的本机语义检索帮她找候选。接着翻哪一页、要不要提起，都还有选择。
- [**空闲时还想做什么**](ARCHITECTURE.md#独处和下一次见面)　她可以接着想一个问题，改一份稿子，或者拿自己写的小程序换一组材料再试。私下做完的东西也可以先收着。

[**读一读架构与设计取舍 →**](ARCHITECTURE.md)

---

## 3 步快速开始

适用于 **Windows x64 · Steam Mono 版**。旧 IL2CPP 游戏请继续使用 [v0.5.1-beta](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.1-beta)。[辨认版本与升级须知](UPGRADE-COMPATIBILITY.zh-CN.md)

1. **下载安装器。** 退出游戏和舞台，升级前备份实际使用的资料目录。下载 [Setup.exe](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/LilithBridge-Setup-0.5.4-beta-cn37-3f8c282c.exe)。首次加装语音时，把[两份语音分卷](NORMAL-USE.zh-CN.md#install)放在安装器旁，无需解压。
2. **核对游戏位置。** 点「一键安装」或「一键更新」。新装默认准备本地记忆检索，网络不便时可以先取消。升级默认沿用原服务、记忆目录和组件选择。
3. **回到桌面见她。** 从 Steam 启动游戏，进入桌面主场景，按 `Enter`，点输入框右侧「⋯ → 模型与资料」连接服务。回到输入框，就可以开聊了。

[安装与使用指南](NORMAL-USE.zh-CN.md)　·　[国内镜像与离线资源](INSTALL-CHAIN.zh-CN.md)　·　[安装中断后怎样继续](NORMAL-USE.zh-CN.md#recovery)

<details>
<summary><strong>支持的模型与本地扩展</strong></summary>

**选对话模型、装本地检索、装语音包是三个独立的选择。** 只用文字聊天时，先连好对话服务就可以了。

| 组件 | 作用 | 怎样启用 |
| --- | --- | --- |
| DeepSeek 或兼容接口 | 云端对话与后台任务 | 在「对话模型」核对提供方，到「密钥与隐私」填写所选服务的 Key。自定义地址可在安装器里配置 |
| OpenAI API 或 ChatGPT 登录 | 按所选方式连接云端 | 在「模型与资料」选择 OpenAI，按所用方式填写 API Key，或在「认证账户」使用 `Continue with ChatGPT` |
| 本机 Qwen3.5 9B（试用） | 本机生成对话，已开启的后台任务也使用同一模型 | 发行包没有附带该模型。菜单显示「未安装」时，点选会保留原服务，不会自动下载 |
| 本地记忆检索（BGE） | 按意思查找往事，补充词面检索 | 安装器可选。没有这个组件也能聊天 |
| 本地听写与播报 | SenseVoice 转写语音，Qwen3-TTS 与 FlashSR 合成 48 kHz 语音 | 首次安装使用两份通用语音分卷，详见[语音说明](NORMAL-USE.zh-CN.md#chat) |

</details>

## 资料、费用与许可

对话记录、笔记和作品保存在本机。**使用云端提供方时，获准的片段可能随请求发送**，包括旧对话、作品资料和按需截图。听写音频在本机处理，确认发送的文字按对话设置处理。对话、后台反思、创作和主动行为都可能消耗额度。长时间挂机前建议在「后台与费用」和「对话过程」查看当前设置。

早期模板第一次迁移时可能开启看屏和重访想法，原来关闭过这些功能的玩家请核对[旧模板迁移说明](NORMAL-USE.zh-CN.md#settings)。排障时请勿分享密钥、登录凭据或整个资料目录。

项目自有代码采用 [MIT 许可](LICENSE)。游戏、第一作语料、模型权重与第三方组件各有自己的权利和使用条件。分发前请查看[许可状态及待核实事项](LICENSE-STATUS.md)与[第三方声明](THIRD-PARTY-NOTICES.md)。

## 文档与源码导航

[游戏内操作速查](docs/PLAYER-GUIDE.md) · [架构图](ARCHITECTURE.md#一次对话) · [源码导航](ARCHITECTURE.md#源码导航) · [技术附录](docs/TECHNICAL-NOTES.md) · [依赖说明](DEPENDENCIES.md) · [本地构建](BUILD.md)

[插件](src/LilithBridge/) · [舞台](src/LilithStageHost/) · [安装器](tools/installer-source/) · [AI 助手指南](AGENTS.md) · [反馈与脱敏](FEEDBACK.zh-CN.md) · [GitHub Issues](https://github.com/gtxpz2021/LilithBridge/issues)
