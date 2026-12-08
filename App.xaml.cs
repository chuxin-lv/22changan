using System.IO;
using System.Windows;
using CarTool.Services;

namespace CarTool;

public partial class App : Application
{
    private Mutex? instance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == "--self-test")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string? report = null;
            try
            {
                if (e.Args.Length < 2) throw new ArgumentException("--self-test 需要报告路径。");
                report = Path.GetFullPath(e.Args[1]);
                await SelfTest.Run(report, e.Args[2..]);
                Shutdown();
            }
            catch (Exception error)
            {
                try
                {
                    if (report != null) AppState.WriteJson(report, new { passed = false, error = error.ToString() });
                }
                catch (Exception reportError) when (reportError is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                { Console.Error.WriteLine("无法写入自测报告：" + reportError.Message); }
                Console.Error.WriteLine(error);
                Shutdown(1);
            }
            return;
        }
        instance = new Mutex(false, @"Local\QiyuanCarTool", out bool first);
        if (!first)
        {
            MessageBox.Show("车机连接安装工具已在运行。", "车机连接安装工具", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
