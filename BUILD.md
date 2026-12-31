# 本地构建说明（源码阅读与开发用）

`v0.5.4-beta` 的发行目标是 **Mono net472 / BepInEx 5.4.23.6**，需要合法取得的游戏 `Lilith_Data\Managed` 程序集、BepInEx 5 core、Unity 2021.3.45 corlibs 覆盖层与公开化参考程序集；仓库不包含这些二进制引用，也不承诺脱离本体引用独立复现。公开化参考副本可由 `tools\Publicize-Refs.ps1` 从本机 Mono 游戏生成（只作编译输入，不提交、不随包分发）。

## Mono 构建（发行目标）

前置：.NET SDK 6.0+（`global.json` 固定于 6.0.428 系）。入口 `tools/Build-Mono.ps1`，参数可由 `-p:` 或 `LILITH_*` 环境变量提供，无硬编码本机路径：

```powershell
.\tools\Publicize-Refs.ps1 `
  -GameDir '<Mono 游戏根目录>' `
  -BepInEx5Dir '<BepInEx 5.4.23.6 根目录>' `
  -OutDir '<公开化参考副本目录>'

.\tools\Build-Mono.ps1 -Clean -Configuration Release `
  -GameDir '<Mono 游戏根目录>' `
  -BepInEx5Dir '<BepInEx 5.4.23.6 根目录>' `
  -CorlibsDir '<Unity 2021.3.45 corlibs 目录>' `
  -PublicizedDir '<公开化后的 Assembly-CSharp*.dll 目录>'
```

产物在 `artifacts\mono\`：`LilithBridge.dll`、`LilithBridge.pdb` 与 9 个依赖 DLL（不产出 `deps.json`），并自动运行 `tools\mono-audit`。审计必须为：游戏/引擎成员缺失 0、非公开字段引用 0、非公开方法/类型 19、`Il2CppInterop` 引用 0。当前冻结产物见 `artifacts\mono\build-info.json` 与 `SHA256SUMS.txt`；本地重建不保证与发行 pin 逐字节一致，以审计和测试为准。

构建引用与运行时载荷（BepInEx 5 core、corlibs 覆盖层、公共化 patcher）的来源/许可边界见 `THIRD-PARTY-NOTICES.md`、`LICENSE-STATUS.md` 与 `THIRD-PARTY-SOURCES/MonoLoader/README.md`；BepInEx 5（MIT）、Doorstop（LGPL-2.1）等许可/来源已补齐；BCL 覆盖层的 provenance 与再分发许可仍待审阅。

## 公共化 patcher 与运行期边界

- `tools\mono-publicizer\` 是项目自有的 BepInEx 5 preloader patcher 源码（MIT）；构建命令见其 `README.md`。发行包里的二进制仍以 `tools\setup\loader-files-mono5.json` 的 pin 为准，本地重建可能因编译器 MVID 不同而哈希不同；未经实机/升级验收不要替换已钉死的文件。
- 运行期只应放宽插件实际引用的类型/方法（当前契约 `types=1 fields=0 methods=15`，私有实例字段用 `MonoPrivateFields.cs` 反射读取）。`PublicizedDir` 只是编译解析输入；不要把它当作运行期公共化，也不要把游戏派生 DLL 提交或打进发行包。

## 旧 IL2CPP 构建（仅编译守卫，不发行）

`src\LilithBridge\LilithBridge.csproj`（net6.0 / BepInEx 6）保留用于验证 `#if !MONO` 分支；它需要旧 BepInEx 6 be.769 core 与 `BepInEx\interop` 备份（新 Mono 游戏没有这些引用），编译产物不用于新游戏发行。旧 IL2CPP 游戏继续使用 `v0.5.1-beta`。

## 发行打包与测试

- 发行打包流程见 tools/installer-source/MAINTENANCE.zh-CN.md。构建输入与静态核验边界见 CANDIDATE-VALIDATION.md。
- 安装器固定输入/来源、安装清单与更新说明随实际选入文件更新；`install-manifest.json` 的 `runtime: "mono"`、`mono` 段与 `loader-files-mono5.json` 需与 `release-profile.json`、产品 DLL 哈希和 `tools/setup/payload/mono/**` 保持一致。
- 测试迁移注意：`Verify-All` 与旧 `daily_full` 连续性套件运行在同源 net6（IL2CPP）测试构建上；Mono 发行 DLL 为 net472，需通过 `tools\mono-audit`、批量读图回归与安装器升级夹具覆盖。旧 `daily_full` 套件本轮未作为发行门禁。

## 本版源码与测试

正式插件和舞台分别从 `src/LilithBridge` 与 `src/LilithStageHost` 构建。请保留嵌入的 `Interaction.js`、`JointSheet.js`、`SunProof.html` 和 `TwoBars.html`。发布源包的字节清单见 [SOURCE-FILES.json](SOURCE-FILES.json)。Git 检出时文本行尾可能变化。

[技术附录](docs/TECHNICAL-NOTES.md#开发者怎样验证)列出隔离测试入口。可用 Node.js 18 或更高版本执行 `node tests/Test-Interaction.cjs` 检查交互时序。Windows PowerShell 下的 `Test-JointBook.ps1` 接收 `-HostExe` 和空的 `-ScratchParent`。涉及舞台和交接的测试需要匹配的宿主、WebView2 或安装器依赖。请勿指向玩家正在使用的资料目录。
