# 安装与首次使用网络清点（v0.5.4-beta / cn37 / Mono）

新装默认进游戏后再配置服务。升级默认沿用服务和可选组件开关。安装器「更多选项」中可指定离线目录或关闭联网补齐。第一作资料库不会自动授予模型读取权限。

[当前资源清单](INSTALL-NETWORK-INVENTORY.json)列出 48 项资源记录，包含随包项、旧版参考和按需下载项。更新没有更换语音包或 BGE 模型。下文的实网抽查沿用之前的记录，本次仅对照了文件与下载逻辑。

## 本地检索依赖如何下载

1. **先复用本地文件**。安装器检查随包、离线目录、已有模型和缓存，按清单核对长度与 SHA-256。缺少资源且允许联网时才下载。
2. **优先国内镜像**。普通 Python 依赖先用清华 TUNA，CPU 版 torch 先用上海交大 SJTUG，BGE 模型先用 ModelScope。失败后可分别切换至 Python 包官方文件站、PyTorch 或 Hugging Face。镜像只提供固定文件，不接收模型服务凭据。详见[逐项清单](INSTALL-NETWORK-INVENTORY.json)。
3. **弱网切换**。双源文件首次尝试每个来源的响应超时为 12 秒。单源和符合条件的重试为 45 秒，读写超时为 45 秒。它们不代表整份文件必须在这些时间内下完。可重试的网络故障每个来源最多追加一次尝试。若同一镜像连续两个文件网络失败且官方回退成功，接下来最多四个同镜像文件先试官方，随后恢复镜像优先。单个文件 404 不会让整批改走官方。
4. **中断后**。保留缓存，重开向导。服务器返回正确的分段响应时可从 `.part` 续传，返回完整文件时重新写入。文件仍须通过完整校验。磁盘写入失败请先检查空间与权限。

> v0.5.3-beta 发布前抽查了三个公开资源的 HTTPS 响应。清华的 networkx 和 ModelScope 的模型权重入口返回 200。交大的 torch 经 `ftp.sjtu.edu.cn` 同路径转到 `s3.jcloud.sjtu.edu.cn`，当时的网络在最后一跳 TLS 握手失败。向导保留 PyTorch 官方回退。抽查未下载完整文件，实际安装仍需逐项校验。

## 各阶段网络来源

| 阶段 | 当前实际来源与复用 | 国内优先/内置措施 | 校验与未验 |
|---|---|---|---|
| 安装入口、插件、向导、Mono.Cecil 与语料 | 单 EXE 内嵌 | 初装无需另从 GitHub 获取插件 | 插件 `3f8c282c…`，载荷按清单校验 |
| Python 3.12.10，14,515,433 B | 固定 NuGet URL，已内置 | 正常流程不需 NuGet 下载；缓存校验复用 | 原 size/SHA；随包 LICENSE 保留 |
| Mono 加载链，共 36 个文件 | `setup/payload/mono/` 内置 | 无需在线获取加载器 | `install-manifest.json` 绑定 `loader-files-mono5.json`。逐项核对长度和 SHA-256，BCL 来源与许可见下文 |
| 旧 IL2CPP 加载器（BepInEx 6 be.769+32fb12f，34,325,441 B） | 已从安装缓存移除，无需下载或手动补包 | Mono 安装和旧版迁移均不需要旧 ZIP | 保留 `old_il2cpp` 的 227 条旧文件校验记录。仍可识别、备份并迁移原有旧加载器 |
| 旧版 CoreCLR/.NET 6、Interop、Cpp2IL 等 | 只涉及旧 IL2CPP 安装 | 新版无需获取这些文件 | 迁移时将原有的相关文件移入备份 |
| 34 个 CPU wheel，共 712,733,417 B | 33 个来自 files.pythonhosted.org；torch 来自 download-r2.pytorch.org | 25 个 ≤1MiB 合计 5,776,607 B 内置；其余 PyPI 文件先清华，torch 先 SJTU | 精确文件逐项 size/SHA；手动损坏目录不能压过有效文件 |
| pip/ensurepip | Python 归档自带 pip 25.0.1；依赖安装 no-index/no-deps/require-hashes | 无额外 pip 联网解析 | Python 标准 venv 路径；未执行 |
| BGE 11 项，共 96,405,966 B | 固定 HF 7999e1d…，ModelScope 8399f11… 内容相同 | 10 小文件 578,318 B 内置；95,827,648 B 权重先 ModelScope，失败 HF | 精确 size/SHA；worker local_files_only、trust_remote_code=false |
| Unity 基础库：旧 IL2CPP 首次生成 | 旧 BepInEx 6 默认 `unity.bepinex.dev/libraries/{VERSION}.zip`；同名本地 ZIP 优先 | **Mono 不再需要**（不生成 interop/不使用 unity-libs）；旧 IL2CPP 参考保留 | Mono 游戏不再走该路径；旧 IL2CPP 参考未闭合 |
| 系统 .NET Framework 4.8 | OS 现有前提，不自动下载 | **未闭合**：缺失时当前 EXE 不能先自救安装 Framework | 编译目标 4.8；新旧 Windows 覆盖未验；不等同 Mono 运行时 |
| 系统 VC++/UCRT | Python 自带 vcruntime140/140_1；其他原生依赖可依赖 OS | **未闭合**：不引入未锁定 vc_redist/静默提权；Microsoft 官方可另行提供 | 仅读包目录；不声称干净系统 torch 必可加载；未执行 native import |
| 检查项目更新（可选） | api.github.com 和 GitHub 发布附件 | 初装使用随包版本，未部署国内更新站 | 固定仓库与资产摘要校验。v0.5.1 及更早的安装器遇到 Mono 游戏需要手动下载新版 |
| DeepSeek 生成/后台 | api.deepseek.com；已有自定义 endpoint 由本人选择 | 国内官方原服务，不改用户现有 provider 或许可 | 属真实服务/账户调用，不能镜像缓存；真实迁移冒烟曾调用 1 次 DeepSeek |
| ChatGPT 登录/目录/生成；OpenAI API | auth.openai.com discovery/token/JWKS、api.openai.com/v1/models 与 responses；chatgpt.com usage | 保持官方认证，不转交镜像/代理，不保证中国直连 | 本人授权、账户/地区/额度/模型权限仍必要；**Mono 版本未优先/未完整验证 ChatGPT 分支** |
| Steam/游戏内容 | 用户已取得的官方游戏与 Steam 自身更新 | 安装器不下载或代替游戏本体，不改 Steam 入口 | 不纳游戏素材/生成 interop；不修改真实游戏文件（仅加载器/插件目录） |
| 开发/维护旧 CLI | runtime_setup.py 的 download 动作仍官方 URL，Optional-Recall 等非普通 EXE 向导入口 | 普通向导先由 .NET 下载器镜像获取，再调用离线 install；不推荐用户绕向导拼命令 | 未改为另一套下载器；不把源码维护脚本当默认用户安装链 |

## Mono 加载链适配、来源与许可

`v0.5.4-beta` 面向 Steam 更新后的 **Unity 2021.3.45f2 Mono** 游戏。随包内置 **BepInEx 5.4.23.6 + Doorstop 4.6.0**，配 `BepInEx\unstripped_corlib` 的 4 个 BCL 覆盖 DLL、`BepInEx.cfg [Preloader.Entrypoint] Type = MonoBehaviour`、`BepInEx\patchers\LilithBridge.MonoPublicizer.dll`（只公开方法/类型，`fields=0`）、插件与 9 个依赖 DLL。旧 IL2CPP 加载器、interop、unity-libs、cache、dotnet 在迁移时移入 `loader-migrations\<id>\before\`，不再被 Mono 流程使用。

- **来源与 pin**：36 条 Mono 文件 pin、227 条旧 IL2CPP loader pin 与旧根辅助/stale 路径记录在 `tools/setup/loader-files-mono5.json`；`install-manifest.json` 的 `mono.catalog_sha256` 绑定该文件。
- **BCL 覆盖层（必须披露）**：`System.dll` / `System.Core.dll` 取自 Unity 2022.3.14f1 的另一款游戏 BCL，`System.Net.Http.dll` / `Mono.Security.dll` 取自 Unity 2021.3.45 官方 corlibs；编译引用为 `corlibs-2021.3.45`。该布局已在迁移后的真实游戏上验证可用，但 **provenance 与再分发许可尚未完成法务审阅，发行前必须确认；本版不声称已获再分发授权**。若需统一 BCL 版本，应重新验证布局。
- **BepInEx 5 许可**：BepInEx 5.4.23.6 的官方 LICENSE 是 **MIT**（`THIRD-PARTY-SOURCES/BepInEx5/` 有精确源码与 `BepInEx.Harmony` 子模块）；Doorstop 4.6.0 是 **LGPL-2.1**（`THIRD-PARTY-SOURCES/UnityDoorstop/` 有对应源码）；HarmonyX / MonoMod / Mono.Cecil / .NET 依赖为 MIT（`LICENSES/`）。旧 BepInEx 6 的源码和 LGPL-2.1 许可仍保留在 `THIRD-PARTY-SOURCES/BepInEx/`，其传递依赖通知仍待逐项核查。逐文件映射见 `THIRD-PARTY-SOURCES/MonoLoader/README.md`。
- **公共化 patcher**：`LilithBridge.MonoPublicizer.dll` 为项目自有 BepInEx 5 preloader patcher，仅公开方法/类型；字段公共化会触发 `level0 corrupted`，不在发行/迁移中启用。
- **历史版本**。自 v0.5.3-beta 起省去约 34 MB 的旧加载器压缩包，旧版迁移校验仍在。旧 IL2CPP 游戏继续用 `v0.5.1-beta`。已切换到 Mono 游戏时请从 [v0.5.4-beta 发布页](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.4-beta) 下载新安装器。
- 安装器 `0.1.5.37`（`installer_schema: 22` / `min_installer_schema: 22`）随包提供 Installer/Handoff。下载策略和文件清单不能保证任一网络的实时可达性。

Unity 基础库/旧 interop 的来源证据（历史）：[同一提交 InteropManager](https://raw.githubusercontent.com/BepInEx/BepInEx/32fb12f/Runtimes/Unity/BepInEx.Unity.IL2CPP/Il2CppInteropManager.cs) 与 [官方 Unity 库站](https://unity.bepinex.dev/)；旧 IL2CPP 游戏仍按 `v0.5.1-beta` 的边界处理。

VC++ 后续若需捆绑，必须锁定具体版本/签名/bytes/SHA 并保留 Microsoft 适用条款，[官方说明](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist?view=msvc-170)；不是可随意从系统目录复制 DLL。此轮未下载、运行或安装 VC++。
