using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CarTool.Services;

namespace CarTool;

public partial class DiagnosticsWindow : Window
{
    private readonly AdbService adb;
    private readonly Action<string> log;
    private readonly ObservableCollection<CheckLine> checks = [];
    private readonly Stopwatch elapsed = new();
    private readonly DispatcherTimer timer;
    private string currentStep = "正在准备连接检测";
    private bool busy;
    internal Diagnosis? Result { get; private set; }

    internal DiagnosticsWindow(AdbService adb, Action<string> log, bool testing = false)
    {
        this.adb = adb;
        this.log = log;
        InitializeComponent();
        CheckResults.ItemsSource = checks;
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => UpdateSummary();
        WindowAppearance.UseDarkTitleBar(this);
        Closing += (_, args) => { if (busy) args.Cancel = true; };
        if (!testing) Loaded += InitialCheck;
        Controls();
    }

    private async void InitialCheck(object sender, RoutedEventArgs e)
    {
        Loaded -= InitialCheck;
        await Run();
    }

    private void Controls()
    {
        CloseButton.IsEnabled = RetryButton.IsEnabled = !busy;
        CopyButton.IsEnabled = !busy && Result != null;
        RestartButton.IsEnabled = !busy && Result?.CanRestart == true;
        StopButton.IsEnabled = !busy && Result?.OtherProcesses.Count > 0;
    }

    private async Task Run(Func<Task<string>>? repair = null)
    {
        if (busy) return;
        busy = true;
        Result = null;
        checks.Clear();
        elapsed.Restart();
        currentStep = repair == null ? "正在准备连接检测" : "正在执行修复";
        DetectionProgress.Visibility = Visibility.Visible;
        UpdateSummary();
        timer.Start();
        Controls();
        string? outcome = null;
        try
        {
            if (repair != null)
            {
                UpdateCheck(new("ADB 修复", "检测中", "正在执行修复，完成后将逐项重新检测…"));
                try { outcome = await Task.Run(repair); }
                catch (Exception error) { outcome = error.Message; }
                log(outcome);
                checks.Clear();
                currentStep = "正在准备连接检测";
                UpdateSummary();
            }
            Result = await Task.Run(() => adb.Diagnose(check => Dispatcher.Invoke(() => UpdateCheck(check))));
            int passed = Result.Checks.Count(item => item.Status == "通过");
            int failed = Result.Checks.Count(item => item.Status == "失败");
            int notes = Result.Checks.Count(item => item.Status == "注意");
            int skipped = Result.Checks.Count(item => item.Status == "跳过");
            string summary = $"{passed} 项通过 · {notes} 项需留意 · {failed} 项失败";
            if (skipped > 0) summary += $" · {skipped} 项跳过";
            summary += $" · 用时 {(int)elapsed.Elapsed.TotalSeconds} 秒";
            Summary.Text = outcome == null ? summary : outcome + "\n" + summary;
            log("连接检测 · " + summary);
            foreach (var item in Result.Checks.Where(check => check.Status != "通过"))
                log(item.Name + " · " + item.Detail);
        }
        catch (Exception error)
        {
            for (int index = 0; index < checks.Count; index++)
                if (checks[index].Status is "检测中" or "待检测")
                    checks[index] = checks[index] with
                    {
                        Status = checks[index].Status == "检测中" ? "失败" : "跳过",
                        Detail = "检测中断：" + error.Message
                    };
            Summary.Text = error.Message;
            log(error.Message);
        }
        finally
        {
            timer.Stop();
            elapsed.Stop();
            DetectionProgress.Visibility = Visibility.Collapsed;
            busy = false;
            Controls();
        }
    }

    private void UpdateCheck(CheckLine check)
    {
        int index = checks.ToList().FindIndex(item => item.Name == check.Name);
        if (index < 0) { index = checks.Count; checks.Add(check); }
        else checks[index] = check;
        if (check.Status == "检测中")
        {
            currentStep = "正在检测：" + check.Name;
            Dispatcher.InvokeAsync(() =>
                (CheckResults.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement)?.BringIntoView(),
                DispatcherPriority.Loaded);
        }
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        if (!busy) return;
        int completed = checks.Count(item => item.Status is not ("待检测" or "检测中"));
        Summary.Text = $"{currentStep} · 已完成 {completed} 项 · 已用 {(int)elapsed.Elapsed.TotalSeconds} 秒";
    }

    internal Task TestRun() => Run();

    private async void RetryClick(object sender, RoutedEventArgs e) => await Run();

    private async void RestartClick(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        await adb.Restart();
        return $"已重启本工具的 ADB 服务（端口 {adb.Port}）。";
    });

    private async void StopClick(object sender, RoutedEventArgs e)
    {
        if (Result?.OtherProcesses is not { Count: > 0 } targets) return;
        string names = string.Join("\n", targets.Select(process => $"PID {process.Pid} · {process.Path}"));
        if (MessageBox.Show(this, "将停止以下其他 ADB 进程，相关调试连接会断开。\n\n" + names,
            "停止其他 ADB", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await Run(() => adb.StopOther(targets));
    }

    private void DeviceManagerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mmc.exe")) { UseShellExecute = true };
            info.ArgumentList.Add(Path.Combine(Environment.SystemDirectory, "devmgmt.msc"));
            Process.Start(info);
        }
        catch (Exception error) { Summary.Text = error.Message; log(error.Message); }
    }

    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (Result == null) return;
        try { Clipboard.SetText(string.Join("\n\n", Result.Checks.Select(item => $"{item.Status} · {item.Name}\n{item.Detail}"))); }
        catch (Exception error) { Summary.Text = error.Message; }
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}
