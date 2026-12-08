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
        if (e.Args is ["--self-test", var report, .. var options])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                await SelfTest.Run(Path.GetFullPath(report), options);
                Shutdown();
            }
            catch (Exception error)
            {
                AppState.WriteJson(Path.GetFullPath(report), new { passed = false, error = error.ToString() });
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
