using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CarTool.Services;

namespace CarTool;

internal static class DiagnosticsTests
{
    internal static async Task<object> Run(AdbService adb, string output)
    {
        var window = new DiagnosticsWindow(adb, _ => { }, testing: true);
        Task? running = null;
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool sawPending = false, sawPartial = false, sawElapsed = false, savedPreview = false;
            ((INotifyCollectionChanged)window.CheckResults.ItemsSource).CollectionChanged += (_, _) =>
            {
                var rows = window.CheckResults.Items.Cast<CheckLine>().ToList();
                sawPending |= rows.Any(row => row.Status == "待检测");
                sawPartial |= rows.Any(row => row.Status == "检测中") && rows.Any(row => row.Status == "通过");
            };
            for (int attempt = 0; attempt < 2; attempt++)
            {
                running = window.TestRun();
                Require(window.Result == null && window.CheckResults.Items.Count == 0 &&
                    !window.RetryButton.IsEnabled && !window.CopyButton.IsEnabled &&
                    window.DetectionProgress.IsVisible, "重新检测清除旧结果并显示进度");
                await window.TestRun();
                var deadline = DateTime.UtcNow.AddSeconds(90);
                while (!running.IsCompleted)
                {
                    Require(DateTime.UtcNow < deadline, "检测在限时内完成");
                    if (window.Summary.Text.Contains("已用 ") && !window.Summary.Text.EndsWith("已用 0 秒")) sawElapsed = true;
                    if (!savedPreview && window.CheckResults.Items.Cast<CheckLine>().Any(row => row.Name == "ADB 服务" && row.Status == "检测中"))
                    {
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        SavePreview(window, Path.Combine(output, "连接检测逐项进度.png"));
                        savedPreview = true;
                    }
                    await Task.Delay(100);
                }
                await running;
                Require(window.Result != null && window.CheckResults.Items.Cast<CheckLine>().SequenceEqual(window.Result.Checks) &&
                    window.Result.Checks.All(row => row.Status is not ("待检测" or "检测中")) &&
                    window.RetryButton.IsEnabled && window.CloseButton.IsEnabled && window.CopyButton.IsEnabled &&
                    !window.DetectionProgress.IsVisible, "完成后结果一致、恢复按钮并停止进度");
            }
            Require(sawPending && sawPartial && sawElapsed && savedPreview, "检测过程中展示待检测、部分结果与计时");
            window.Width = 650;
            window.Height = 445;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(window.CheckResults.ActualWidth > 200 && window.CloseButton.IsVisible &&
                window.CloseButton.TranslatePoint(new Point(0, window.CloseButton.ActualHeight), window).Y < window.ActualHeight,
                "最小窗口可查看结果及按钮");
            return new { passed = true, incrementalResults = true, elapsedTimer = true, retryClearsResults = true, minimumLayout = true };
        }
        finally
        {
            if (running != null) await running;
            window.Close();
        }
    }

    private static void SavePreview(DiagnosticsWindow window, string path)
    {
        var content = (FrameworkElement)window.Content;
        var dpi = VisualTreeHelper.GetDpi(content);
        var bitmap = new RenderTargetBitmap((int)(content.ActualWidth * dpi.DpiScaleX),
            (int)(content.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var canvas = drawing.RenderOpen())
        {
            var area = new Rect(content.RenderSize);
            canvas.DrawRectangle(window.Background, null, area);
            canvas.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None }, null, area);
        }
        bitmap.Render(drawing);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static void Require(bool passed, string title)
    {
        if (!passed) throw new InvalidOperationException("连接检测自测失败：" + title);
    }
}
