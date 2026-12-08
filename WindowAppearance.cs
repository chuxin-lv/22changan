using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace CarTool;

internal static class WindowAppearance
{
    private const int UseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int valueSize);

    public static void UseDarkTitleBar(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) || SystemParameters.HighContrast) return;
        window.SourceInitialized += (_, _) =>
        {
            int enabled = 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, UseImmersiveDarkMode, ref enabled, sizeof(int));
        };
    }
}
