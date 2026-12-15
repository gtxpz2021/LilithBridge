# 3 步快速开始

适用于《不/存在的莉莉丝》**官方 V4.1 的 Steam Mono 构建**（Unity 2021.3.45f2 · Windows x64），首次一键安装与保留存档无损升级通用。

> [!IMPORTANT]
> **先确认游戏版本**：Steam 更新后的 Mono 游戏（`Lilith_Data\Managed`，无 `GameAssembly.dll`）使用本版 `v0.5.2-beta`；仍在旧 IL2CPP 游戏（有 `GameAssembly.dll`）上的，继续使用 `v0.5.1-beta`。
> **旧安装器在 Mono 游戏上无法自更新**：请手动下载本版 **`LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe`** 运行，不要依赖旧安装器的「检查项目更新」。旧插件（v0.5.1 及更早已知版本，含真实旧机 `0.3.150.104`）可直接迁移；旧 IL2CPP 加载器与旧插件会被备份到 `.LilithBridge-installer\loader-migrations\<id>\before\`，数据、配置、标记与其他 mod 保留。**第三方 IL2CPP mod** 通常无法在 Mono / BepInEx 5 下加载，升级前请备份、停用或更新；数据不会自动快照。

1. **下载最新版安装器（与可选语音分卷）**：前往 [**Releases 最新版**](https://github.com/gtxpz2021/LilithBridge/releases/latest) 手动下载 **`LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe`**（GitHub 自动生成的 Source code ZIP 不是安装包）。若要用本地离线语音，将 **`LilithBridge-VoicePack-v1.zip.001`** 与 **`.002`** 和安装器放在同一文件夹即可（**无需自己解压合并**；已装过 v0.4.1+ 语音包的老玩家不用重下）。
2. **正常退出游戏并运行安装**：双击运行安装器，向导会自动找到 `Lilith.exe`、识别 Mono 运行时并默认选好推荐组件（插件与 BepInEx 5 Mono 加载链、本地向量召回及同目录语音包）。Mono 版一次写齐加载器、BCL 覆盖层与插件，不需要再等游戏生成 interop；旧 IL2CPP 加载器/旧插件会先备份再切换。记忆、配置、密钥、登录态与游戏原生存档留在原地。没写完的一轮反思不挡安装。
3. **进入游戏启用**：在右上角 **`⋯ → 模型与资料设置`** 配好 DeepSeek Key / `Continue with ChatGPT` / OpenAI API，点一次 **`推荐使用设置`**，随后回桌面主界面按 **回车键（Enter）**（或按 `F8` 直接说话）就能开聊。

详细安装说明、分卷语音包细节、旧加载器迁移与故障排查见 [**安装与使用指南**](NORMAL-USE.zh-CN.md)；升级/回退边界见 [**升级兼容说明**](UPGRADE-COMPATIBILITY.zh-CN.md)。
