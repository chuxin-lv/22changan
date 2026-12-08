using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CarTool.Services;

namespace CarTool;

internal static class SelfTest
{
    public static async Task Run(string report, string[] options)
    {
        if (options.Length != 0 && options.Length != 3 && !(options.Length == 4 && options[3] == "online"))
            throw new ArgumentException("自测参数应为：报告路径 [JDK目录 Build-Tools目录 android.jar路径 [online]]。");
        var work = Path.Combine(Path.GetDirectoryName(report)!, ".acceptance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var android = Path.Combine(work, "android");
        Directory.CreateDirectory(android);
        Environment.SetEnvironmentVariable("ANDROID_USER_HOME", android);
        var state = new AppState(Path.Combine(work, "state"), FreePort());
        var adb = new AdbService(state);
        var apk = new ApkService(state);
        var library = new PackageLibrary(state, apk);
        var checks = new Dictionary<string, object>();
        bool cleanupComplete = false;
        try
        {
            checks["process_output_failure_cleanup"] = await ProcessTests.Run();
            checks["cluster_install_workflow_simulated"] = await ClusterInstallerTests.Run(work);
            checks["package_cache_validation"] = PackageCacheTests.Run(work);
            checks["download_boundaries"] = await DownloadBoundaryTests.Run();
            var captured = new List<string>();
            try
            {
                await Commands.Run(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell/v1.0/powershell.exe"),
                    ["-NoProfile", "-NonInteractive", "-Command", "[Console]::WriteLine('fixture-private-password'); Start-Sleep -Seconds 8"],
                    seconds: 2, secrets: ["fixture-private-password"], onOutput: captured.Add);
                throw new InvalidOperationException("进程未按超时退出。");
            }
            catch (TimeoutException)
            {
                Require(captured.Any(line => line.Contains("[已隐藏]")) &&
                    captured.All(line => !line.Contains("fixture-private-password")), "实时日志脱敏");
                checks["process_timeout_preserves_redacted_log"] = true;
            }
            using (var cancellation = new CancellationTokenSource())
            {
                var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var command = Commands.Run(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell/v1.0/powershell.exe"),
                    ["-NoProfile", "-NonInteractive", "-Command", "[Console]::WriteLine($PID); Start-Sleep -Seconds 30"],
                    cancellationToken: cancellation.Token, onOutput: line =>
                    {
                        if (int.TryParse(line, out int pid)) started.TrySetResult(pid);
                    });
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById(await started.Task.WaitAsync(TimeSpan.FromSeconds(10)));
                    cancellation.Cancel();
                    try
                    {
                        await command.WaitAsync(TimeSpan.FromSeconds(5));
                        throw new InvalidOperationException("取消后进程仍正常完成。");
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    checks["cancel_stops_running_command"] = true;
                }
                finally { cancellation.Cancel(); }
                try
                {
                    await Commands.Run("must-not-start.exe", [], cancellationToken: cancellation.Token);
                    throw new InvalidOperationException("已取消的命令仍被执行。");
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    checks["cancel_prevents_next_command"] = true;
                }
            }
            var bundled = library.Bundled();
            var metadata = await apk.Inspect(bundled.Path!);
            Require(metadata.Package == PackageLibrary.OfficialPackage && metadata.Version == bundled.Version, "内置 APK");
            checks["bundled_release"] = bundled.Version;
            // Repacking removes the APK Signing Block; also remove JAR signatures and private assets.
            string unsignedFile = Path.Combine(work, "unsigned.apk");
            using (var originalApk = ZipFile.OpenRead(bundled.Path!))
            using (var unsignedZip = ZipFile.Open(unsignedFile, ZipArchiveMode.Create))
                foreach (var entry in originalApk.Entries.Where(entry => entry.Name.Length > 0 &&
                    !entry.FullName.StartsWith("META-INF/") && !entry.FullName.StartsWith("assets/")))
                {
                    using var input = entry.Open();
                    using var output = unsignedZip.CreateEntry(entry.FullName).Open();
                    input.CopyTo(output);
                }
            var missingTools = new ToolLocations(Path.Combine(work, "no-jdk"), Path.Combine(work, "no-build-tools"));
            var unknownItem = await library.Import(unsignedFile, missingTools);
            Require(unknownItem.SignatureUnknown && !unknownItem.NeedsSignature, "签名未知状态");
            try
            {
                await apk.Verify(unknownItem, missingTools);
                throw new Exception("缺少验证工具时意外通过");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("尚未验证")) { }
            try
            {
                await adb.Install(new Device("NEVER", "device", ""), unknownItem,
                    await apk.Inspect(unsignedFile, missingTools), _ => { });
                throw new Exception("未验证的本地 APK 进入 ADB 安装");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("尚未通过验证")) { }
            checks["unknown_signature_blocked_before_adb"] = true;
            var sha = bundled.Sha256;
            Require(PackageLibrary.PublisherChecksum($"| dica-release.apk | {sha[..16]}… |\nSHA-256 (dica-release.apk) = {sha}") == sha,
                "摘要格式");
            try
            {
                PackageLibrary.PublisherChecksum($"| dica-release.apk | {sha[..16]}… |\nSHA-256 (dica-release.apk) = {new string('f', 64)}");
                throw new Exception("摘要矛盾未拒绝");
            }
            catch (InvalidOperationException) { checks["conflicting_checksums_rejected"] = true; }

            await adb.Restart();
            var original = await adb.CheckedOwner();
            Require(original != null, "本工具 ADB 未启动");
            var updates = new List<CheckLine>();
            var diagnose = await adb.Diagnose(updates.Add);
            Require(diagnose.Checks.Any(check => check.Name == "ADB 服务" && check.Status == "通过"), "连接检测");
            Require(updates.Take(5).All(check => check.Status == "待检测") &&
                diagnose.Checks.All(check => updates.Last(update => update.Name == check.Name) == check &&
                    updates.Any(update => update.Name == check.Name && update.Status == "检测中")) &&
                updates.FindIndex(check => check.Name == "内置 ADB" && check.Status == "通过") <
                    updates.FindIndex(check => check.Name == "ADB 服务" && check.Status == "检测中") &&
                diagnose.Checks.All(check => check.Status is not ("待检测" or "检测中")), "连接检测逐项上报及最终结果一致");
            checks["diagnostics_progress_updates"] = true;
            Require(Path.GetDirectoryName(adb.Executable)!.StartsWith(state.Root, StringComparison.OrdinalIgnoreCase), "ADB 稳定目录");
            checks["connection_diagnostics"] = diagnose.Checks.Select(item => new { item.Name, item.Status }).ToList();
            await TestConflict(adb, work, original!.Value);
            checks["adb_conflict_and_repair"] = true;
            using (var listener = new TcpListener(IPAddress.Loopback, 0))
            {
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var conflict = new AdbService(new AppState(state.Root, port));
                await RequireConflict(conflict);
                var conflictUpdates = new List<CheckLine>();
                var conflictResult = await conflict.Diagnose(conflictUpdates.Add);
                Require(conflictResult.Checks.Any(check => check.Name == "ADB 服务" && check.Status == "失败") &&
                    conflictResult.Checks.All(check => check.Status is not ("待检测" or "检测中")) &&
                    conflictUpdates.FindIndex(check => check.Name == "ADB 服务" && check.Status == "失败") <
                        conflictUpdates.FindIndex(check => check.Name == "Windows USB 识别" && check.Status == "检测中"),
                    "ADB 服务失败后继续逐项检测");
                checks["diagnostics_progress_after_failure"] = true;
            }
            checks["non_adb_port_protected"] = true;
            checks["diagnostics_live_ui"] = await DiagnosticsTests.Run(adb, Path.GetDirectoryName(report)!);

            if (options.Length is 3 or 4)
            {
                var tools = new ToolLocations(options[0], options[1]);
                var output = await TestSigning(state, apk, library, tools, options[2], work);
                checks["local_signing"] = output;
            }
            if (options.Length == 4 && options[3] == "online")
            {
                var cluster = new ClusterRelease(state, apk);
                var release = await cluster.Query();
                var folder = await cluster.Download(release, _ => { });
                ClusterInstaller.ValidateFiles(release, folder);
                Require(File.Exists(Path.Combine(folder, release.ApkName)) &&
                    File.Exists(Path.Combine(folder, "install_new_car.sh")), "ClusterMirror 完整附件");
                var clusterInfo = await apk.Inspect(Path.Combine(folder, release.ApkName));
                checks["cluster_release"] = new { release.Tag, clusterInfo.Package, release.Md5,
                    attachmentCount = release.Assets.Count, systemDeploymentGuide = true };
                try
                {
                    var item = new PackageItem("test", "", "", 0, null, ClusterRelease.Package, "");
                    await adb.Install(new Device("NEVER", "device", ""), item, clusterInfo, _ => { });
                    throw new Exception("ClusterMirror 意外进入通用安装");
                }
                catch (InvalidOperationException error) when (error.Message.Contains("专用部署")) { }
                var onlineItem = await library.Download(_ => { });
                Require(library.Cached()?.Sha256 == onlineItem.Sha256, "下载缓存");
                checks["online"] = new { available = true, onlineItem.Version, onlineItem.Sha256 };
            }
            else checks["online"] = "skipped";

            var window = new MainWindow(state, testing: true);
            try
            {
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var details = new ClusterDetails("v1.37-only-ok", "fixture notes", "fixture.apk", "", 29,
                    new Dictionary<string, string>());
                var clusterDialog = new ClusterWindow(new ClusterRelease(state, apk), details, state, adb, _ => { }) { Owner = window };
                try
                {
                    clusterDialog.Show();
                    clusterDialog.Width = 600;
                    clusterDialog.Height = 440;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var status = Children(clusterDialog).OfType<System.Windows.Controls.ScrollViewer>()
                        .Single(viewer => viewer.Name == "ClusterStatus");
                    ((System.Windows.Controls.TextBlock)status.Content).Text = string.Join("\n", Enumerable.Repeat("检测结果与备份路径", 20));
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var buttons = Children(clusterDialog).OfType<System.Windows.Controls.Button>().ToList();
                    var confirm = buttons.Single(button => button.Name == "InstallCluster");
                    Require(!confirm.IsEnabled && confirm.IsVisible && confirm.ActualHeight >= 30 &&
                        confirm.TranslatePoint(new Point(0, confirm.ActualHeight), clusterDialog).Y < clusterDialog.ActualHeight,
                        "完整安装确认窗口最小尺寸");
                    checks["cluster_confirmation_ui"] = true;
                }
                finally { clusterDialog.Close(); }
                Require(window.Packages.Items.Count >= 2 &&
                    !window.InstallButton.IsEnabled && window.RefreshLibraryButton.IsEnabled, "离线打开软件库");
                window.Packages.SelectedItem = window.Packages.Items.Cast<PackageItem>().Single(item => item.Package == ClusterRelease.Package);
                Require(window.InstallButton.IsEnabled && (string)window.InstallButton.Content == "完整安装"
                    && !window.SignButton.IsEnabled && window.Icon != null, "ClusterMirror 专用部署与车标");
                window.Packages.SelectedIndex = 0;
                var car = new Device("TEST-CAR", "device", "车机样本");
                window.TestConnection([car]);
                Require(window.InstallButton.IsEnabled && window.ConnectionLabel.Text == "已连接车机", "自动使用单台车机");
                window.TestWifiPage(true);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    Require(window.WifiCheckButton.IsEnabled && !window.WifiStopButton.IsEnabled, "Wi-Fi 可开始验证");
                    var verification = window.TestWifiCheck();
                    Require(!window.WifiCheckButton.IsEnabled && window.WifiStopButton.IsEnabled &&
                        !window.RefreshDeviceButton.IsEnabled && window.WifiResult.Text.Contains("正在验证"), "Wi-Fi 验证中按钮状态");
                    await window.TestWifiCheck();
                    window.WifiStopButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    Require(!window.WifiStopButton.IsEnabled, "Wi-Fi 停止后不可重复取消");
                    await verification.WaitAsync(TimeSpan.FromSeconds(5));
                    Require(window.WifiResult.Text == "已停止 Wi-Fi 验证。" && window.StatusText.Text == window.WifiResult.Text &&
                        window.WifiCheckButton.IsEnabled && !window.WifiStopButton.IsEnabled && window.RefreshDeviceButton.IsEnabled &&
                        window.ConnectionLabel.Text == "已连接车机", "Wi-Fi 停止后恢复控件且保留连接状态");
                }
                checks["wifi_cancel_and_restart"] = true;
                window.TestWifiPage(false);
                var originalRows = window.Packages.ItemsSource;
                window.Packages.ItemsSource = new[] { unknownItem };
                window.Packages.SelectedIndex = 0;
                Require(!window.InstallButton.IsEnabled && window.SignButton.IsEnabled &&
                    window.InstallHint.Text.Contains("尚未验证"), "未验证的本地 APK 安装按钮");
                var verificationDialog = new SigningWindow(apk, unknownItem, missingTools, state, _ => { }) { Owner = window };
                try
                {
                    verificationDialog.Show();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Require(verificationDialog.VerifyButton.IsEnabled && !verificationDialog.SubmitButton.IsEnabled,
                        "正式版允许验证但不允许重签名");
                }
                finally { verificationDialog.Close(); }
                window.Packages.ItemsSource = originalRows;
                window.Packages.SelectedIndex = 0;
                checks["unknown_signature_ui"] = true;
                window.TestConnection([car, new("SECOND", "unauthorized", "")]);
                Require(!window.InstallButton.IsEnabled && window.ConnectionLabel.Text.Contains("多台"), "禁止多设备安装");
                window.TestConnection([]);
                foreach (var (width, height) in new[] { (1160d, 748d), (960d, 700d), (920d, 620d) })
                {
                    window.Width = width;
                    window.Height = height;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Require(window.Packages.ActualWidth > 185 && window.Packages.ActualHeight > 100
                        && window.InstallButton.IsVisible && window.SignButton.IsVisible && window.LogText.ActualHeight > 100, "软件库布局");
                    window.TestWifiPage(true);
                    window.UpdateLayout();
                    Require(window.WifiCheckButton.IsVisible && window.WifiCheckButton.ActualHeight > 0 &&
                        window.WifiStopButton.IsVisible && window.WifiStopButton.ActualHeight > 0 &&
                        !window.WifiCheckButton.IsEnabled && !window.WifiStopButton.IsEnabled, "Wi-Fi 页布局及未连接状态");
                    window.TestWifiPage(false);
                }
                window.Width = 1160;
                window.Height = 748;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.LogText.Text = "车机工具已就绪。\n未连接车机 · 请连接数据线，并在车机允许 ADB 调试。";
                using var image = File.Create(Path.Combine(Path.GetDirectoryName(report)!, "WPF主界面预览.png"));
                var dpi = VisualTreeHelper.GetDpi(window.Workspace);
                var bitmap = new RenderTargetBitmap((int)(window.Workspace.ActualWidth * dpi.DpiScaleX),
                    (int)(window.Workspace.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                var drawing = new DrawingVisual();
                using (var canvas = drawing.RenderOpen())
                {
                    var area = new Rect(window.Workspace.RenderSize);
                    canvas.DrawRectangle(window.Background, null, area);
                    canvas.DrawRectangle(new VisualBrush(window.Workspace) { Stretch = Stretch.None }, null, area);
                }
                bitmap.Render(drawing);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(image);
                checks["wpf_layout_sizes"] = new[] { "1160x748", "960x700", "920x620" };
            }
            finally { window.Close(); }
        }
        finally
        {
            if (await adb.CheckedOwner() != null)
                (await Commands.Run(adb.Executable, ["-P", adb.Port.ToString(), "kill-server"])).RequireSuccess("清理测试 ADB");
            for (int attempt = 0; attempt < 12 && !cleanupComplete; attempt++)
            {
                try { Directory.Delete(work, true); cleanupComplete = true; }
                catch (IOException) when (attempt < 11) { await Task.Delay(200); }
            }
        }
        AppState.WriteJson(report, new { passed = true, version = "3.2.4", cleanupComplete, checks });
    }

    private static async Task TestConflict(AdbService own, string work, int ownPid)
    {
        string folder = Path.Combine(work, "other-adb");
        Directory.CreateDirectory(folder);
        foreach (string name in AppState.AdbFiles)
            File.Copy(Path.Combine(Path.GetDirectoryName(own.Executable)!, name), Path.Combine(folder, name));
        string otherExe = Path.Combine(folder, "adb.exe");
        int port = FreePort();
        var contender = new AdbService(new AppState(Path.Combine(work, "state"), port));
        Require(await contender.CheckedOwner() == null, "测试端口需空闲");
        AdbProcess? testProcess = null;
        try
        {
            (await Commands.Run(otherExe, ["-P", port.ToString(), "start-server"])).RequireSuccess("测试 ADB 服务");
            testProcess = own.OtherProcesses().Single(item => string.Equals(item.Path, otherExe, StringComparison.OrdinalIgnoreCase));
            await RequireConflict(contender);
            await own.StopOther([testProcess with { Started = 0 }]);
            Require(own.OtherProcesses().Contains(testProcess), "误停身份不匹配的 PID");
            await own.StopOther([testProcess]);
            Require(!own.OtherProcesses().Contains(testProcess) && await own.CheckedOwner() == ownPid, "停止其他 ADB");
            Require(await contender.CheckedOwner() == null, "端口释放");
            await own.Restart();
            Require(await own.CheckedOwner() is int after && after != ownPid, "本工具重启");
        }
        finally
        {
            if (testProcess != null && own.OtherProcesses().Contains(testProcess))
                await own.StopOther([testProcess]);
        }
    }

    private static async Task RequireConflict(AdbService service)
    {
        try
        {
            await service.Restart();
            throw new Exception("意外连接到其他进程占用的端口");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("占用")) { }
    }

    private static async Task<object> TestSigning(AppState state, ApkService apk, PackageLibrary library,
        ToolLocations tools, string platform, string work)
    {
        var reader = Path.Combine(state.Runtime("Reader", "apk-reader", ["aapt2.exe", "libwinpthread-1.dll"]), "aapt2.exe");
        string manifest = Path.Combine(work, "AndroidManifest.xml");
        string input = Path.Combine(work, "fixture.apk");
        string signed = Path.Combine(work, "signed.apk");
        string second = Path.Combine(work, "signed-again.apk");
        File.WriteAllText(manifest, """
            <manifest xmlns:android="http://schemas.android.com/apk/res/android" package="local.cartool.signingtest" android:versionCode="7" android:versionName="1.7">
              <uses-sdk android:minSdkVersion="25" android:targetSdkVersion="35"/>
              <application android:hasCode="false"/>
            </manifest>
            """);
        (await Commands.Run(reader, ["link", "-I", platform, "--manifest", manifest, "-o", input])).RequireSuccess("生成测试 APK");
        using (var archive = ZipFile.Open(input, ZipArchiveMode.Update))
        {
            using var resource = archive.CreateEntry("lib/arm64-v8a/libalignment_fixture.so", CompressionLevel.NoCompression).Open();
            resource.Write(new byte[64]);
        }
        var item = await library.Import(input, tools);
        Require(item.NeedsSignature, "未签名 APK 提示");
        var key = new SigningKey(Path.Combine(work, "test-key.p12"), "release", Guid.NewGuid().ToString("N"), "");
        await apk.CreateKey(key, tools);
        var first = await apk.Sign(item, signed, key, tools, _ => { });
        var signedItem = await library.Import(signed, tools);
        Require(!signedItem.SignatureUnknown && !signedItem.NeedsSignature, "已验证签名状态");
        string originalSignedHash = AppState.HashFile(signed);
        await apk.Verify(signedItem, tools);
        Require(AppState.HashFile(signed) == originalSignedHash, "验证现有签名修改了 APK");
        try
        {
            await apk.Verify(item, tools);
            throw new Exception("未签名 APK 意外验证通过");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("未签名或签名无效")) { }
        var nextKey = key with { File = Path.Combine(work, "test-next.p12") };
        await apk.CreateKey(nextKey, tools);
        var output = await apk.Sign(await library.Import(signed, tools), second, nextKey, tools, _ => { });
        Require(output is { Verified: true, V1: true, V2: true, V3: false }
            && output.Fingerprint.Length == 64 && output.Fingerprint != first.Fingerprint, "签名复核");
        Require(item.Sha256 == AppState.HashFile(input), "源 APK 被修改");
        Require(!File.Exists(second + ".idsig"), "意外产生 v4 签名");
        return new { aligned16KB = true, output.V1, output.V2, output.V3, reSigned = true, originalUnchanged = true };
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private static void Require(bool passed, string title)
    {
        if (!passed) throw new InvalidOperationException("自测失败：" + title);
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Children(child)) yield return descendant;
        }
    }
}
