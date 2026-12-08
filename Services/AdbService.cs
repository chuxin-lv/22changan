using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CarTool.Services;

internal sealed record Device(string Serial, string State, string Model);
internal sealed record AdbProcess(int Pid, string Path, long Started);
internal sealed record CheckLine(string Name, string Status, string Detail);
internal sealed record Diagnosis(IReadOnlyList<CheckLine> Checks, IReadOnlyList<Device> Devices,
    IReadOnlyList<AdbProcess> OtherProcesses, bool CanRestart);

internal sealed class AdbService(AppState state)
{
    private static readonly string PowerShell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
    private readonly Lazy<string> executable = new(() =>
        Path.Combine(state.Runtime("Adb", "platform-tools", AppState.AdbFiles), "adb.exe"));
    public string Executable => executable.Value;
    public int Port => state.Port;

    private Task<CommandResult> Adb(string[] args, int timeout = 25) =>
        Commands.Run(Executable, new[] { "-P", Port.ToString() }.Concat(args), timeout);

    public static Device? Target(IReadOnlyList<Device> devices) =>
        devices.Count == 1 && devices[0].State == "device" ? devices[0] : null;

    private static bool SameFile(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<AdbProcess> OtherProcesses()
    {
        var results = new List<AdbProcess>();
        foreach (var candidate in Process.GetProcessesByName("adb"))
        {
            using (candidate)
            {
                try
                {
                    if (candidate.MainModule?.FileName is string path && !SameFile(path, Executable))
                        results.Add(new(candidate.Id, path, candidate.StartTime.ToUniversalTime().Ticks));
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
        }
        return results.OrderBy(item => item.Pid).ToList();
    }

    public async Task<string> StopOther(IReadOnlyList<AdbProcess> confirmed)
    {
        var outcomes = new List<string>();
        foreach (var item in confirmed)
        {
            try
            {
                using var process = Process.GetProcessById(item.Pid);
                _ = process.Handle;
                if (!process.ProcessName.Equals("adb", StringComparison.OrdinalIgnoreCase) ||
                    process.MainModule?.FileName is not string path || !SameFile(path, item.Path) ||
                    SameFile(path, Executable) || process.StartTime.ToUniversalTime().Ticks != item.Started)
                {
                    outcomes.Add($"PID {item.Pid} 已变化，已跳过");
                    continue;
                }
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
                outcomes.Add($"PID {item.Pid} 已停止");
            }
            catch (ArgumentException) { outcomes.Add($"PID {item.Pid} 已退出"); }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or TimeoutException)
            {
                outcomes.Add($"PID {item.Pid} 停止失败，请关闭来源工具");
            }
        }
        return string.Join("；", outcomes);
    }

    public async Task<int?> CheckedOwner(CancellationToken cancellationToken = default)
    {
        const string script = """
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [Text.Encoding]::UTF8
            $ids = @(Get-NetTCPConnection -State Listen | Where-Object {
                $_.LocalPort -eq $env:QIYUAN_WPF_ADB_PORT -and
                $_.LocalAddress -in @('127.0.0.1','::1','0.0.0.0','::')
            } | Select-Object -ExpandProperty OwningProcess -Unique)
            ConvertTo-Json -InputObject $ids -Compress
            """;
        var command = await Commands.Run(PowerShell, ["-NoProfile", "-NonInteractive", "-Command", script], 15,
            new Dictionary<string, string> { ["QIYUAN_WPF_ADB_PORT"] = Port.ToString() }, cancellationToken: cancellationToken);
        command.RequireSuccess("读取 ADB 端口状态");
        int[] owners = JsonSerializer.Deserialize<int[]>(command.Output.Trim('\ufeff', '\r', '\n', ' ')) ?? [];
        foreach (int pid in owners)
        {
            string name = "未知进程";
            try
            {
                using var process = Process.GetProcessById(pid);
                name = process.ProcessName;
                if (process.MainModule?.FileName is string path && SameFile(path, Executable))
                    continue;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception) { }
            throw new InvalidOperationException($"ADB 端口 {Port} 正被 {name}（PID {pid}）占用。请打开「连接检测」处理。");
        }
        return owners.Length == 0 ? null : owners[0];
    }

    public async Task Restart()
    {
        if (await CheckedOwner() != null)
        {
            (await Adb(["kill-server"], 12)).RequireSuccess("停止本工具 ADB");
            await CheckedOwner();
        }
        (await Adb(["start-server"], 15)).RequireSuccess("启动本工具 ADB");
        if (await CheckedOwner() == null) throw new InvalidOperationException("ADB 启动后暂未监听本机端口。");
    }

    public async Task<IReadOnlyList<Device>> Devices()
    {
        await CheckedOwner();
        var result = await Adb(["devices", "-l"]);
        result.RequireSuccess("读取 ADB 设备");
        return result.Output.Split('\n')
            .Select(line => Regex.Match(line, @"^(\S+)\s+(device|unauthorized|offline|recovery|sideload|bootloader|authorizing|no permissions)(?:\s+(.*?))?\r?$"))
            .Where(match => match.Success)
            .Select(match => new Device(match.Groups[1].Value, match.Groups[2].Value,
                Regex.Match(match.Groups[3].Value, @"\bmodel:(\S+)").Groups[1].Value.Replace('_', ' ')))
            .ToList();
    }

    private async Task RequireTarget(string serial)
    {
        var devices = await Devices();
        if (Target(devices)?.Serial != serial)
            throw new InvalidOperationException("当前连接已变化。请仅保留一台已授权车机，再刷新设备。");
    }

    private Task<CommandResult> Shell(Device target, params string[] command) =>
        Adb(new[] { "-s", target.Serial, "shell" }.Concat(command).ToArray(), 10);

    public async Task<IReadOnlyList<string>> Wifi(Device target)
    {
        await RequireTarget(target.Serial);
        string preferred = (await Shell(target, "getprop", "wifi.interface")).Output.Trim();
        var reply = await Shell(target, "ip", "-o", "-4", "addr", "show", "up", "scope", "global");
        reply.RequireSuccess("读取车机 Wi-Fi 地址");
        var addresses = new List<string>();
        foreach (string line in reply.Output.Split('\n'))
        {
            var match = Regex.Match(line, @"^\d+:\s+([^@\s]+)(?:@\S+)?\s+inet\s+([0-9.]+)/");
            if (!match.Success) continue;
            string name = match.Groups[1].Value;
            if (name != preferred && !Regex.IsMatch(name, @"^(wlan|wifi)\d+$")) continue;
            if (IPAddress.TryParse(match.Groups[2].Value, out var address) && address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(address) && !address.Equals(IPAddress.Any) &&
                !address.ToString().StartsWith("169.254."))
                addresses.Add(address.ToString());
        }
        return addresses.Distinct().ToList();
    }

    public async Task<Diagnosis> Diagnose()
    {
        var checks = new List<CheckLine>();
        var devices = (IReadOnlyList<Device>)[];
        var others = (IReadOnlyList<AdbProcess>)[];
        bool programAvailable = false;
        try
        {
            var adb = await Adb(["version"], 8);
            adb.RequireSuccess("启动内置 ADB");
            programAvailable = true;
            checks.Add(new("内置 ADB", "通过", adb.Output.Split('\n')[0].Trim()));
            try
            {
                devices = await Devices();
                checks.Add(new("ADB 服务", "通过", $"本机端口 {Port} 可用，读取到 {devices.Count} 台设备。"));
            }
            catch (Exception error) { checks.Add(new("ADB 服务", "失败", error.Message)); }
            others = OtherProcesses();
            checks.Add(new("其他 ADB 进程", others.Count == 0 ? "通过" : "注意", others.Count == 0
                ? "未发现其他路径启动的 ADB。" : string.Join("\n", others.Select(item => $"PID {item.Pid} · {item.Path}"))));
        }
        catch (Exception error) { checks.Add(new("内置 ADB", "失败", error.Message)); }

        const string usbScript = """
            [Console]::OutputEncoding = [Text.Encoding]::UTF8
            $ErrorActionPreference = 'Stop'
            Get-PnpDevice -PresentOnly | Where-Object {
              $_.InstanceId -like 'USB\*' -and ($_.Class -match 'ADB|Android|WPD' -or $_.FriendlyName -match 'ADB|Android|MTP')
            } | ForEach-Object {"$($_.Status) · $($_.FriendlyName)"}
            """;
        try
        {
            var usb = await Commands.Run(PowerShell, ["-NoProfile", "-NonInteractive", "-Command", usbScript], 15);
            usb.RequireSuccess("读取 USB 设备");
            var lines = usb.Output.Trim();
            checks.Add(new("Windows USB 识别", lines.StartsWith("OK ·") ? "通过" : "注意", lines.Length == 0
                ? "未发现 Android USB 接口。可检查数据线、车机 USB 调试和设备管理器。" : lines));
        }
        catch (Exception error) { checks.Add(new("Windows USB 识别", "注意", error.Message)); }
        if (Target(devices) is Device target)
        {
            checks.Add(new("车机授权", "通过", target.Model));
            foreach (var (title, arguments) in new (string, string[])[]
            {
                ("Android API", ["getprop", "ro.build.version.sdk"]),
                ("包管理器", ["pm", "path", "android"]),
                ("内部存储", ["df", "-h", "/data"]),
            })
            {
                try
                {
                    var reply = await Shell(target, arguments);
                    checks.Add(new(title, reply.ExitCode == 0 && reply.Output.Trim().Length > 0 ? "通过" : "注意", reply.Detail));
                }
                catch (Exception error) { checks.Add(new(title, "注意", error.Message)); }
            }
        }
        else
        {
            string detail = devices.Count switch
            {
                0 => "未检测到车机。",
                1 => $"设备状态 {devices[0].State}，请在车机上允许 ADB 调试。",
                _ => "检测到多台设备。请仅保留要操作的车机。"
            };
            checks.Add(new("车机授权", "注意", detail));
        }
        return new(checks, devices, others, programAvailable);
    }

    public async Task<string?> Install(Device target, PackageItem item, ApkInfo info, Action<string> log)
    {
        if (item.Package == ClusterRelease.Package || info.Package == ClusterRelease.Package)
            throw new InvalidOperationException("ClusterMirror 需要依照专用部署说明进行完整安装。");
        if (item.IsLocal && info.Verified != true)
            throw new InvalidOperationException("本地 APK 签名尚未通过验证，请先验证或签名。");
        await RequireTarget(target.Serial);
        var sdk = await Shell(target, "getprop", "ro.build.version.sdk");
        if (sdk.ExitCode == 0 && int.TryParse(sdk.Output.Trim(), out int api) && info.MinSdk is int min && api < min)
            throw new InvalidOperationException($"车机 Android API {api} 低于 APK 要求的 API {min}。");
        if (AppState.HashFile(item.Path!) != item.Sha256)
            throw new InvalidOperationException("安装包已变化，请重新导入或刷新软件库。");

        log($"正在向 {target.Serial} 安装 {item.Name} …");
        var result = await Adb(["-s", target.Serial, "install", "-r", item.Path!], 180);
        if (!Success(result) && !Regex.IsMatch(result.Detail,
            @"INSTALL_(?:FAILED_(?!INTERNAL_ERROR\b)\w+|PARSE_FAILED_\w+)|-118\b|unauthorized|offline|permission denied|not allowed|is not auth",
            RegexOptions.IgnoreCase))
        {
            await RequireTarget(target.Serial);
            log("标准安装未完成，正在通过 ADB 非流式安装重试。");
            result = await Adb(["-s", target.Serial, "install", "--no-streaming", "-r", item.Path!], 180);
        }
        string? warning = null;
        try
        {
            var reportPath = Path.Combine(state.Root, "install-reports", $"{DateTime.Now:yyyyMMdd-HHmmss-fffffff}.json");
            AppState.WriteJson(reportPath, new { target.Serial, item.Package, item.Version, ok = Success(result), result.Detail });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            warning = "安装报告写入失败：" + error.Message;
        }
        if (!Success(result))
        {
            string heading = result.Detail switch
            {
                var text when text.Contains("UPDATE_INCOMPATIBLE") => "车机已安装同包名但签名不同的应用。",
                var text when text.Contains("VERSION_DOWNGRADE") => "车机已安装更高版本。",
                var text when text.Contains("-118") || text.Contains("NOT_AUTH") => "车机安装授权检查未通过。",
                _ => "安装未完成。"
            };
            throw new InvalidOperationException(heading + "\n" + result.Detail);
        }
        return warning;
    }

    private static bool Success(CommandResult result) =>
        result.ExitCode == 0 && Regex.IsMatch(result.Output, @"(?m)^\s*Success\s*$");
}
