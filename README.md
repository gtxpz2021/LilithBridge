# LilithBridge

> To call up a demon, you must learn its name.

[![Version](https://img.shields.io/badge/Version-v0.5.3--beta%20%C2%B7%20c07095aa-79677f?style=flat-square)](RELEASE-NOTES.zh-CN.md)
[![Game Target](https://img.shields.io/badge/Game-Steam%20Mono%20%C2%B7%20Windows%20x64-6e7781?style=flat-square)](NORMAL-USE.zh-CN.md)
[![Voice](https://img.shields.io/badge/Voice-SenseVoice%20%2B%2048kHz%20Qwen3--TTS-5c786b?style=flat-square)](NORMAL-USE.zh-CN.md)
[![License](https://img.shields.io/badge/License-MIT-3fb950?style=flat-square)](LICENSE)

**让今天的对话、停顿与声音，真正成为明天相处的一部分。**

LilithBridge 是桌面伴侣游戏[《不/存在的莉莉丝》](https://store.steampowered.com/app/4643090/?l=schinese)的非官方开源 MOD。它把游戏里的莉莉丝、你选择的对话模型和保存在本机的经历接在一起。除了聊天和语音，你们还可以一起画画、玩一局游戏，或把没做完的东西留到下一次。

[**下载一键安装器**](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/LilithBridge-Setup-0.5.3-beta-cn36-c07095aa.exe)　·　[三步开始](QUICK-START.md)　·　[玩家指南](NORMAL-USE.zh-CN.md)　·　[架构入门](ARCHITECTURE.md)　·　[问题反馈](FEEDBACK.zh-CN.md)

## v0.5.3-beta · 留到下次见面

这次，你们可以在同一张纸上画画。你画一条街，她接着画一盏灯。下次打开画册，两个人各自动过的笔都还在。

| 你想做的事 | 可以从这里开始 |
| --- | --- |
| 接着读她留下的稿子 | 在输入框右侧点「⋯ → 历史记录与稿页 → 稿页」。按题名找回来，可以聊整篇，也可以只选几行 |
| 说说画里那盏灯 | 打开「⋯ → 工作台 · 看结果」，放大她交来的图片，点中那盏灯，再选「聊这里」 |
| 一起消磨一点时间 | 试试共同画桌、晒印窗、《风的邮局》或《差不多到了》。收下一张游戏信笺，给她以后重试那一手的机会 |
| 看看她会不会改口 | 聊到旧事时，她可以回看当年的一问一答，暂时放下以前的解释，试着重新回答。也可以把试过的程序用在新选的材料上 |

她能否接住这些机会，取决于当时的对话、工具、模型和你允许使用的资料。[完整更新介绍](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.3-beta) · [稿页、工作台与游戏](NORMAL-USE.zh-CN.md#play)

## 第一次安装或从旧版升级

本版适用于 **Windows x64 · Steam Mono 游戏**。如果仍在旧 IL2CPP 版，请使用 [v0.5.1-beta](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.1-beta)。[如何辨认游戏版本](UPGRADE-COMPATIBILITY.zh-CN.md)

1. **退出游戏和舞台**。升级前备份实际使用的资料目录。下载 [Setup.exe](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/LilithBridge-Setup-0.5.3-beta-cn36-c07095aa.exe)，核对游戏位置后点「一键安装」或「一键更新」。可以稍后再填 Key。
2. **选择需要的组件**。新装默认准备本地检索，首次需要补齐资源。网络不便时可先取消，日后再装。已有玩家默认沿用原服务与组件选择，语音包无需重下。[语音分卷与离线安装](NORMAL-USE.zh-CN.md#install)
3. **从 Steam 启动游戏**。回到桌面主场景按 `Enter`，点输入框右侧「⋯ → 模型与资料」连接服务。文字可以直接发，启用语音后还可按 `F8` 听写，检查转写内容再发。

安装器优先复用已校验资源，支持国内镜像、官方源回退与断点续传。遇到问题请先看[安装中断后怎样继续](NORMAL-USE.zh-CN.md#recovery)。回退插件不会把个人资料恢复到升级前。

## 本机能做什么

**选对话模型、装本地检索、装语音包是三个独立的选择。** 只用文字聊天时，先连好对话服务就可以了。

| 组件 | 作用 | 怎样启用 |
| --- | --- | --- |
| DeepSeek 或兼容接口 | 云端对话与后台任务 | 在「对话模型」核对提供方，到「密钥与隐私」填写所选服务的 Key。自定义地址可在安装器里配置 |
| OpenAI API 或 ChatGPT 登录 | 按所选方式连接云端 | 在「模型与资料」选择 OpenAI，按所用方式填写 API Key，或在「认证账户」使用 `Continue with ChatGPT` |
| 本机 Qwen3.5 9B（试用） | 本机生成对话，已开启的后台任务也使用同一模型 | 发行包没有附带该模型。菜单显示「未安装」时，点选会保留原服务，不会自动下载 |
| 本地记忆检索（BGE） | 按意思查找往事，补充词面检索 | 安装器可选。没有这个组件也能聊天 |
| 本地听写与播报 | SenseVoice 转写语音，Qwen3-TTS 与 FlashSR 合成播报 | 首次安装使用两份通用语音分卷，详见[语音说明](NORMAL-USE.zh-CN.md#chat) |

## 一段话怎样留下来

- **她说到哪里**　可以打断一段没说完的话。聊天记录按实际显示的部分记，符合条件的生成原文单独保存，供以后核对差别。
- **后来怎样理解**　她可以回看、补充或修订笔记。旧话离开聊天窗口后，还可以从当时的经历重新找起。
- **以后还要不要提**　她可以给自己留个问题，等碰到相关场合再翻，也可以选择不翻。没有固定的好感度条来替她决定下一句。

[架构入门](ARCHITECTURE.md)用一张旧书店招牌串起这些过程。[技术附录](docs/TECHNICAL-NOTES.md)列出文件位置、源码入口和可以自己运行的验证。

## 资料、费用与许可

对话记录、笔记和作品保存在本机。**使用云端提供方时，获准的片段可能随请求发送**，包括旧对话、作品资料和按需截图。听写音频在本机处理，确认发送的文字按对话设置处理。对话、后台反思、创作和主动行为都可能消耗额度。长时间挂机前建议在「后台与费用」和「对话过程」查看当前设置。

早期模板第一次迁移时可能开启看屏和重访想法，原来关闭过这些功能的玩家请核对[旧模板迁移说明](NORMAL-USE.zh-CN.md#settings)。排障时请勿分享密钥、登录凭据或整个资料目录。

项目自有代码采用 [MIT 许可](LICENSE)。游戏、第一作语料、模型权重与第三方组件各有自己的权利和使用条件。分发前请查看[许可状态及待核实事项](LICENSE-STATUS.md)与[第三方声明](THIRD-PARTY-NOTICES.md)。

## 继续阅读

| 目的 | 入口 |
| --- | --- |
| 安装或排障 | [快速开始](QUICK-START.md) · [玩家指南](NORMAL-USE.zh-CN.md) · [网络与下载](INSTALL-CHAIN.zh-CN.md) · [升级与回退](UPGRADE-COMPATIBILITY.zh-CN.md) |
| 理解系统 | [架构图](ARCHITECTURE.md#一次对话) · [源码导航](ARCHITECTURE.md#源码导航) · [依赖说明](DEPENDENCIES.md) · [技术附录](docs/TECHNICAL-NOTES.md) |
| 参与开发 | [本地构建](BUILD.md) · [插件](src/LilithBridge/) · [舞台](src/LilithStageHost/) · [安装器](tools/installer-source/) · [AI 助手指南](AGENTS.md) |
| 核对版本或报告问题 | [发行记录](https://github.com/gtxpz2021/LilithBridge/releases) · [构建校验](CANDIDATE-VALIDATION.md) · [反馈与脱敏](FEEDBACK.zh-CN.md) · [Issues](https://github.com/gtxpz2021/LilithBridge/issues) |
