using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using CarTool.Services;

namespace CarTool;

internal sealed class ClusterWindow : Window
{
    public ClusterWindow(ClusterRelease service, ClusterDetails details, AppState state, AdbService adb, Action<string> log)
    {
        Title = "ClusterMirror · 发布与部署说明";
        Width = 730;
        Height = 650;
        MinWidth = 600;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowAppearance.UseDarkTitleBar(this);
        var grid = new Grid { Margin = new Thickness(20) };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new TextBlock { Text = "ClusterMirror " + details.Tag, FontSize = 22, Margin = new Thickness(0, 0, 0, 12) };
        grid.Children.Add(header);
        var notes = new TextBox { Text = ClusterRelease.Rules + "\n\n—— 对应版本原始发布说明 ——\n\n" + details.Notes,
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(notes, 1); grid.Children.Add(notes);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var statusScroll = new ScrollViewer { Name = "ClusterStatus", Content = status, MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 8) };
        Grid.SetRow(statusScroll, 2); grid.Children.Add(statusScroll);
        var actions = new WrapPanel();
        var download = new Button { Content = "下载官方附件", Style = (Style)FindResource("Primary") };
        var source = new Button { Content = "打开发布页", Margin = new Thickness(8, 0, 0, 0) };
        var close = new Button { Content = "关闭", Margin = new Thickness(8, 0, 0, 0) };
        actions.Children.Add(download); actions.Children.Add(source); actions.Children.Add(close);
        var credentials = new StackPanel { Margin = new Thickness(0, 4, 0, 10) };
        credentials.Children.Add(new TextBlock { Text = "车机 ADB 验证密码（需要时填写）" });
        var password = new PasswordBox { Margin = new Thickness(0, 4, 0, 8), MaxWidth = 260, MaxLength = 128,
            HorizontalAlignment = HorizontalAlignment.Left, Width = 250 };
        credentials.Children.Add(password);
        var acknowledged = new CheckBox { Content = new TextBlock { Text = "我确认是 UNI-V 2022 款尊贵版，已具备完整备份及刷机恢复手段",
            TextWrapping = TextWrapping.Wrap },
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush") };
        credentials.Children.Add(acknowledged);
        Grid.SetRow(credentials, 3); grid.Children.Add(credentials);
        var precheck = new Button { Name = "CheckCluster", Content = "检测车型和权限", Style = (Style)FindResource("Primary") };
        var install = new Button { Name = "InstallCluster", Content = "确认完整安装", Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
        actions.Children.Insert(0, precheck); actions.Children.Insert(1, install);
        Grid.SetRow(actions, 4); grid.Children.Add(actions);
        Content = grid;
        bool busy = false;
        ClusterCheck? checkedCar = null;
        ClusterInstaller? installer = null;
        string? downloaded = null;
        string checkedPassword = "";
        void Controls()
        {
            precheck.IsEnabled = download.IsEnabled = close.IsEnabled = !busy;
            install.IsEnabled = !busy && checkedCar != null && checkedPassword == password.Password && acknowledged.IsChecked == true;
            password.IsEnabled = acknowledged.IsEnabled = !busy;
        }
        password.PasswordChanged += (_, _) => Controls();
        acknowledged.Checked += (_, _) => Controls();
        acknowledged.Unchecked += (_, _) => Controls();
        Closing += (_, args) => { if (busy) args.Cancel = true; };
        close.Click += (_, _) => Close();
        source.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(ClusterRelease.Page) { UseShellExecute = true }); }
            catch (Exception error) { status.Text = error.Message; }
        };
        download.Click += async (_, _) =>
        {
            busy = true; Controls();
            status.Text = "正在下载发布者的完整附件并核对 APK…";
            try
            {
                string folder = await service.Download(details, log);
                status.Text = "官方附件已下载。直接运行官方脚本不包含本工具的失败恢复保护，建议使用「确认完整安装」。";
                log(status.Text);
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            }
            catch (Exception error) { status.Text = error.Message; log(error.Message); }
            finally { busy = false; Controls(); }
        };
        precheck.Click += async (_, _) =>
        {
            busy = true; checkedCar = null; Controls();
            status.Text = "正在下载并校验已审查脚本，然后检查车型及 root 权限…";
            try
            {
                downloaded = await service.Download(details, log);
                ClusterInstaller.ValidateFiles(details, downloaded);
                checkedPassword = password.Password;
                installer = new ClusterInstaller(state, new ClusterTransport(adb, checkedPassword, log), log);
                checkedCar = await installer.Check();
                status.Text = checkedCar.Summary;
            }
            catch (Exception error) { status.Text = error.Message; log(error.Message); }
            finally { busy = false; Controls(); }
        };
        install.Click += async (_, _) =>
        {
            if (busy || checkedCar == null || installer == null || downloaded == null ||
                password.Password != checkedPassword || acknowledged.IsChecked != true) return;
            string confirmation = checkedCar.Summary + "\n\n目标序列号：" + checkedCar.Serial +
                "\n将备份原系统文件到电脑，再修改：\n/system/priv-app/ClusterMirrorRS\n" +
                "/system/etc/permissions/privapp-permissions-clustermirror-rs.xml\n/system/etc/init/hw/init.aee.rc\n\n" +
                "随后安装应用并重启车机。期间保持供电和数据线连接。确认执行？";
            if (MessageBox.Show(this, confirmation, "确认系统级完整安装",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            busy = true; Controls();
            status.Text = "正在备份和安装，进度见主窗口运行日志…";
            try
            {
                await installer.Install(checkedCar, details, downloaded);
                status.Text = "完整安装及重启后自检通过。请切换 U 盘模式，打开仪表盘投屏 RS。";
                password.Clear();
            }
            catch (Exception error) { status.Text = error.Message; log(error.Message); }
            finally { checkedCar = null; busy = false; Controls(); }
        };
    }
}
