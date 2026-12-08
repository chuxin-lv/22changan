车机连接安装工具 v3.2.4 · C# / WPF

Windows x64 桌面工具。包含车机连接状态、ADB 占用处理、软件库、自定义 APK 签名，以及九月季 ClusterMirror 完整安装流程。

构建
需要 Windows 和 .NET 10 SDK。支持 Windows PowerShell 5.1 和 PowerShell 7。在项目目录运行 .\打包.ps1，自包含单文件 EXE 输出到 artifacts\publish。
构建脚本会先准备九月季官方 v0.2.32 离线备用 APK，并核对固定的 SHA-256 和文件大小。APK 为外部发布资源，保存在本机且由 Git 忽略。
已有旧版构建资源时，可先运行 准备离线资源.ps1 -AssetsSource <原项目的 Assets 目录>，再运行 打包.ps1。

项目资源
Assets\Adb 和 Assets\Reader 是已有桌面成品使用的 ADB 与 APK 元数据工具。相关许可见 THIRD_PARTY_NOTICES.txt。
车标取自长安品牌规范页，来源和商标归属见 THIRD_PARTY_NOTICES.txt。

使用与审查
操作流程见 使用说明.txt，ClusterMirror 审查结果见 ClusterMirror审查记录.txt。
完整安装只支持已审查的 v1.37-only-ok，检测通过且用户确认后才修改车机系统。真实车机安装结果仍需实测。
工具核对官方原始脚本的固定摘要后，执行内置 install_safe_car.sh。三个系统文件先完整暂存到目标分区，再原子替换；可确认的失败会尝试恢复原文件，恢复失败保留车机副本。脚本本身不会重启设备。
工具在执行脚本前记录原文件状态。安装未通过校验且无法确认原文件恢复时，车机安装锁会保留。进入下一启动周期后，工具在再次安装前比对上次原文件的摘要、权限、属主和 SELinux 安全标签，确认恢复才继续。旧恢复记录缺少安全标签时保留锁，需结合原备份核对处理。
重启验收结束前还会复核设备身份、启动标识、开机状态及守护进程状态，避免在验收途中再次重启或断开时误报成功。
强制断电或不可捕获的终止信号可能中断整体恢复。请保留电脑和车机上的恢复副本，按安装报告核对系统状态。
自有 APK 签名需要 JDK、Android SDK Build-Tools 和自有签名密钥。
本地 APK 缺少验证工具时显示“签名未验证”并暂停安装。点击“验证 / 签名”，选择 JDK 和 Build-Tools 后可仅验证现有签名，不需密钥也不修改原文件。

测试
发布后的 EXE 支持 --self-test <报告路径>；附加 JDK目录 Build-Tools目录 android.jar路径 可运行真实签名回归，再附加 online 可验证在线发布资源。
安装状态机自测使用模拟设备，不执行真实车机安装；也会检查正常下载缓存及损坏缓存的处理。另用 Git for Windows 的 Bash 运行 bash Tests/installer-safety.sh，对实际内置脚本执行本地路径隔离的故障注入测试。
明确指定 online 时，两项在线资源校验必须通过，否则自测返回失败。参数错误、报告路径缺失或不可写均返回非零退出码；常规自测未指定签名工具和 online 时，不代表签名及在线验收通过。
构建 Release 后可运行 powershell.exe -NoProfile -ExecutionPolicy Bypass -File Tests/self-test-cli.ps1 验证命令行异常处理，默认使用项目 .sdk，可通过 -Dotnet 指定 SDK 的 dotnet.exe。
本轮全项目审查进度和结果见 AUDIT_PROGRESS.md、AUDIT_REPORT.md；本地验证证据位于 artifacts/audit。

源码同步
项目的 SDK、构建缓存、EXE 成品、APK 和签名密钥由 .gitignore 排除。
