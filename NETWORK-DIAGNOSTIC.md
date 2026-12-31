# 一次无 Key 网络自检

[安装网络清单](INSTALL-CHAIN.zh-CN.md) · [遇到中断怎样继续](NORMAL-USE.zh-CN.md#recovery)

如果安装或下载依赖未完成，可直接对单文件安装器释放后的缓存目录（或解压后的 `installer-*.zip` 目录）运行 `setup\LilithBridge-Installer.exe --network-diagnostic`。窗口会自动完成三步排查：

1. 读取官方 LilithBridge Release 信息。
2. 下载并校验固定的官方安装包。
3. 检查官方 Python 包的 HTTPS 响应（不改写系统或安装环境）。

整个过程不需要 API Key，不选择游戏，不读取游戏配置或记忆，也不改系统安全设置。结束后可点击“复制脱敏报告”复制错误类别，方便排查代理、证书或网络拦截原因；已核验通过的小安装包也会自动缓存复用。

证书、代理或网络失败会按实际错误类别记录，未通过时不会伪装成功。这项自检专门用于定位下载环境问题；日常安装与更新流程请直接参阅[安装与使用指南](NORMAL-USE.zh-CN.md)与[本版更新说明](RELEASE-NOTES.zh-CN.md)。
