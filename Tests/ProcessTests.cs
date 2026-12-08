using System.Diagnostics;
using CarTool.Services;

namespace CarTool;

internal static class ProcessTests
{
    internal static async Task<object> Run()
    {
        int child = 0;
        var watch = Stopwatch.StartNew();
        try
        {
            await Commands.Run(System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell/v1.0/powershell.exe"),
                ["-NoProfile", "-NonInteractive", "-Command", "[Console]::WriteLine($PID); Start-Sleep -Seconds 30"],
                seconds: 8, onOutput: line =>
                {
                    if (!int.TryParse(line, out child)) throw new Exception("Missing process ID");
                    throw new InvalidOperationException("fixture-output-failure");
                });
            throw new Exception("Output callback failure was ignored");
        }
        catch (InvalidOperationException error) when (error.Message == "fixture-output-failure") { }
        if (child == 0 || watch.Elapsed > TimeSpan.FromSeconds(7))
            throw new Exception("Output failure did not promptly stop the command");
        try
        {
            using var process = Process.GetProcessById(child);
            if (!process.HasExited) throw new Exception("Command process survived its output failure");
        }
        catch (ArgumentException) { }
        return new { passed = true, callbackErrorPreserved = true, childStopped = true };
    }
}
