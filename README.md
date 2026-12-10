# 车机连接安装工具

面向 Windows x64 的 C# / WPF 桌面工具，用于查看车机连接状态、排查 ADB、安装 APK 和管理自有 APK 的签名。

**[下载 v3.2.4 单文件 EXE](https://github.com/chuxin-lv/22changan/releases/download/v3.2.4/CarTool-v3.2.4-win-x64.exe)** · [所有发布版本](https://github.com/chuxin-lv/22changan/releases) · [SHA-256 校验文件](https://github.com/chuxin-lv/22changan/releases/download/v3.2.4/SHA256SUMS.txt)

EXE 自带 .NET 运行时、ADB 和 APK 元数据读取工具。退出已打开的旧版窗口后，双击 EXE 即可启动。

![v3.2.4 主界面，包含车机状态、软件库、安装选项和运行日志](docs/images/main-window-v3.2.4.png)

## 功能

| 功能 | 用途 |
| --- | --- |
| 车机连接 | 显示授权和连接状态。仅连接一台已授权车机时，应用会将其作为安装目标。 |
| 连接检测 | 检查 USB、ADB 端口、占用进程和设备授权。支持重启本工具的 ADB，或在确认进程后停止其他 ADB。 |
| Wi-Fi 验证 | 读取车机的 Wi-Fi 地址。软件安装无需先做 Wi-Fi 验证。 |
| 软件库 | 下载并校验九月季 DiPlay 正式版，支持已验证的缓存和内置离线备用包。另有 ClusterMirror 的专用部署入口。 |
| 本地 APK | 导入完整 APK，验证现有签名，或用自有 JKS / PKCS12 密钥进行 16 KB 对齐和 v1/v2 签名，另存为新文件。 |
| 运行日志 | 查看、导出日志或打开日志目录。日志、下载缓存和连接设置位于 %LOCALAPPDATA%\QiyuanCarTool。 |

## 使用步骤

1. 用 USB 数据线连接车机，在车机上允许 ADB 调试。点击 **刷新设备**，确认列表中只有一台已授权车机。若未识别或提示端口被占用，打开 **连接检测**。
2. 在 **软件库** 点 **刷新软件库**，下载并校验 DiPlay 正式版，同时查询 ClusterMirror 的发布信息。当前 main 源码将同一按钮命名为 **一键获取最新版**。可在连接车机前下载，离线时可选择内置备用版或已验证的缓存。
3. 选择 DiPlay 或已通过签名验证的本地 APK，点击 **一键安装**。安装 ClusterMirror 请先阅读下方的专用部署说明。
4. 安装自己的 APK 时，先点 **添加 APK**。如需验证现有签名，在 **验证 / 签名** 中选取 JDK 和包含 zipalign、apksigner 的 Android SDK Build-Tools，再点 **验证现有签名**。为自有 APK 生成新签名时需提供自己的密钥，覆盖升级时应使用原签名密钥。

详细操作见 [使用说明](使用说明.txt)。

## ClusterMirror 适用车型和安装注意事项

| 项目 | 要求 |
| --- | --- |
| 发布者实测车型 | **长安 UNI-V 2022 款尊贵版** |
| 车机平台和系统 | **spm8666p1_64_car，Android 9（API 28），userdebug / test-keys** |
| 支持的安装包 | **ClusterMirror RS v1.37-only-ok** |
| 安装权限 | 已授权 ADB 调试，车机原有调试权限允许 adb root，系统路径及临时目录通过检测 |

其他年款、配置及固件的兼容性未验证。请先核对车辆年款和配置，再以工具的车型及权限检测结果为准。发布者的实车适用范围与本项目的验证范围分别见 [ClusterMirror 发布信息](https://gitee.com/jiuyueji/car-cluster-mirror/releases) 和 [本项目自测报告](https://github.com/chuxin-lv/22changan/releases/download/v3.2.4/SelfTest-v3.2.4.json)。

> [!IMPORTANT]
> **完整安装会写入车机的系统 APK、权限白名单和启动配置，并在写入校验通过后重启。** 请将车辆停稳，保持供电和 USB 连接，并在操作前准备完整系统备份和可用的刷机恢复手段。工具备份覆盖本次涉及的原系统文件，完整系统镜像及应用数据需另行备份。

在软件库选中 **ClusterMirror 仪表投屏 RS**，打开 **完整安装**。先运行 **检测车型和权限**，核对目标车机、版本和备份条件。检测通过且用户确认后，工具才修改系统文件。重启自检会核对目标设备、启动状态、应用版本和守护进程；通过后按界面提示切换到 U 盘模式使用。

安装中断或恢复失败时，请保留运行日志、电脑备份及车机恢复副本。若工具提示保留安装锁，请先核对报告并确认原文件已恢复，再重新检测。电脑备份与报告位于 %LOCALAPPDATA%\QiyuanCarTool\cluster-backups。系统文件恢复的范围不含 Android 应用数据。

v3.2.4 的安装与故障处理已通过模拟及本地脚本测试。本项目的实车系统写入、重启和投屏效果仍待验证。[ClusterMirror 审查记录](ClusterMirror审查记录.txt) · [发布版自测报告](https://github.com/chuxin-lv/22changan/releases/download/v3.2.4/SelfTest-v3.2.4.json)

## 从源码构建

需要 Windows 和 .NET 10 SDK。在 Windows PowerShell 5.1 或 PowerShell 7 中，从仓库根目录运行 .\打包.ps1。脚本会下载并校验内置的 DiPlay 离线备用资源，单文件成品输出到 artifacts\publish。

如果已有校验通过的离线资源，可先运行 .\准备离线资源.ps1 -AssetsSource，参数填原项目的 Assets 目录。验证方式和测试入口见 [审查报告](AUDIT_REPORT.md)，第三方资源及商标来源见 [第三方声明](THIRD_PARTY_NOTICES.txt)。
