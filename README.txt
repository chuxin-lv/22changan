车机连接安装工具 v3.2.1 · C# / WPF

Windows x64 桌面工具。包含车机连接状态、ADB 占用处理、软件库、自定义 APK 签名，以及九月季 ClusterMirror 完整安装流程。

构建
需要 Windows 和 .NET 10 SDK。在项目目录运行 打包.ps1，自包含单文件 EXE 输出到 artifacts\publish。
构建脚本会先准备九月季官方 v0.2.32 离线备用 APK，并核对固定的 SHA-256 和文件大小。APK 为外部发布资源，保存在本机且由 Git 忽略。
已有旧版构建资源时，可先运行 准备离线资源.ps1 -AssetsSource <原项目的 Assets 目录>，再运行 打包.ps1。

项目资源
Assets\Adb 和 Assets\Reader 是已有桌面成品使用的 ADB 与 APK 元数据工具。相关许可见 THIRD_PARTY_NOTICES.txt。
车标取自长安品牌规范页，来源和商标归属见 THIRD_PARTY_NOTICES.txt。

使用与审查
操作流程见 使用说明.txt，ClusterMirror 审查结果见 ClusterMirror审查记录.txt。
完整安装只支持已审查的 v1.37-only-ok，检测通过且用户确认后才修改车机系统。真实车机安装结果仍需实测。
自有 APK 签名需要 JDK、Android SDK Build-Tools 和自有签名密钥。

源码同步
项目的 SDK、构建缓存、EXE 成品、APK 和签名密钥由 .gitignore 排除。GitHub 同步目录中的 C# 和 XAML 来自桌面最终 v3.2.1 源码。
