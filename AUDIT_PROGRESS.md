# 全项目审查进度

日期：2026-12-08。PROJECT_ROOT：`D:\GPT\车机\22changan`。
审查阶段用户授权：全项目审查、修复及本地验证，不修改真实车机。后续用户明确要求同步 GitHub，并反馈“一键获取最新版”按钮不可见，授权修复入口并同步。当前主会话串行执行，不调用子代理。

## 执行和恢复约定

逐项审查 → 根因确认 → 修复 → 测试 → 复审；失败继续当前项。后续变更影响前项时重新打开回归。状态仅使用用户指定状态。历史报告仅作线索，当前结论以本轮证据为准。
构建、运行报告与隔离测试输出保存在 `artifacts/audit/`。数据库、Web API、浏览器安全项无对应实现，不伪造测试。

| 编号 | 模块 | 范围 | 状态 | 复审次数 | 最终验收结论 / 阻塞 |
|---|---|---|---|---|---|
| A01 | 架构与基线 | 文件覆盖、依赖、构建、资源、启动入口 | 已通过 | 2 | F04 启动入口变更后 CLI 四项异常及最终 EXE 全套回归通过 |
| A02 | 进程与 ADB | 超时取消、资源释放、端口、唯一设备、普通安装 | 已通过 | 2 | F01 单项、服务集成及最终成品 ADB/取消/超时回归通过 |
| A03 | 软件库及下载 | 缓存、清单、重定向、大小/摘要、并发、异常数据 | 已通过 | 2 | 边界、缓存、两项实际在线资源及 DiPlay 失败注入通过 |
| A04 | APK 与密钥 | 元数据、签名验证、对齐、密钥保护、输入校验 | 已通过 | 1 | 真实生成密钥、签名/重签/仅验证、16KB 对齐及源文件不变测试通过 |
| A05 | 系统安装状态机 | 预检、身份、备份、锁、恢复、重启验收 | 已通过 | 1 | 代码复核及 55 个模拟场景通过；实车独立列为阻塞 |
| A06 | 设备脚本 | 原子替换、回滚、SELinux、故障注入、重复安装 | 已通过 | 1 | 实际内置脚本 20 个隔离故障注入场景通过 |
| A07 | WPF 界面 | 全部窗口、事件、忙碌状态、错误反馈、尺寸 | 已通过 | 1 | 四个窗口源代码、事件、现有 UI 自测及两张实际渲染图复核通过 |
| A08 | 安全性能及部署 | 依赖、安全边界、日志、构建脚本、文档 | 已通过 | 1 | F02 声明更正；PS5.1 发布成功；NuGet 无包依赖；二进制来源另列 A12 |
| A09 | 数据库 / Web | SQL、事务、Oracle/SQL Server、HTTP 服务、XSS/CSRF | 不适用 | 0 | 无数据库、ORM、服务端或浏览器页面 |
| A10 | 全局交叉验收 | 文件遗漏、跨模块契约、完整测试、发布、启动 | 已通过 | 2 | 42 个基线文件及本轮新增文件交叉复审完成；4 项问题修复并验证；最终成品 passed=true、cleanupComplete=true |
| A11 | 真实车机验收 | 安装、系统写入、重启、断电恢复、投屏及硬件兼容性 | 存在阻塞 | 0 | 缺少已授权且可恢复的真实测试车机 |
| A12 | 第三方二进制 | adb/aapt2/DLL/APK 源码及可复现来源、安全与许可完整性 | 存在阻塞 | 0 | 已记录本地版本和摘要，缺少对应源码及完整上游证明 |
| A13 | 后续 UI 反馈 | 恢复“一键获取最新版”入口、构建及布局回归 | 已通过 | 1 | 绿色入口、提示及说明已恢复；新成品自测 passed=true、cleanupComplete=true；三种尺寸及渲染图复核通过 |

## 问题与阶段证据

### F01（中等）：输出回调异常被掩盖且进程继续运行

根因：`Commands.Run` 先等进程结束，再读取输出任务异常；回调失败后输出流停止消费，长时间进程只能等超时。
修复：同时监视进程退出与两个输出任务，任意失败立即终止进程树、取消并观察读取任务，保留原异常。
修改：`Services/AppState.cs`、`Tests/ProcessTests.cs`、`SelfTest.cs`（均相对 PROJECT_ROOT）。
证据：`dotnet run --project artifacts/audit/process-harness`，修复前 `process-before.log` 返回 TimeoutException；修复后 `process-after.log` 通过，核对原异常与子进程退出。
基线全套：`dotnet bin/Release/net10.0-windows/车机连接安装工具.dll --self-test artifacts/audit/baseline-self-test.json`，passed=true、cleanupComplete=true。

### A03 复审

确认临时下载目录唯一、最终缓存原子替换；所有 HTTPS 跳转重新校验主机/端口/用户信息；附件及 JSON 流量有上限、超时；APK 摘要和元数据再次核对。新增 `Tests/DownloadBoundaryTests.cs` 接入 `SelfTest.cs`，隔离服务测试命令 `dotnet run --project artifacts/audit/service-harness -- artifacts/audit/cache-fixture` 通过，证据 `download-boundaries.log`。发布者仅提供 SHA-256 前缀或 MD5 的信任强度边界在报告中披露，不修改发布协议。

### A04 / A05 复审

`services-build.log` 构建成功；`services-self-test.json` passed=true、cleanupComplete=true。命令：项目 `.sdk/dotnet.exe` 运行 Release DLL，参数 `--self-test`、报告绝对路径、`.sdk/java/jdk-21.0.13.1+2`、`.sdk/android/android-15`、`.sdk/android/android-35/android.jar`（各目录使用绝对路径）。
签名实测覆盖 v1/v2、v3/v4 禁用、换密钥重签、仅验证不改源文件、缺少工具和无签名拒绝。复查密码仅经子进程环境传递且脱敏，不写配置；源文件锁定，目标文件禁止覆盖。
安装复查覆盖全部 `Services/ClusterInstaller.cs`、`ClusterInstallerTests.cs`，55 个场景验证设备变更、root、备份、未知脚本状态、恢复锁、标签、重启/服务变化；通过仅指代码与模拟，不包含实车兼容性。

### A06 / A07 复审

`C:/Program Files/Git/bin/bash.exe Tests/installer-safety.sh`：20 场景通过（`installer-safety.log`）。包含重复安装、CRLF、SELinux、备份/写入/摘要/rename/权限/标签失败、数据区安装失败、恢复失败/假成功、首次安装及三处替换后信号中断。使用本地重定向路径及替代设备命令，绝不连接真实车机。
WPF 自测与人工查看生成图片通过：主窗口三个尺寸、诊断窗口最小尺寸及逐项进度、重复触发阻止、Wi-Fi 取消/重试、未知签名禁止安装、系统安装确认窗口。检查全部 XAML 和事件处理器，没有需要实现的搜索/分页功能，也没有对应无效按钮。Windows 高对比度、跨设备 DPI 和实车交互不在已验证结论中。

### F02（低）：第三方声明与当前交付不符

`THIRD_PARTY_NOTICES.txt` 仍宣称包含旧版 Python/Tcl/Tk/PyInstaller，且遗漏 aapt2/DLL 来源限制。已改为当前 .NET/WPF、自行提供 JDK/Build-Tools 的实际情况，并明确二进制来源尚未核实。官方 .NET 许可及声明链接已访问核实；这不代表完成第三方许可审计。
`powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File .\打包.ps1` 成功，见 `deployment-build.log`。NuGet 检查见 `nuget-vulnerabilities.json`（无 PackageReference，不等于内置原生组件无漏洞）；原生组件摘要见 `binary-inventory.json`。

### F03 / F04（中等，已修复并复审通过）

F03：指定 online 后，DiPlay 下载异常被捕获并仅记录 available=false，总报告仍 passed=true。
F04：自测参数数量不符或末尾 online 拼错时静默跳过签名/在线测试；仅传 --self-test 时意外启动普通窗口。失败报告无法写入时，异常处理内再次抛异常。
修复：`SelfTest.cs` 验证完整参数契约，显式 online 下载失败直接传播；`App.xaml.cs` 统一进入自测模式并确保失败返回 1，报告无法写入时写 stderr，不启动普通 UI。
新增 `Tests/self-test-cli.ps1`：缺少报告、工具参数不全、online 拼错、报告路径为目录四项退出码及失败 JSON 检查均通过；脚本兼容 Windows PowerShell 5.1，已实际运行，证据 `cli-validation-ps51.log`。
最终生产源码 `final-build.log`：0 警告/错误；`final-publish.log`：PS5.1 单文件发布成功。未修改版本号，最终文件身份以 SHA-256 为准。

### 全局二次复审与验收

- 最终生产 EXE 自测：`artifacts/audit/final-self-test.json`，退出码 0，passed=true、cleanupComplete=true。包含 55 个安装模拟、缓存/输入边界、真实 APK 签名、ADB 独立端口、WPF 交互及三个布局尺寸。
- 实际网络校验：ClusterMirror v1.37-only-ok 的 8 个附件通过；DiPlay 0.2.33-hud-release 下载并匹配发布摘要。
- F03 失败路径：在 `artifacts/audit/online-fault` 的隔离源码副本内，仅将 online 分支的 DiPlay 下载调用替换为 `Task.FromException<PackageItem>(new IOException("AUDIT_INJECTED_DIPLAY_DOWNLOAD_FAILURE"))`，其余代码照原样构建运行。结果退出码 1、passed=false、报告包含注入错误；见 `online-failure-self-test.json`、`online-failure.log`。生产源码与成品无故障注入。
- 全部跟踪文件及本轮新增测试/文档再次逐项核对，检查安装脚本与电脑端常量、签名状态与 UI、缓存摘要、失败报告和源文件保护，未发现新的可确认问题。`git diff --check` 通过。
- F01/F04 影响 A01/A02，F03 影响 A03，均重新打开并完成回归。A04/A05/A07 在最终成品中同步回归；A06 脚本没有再修改，其已通过的 20 场景结果继续有效。
- 交付 `AUDIT_REPORT.md`；本轮确认 4 项（中等 3、低 1）均修复并复审，无已知未解决的严重源码问题。A11/A12 保留阻塞，不能将其视为已验收。
- 最终成品 SHA-256：`018192BE486C33095C2DDFC8556B102B497ADAC3F7DC8F890F729E36896D8550`；未提交、未推送 Git。

## 验证边界

后续 UI 修正使用现有自测回归：`artifacts/audit/latest-button/self-test.json`（退出码 0）。本次未再次运行签名/在线分支，下载服务无代码变化，原完整在线及签名证据仍见 `final-self-test.json`。新版独立产物及摘要见报告“用户反馈后的入口恢复与同步”；源码、测试和文档按后续授权同步至 `origin/main`。

- 真实车机安装、重启、断电恢复、Android SELinux 及投屏效果尚未验证；仅可运行隔离模拟和脚本故障注入。
- 内置 adb/aapt2/DLL 及外部 APK 没有对应源码，无法宣布其内部实现完成源码审计。
