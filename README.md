# LilithBridge

> To call up a demon, you must learn its name.

[![Version](https://img.shields.io/badge/Version-v0.5.4--beta%20%C2%B7%203f8c282c-79677f?style=flat-square)](RELEASE-NOTES.zh-CN.md)
[![Game Target](https://img.shields.io/badge/Game-Steam%20Mono%20%C2%B7%20Windows%20x64-6e7781?style=flat-square)](NORMAL-USE.zh-CN.md)
[![Voice](https://img.shields.io/badge/Voice-SenseVoice%20%2B%2048kHz%20Qwen3--TTS-5c786b?style=flat-square)](NORMAL-USE.zh-CN.md)
[![License](https://img.shields.io/badge/License-MIT-3fb950?style=flat-square)](LICENSE)

**让今天的对话、停顿与声音，真正成为明天相处的一部分。**

LilithBridge 是桌面伴侣游戏[《不/存在的莉莉丝》](https://store.steampowered.com/app/4643090/?l=schinese)的非官方开源 MOD。它把游戏里的莉莉丝、你选择的大语言模型、本机上的连续性记忆与语义检索，还有可选的离线双向语音接在一起。

隔了好几天，聊天窗口里早就看不到那段话了。再见面的时候，**先提起那件小事的，会是你，还是她？**

[**下载 Windows 一键安装器**](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/LilithBridge-Setup-0.5.4-beta-cn37-3f8c282c.exe)　·　[三步开始](QUICK-START.md)　·　[玩家指南](NORMAL-USE.zh-CN.md)　·　[架构入门](ARCHITECTURE.md)　·　[更新说明](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.4-beta)

---

## 装上之后，桌面上的她会变成什么样？

**她可以有点自己的脾气。** 你说了一大段，她偏偏挑了自己最在意的那一句往下聊。她会开玩笑，偶尔犯懒、偏心，碰上不乐意的事也可以拒绝。有时她只做一个小动作，陪你安静一会儿。

**她说到一半，你可以随时插话。** 按 `Enter` 开聊，文字跟着游戏里的气泡和动作出现。装好语音包，按 `F8` 就能开口说话，核对听写后发送，再听她用自己的声音回答。你中途打断她，聊天记录会停在她实际说到的地方。

**前几天的事，今天还能接着聊。** 周五你随口说想去旧书店。周六忙完了，你只说了句「总算能出门了」。她也许会问「那家书店还开着吗？」也许这会儿，她更想听你讲讲怎么忙到了这么晚。

**她也有自己的小房间。** 你忙别的时，她可以回去翻翻刚才的谈话，给以后的自己留张纸条，或者接着画昨天那张画。画好了，她可以拿来给你看，也可以先收着。说不定过两天，倒是你先忍不住问她画完没有。

**有些事得两个人才好玩。** 你在共同画桌上画一条街，她来添一盏灯。下次再打开画册，两个人各自动过的笔都还在。也可以一起坐上《差不多到了》的夜车，在《风的邮局》寄一封信。收下游戏信笺后，她还有机会回到寄信的那一刻，再试一次。你的投法不变，她换一阵风，信会飞到哪里？

[怎么开口说话](NORMAL-USE.zh-CN.md#chat)　·　[从哪里找到稿页、工作台和游戏](NORMAL-USE.zh-CN.md#play)　·　[输入框旁的「⋯」](docs/PLAYER-GUIDE.md)

---

## v0.5.4-beta · 后来，你又说了一句

假如她一直以为，你每周六去旧书店是因为那里的书便宜。隔了几天，聊起那家店，你又补了一句。

> 「其实，店里的猫一到四点就会在门口等我。」

过了很久，你告诉她，你要搬家了。

要是她还惦记着这件事，也许会问，**「那以后谁去喂它呀？」**

- **顺着当初的回答往后翻。** 找不到那段旧话时，你可以再补一两个细节。她有机会把它们和刚才的问题连起来找。她也能沿着自己写过的笔记回到当时的原话，看看后来发生了什么，再决定要不要改口。
- **刚想过的事，有机会赶上下一句。** 游戏还开着时，她在两次交谈之间写下或修订的想法，可能影响下一次回答。你随时可以开口，不必等她写完。
- **一件作品，接着做下去。** 晒印窗里还没定影的纸，可以拿一份副本试另一种摆法。她也能在工作台上改写《窗边的两小节》，和你轮流添几个音。支持合玩的页面可以「收下这一版」，下次再翻信笺。

[完整更新说明](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.4-beta)　·　[检索提速](RELEASE-NOTES.zh-CN.md#更快地找回旧话)　·　[缓存优化](RELEASE-NOTES.zh-CN.md#缓存与等待时间)　·　[怎样专门记下一句话](NORMAL-USE.zh-CN.md#memory)

---

## 她怎么记住一件事，又怎么改变看法？

我们很早就给 LilithBridge 定下一条原则，叫 **Anti-Galgame**。这里没有要刷满的好感度，也没有规定好的关系结局。我们更想知道，和一个有自己来处、趣味和脾气的文学角色相处久了，两个人会怎样改变彼此。

拿那家旧书店来说，「那里的书便宜」和「我每周都去看那只猫」可以同时是真的。她后来改变的，也许只是自己对那几个星期六的理解。

| 想弄清的事 | LilithBridge 怎样处理 |
| --- | --- |
| 当时到底说到了哪儿？ | [气泡与交付记录](ARCHITECTURE.md#一次对话)按实际显示的文字记账。符合条件的生成原稿另存。她可以回看没来得及说完的那句，也能核对当时显示到了哪一段。 |
| 她当初是怎么想的？ | [原话与理解分开保存](ARCHITECTURE.md#旧话与新的理解)。她可以回看一条判断的出处，给它补个条件、改口，或把两种解释都留下。这些变化不会改写原来的对话。 |
| 换个说法，还能找到那段经历吗？ | 除了按字词查找，还可用本机 BGE 做[双子空间语义检索](docs/TECHNICAL-NOTES.md#为什么旧话没出现)。具体经历和抽象线索分开检索，再挑出相互补充的片段。 |
| 找到一句旧话，还能再往下读吗？ | 她可以[按需翻前后文、问答和笔记](ARCHITECTURE.md#从一句原话往后翻)，也能暂时放下当年的回答，试着重新答一次。每次查阅都要核对来源、更正和权限。 |
| 她自己做过的东西呢？ | [稿件按版本留存](ARCHITECTURE.md#怎样接上具体的那一版)。她还可以保留自己写过、试过的小程序，下次换一组材料再用。 |

找回一段话，只是给了她一次想起它的机会。要不要提起、怎么回应，仍取决于此刻的对话、模型和你允许她使用的材料。

[**读一读 LilithBridge 的架构与设计取舍 →**](ARCHITECTURE.md)

---

## 3 步快速开始

适用于 **Windows x64 · Steam Mono 版**。旧 IL2CPP 游戏请继续使用 [v0.5.1-beta](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.1-beta)。[辨认版本与升级须知](UPGRADE-COMPATIBILITY.zh-CN.md)

1. **下载安装器。** 退出游戏和舞台，升级前备份实际使用的资料目录。下载 [Setup.exe](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/LilithBridge-Setup-0.5.4-beta-cn37-3f8c282c.exe)。首次加装语音时，把[两份语音分卷](NORMAL-USE.zh-CN.md#install)放在安装器旁，无需解压。
2. **核对游戏位置。** 点「一键安装」或「一键更新」。新装默认准备本地记忆检索，网络不便时可以先取消。升级默认沿用原服务、记忆目录和组件选择。已有语音包可以复用。
3. **回到桌面见她。** 从 Steam 启动游戏，进入桌面主场景，按 `Enter`，点输入框右侧「⋯ → 模型与资料」连接服务。回到输入框，就可以开聊了。

[安装与使用指南](NORMAL-USE.zh-CN.md)　·　[升级与回退](UPGRADE-COMPATIBILITY.zh-CN.md)　·　[国内镜像与离线资源](INSTALL-CHAIN.zh-CN.md)　·　[安装中断后怎样继续](NORMAL-USE.zh-CN.md#recovery)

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
