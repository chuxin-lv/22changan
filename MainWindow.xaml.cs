using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CarTool.Services;
using Microsoft.Win32;

namespace CarTool;

public partial class MainWindow : Window
{
    private readonly AppState state;
    private readonly AdbService adb;
    private readonly ApkService apk;
    private readonly PackageLibrary library;
    private readonly ClusterRelease cluster;
    private ClusterDetails? clusterDetails;
    private readonly string logFile;
    private readonly List<PackageItem> local = [];
    private PackageItem? downloaded;
    private PackageItem? bundled;
    private Device? target;
    private bool busy;
    private CancellationTokenSource? wifiCancellation;
    private bool logWarning;
    private ToolLocations tools = new();
    private readonly bool testing;

    public MainWindow() : this(new AppState()) { }

    internal MainWindow(AppState state, bool testing = false)
    {
        this.state = state;
        this.testing = testing;
        adb = new(state);
        apk = new(state);
        library = new(state, apk);
        cluster = new(state, apk);
        logFile = Path.Combine(state.Logs, $"{DateTime.Now:yyyyMMdd-HHmmss}-wpf.log");
        InitializeComponent();
        WindowAppearance.UseDarkTitleBar(this);
        Loaded += Initialize;
        Closing += (_, args) => { if (busy) args.Cancel = true; };
        Controls();
    }

    private async void Initialize(object sender, RoutedEventArgs e)
    {
        Loaded -= Initialize;
        try { bundled = library.Bundled(); }
        catch (Exception error) { Log(error.Message); }
        downloaded = library.Cached();
        RenderLibrary();
        Log("车机工具已就绪。");
        if (!testing) await RefreshDevices();
    }

    private async Task Run(string working, Func<Task> action, bool connectionOperation = false)
    {
        if (busy) return;
        busy = true;
        StatusText.Text = working;
        Controls();
        try { await action(); }
        catch (Exception error)
        {
            string message = error is OperationCanceledException or TimeoutException
                ? "操作超时，请检查连接后重试。" : error.Message;
            if (connectionOperation) RenderConnection([], message);
            StatusText.Text = message;
            Log(message);
        }
        finally
        {
            busy = false;
            Controls();
        }
    }

    private void Log(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => Log(message));
            return;
        }
        string line = $"{DateTime.Now:HH:mm:ss}  {message}\n";
        LogText.AppendText(line);
        if (LogText.Text.Length > 120_000)
            LogText.Text = LogText.Text[^100_000..];
        LogText.ScrollToEnd();
        try
        {
            Directory.CreateDirectory(state.Logs);
            File.AppendAllText(logFile, line, Encoding.UTF8);
            logWarning = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!logWarning) LogText.AppendText("无法写入日志目录，仍可查看和导出当前日志。\n");
            logWarning = true;
        }
    }

    private void Controls()
    {
        var item = Packages.SelectedItem as PackageItem;
        RefreshDeviceButton.IsEnabled = DiagnosticsButton.IsEnabled = ImportButton.IsEnabled =
            RefreshLibraryButton.IsEnabled = !busy;
        WifiCheckButton.IsEnabled = !busy && target != null;
        WifiStopButton.IsEnabled = busy && wifiCancellation is { IsCancellationRequested: false };
        bool special = item?.Package == ClusterRelease.Package;
        InstallButton.IsEnabled = !busy && (special || target != null && item != null && !item.NeedsSignature && !item.SignatureUnknown);
        SignButton.IsEnabled = !busy && item is { IsLocal: true } && !special;
        SignButton.Content = item?.Package == PackageLibrary.OfficialPackage ? "验证签名" : "验证 / 签名";
        InstallButton.Content = special ? "完整安装" : item is { IsOnline: true } ? "下载并安装" : "一键安装";
        PackageTitle.Text = item?.Name ?? "请选择安装包";
        PackageTitle.ToolTip = item?.Path ?? item?.Name;
        PackageDetail.Text = item?.Summary ?? "";
        InstallHint.Text = special ? "仅指定车型实测。完整部署涉及车机系统分区。" : item is { SignatureUnknown: true }
            ? "签名尚未验证，请先选择验证工具。" : item is { NeedsSignature: true } ? "APK 待签名" :
            target == null ? "连接一台已授权车机后即可安装。" : "";
    }

    private void RenderConnection(IReadOnlyList<Device> devices, string? error = null)
    {
        Device? current = AdbService.Target(devices);
        if (target?.Serial != current?.Serial) WifiResult.Text = "尚未验证车机 Wi-Fi";
        target = current;
        string tone = current != null ? "AccentBrush" : devices.Count > 0 || error != null ? "WarningBrush" : "MutedBrush";
        ConnectionDot.Fill = (Brush)FindResource(tone);
        (ConnectionLabel.Text, ConnectionDetail.Text) = (devices.Count, current, error) switch
        {
            (_, _, not null) => ("连接异常", error),
            (_, not null, _) => ("已连接车机", $"{(current.Model.Length > 0 ? current.Model : "ADB 已授权")} · {current.Serial}"),
            (> 1, _, _) => ("检测到多台设备", "请仅保留要操作的车机，再刷新设备。"),
            (1, _, _) when devices[0].State == "unauthorized" => ("等待车机授权", "请在车机上允许 ADB 调试。"),
            (1, _, _) => ("车机未就绪", $"ADB 状态 {devices[0].State}，请检查车机和数据线。"),
            _ => ("未连接车机", "请连接数据线，并在车机允许 ADB 调试。")
        };
        Log(ConnectionLabel.Text + " · " + ConnectionDetail.Text);
        Controls();
    }

    private async Task RefreshDevices() => await Run("正在读取 ADB 设备…", async () =>
    {
        RenderConnection(await adb.Devices());
        StatusText.Text = "已刷新车机连接状态。";
    }, connectionOperation: true);

    private async void RefreshDeviceClick(object sender, RoutedEventArgs e) => await RefreshDevices();

    private void DiagnosticsClick(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var dialog = new DiagnosticsWindow(adb, Log) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Result is { } report)
        {
            var failure = report.Checks.FirstOrDefault(check => check.Name == "ADB 服务" && check.Status == "失败");
            RenderConnection(report.Devices, failure?.Detail);
            StatusText.Text = "连接检测完成。";
        }
    }

    private void ShowLibrary(bool show)
    {
        LibraryPage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        WifiPage.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        LibraryTab.Style = (Style)FindResource(show ? "Primary" : typeof(Button));
        WifiTab.Style = (Style)FindResource(show ? typeof(Button) : "Primary");
    }

    private void LibraryClick(object sender, RoutedEventArgs e) => ShowLibrary(true);
    private void WifiClick(object sender, RoutedEventArgs e) => ShowLibrary(false);

    private async void WifiCheckClick(object sender, RoutedEventArgs e) => await CheckWifi();

    private void WifiStopClick(object sender, RoutedEventArgs e)
    {
        if (wifiCancellation is not { IsCancellationRequested: false } cancellation) return;
        cancellation.Cancel();
        StatusText.Text = WifiResult.Text = "正在停止 Wi-Fi 验证…";
        Controls();
    }

    private async Task CheckWifi()
    {
        if (busy || target is not { } device) return;
        using var cancellation = new CancellationTokenSource();
        wifiCancellation = cancellation;
        try
        {
            await Run("正在验证车机 Wi-Fi…", async () =>
            {
                WifiResult.Text = "正在验证车机 Wi-Fi…";
                try
                {
                    var addresses = await adb.Wifi(device, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    WifiResult.Text = addresses.Count == 0 ? "未读取到 Wi-Fi IPv4 地址。" : "Wi-Fi 已连接 · " + string.Join("、", addresses);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    WifiResult.Text = "已停止 Wi-Fi 验证。";
                }
                catch (Exception error)
                {
                    string message = error is OperationCanceledException or TimeoutException
                        ? "操作超时，请检查连接后重试。" : error.Message;
                    RenderConnection([], message);
                    WifiResult.Text = message;
                }
                StatusText.Text = WifiResult.Text;
                Log(WifiResult.Text);
            });
        }
        finally
        {
            wifiCancellation = null;
            Controls();
        }
    }

    private void RenderLibrary(PackageItem? preferred = null)
    {
        var rows = new List<PackageItem> { downloaded ?? PackageLibrary.Online };
        if (bundled != null && bundled.Sha256 != downloaded?.Sha256) rows.Add(bundled);
        rows.Add(clusterDetails?.Item ?? ClusterRelease.Placeholder);
        rows.AddRange(local);
        Packages.ItemsSource = rows;
        Packages.SelectedItem = preferred != null && rows.Contains(preferred) ? preferred : downloaded ?? bundled ?? rows[0];
        if (Packages.SelectedItem == null) Packages.SelectedIndex = 0;
        Controls();
    }

    private void PackageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsInitialized) Controls();
    }

    private async void RefreshLibraryClick(object sender, RoutedEventArgs e) =>
        await Run("正在获取最新正式版…", async () =>
        {
            var messages = new List<string>();
            try { clusterDetails = await cluster.Query(); messages.Add($"ClusterMirror {clusterDetails.Tag} 信息已更新"); }
            catch (Exception error) { Log("ClusterMirror · " + error.Message); messages.Add("ClusterMirror 查询失败"); }
            try { downloaded = await library.Download(Log); messages.Add($"DiPlay {downloaded.Version} 已验证"); }
            catch (Exception error) { Log("DiPlay · " + error.Message); messages.Add("DiPlay 查询失败"); }
            RenderLibrary();
            StatusText.Text = string.Join(" · ", messages);
        });

    private void AddLocal(PackageItem item)
    {
        local.RemoveAll(existing => string.Equals(existing.Path, item.Path, StringComparison.OrdinalIgnoreCase));
        local.Add(item);
        RenderLibrary(item);
        StatusText.Text = item.SignatureUnknown ? "APK 已添加，请先验证签名。" :
            item.NeedsSignature ? "APK 已添加，请先完成签名。" : "APK 已添加到软件库。";
        Log($"已添加 {item.Name} · {item.Package}");
    }

    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "添加自定义 APK", Filter = "Android 安装包 (*.apk)|*.apk" };
        if (picker.ShowDialog(this) == true)
            await Run("正在读取 APK 信息…", async () => AddLocal(await library.Import(picker.FileName, tools)));
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (!busy && Packages.SelectedItem is PackageItem { Package: ClusterRelease.Package })
        {
            await Run("正在读取 ClusterMirror 发布说明…", async () =>
            {
                clusterDetails = await cluster.Query();
                var dialog = new ClusterWindow(cluster, clusterDetails, state, adb, Log) { Owner = this };
                dialog.ShowDialog();
                RenderLibrary(clusterDetails.Item);
                StatusText.Text = "ClusterMirror 发布信息已更新。";
            });
            return;
        }
        if (target is not { } device || Packages.SelectedItem is not PackageItem selected || busy || selected.NeedsSignature || selected.SignatureUnknown) return;
        if (MessageBox.Show(this, $"将 {selected.Name} 安装到 {device.Serial}？",
            "安装 APK", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await Run("正在校验并安装 APK…", async () =>
        {
            var item = selected;
            if (item.IsOnline)
            {
                downloaded = item = await library.Download(Log);
                RenderLibrary(item);
            }
            using var file = new FileStream(item.Path!, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (AppState.HashFile(item.Path!) != item.Sha256) throw new IOException("安装包已变化，请重新导入或下载。");
            var info = await apk.Inspect(item.Path!, tools);
            if (info.Verified == false || item.IsLocal && info.Verified != true || info.Package != item.Package ||
                (info.HasPrivateAssets && info.Package != PackageLibrary.OfficialPackage))
                throw new InvalidOperationException("APK 校验失败，请检查包名、签名及来源。");
            string? warning = await adb.Install(device, item, info, Log);
            StatusText.Text = warning == null ? "APK 安装成功。" : "APK 安装成功，安装报告未保存。";
            Log(StatusText.Text);
            if (warning != null) Log(warning);
        });
    }

    private async void SignClick(object sender, RoutedEventArgs e)
    {
        if (busy || Packages.SelectedItem is not PackageItem { IsLocal: true } item) return;
        var signing = new SigningWindow(apk, item, tools, state, Log) { Owner = this };
        if (signing.ShowDialog() != true || signing.ResultFile == null) return;
        tools = signing.Locations;
        await Run("正在加载已验证的 APK…", async () => AddLocal(await library.Import(signing.ResultFile, tools)));
    }

    private void ClearLogClick(object sender, RoutedEventArgs e) => LogText.Clear();

    private void OpenLogClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(state.Logs);
            Process.Start(new ProcessStartInfo(state.Logs) { UseShellExecute = true });
        }
        catch (Exception error) { StatusText.Text = error.Message; Log(error.Message); }
    }

    private void ExportLogClick(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog { FileName = Path.GetFileName(logFile), Filter = "日志文件 (*.log)|*.log|文本 (*.txt)|*.txt" };
        if (picker.ShowDialog(this) != true) return;
        try { File.WriteAllText(picker.FileName, LogText.Text, new UTF8Encoding(true)); StatusText.Text = "已导出日志。"; }
        catch (Exception error) { StatusText.Text = error.Message; Log(error.Message); }
    }

    private void HelpClick(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this, "只连接一台车机并授权 ADB 调试。多人设备或端口冲突时，使用「连接检测」。\n\n" +
            "点击「一键获取最新版」下载并校验最新 DiPlay，同时更新 ClusterMirror 发布信息。可先下载 APK，连上车机后再安装。\n\n" +
            "自有 APK 可按九月季兼容配置做 16 KB 对齐和 v1/v2 签名。签名时选择 JDK、Android SDK Build-Tools 和自己的密钥仓库。",
            "使用说明", MessageBoxButton.OK, MessageBoxImage.Information);

    internal void TestConnection(IReadOnlyList<Device> devices) => RenderConnection(devices);
    internal void TestWifiPage(bool shown) => ShowLibrary(!shown);
    internal Task TestWifiCheck() => CheckWifi();
}
