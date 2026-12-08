# 全项目审查、修复及验收报告

审查日期：2026-12-08。项目：`D:\GPT\车机\22changan`。基线提交：`2d4383b`，应用版本 3.2.4。本轮由当前主会话串行执行，没有提交或推送代码，没有对真实车机执行安装、写入或重启。

## 当前结论

当前环境可执行的源码审查、修复、发布构建、完整回归及全局二次复审均已完成并通过，在线失败故障注入也确认了失败状态正确传播。真实车机验收和第三方二进制内部安全审计仍存在阻塞，不能宣布其通过。

本轮新确认 **4 项问题：中等 3 项、低 1 项**，均已修复并复审。没有新确认的严重/高危源码缺陷，也没有已确认而未修复的严重源码问题。历史报告中的旧缺陷不重复计入本轮数量。新增输入边界测试作为覆盖补充，不算已发现缺陷。

## 覆盖清单与不适用项

检查基线全部 42 个 Git 跟踪文件，并复核本轮新增文件；`.sdk`、`bin`、`obj`、`artifacts` 是 SDK/构建缓存/测试证据，不作为业务源码重复审查。二进制资源仅检查引用、文件摘要、可运行版本和使用边界，没有声称逆向审计其内部实现。

| 编号 | 模块 / 文件覆盖 | 审查内容及结果 |
|---|---|---|
| A01 | `CarTool.csproj`、`App.xaml.cs`、`.gitignore`、`.gitattributes` | WPF 单进程入口、资源绑定、默认编译范围、目标框架；界面调用服务，安装 transport 可替换；基线和最终构建均成功，无需大规模重构 |
| A02 | `Services/AppState.cs`、`Services/AdbService.cs` | 子进程参数、取消/超时、日志脱敏、端口归属、PID/启动时间复核、唯一授权设备、安装重试；修复 F01，真实本机 ADB 独立端口测试通过 |
| A03 | `Services/PackageLibrary.cs`、`Services/ClusterRelease.cs`、`Assets/Packages/manifest.json` | 缓存异常字段、下载上限、超时、HTTPS 跳转白名单、摘要和版本契约、临时文件/缓存发布；边界和在线校验通过 |
| A04 | `Services/ApkService.cs` | APK 元数据、拆分包拒绝、私密资源限制、签名三态、输入文件共享锁、禁止覆盖、临时密钥/签名文件清理；真实工具链验证通过 |
| A05 | `Services/ClusterInstaller.cs`、`ClusterInstallerTests.cs` | 平台预检、唯一设备、root、备份、身份/启动周期、原文件状态、安装互斥、恢复记录、重启验收；55 个模拟场景通过 |
| A06 | `Assets/Installer/install_safe_car.sh`、`Assets/Installer/install_new_car.sh`、`Tests/installer-safety.sh` | 完整暂存、同分区原子替换、回滚核对、标签、失败清理、重复安装、异常信号；实际安全脚本 20 场景通过。官方原始脚本仅作摘要对照，不是工具实际执行脚本 |
| A07 | `MainWindow.xaml` / `.cs`、`DiagnosticsWindow.xaml` / `.cs`、`SigningWindow.xaml` / `.cs`、`ClusterWindow.cs`、`App.xaml`、`WindowAppearance.cs` | 所有页面/按钮事件、忙碌状态、取消、错误提示、签名与安装保护、窗口关闭、最小尺寸；UI 自测和实际渲染图检查通过 |
| A08 | `打包.ps1`、`准备离线资源.ps1`、`README.txt`、`使用说明.txt`、`THIRD_PARTY_NOTICES.txt`、`ClusterMirror审查记录.txt` | 离线资源固定摘要、PowerShell 5.1、单文件自包含发布、说明一致性；修复 F02。第三方来源未确认项独立保留 |
| A09 | 数据库 / Web | **不适用**：没有数据库、SQL、ORM、服务端 API、Web 页面或账号权限系统，因此 Oracle/SQL Server、SQL 注入、事务隔离、N+1、XSS/CSRF、Web 分页/会话测试无对应对象。设备授权及系统写入保护已在 A02/A05 覆盖 |
| A10 | `SelfTest.cs`、`Tests/PackageCacheTests.cs`、`Tests/DiagnosticsTests.cs`及新增测试 | 验收结果真实性、参数契约、全局交叉检查；修复 F03/F04，最终发布产物全套回归通过，故障注入结果见下文 |
| A11 | 实车完整业务流程 | **存在阻塞**：没有已授权且具备恢复条件的真实测试车机；未验证普通 APK 实装、系统安装、开机恢复、投屏及长时间实车稳定性 |
| A12 | `Assets/Adb/*`、`Assets/Reader/*`、离线及在线 APK | **存在阻塞**：缺少对应源码、完整构建来源及上游许可包；只能记录本地版本、摘要和功能测试。品牌 `Assets/Brand/logo-pic1.png`、`univ.png`、`univ.ico` 已检查引用/显示，商标归属保留在声明中 |

UI 列表目前没有需求定义的搜索、筛选、排序或分页，不以未要求的新增功能作为缺陷。CLI 和服务层接口已核对；本项目没有前后端 HTTP 数据契约。

## 问题、根因与修复复审

| 编号 / 级别 | 根因和影响 | 修复 | 复审证据 |
|---|---|---|---|
| F01 / 中等 | `Commands.Run` 先等待进程，再观察输出任务。输出回调抛异常后停止消费流，子进程仍运行，最后把原错误变成超时 | 同时监视进程退出和两条输出任务；任意失败终止进程树、取消并观察读取任务，在清理后保留原错误 | `process-before.log` 真实 PowerShell 子进程复现 TimeoutException；`process-after.log` 和最终 EXE 自测确认原异常保留、子进程退出；原超时/取消/脱敏测试继续通过 |
| F02 / 低 | 依赖声明沿用 Python 版本，误称包含 Tcl/Tk/PyInstaller，同时未明确 aapt2/DLL 的来源限制 | 更正为当前 .NET/WPF、自行提供 JDK/Build-Tools；明确内置二进制来源未核实 | 对照 csproj 的嵌入资源和实际构建；核实 [.NET 许可](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT) 与[第三方声明](https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT)链接；PS5.1 发布通过。没有据此宣称许可审计完成 |
| F03 / 中等 | 指定 online 后，DiPlay 下载异常只记 available=false，仍把总结果写成 passed=true | 显式请求的在线检查失败直接传播，统一返回失败报告和非零退出码 | 最终 EXE 在线成功路径通过；隔离副本只在 DiPlay 下载调用处注入异常，实际返回退出码 1 和 passed=false，见 `online-failure-self-test.json` |
| F04 / 中等 | 无效自测参数静默跳过签名/在线检查；缺少报告参数会启动普通 UI；失败报告不可写会再次抛异常 | 进入自测模式即校验参数数量和 online 拼写；缺少路径返回 1；报告写入失败仍可靠退出并写 stderr | `Tests/self-test-cli.ps1` 在 Windows PowerShell 5.1 执行 4 项真实进程测试：缺少报告、工具参数不全、online 拼错、报告路径为目录；退出码及可写失败 JSON 全通过 |

F01 影响所有外部工具调用，已重新运行 ADB、签名和安装模拟集成。F04 影响启动，重新检查入口与 CLI。F03 影响验收，重新运行实际在线下载。没有修改正常安装业务规则、签名标准或系统脚本。

## 修改文件清单

以下均位于已确认的 PROJECT_ROOT，未删除业务功能或文件。

| 精确路径 | 类型与变更 |
|---|---|
| `D:\GPT\车机\22changan\Services\AppState.cs` | 修改：子进程输出异常传播与资源回收 |
| `D:\GPT\车机\22changan\App.xaml.cs` | 修改：自测入口及失败报告处理 |
| `D:\GPT\车机\22changan\SelfTest.cs` | 修改：自测参数验证、在线失败传播、新测试接入 |
| `D:\GPT\车机\22changan\THIRD_PARTY_NOTICES.txt` | 修改：当前交付依赖说明和来源边界 |
| `D:\GPT\车机\22changan\README.txt` | 修改：明确自测参数、失败行为及审查记录入口 |
| `D:\GPT\车机\22changan\Tests\ProcessTests.cs` | 新增：真实子进程回调异常和退出验证 |
| `D:\GPT\车机\22changan\Tests\DownloadBoundaryTests.cs` | 新增：6 类非预期 URL、4 类摘要异常、大小边界 |
| `D:\GPT\车机\22changan\Tests\self-test-cli.ps1` | 新增：4 项 CLI 异常路径回归；UTF-8 BOM 兼容 PS5.1 |
| `D:\GPT\车机\22changan\AUDIT_PROGRESS.md` | 新增：阶段状态、问题根因、验证证据与阻塞 |
| `D:\GPT\车机\22changan\AUDIT_REPORT.md` | 新增：本报告 |

忽略目录中的复现 harness、日志、隔离故障副本、截图及成品保存在 `artifacts/audit`、`artifacts/installer-safety`、`artifacts/publish`；这些不是业务代码。生产源码没有注入测试故障。

## 编译与测试依据

测试证据相对路径以项目根目录为基准。关键命令如下（PowerShell）：

```powershell
.\.sdk\dotnet.exe build -c Release --no-restore
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File .\打包.ps1
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File Tests/self-test-cli.ps1
& 'C:/Program Files/Git/bin/bash.exe' Tests/installer-safety.sh
& './artifacts/publish/车机连接安装工具.exe' --self-test "$PWD/artifacts/audit/final-self-test.json" "$PWD/.sdk/java/jdk-21.0.13.1+2" "$PWD/.sdk/android/android-15" "$PWD/.sdk/android/android-35/android.jar" online | Out-Null
.\.sdk\dotnet.exe list CarTool.csproj package --include-transitive --vulnerable --format json
git diff --check
```

| 验证 | 实际结果 / 证据 |
|---|---|
| Release 编译 | 0 警告、0 错误；`artifacts/audit/final-build.log` |
| Windows PowerShell 5.1 发布 | 成功生成自包含 win-x64 单文件 EXE；`artifacts/audit/final-publish.log` |
| 最终成品完整自测 | 退出码 0，passed=true、cleanupComplete=true；[完整 JSON](artifacts/audit/final-self-test.json) |
| 安装状态机 | 55 个场景通过，包含失败/恢复锁/标签/再次重启/设备变化 |
| 实际安全 shell 脚本 | 20 个隔离场景通过；[日志](artifacts/audit/installer-safety.log) |
| 缓存及下载边界 | 正常缓存可用、12 项异常缓存拒绝；10 项 URL/摘要异常和大小上下界通过 |
| ADB / 进程 | 独立端口、其他 ADB 身份校验、非 ADB 占用保护、取消/超时/日志脱敏和回调异常退出通过 |
| APK 实际签名 | JDK 21.0.13.1+2、Android Build-Tools 35；16KB 对齐、v1/v2、换密钥重签、原文件不变、仅验证及未签名拒绝通过 |
| 在线发布资源 | ClusterMirror v1.37-only-ok 的 8 个附件、固定脚本摘要/元数据/MD5 通过；DiPlay 0.2.33-hud-release 下载及 SHA-256 核对通过 |
| UI | 主界面 1160×748、960×700、920×620；诊断窗口最小布局及逐项进度、重复操作、Wi-Fi 取消、签名状态、完整安装确认通过；[主界面](artifacts/audit/WPF主界面预览.png)、[检测进度](artifacts/audit/连接检测逐项进度.png)已目视检查 |
| CLI 异常 | 4 项通过；`artifacts/audit/cli-validation-ps51.log`，失败 JSON 位于 `artifacts/audit/cli/` |
| 显式在线检查失败 | 在 `artifacts/audit/online-fault` 隔离副本中，将 DiPlay 下载调用替换成带 `AUDIT_INJECTED_DIPLAY_DOWNLOAD_FAILURE` 的异常任务；运行同样的完整自测后退出码 1、passed=false 且错误匹配；[失败报告](artifacts/audit/online-failure-self-test.json)、[日志](artifacts/audit/online-failure.log)。这属于失败传播故障注入，不代表实际服务器故障 |
| NuGet | 无 PackageReference；命令没有列出包依赖漏洞，不覆盖框架/内置原生二进制，见 `nuget-vulnerabilities.json` |
| 源码格式 | `git diff --check` 通过 |

最终 EXE：`artifacts/publish/车机连接安装工具.exe`。
SHA-256：`018192BE486C33095C2DDFC8556B102B497ADAC3F7DC8F890F729E36896D8550`。
文件仍标记 3.2.4，不应仅凭版本号与此前成品混用；本次身份以上述摘要为准。

全局二次复审再次对照全部 42 个基线文件及新增文件，复核签名状态/按钮/安装保护、下载缓存/元数据、电脑端安装契约/内置脚本、故障报告/进程退出关系。A01/A02/A03 因修复重新打开并完成回归；其余有关模块在最终产物测试中回归。最后一次复审未发现新的可确认缺陷。测试副本与生产源码已核对，生产自测仅成功路径调用实际下载，未含注入异常。

## 安全、性能及剩余边界

F01 缩短异常后的子进程存活时间，避免日志通道停止消费导致命令等待。下载流具有硬上限，JSON 有 1MB 上限，缓存/暂存使用独立目录，UI 日志限制显示长度；没有数据库性能项。本轮没有做持续数小时/数天压力或内存曲线测试，不能承诺长期无泄漏。

所有车机 shell 插值均来自固定路径或校验过的标识，普通进程参数使用 ArgumentList；签名密码经环境传递且输出脱敏。系统安装需要车型、root、用户确认，未知执行状态保留锁。正常签名/下载/UI 自测没有发现新增的权限绕过问题。

剩余事项：

1. **实车阻塞**：USB 识别及授权在无车机环境中显示“注意”，这属于真实硬件未具备，不是通过。普通 APK 实装、实际 Android 9 SELinux、投屏、重启和断电恢复均需可恢复的测试车机另行验收。
2. **二进制来源阻塞**：ADB 自报 37.0.1-15733141，aapt2 自报 2.20-13193326；记录在本轮清单，精确文件 SHA-256 见 `artifacts/audit/binary-inventory.json`。自报版本和摘要不能证明来源可信，缺少源码/上游许可包时不能补造结论。
3. 发布者提供的 DiPlay SHA-256 前缀及 ClusterMirror MD5 只能按当前发布协议校验，没有独立发布签名或固定证书身份保证。本轮未擅自更改发布协议，也没有将它描述为完整供应链安全证明。
4. 官方原始 `install_new_car.sh` 为固定摘要对照资源，历史上已知不具备恢复保护；工具实际执行内置安全脚本。直接运行下载的官方附件仍具有文档所述风险，不能把其结果混入本工具安全安装验收。
5. 三个系统文件的逐项原子替换不等于跨文件断电事务，应用数据区也不随系统文件回滚。无法通过纯 PC 模拟消除此硬件边界。
6. 当前仅在本机 Windows x64 与实际 DPI 下验收；其他 Windows 版本、跨显示器 DPI、高对比度和长时间运行没有完成实测。

本地可验证部分具备可重复的构建与回归依据；面向真实车机的最终质量结论仍须以 A11/A12 的补充验证为条件。

## 用户反馈后的入口恢复与同步

用户随后授权“同步 GitHub”，并指出“一键获取最新版”按钮不可见。核查后确认原下载动作仍由“刷新软件库”触发，但按钮名称没有明确表达获取最新版的功能。本次将该入口恢复为绿色“一键获取最新版”，添加无需连接车机即可获取 DiPlay 最新正式版、同步 ClusterMirror 发布信息的说明，并更新运行提示及使用说明。下载和校验逻辑保持原有契约。

补充修改：`D:\GPT\车机\22changan\MainWindow.xaml`、`D:\GPT\车机\22changan\MainWindow.xaml.cs`、`D:\GPT\车机\22changan\使用说明.txt`；进度与本报告同步更新。此项为用户反馈后的 UI 可发现性修正，独立于上文已完成审查确认的 4 项问题。

当前旧程序仍在运行，因此新产物发布到 `artifacts/publish-latest/车机连接安装工具.exe`，未覆盖正在运行的文件。发布构建通过，证据 `artifacts/audit/latest-button-build.log`。SHA-256：`10726948AADC96215CC8DBB185F97BB2D09BEEF4D8AE11BDA7D72401258F3B58`。新成品现有自测退出码 0、passed=true、cleanupComplete=true，三种窗口尺寸及实际渲染图复核通过，证据 [UI 修正回归](artifacts/audit/latest-button/self-test.json) 和[新版界面](artifacts/audit/latest-button/WPF主界面预览.png)。本次仅调整入口及文案，签名/下载服务没有代码变化，完整签名及在线验收仍使用上文 `final-self-test.json` 证据。

GitHub 目标为 `chuxin-lv/22changan` 的 `main`，本轮源码、回归测试和审查文档按用户后续明确授权同步。SDK、EXE、APK、签名密钥及本地测试证据继续由既有 `.gitignore` 管理；上文“未提交/未推送”描述的是最初审查阶段。具体同步提交以 Git 提交历史为准。
