# 安装器交接协议 1

[安装与恢复](INSTALLER-WIZARD.md) · [升级兼容性](../UPGRADE-COMPATIBILITY.zh-CN.md) · [本版下载](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.4-beta)

## 从旧窗口交给新版安装器

`v0.5.4-beta` 要求安装器 schema 22，配置 schema 1，交接协议 1。直接运行新版 Setup 可以跳过交接。若点「检查项目更新」，旧窗口先核验更新 ZIP，再交给包里的 `.37`。

| 来源 | 切换后核对什么 |
| --- | --- |
| `v0.5.3-beta` · `.36` · schema 21 | 已保存的第一作资料选择、来源切换和片段授权可随会话交接。没有保存的服务草稿或密钥不会传入。 |
| `v0.5.2-beta` · `.35` · schema 20 | 旧会话没有第一作资料选项。新窗口将这些选项留空，请重新核对并点「确认并继续」。这一步不会自动撤销已有设置。 |

检索、语音、联网和游戏目录等选择沿用会话记录，不能从中区分当初的默认勾选和手动勾选。

交接失败时可关闭旧窗口，直接运行新版 Setup，核对同一份游戏目录。不要删除游戏资料或手动替换插件。交接本身只负责切换安装器，后续安装另有[检查、备份和回退步骤](INSTALLER-WIZARD.md)。

## 如何验证更新包

1. [更新检查](../tools/installer-source/src/Wizard.Core.cs)只查询固定仓库 `gtxpz2021/LilithBridge` 的公开发行。向导跳过草稿，`.35`、`.36` 和 `.37` 都能看到预发布里的更新 ZIP。发布前请留意这一点。安装器核对仓库下载地址、资产名称、大小上限（50 MiB）与 GitHub 提供的 SHA-256。
2. 只有更新包声明的 `min_installer_schema` 或 `config_schema` 超过当前能力，且用户确认了操作，才准备交接。目标包的 `CANDIDATE.json` 必须声明 `handoff_protocol: 1`，并提供足够的 `installer_schema` 和 `supported_config_schema`。
3. [交接实现](../tools/installer-source/src/Installer.Handoff.cs)把已验证的 ZIP 保存在自有缓存下，按摘要隔离解包目录。即使复用旧缓存，也会从核验后的 ZIP 重读唯一的 `PACKAGE-FILES.json`，比对缓存清单，逐项验证路径、大小和摘要。未列出的文件、重复路径、重解析点或缺少必需文件都会阻止交接。
4. 安装入口固定为包内的 `setup/LilithBridge-Installer.exe`，配置要求取自 `setup/install-manifest.json`。远端清单不能指定其他可执行文件、命令或系统目录。未来版本提升 schema 时，还须实现对应读写能力和接收入口。

## 两个窗口如何衔接

| 阶段 | 发生的事 |
| --- | --- |
| `Prepared` | 旧安装器在缓存的 `handoffs/<id>/` 中写入 `session.json` 和 `handoff.json`，记录更新包、目标安装器及会话摘要、旧进程 PID 和启动时间。 |
| `WaitingForOldInstaller` | 自带的 `LilithBridge-Handoff.exe` 取得交接锁。若 PID 和启动时间都匹配，它最多等待旧安装器退出 120 秒。 |
| `LaunchingNewInstaller` | 辅助程序重验 ZIP、解包目录和会话，以固定的 `--resume-handoff <plan>` 参数启动新安装器。启动阶段失败会记录 `LaunchFailed`。 |
| `Accepted` | 新安装器再次检查自身目录、文件摘要、版本能力及会话。接收成功只代表交接结束，向导还要重新检查游戏、资料和所选组件。 |

[会话](../tools/installer-source/src/Wizard.Session.cs)只保留恢复所需的选择、路径和发行身份，不写入 API Key、服务草稿、配置正文或记忆。计划用 `lost_unsaved_draft` 标记需要重新填写的情况。命令行只传计划路径。辅助程序不会覆盖旧 EXE、提权、强杀游戏、创建服务或计划任务。

[新窗口](../tools/installer-source/src/Wizard.Form.cs)在预检通过后区分三种情况。

- 缺少 `story` 字段的旧会话，或有未传递的服务草稿，停在确认页。
- 由交接入口传入、字段完整且无需补填的会话，可以继续已确认的操作。
- 普通启动不会重放状态为 `Complete` 或 `InstallerHandoffReady` 的上次会话。读取旧版未完成会话时，也不会自动选中它曾记录的旧更新 ZIP。
