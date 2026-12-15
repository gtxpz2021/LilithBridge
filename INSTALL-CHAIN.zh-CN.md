# 安装与首次使用网络清点（v0.5.2-beta / Mono）

默认按中国用户无代理网络考虑，不要求代理；以下为源码/包静态事实与少量迁移实机记录，非本候选国内可达测试。

| 阶段 | 当前实际来源与复用 | 国内优先/内置措施 | 校验与未验 |
|---|---|---|---|
| 安装入口/自有插件/Mono 加载链/Mono.Cecil/向导脚本/语料 | 单 EXE 内嵌，自动释放到自有缓存；旧包 `offline-cache` 与第一作语料复用 | 已内置；无需 GitHub 获取初始产品 | payload 固定 SHA（产品 `5703512a…`、36 个 Mono 载荷 pin、227 条旧 IL2CPP pin）；逐文件核合；未运行最终 Setup |
| Python 3.12.10，14,515,433 B | 固定 NuGet URL，已内置 | 正常流程不需 NuGet 下载；缓存校验复用 | 原 size/SHA；随包 LICENSE 保留 |
| **Mono 加载链**：BepInEx 5.4.23.6 core（18）+ Doorstop 4.6.0 根文件（3）+ `BepInEx.cfg` + `BepInEx\unstripped_corlib` 4 个 BCL 覆盖 DLL + `LilithBridge.MonoPublicizer.dll` + 9 个 companion DLL，共 36 文件 | **随 `setup/payload/mono/**` 内嵌**（`loader-files-mono5.json` 36 条 pin）；不向在线 BepInEx 6 be.769 下载 | 全部随包；`install-manifest.mono.catalog_sha256` 绑定 | 36 条逐文件 SHA/size；真实旧机迁移原型加载验证（`3e71a93d…`，见 `tests/hotfix6_20261216/release/REPORT.md`）；最终包未实机复跑；**BCL 覆盖层 provenance/再分发许可待审阅** |
| 旧 IL2CPP 加载器（BepInEx 6 be.769+32fb12f，34,325,441 B 与原归档） | 旧包 `offline-cache` 原样保留；`release-profile.assets.loader` 仍引用旧 be.769 供旧流程/参考；**Mono 流程不使用** | 不更换/不下载；旧安装由新安装器备份到 `loader-migrations\<id>\before\` | 旧 pin 保留在 `old_il2cpp`（227 条）；旧 IL2CPP 游戏继续用 `v0.5.1-beta` |
| CoreCLR/.NET6 加载器运行文件、Interop/Cpp2IL/Harmony 等 | 旧 BepInEx 6 归档内文件；仅旧 IL2CPP 流程使用 | 随旧 loader 带入，不另访 NuGet | Mono 流程不再使用/不再安装；迁移时移入备份 |
| 34 个 CPU wheel，共 712,733,417 B | 33 个来自 files.pythonhosted.org；torch 来自 download-r2.pytorch.org | 25 个 ≤1MiB 合计 5,776,607 B 内置；其余 PyPI 文件先清华，torch 先 SJTU | 精确文件逐项 size/SHA；手动损坏目录不能压过有效文件 |
| pip/ensurepip | Python 归档自带 pip 25.0.1；依赖安装 no-index/no-deps/require-hashes | 无额外 pip 联网解析 | Python 标准 venv 路径；未执行 |
| BGE 11 项，共 96,405,966 B | 固定 HF 7999e1d…，ModelScope 8399f11… 内容相同 | 10 小文件 578,318 B 内置；95,827,648 B 权重先 ModelScope，失败 HF | 精确 size/SHA；worker local_files_only、trust_remote_code=false |
| Unity 基础库：旧 IL2CPP 首次生成 | 旧 BepInEx 6 默认 `unity.bepinex.dev/libraries/{VERSION}.zip`；同名本地 ZIP 优先 | **Mono 不再需要**（不生成 interop/不使用 unity-libs）；旧 IL2CPP 参考保留 | Mono 游戏不再走该路径；旧 IL2CPP 参考未闭合 |
| 系统 .NET Framework 4.8 | OS 现有前提，不自动下载 | **未闭合**：缺失时当前 EXE 不能先自救安装 Framework | 编译目标 4.8；新旧 Windows 覆盖未验；不等同 Mono 运行时 |
| 系统 VC++/UCRT | Python 自带 vcruntime140/140_1；其他原生依赖可依赖 OS | **未闭合**：不引入未锁定 vc_redist/静默提权；Microsoft 官方可另行提供 | 仅读包目录；不声称干净系统 torch 必可加载；未执行 native import |
| 项目更新（可选） | api.github.com 与 GitHub release 资产 | 初装用内嵌；未部署国内更新站，保留官方 | 50MiB/metadata digest/固定仓库校验；**旧安装器在 Mono 游戏上无法自更新，需手动下载** |
| DeepSeek 生成/后台 | api.deepseek.com；已有自定义 endpoint 由本人选择 | 国内官方原服务，不改用户现有 provider 或许可 | 属真实服务/账户调用，不能镜像缓存；真实迁移冒烟曾调用 1 次 DeepSeek |
| ChatGPT 登录/目录/生成；OpenAI API | auth.openai.com discovery/token/JWKS、api.openai.com/v1/models 与 responses；chatgpt.com usage | 保持官方认证，不转交镜像/代理，不保证中国直连 | 本人授权、账户/地区/额度/模型权限仍必要；**Mono 版本未优先/未完整验证 ChatGPT 分支** |
| Steam/游戏内容 | 用户已取得的官方游戏与 Steam 自身更新 | 安装器不下载或代替游戏本体，不改 Steam 入口 | 不纳游戏素材/生成 interop；不修改真实游戏文件（仅加载器/插件目录） |
| 开发/维护旧 CLI | runtime_setup.py 的 download 动作仍官方 URL，Optional-Recall 等非普通 EXE 向导入口 | 普通向导先由 .NET 下载器镜像获取，再调用离线 install；不推荐用户绕向导拼命令 | 未改为另一套下载器；不把源码维护脚本当默认用户安装链 |

## Mono 加载链适配、来源与许可

`v0.5.2-beta` 面向 Steam 更新后的 **Unity 2021.3.45f2 Mono** 游戏。加载器不再是 BepInEx 6 IL2CPP，而是随包内置的 **BepInEx 5.4.23.6 + Doorstop 4.6.0**，配 `BepInEx\unstripped_corlib` 的 4 个 BCL 覆盖 DLL、`BepInEx.cfg [Preloader.Entrypoint] Type = MonoBehaviour`、`BepInEx\patchers\LilithBridge.MonoPublicizer.dll`（只公开方法/类型，`fields=0`）、插件与 9 个依赖 DLL。旧 IL2CPP 加载器、interop、unity-libs、cache、dotnet 在迁移时移入 `loader-migrations\<id>\before\`，不再被 Mono 流程使用。

- **来源与 pin**：36 条 Mono 文件 pin、227 条旧 IL2CPP loader pin 与旧根辅助/stale 路径记录在 `tools/setup/loader-files-mono5.json`；`install-manifest.json` 的 `mono.catalog_sha256` 绑定该文件。
- **BCL 覆盖层（必须披露）**：`System.dll` / `System.Core.dll` 取自 Unity 2022.3.14f1 的另一款游戏 BCL，`System.Net.Http.dll` / `Mono.Security.dll` 取自 Unity 2021.3.45 官方 corlibs；编译引用为 `corlibs-2021.3.45`。该布局已在迁移后的真实游戏上验证可用，但 **provenance 与再分发许可尚未完成法务审阅，发行前必须确认；本版不声称已获再分发授权**。若需统一 BCL 版本，应重新验证布局。
- **BepInEx 5 许可**：BepInEx 5.4.23.6 的官方 LICENSE 是 **MIT**（`THIRD-PARTY-SOURCES/BepInEx5/` 有精确源码与 `BepInEx.Harmony` 子模块）；Doorstop 4.6.0 是 **LGPL-2.1**（`THIRD-PARTY-SOURCES/UnityDoorstop/` 有对应源码）；HarmonyX / MonoMod / Mono.Cecil / .NET 依赖为 MIT（`LICENSES/`）。旧 BepInEx 6 归档为 LGPL-2.1，仍保留在 `THIRD-PARTY-SOURCES/BepInEx/`，其传递依赖通知尚未逐项闭合。逐文件映射见 `THIRD-PARTY-SOURCES/MonoLoader/README.md`。
- **公共化 patcher**：`LilithBridge.MonoPublicizer.dll` 为项目自有 BepInEx 5 preloader patcher，仅公开方法/类型；字段公共化会触发 `level0 corrupted`，不在发行/迁移中启用。
- **旧 IL2CPP 参考**：旧 be.769 归档与 `loader-files.json` 保留；`v0.5.1-beta` 继续服务旧 IL2CPP 游戏。旧安装器在 Mono 游戏上无法自更新，必须手动下载新版 Setup。
- 安装器 `0.1.5.35`（`installer_schema: 20` / `min_installer_schema: 20`）随包提供 Installer/Handoff；真实最终 Setup 的安装、升级、UI 与网络可达仍未完整验收。

Unity 基础库/旧 interop 的来源证据（历史）：[同一提交 InteropManager](https://raw.githubusercontent.com/BepInEx/BepInEx/32fb12f/Runtimes/Unity/BepInEx.Unity.IL2CPP/Il2CppInteropManager.cs) 与 [官方 Unity 库站](https://unity.bepinex.dev/)；旧 IL2CPP 游戏仍按 `v0.5.1-beta` 的边界处理。

VC++ 后续若需捆绑，必须锁定具体版本/签名/bytes/SHA 并保留 Microsoft 适用条款，[官方说明](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist?view=msvc-170)；不是可随意从系统目录复制 DLL。此轮未下载、运行或安装 VC++。
