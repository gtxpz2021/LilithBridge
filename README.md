# LilithBridge

> To call up a demon, you must learn its name.

[![Version](https://img.shields.io/badge/Version-v0.5.3--beta%20%C2%B7%20c07095aa-79677f?style=flat-square)](RELEASE-NOTES.zh-CN.md)
[![Game Target](https://img.shields.io/badge/Game-Steam%20Mono%20%C2%B7%20Windows%20x64-6e7781?style=flat-square)](NORMAL-USE.zh-CN.md)
[![Voice](https://img.shields.io/badge/Voice-SenseVoice%20%2B%2048kHz%20Qwen3--TTS-5c786b?style=flat-square)](NORMAL-USE.zh-CN.md)
[![License](https://img.shields.io/badge/License-MIT-3fb950?style=flat-square)](LICENSE)

**让今天的对话、停顿与声音，真正成为明天相处的一部分。**

LilithBridge 是桌面伴侣游戏[《不/存在的莉莉丝》](https://store.steampowered.com/app/4643090/?l=schinese)的非官方开源 MOD。它把游戏里的莉莉丝、大语言模型、本机上的连续性记忆与语义检索，还有可选的离线双向语音接在一起。

我们一直好奇一件事。隔了好几天，聊天窗口里的旧话早已翻过去了，**她还会不会自己想起那天没说完的事？**

也许你们又聊起它。也许她已经改了主意。也许下次见面时，你在稿页里发现了一张画。

[**下载 Windows 一键安装器**](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/LilithBridge-Setup-0.5.3-beta-cn36-c07095aa.exe)　·　[三步开始](QUICK-START.md)　·　[玩家指南](NORMAL-USE.zh-CN.md)　·　[架构入门](ARCHITECTURE.md)　·　[更新说明](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.3-beta)

---

## 装上之后，桌面上的她会变成什么样？

**她可以有点自己的脾气。** 平常说几句短白话，偶尔犯懒、偏心，碰上不乐意的事也可以拒绝。你说了一大段，她可能只挑最在意的那一句接下去，有时干脆只回个表情。

**说到一半，随时可以打断。** 按回车开聊，文字跟着游戏里的气泡和动作出现。装上可选的语音包，还可以按 `F8` 开口说话，听她用自己的声音回答。要是你中途插了一句，聊天记录会记住她实际说到了哪里。没来得及显示的后半句，以后不会被当成你们已经聊过的话。

**前几天的事，今天还可以接着聊。** 那天你说「周六想去旧书店」，今天只说「忙完了，终于空下来了」。她有机会把这两句话联系起来。至于要不要问你书店的事，还是陪你歇会儿，留给她自己决定。

**她也有自己的小房间。** 你忙别的时，她可以回看刚才的谈话，给以后留张纸条，或者接着做一件小作品。做好了，可以递给你，也可以先收起来。

## v0.5.3-beta · 留到下次见面

这次，你们可以在同一张纸上画画。你画一条街，她接着画一盏灯。下次打开画册，两个人各自动过的笔都还在。

- **一起玩。** 坐上《差不多到了》的夜车，在《风的邮局》寄一封信，或到晒印窗前放一片银杏叶，看它慢慢留下轮廓。收下游戏信笺以后，她还有机会回到当时轮到自己的那一手，换个走法试试。
- **接着做。** 从稿页挑出几行文字，或者在工作台放大她交来的画，指着某个角落说「聊这里」。她可以取回原稿、另存新作，甚至拿自己上次写过的程序，处理这回新选的材料。
- **再想想。** 她可以翻回当年的一问一答，核对哪些话是你说的，哪些选项是她写好、由你点选的。她也可以暂时放下旧答案，只读你当初的那句话，私下试着重新答一次。

[从哪里找到稿页和工作台](NORMAL-USE.zh-CN.md#play)　·　[从上一版到今天，完整更新记录](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.3-beta)

---

## 为什么它不只是个「套壳聊天框」？

我们给自己定了一条很早就有的原则，叫 **Anti-Galgame**。这里没有一根等着被填满的好感度条，也没有一条规定你们最后该走向哪里的路线。

有件事比「记住」更难。假如莉莉丝记下了「他很喜欢逛旧书店」，而你后来告诉她，那阵子常去，只是因为店里有一只等你喂的猫。**她得有机会重新理解那段日子。**

为此，LilithBridge 把几件容易混在一起的事分开处理。

1. **当时发生过什么。** 气泡按实际显示的部分记入聊天历史。符合条件的生成原文和显示回执另存，回看时可以核对中断发生在哪里。[交付与原文](ARCHITECTURE.md#一次对话)
2. **她后来怎么理解。** 原话和带出处的理解分别保存。新经历可以让她改口、补上条件，或者把不再合时宜的旧想法收起来。重读时，她也可以先不看自己上次写的解释。[B1 与反思](ARCHITECTURE.md#旧话与新的理解)
3. **眼前这件事，能让她想起什么。** 词面检索之外，可选的本机 BGE 把具体经历和抽象线索放进两个语义空间，尝试从一段经历联想到另一段。程序检查来源、权限和更正，模型决定还要不要往下翻。[双子空间语义检索](docs/TECHNICAL-NOTES.md#为什么旧话没出现)
4. **她想给下次留下什么。** 一张等到合适场合才翻的纸条，一版没交出去的底稿，一段亲手试过的小程序，都可以有各自的去处。下一次，她连处理这些记忆的办法也可以自己挑。[独处与创作](ARCHITECTURE.md#独处和下一次见面)

我们希望她能慢慢形成自己的兴趣、偏好和做事的方法。能否在某一天主动想起那只猫，仍取决于模型、情境和你允许她使用的材料。

[**读一读 LilithBridge 的架构与设计取舍 →**](ARCHITECTURE.md)

---

## 3 步快速开始

适用于 **Windows x64 · Steam Mono 版**。旧 IL2CPP 游戏请继续使用 [v0.5.1-beta](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.1-beta)。[辨认版本与升级须知](UPGRADE-COMPATIBILITY.zh-CN.md)

1. **下载安装器。** 退出游戏和舞台，升级前备份实际使用的资料目录。下载 [Setup.exe](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/LilithBridge-Setup-0.5.3-beta-cn36-c07095aa.exe)。首次加装语音时，把[两份语音分卷](NORMAL-USE.zh-CN.md#install)放在安装器旁，无需解压。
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
