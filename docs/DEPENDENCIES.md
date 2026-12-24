# 依赖与本地召回

正常安装使用一体化向导，不需要手动运行环境脚本或填写 Python、worker、模型路径。[安装与正常使用](../NORMAL-USE.zh-CN.md)与[向导说明](INSTALLER-WIZARD.md)解释当前状态和下一步。

## 游戏与加载环境

游戏由用户通过合法渠道取得。**`v0.5.3-beta` 面向 Steam 更新后的 Mono 游戏**（Unity 2021.3.45f2；`Lilith_Data\Managed`、`MonoBleedingEdge`，无 `GameAssembly.dll`），加载器使用随安装包内置的 **BepInEx 5.4.23.6 + Doorstop 4.6.0**，配 4 个 Unity BCL 覆盖 DLL（`BepInEx\unstripped_corlib`）、`BepInEx\config\BepInEx.cfg`、公共化 patcher（`BepInEx\patchers\LilithBridge.MonoPublicizer.dll`）、插件与 9 个 System.Text.Json / BCL 依赖 DLL。不再需要 `BepInEx\interop\`、`unity-libs\`、`cache\` 或 `dotnet\`，也不再等待游戏首次启动生成 interop。旧 IL2CPP 游戏（有 `GameAssembly.dll`）继续使用 `v0.5.1-beta`，本版安装器会识别并停止。

**旧安装迁移**：v0.5.1 及更早的旧安装器在 Mono 游戏上无法自更新，请手动下载新版 Setup。安装器会把旧 BepInEx 6 be.769 core、`interop`、`unity-libs`、`cache`、`dotnet\`、根加载器文件、旧 `BepInEx.cfg` 与旧插件移入 `<GameDir>\.LilithBridge-installer\loader-migrations\<id>\before\`；保留其他 `plugins` / `patchers` / `config`、标记与数据根；未知加载器 core 文件会让安装器停止。**第三方 IL2CPP mod 通常无法在 Mono / BepInEx 5 下加载**，升级前请备份、停用或更新。

**Mono 加载器来源与许可**：BepInEx 5.4.23.6（MIT，含精确源码与 `BepInEx.Harmony` 子模块）、Doorstop 4.6.0（LGPL-2.1，对应源码随附）、HarmonyX 2.9.0 / MonoMod 22.1.29.1 / Mono.Cecil 0.10.4 与 9 个 .NET companion DLL（MIT）的许可文本和来源映射已补齐，见 [MonoLoader/README.md](../THIRD-PARTY-SOURCES/MonoLoader/README.md)。**尚未闭合的是 `BepInEx\unstripped_corlib` 的 4 个 BCL 覆盖 DLL**：`System.dll` / `System.Core.dll` 取自 Unity 2022.3.14f1 的另一款游戏 BCL，`System.Net.Http.dll` / `Mono.Security.dll` 取自 Unity 2021.3.45 官方 corlibs；编译引用使用 `corlibs-2021.3.45`。该布局已在迁移后的真实游戏上验证可用，但**跨版本 BCL 的 provenance 与再分发许可尚未完成法务审阅，本版不声称已获再分发授权**。另见 [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md) 与 [LICENSE-STATUS.md](../LICENSE-STATUS.md)。

## 对话服务与本机组件

默认提供方为 DeepSeek。可在游戏里连接 OpenAI API 或登录 ChatGPT。使用自定义兼容服务需要 HTTPS 地址、模型 ID 和对应服务的 Key。云端对话和后台请求可能使用额度。[选择和切换提供方](../NORMAL-USE.zh-CN.md#models)

- **本机对话试用**　提供方菜单保留 Qwen3.5 9B 入口。本版未附带推理程序或模型包，缺件时点选不会下载或切换服务。启用后对话与后台任务使用同一本机模型，联网查证关闭，失败不会自动切到云端。
- **本地听写与播报**　SenseVoice 和 Qwen3-TTS 使用可选语音包。语音和检索都可以单独使用。[语音说明](../NORMAL-USE.zh-CN.md#chat)
- **独立舞台**　安装器部署 `stage-runtime`，包括 `LilithStageHost.exe` 和 WebView2 组件。只替换插件可能使游戏和舞台版本不匹配。[运行位置和诊断](TECHNICAL-NOTES.md)

## 可选本地召回

勾选本地召回后，向导准备官方 NuGet Python 3.12.10、普通隔离 venv、34 个固定 CPU wheel 与 BGE-small-zh-v1.5 固定 revision 的 11 个文件。模型负责按意思找旧经历，不生成聊天回复。选中的历史片段可能随请求发给当前对话服务。

Python 包来自 [CPython 官方 NuGet 发行](https://www.nuget.org/packages/python/3.12.10)，模型来自 [BAAI 固定 revision](https://huggingface.co/BAAI/bge-small-zh-v1.5/tree/7999e1d3359715c523056ef9478215996d62a620)。这是已验证基线，不代表最新 Python 安全补丁推荐。安装位置采用本机产品专用短目录，避免要求修改 Windows 路径长度策略。不会注册 Python 或改 PATH。

## 离线包

从「更多选项」选择离线资源目录。Python nupkg 放在根目录，wheel 放在 `wheelhouse/`，模型按缓存文件名放在 `model/`。无需旧版 IL2CPP 加载器 ZIP。[下载清单、国内镜像与断点恢复](../INSTALL-CHAIN.zh-CN.md)Mono 加载链已随 Setup 内嵌，不需要额外下载 BepInEx 5。默认联网安装无需用户整理这些目录。已配置且健康的组件会复用。

## 工具与系统要求

向导使用 Windows .NET Framework 4.8，随附 Mono.Cecil 的许可见第三方说明。CPU 环境可能依赖系统已有的 VC 运行库；全新 Windows 的缺失情形尚未验收，失败时不自动改管理员或安全设置。

根目录 Optional-Recall.ps1 和 optional-recall/runtime_setup.py 保留作高级离线排障入口，不是正常安装的必经步骤。生产 worker 在 optional/semantic-worker/，probe-fixture 只用于环境测试，绝不能配置成游戏 worker。
