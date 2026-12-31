# 问题反馈与日志脱敏指南

遇到无法排查的问题时，欢迎提交到 [GitHub Issues](https://github.com/gtxpz2021/LilithBridge/issues)。

> [!TIP]
> **如果你平时使用 AI 编程助手（DeepSeek Harness / OpenAI Codex / Claude Code / Cursor 等）**：可以直接把仓库根目录或 Release 页面下载的 [**AGENTS.md（AI 助手排查、调优与二创指南）**](AGENTS.md) 喂给你的 Agent，它就能按内置手册自动帮你定位环境故障、调优参数、本地重编修复，并生成符合脱敏规范的诊断报告或 PR。

## 提交前请带上这几项信息

1. **版本身份**：在 Release 页面下载的 EXE/DLL 版本（例如 `v0.5.4-beta · 3f8c282c`，Mono 运行时；旧 IL2CPP 游戏为 `v0.5.1-beta · 3cc476c9`），可通过 `BepInEx\LogOutput.log` 开头确认（Mono 版应看到 BepInEx 5.4.23.6、`publicized types=1 fields=0 methods=15` 与 `Lilith Native Bridge 0.5.4-beta`）。
2. **发生时间与最短复现步骤**：例如“Steam 更新后运行 Setup 迁移旧加载器”“刚升级后首次启动”“连续聊天几轮后无回复”“语音播报或勾选本地召回时某一步卡住”。
3. **按需挑选的脱敏日志**（请先打开看一眼，确认无私密信息再传）：
   - 运行与插件加载日志：游戏目录下的 `BepInEx\LogOutput.log`（Mono 迁移问题请附带；若涉及旧加载器，可核对 `.LilithBridge-installer\loader-migrations\<id>\report.md`）
   - 对话／事件遥测（仅需问题时段对应片段）：`LilithBridgeData\telemetry\v4-native-events.jsonl`
   - 安装或本地召回异常：`LilithBridgeData\.setup-checks\local-recall-check.log` 或运行目录的 `environment-check.log`
   - 若安装器报告迁移/回滚问题：安装目录 `.LilithBridge-installer\` 下的相关 journal/report（先脱敏本机用户名与路径）

> [!CAUTION]
> **以下文件绝对不要上传或公开：**
> - `config.json`（及 `.bak` 配置备份，**内含明文 API Key**）
> - `LilithBridgeData\chatgpt-signin\` 目录（包含登录凭据）
> - 完整的 `LilithBridgeData\` 记忆目录或私人聊天记录原文

## 这次少了一句，还是没找到旧话？

请用虚构的两三句话说明怎样复现。标明你当时在打字、听写、点选还是指向稿页，是否有下一句补充、动作或状态提示。若在查阅后中断，附上脱敏的错误类别和大致等待时间。涉及合玩信笺时，请注明是否回到同一版作品。不要贴聊天记录、完整请求、截图中的私密内容或整个诊断文件。
