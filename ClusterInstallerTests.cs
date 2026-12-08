using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CarTool.Services;

namespace CarTool;

internal static class ClusterInstallerTests
{
    private const string OriginalInit = "# original system configuration\non early-init\n    mkdir /dev/example\n\non property:example=1\n    start example\n";
    private static string Md5(byte[] value) => Convert.ToHexStringLower(MD5.HashData(value));

    internal static async Task<object> Run(string root)
    {
        string folder = Path.Combine(root, "cluster-fixture");
        Directory.CreateDirectory(folder);
        using (var resource = AppState.Resource("Installer.install_new_car.sh"))
        using (var output = File.Create(Path.Combine(folder, "install_new_car.sh"))) resource.CopyTo(output);
        File.WriteAllText(Path.Combine(folder, "app.apk"), "fixture APK");
        string md5 = Md5(File.ReadAllBytes(Path.Combine(folder, "app.apk")));
        var release = new ClusterDetails("v1.37-only-ok", "", "app.apk", md5, 29, new Dictionary<string, string>());
        var verified = new List<string>();
        var framed = ClusterTransport.ReadShellResult(
            new CommandResult(0, "please input verify password:\nCM_TEST_BEGIN\nuid=0(root)\nCM_TEST_END:0\n", ""), "CM_TEST");
        Require(framed.Output == "uid=0(root)" && framed.ExitCode == 0, "authentication banner parsing");
        Require(ClusterTransport.ReadShellResult(
            new CommandResult(0, "CM_TEST_BEGIN\npartial failure\nCM_TEST_END:7\n", ""), "CM_TEST").ExitCode == 7,
            "remote exit code parsing");
        try
        {
            ClusterTransport.ReadShellResult(new(0, "uid=0(root)", ""), "CM_TEST");
            throw new Exception("Missing shell completion was accepted");
        }
        catch (InvalidOperationException) { }
        verified.Add("authenticated-shell-frame");
        foreach (var failure in new[] { "wrong-car", "no-root", "recovery-device", "changed", "backup",
            "partial-backup", "changed-original", "changed-absence", "unsafe-init", "script", "script-exit",
            "script-timeout", "script-disconnect", "bad-init", "bad-xml", "bad-permissions", "remount-reboot", "root-reboot",
            "busy-lock", "none", "reboot-disconnect", "fresh-install", "stale-lock", "final-report-locked", "error-report-locked" })
        {
            var state = new AppState(Path.Combine(root, failure));
            using var transport = new Fake(folder, failure, state.Root);
            var messages = new List<string>();
            var installer = new ClusterInstaller(state, transport, messages.Add);
            bool succeeded = false;
            try
            {
                var check = await installer.Check();
                if (failure == "changed") transport.Serial = "SECOND";
                await installer.Install(check, release, folder);
                succeeded = true;
            }
            catch (InvalidOperationException) when (failure is not ("none" or "reboot-disconnect" or "fresh-install" or "stale-lock" or "final-report-locked")) { }
            Require(succeeded == (failure is "none" or "reboot-disconnect" or "fresh-install" or "stale-lock" or "final-report-locked"), failure);
            if (failure is "final-report-locked" or "error-report-locked")
                Require(messages.Any(line => line.Contains("报告") && (line.Contains("失败") || line.Contains("无法"))), "report write warning missing");
            if (failure is "wrong-car" or "no-root" or "recovery-device" or "changed" or "backup"
                or "partial-backup" or "changed-original" or "changed-absence" or "unsafe-init" or "root-reboot" or "busy-lock")
                Require(!transport.Executed && transport.RebootCommands == 0 && !transport.Remounted, failure + " wrote system");
            if (failure is "script" or "script-exit" or "script-timeout" or "script-disconnect" or "bad-init" or "bad-xml" or "bad-permissions")
                Require(!transport.Rebooted, failure + " rebooted");
            if (failure == "script-exit") Require(transport.LockOwner == null, "completed failed script lock was retained");
            if (failure == "remount-reboot") Require(!transport.Executed, "post-remount changed boot");
            if (failure == "partial-backup")
            {
                string manifest = Directory.GetFiles(state.Root, "原文件清单.json", SearchOption.AllDirectories).Single();
                using var data = JsonDocument.Parse(File.ReadAllText(manifest));
                var entry = data.RootElement.GetProperty(ClusterInstaller.Init);
                Require(entry.GetProperty("Present").GetBoolean() && entry.GetProperty("Metadata").GetString() == "644 0 0",
                    "partial backup manifest missing");
            }
            if (failure is "script-timeout" or "script-disconnect")
            {
                Require(transport.LockOwner != null && messages.Any(line => line.Contains("系统原文件已备份")), "unknown remote state lock");
                var reportFile = Directory.GetFiles(state.Root, "install.json", SearchOption.AllDirectories).Single();
                using var report = JsonDocument.Parse(File.ReadAllText(reportFile));
                Require(report.RootElement.GetProperty("remoteScriptMayBeRunning").GetBoolean(), "unknown execution report");
                int count = transport.ExecutionCount;
                try
                {
                    await installer.Install(await installer.Check(), release, folder);
                    throw new Exception("Repeated unknown installation accepted");
                }
                catch (InvalidOperationException error) when (error.Message.Contains("状态未知")) { }
                Require(transport.ExecutionCount == count, "unknown remote script duplicated");
            }
            verified.Add(failure);
        }

        var approved = new ClusterCheck("CAR", "fixture/fingerprint", Fake.OldBoot, "");
        foreach (string scenario in new[] { "empty-boot", "malformed-boot", "same-boot", "changed-fingerprint",
            "version-prefix", "hidden-package-version", "wrong-process", "wrong-user", "bad-xml", "bad-init", "deadline", "healthy" })
        {
            var transport = new Fake(folder, scenario);
            transport.InstallFiles();
            transport.Rebooted = true;
            var installer = new ClusterInstaller(new AppState(Path.Combine(root, "boot-" + scenario)), transport, _ => { });
            bool passed = false;
            try
            {
                await installer.WaitForBoot(approved, release, ClusterInstaller.ExpectedInit(OriginalInit),
                    TimeSpan.FromMilliseconds(90), TimeSpan.FromMilliseconds(1));
                passed = true;
            }
            catch (TimeoutException) when (scenario != "healthy") { }
            Require(passed == (scenario == "healthy"), "post-reboot " + scenario);
            verified.Add("post-reboot-" + scenario);
        }
        Require(ClusterInstaller.ExpectedInit(ClusterInstaller.Header + "\n\n" + OriginalInit) ==
            ClusterInstaller.ExpectedInit(OriginalInit), "reinstallation init preservation");
        File.AppendAllText(Path.Combine(folder, "install_new_car.sh"), "\nchanged");
        try { ClusterInstaller.ValidateFiles(release, folder); throw new Exception("Changed script was accepted"); }
        catch (InvalidOperationException) { verified.Add("changed-script"); }
        return new { passed = true, scenarioCount = verified.Count, scenarios = verified };
    }

    private static void Require(bool passed, string message)
    {
        if (!passed) throw new Exception("Cluster installer regression: " + message);
    }

    private sealed class Fake : IClusterTransport, IDisposable
    {
        private readonly string folder, scenario;
        private readonly string? reportRoot;
        private FileStream? reportLock;
        private readonly Dictionary<string, byte[]> files = new();
        public const string OldBoot = "11111111-1111-1111-1111-111111111111";
        private const string NewBoot = "22222222-2222-2222-2222-222222222222";
        public string Serial = "CAR";
        public bool Executed, Rebooted, Remounted;
        public int ExecutionCount, RebootCommands;
        public string? LockOwner;
        private int pulls, pushes;

        public Fake(string folder, string scenario, string? reportRoot = null)
        {
            this.folder = folder;
            this.scenario = scenario;
            this.reportRoot = reportRoot;
            files[ClusterInstaller.Init] = Encoding.UTF8.GetBytes(scenario == "unsafe-init"
                ? "on boot\n    start original-service\n# untouched\n# body\n# end\n" : OriginalInit);
            files[ClusterInstaller.SysApk] = "old apk"u8.ToArray();
            if (scenario is not ("changed-absence" or "fresh-install")) files[ClusterInstaller.Xml] = "original xml"u8.ToArray();
            if (scenario == "fresh-install") files.Remove(ClusterInstaller.SysApk);
            if (scenario is "busy-lock" or "stale-lock")
                LockOwner = (scenario == "busy-lock" ? OldBoot : NewBoot) + ":" + new string('a', 32);
        }

        public void Dispose() => reportLock?.Dispose();

        private void LockReport()
        {
            if (reportRoot == null || reportLock != null) return;
            string path = Directory.GetFiles(reportRoot, "install.json", SearchOption.AllDirectories).Single();
            reportLock = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        }

        public void InstallFiles()
        {
            Executed = true;
            files[ClusterInstaller.SysApk] = File.ReadAllBytes(Path.Combine(folder, "app.apk"));
            files[ClusterInstaller.Init] = Encoding.UTF8.GetBytes(ClusterInstaller.ExpectedInit(OriginalInit) +
                (scenario == "bad-init" ? "\n#unexpected change" : ""));
            files[ClusterInstaller.Xml] = Encoding.UTF8.GetBytes(scenario == "bad-xml" ? "<permissions/>" :
                """<permissions><privapp-permissions package="com.driver.clustermirror.rs"><permission name="android.permission.CAPTURE_VIDEO_OUTPUT"/></privapp-permissions></permissions>""");
        }

        public async Task<CommandResult> Run(string[] args, int seconds = 25, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string output = "";
            if (args[0] == "devices") output = Serial + " device model:CAR\n" +
                (scenario == "recovery-device" ? "RECOVERY recovery\n" : "");
            else if (args.Contains("pull"))
            {
                pulls++;
                if (scenario == "partial-backup" && pulls == 2) return new(1, "", "pull failed");
                var bytes = scenario == "backup" ? "bad"u8.ToArray() : files[args[^2]];
                File.WriteAllBytes(args[^1], bytes);
            }
            else if (args.Contains("push"))
            {
                pushes++;
                if (scenario == "changed-original") files[ClusterInstaller.Init] = "changed original"u8.ToArray();
                if (scenario == "changed-absence") files[ClusterInstaller.Xml] = "new file"u8.ToArray();
            }
            else if (args.Contains("remount"))
            {
                Remounted = true;
                if (scenario == "remount-reboot") Rebooted = true;
            }
            else if (args.Contains("root") && scenario == "root-reboot") Rebooted = true;
            else if (args.Contains("reboot"))
            {
                RebootCommands++;
                Rebooted = true;
                if (scenario == "reboot-disconnect") return new(1, "", "device disconnected");
            }
            else if (args.Contains("shell"))
            {
                string command = args[^1];
                if (scenario == "deadline" && Rebooted)
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                output = command switch
                {
                    "getprop ro.product.model" or "getprop ro.product.device" => scenario == "wrong-car" ? "OTHER" : "spm8666p1_64_car",
                    "getprop ro.build.version.sdk" => "28",
                    "getprop ro.build.type" => "userdebug",
                    "getprop ro.build.tags" => "test-keys",
                    "getprop ro.build.fingerprint" => scenario == "changed-fingerprint" && Rebooted ? "new/fingerprint" : "fixture/fingerprint",
                    "getprop sys.boot_completed" => "1",
                    "getprop init.svc.clustermirror" => "running",
                    "cat /proc/sys/kernel/random/boot_id" => !Rebooted ? OldBoot : scenario switch
                    {
                        "empty-boot" => "", "malformed-boot" => "garbage", "same-boot" => OldBoot, _ => NewBoot
                    },
                    "id" => scenario == "no-root" ? "uid=2000(shell)" : "uid=0(root)",
                    "ps -A" => (scenario == "wrong-user" ? "shell" : "root") + " 123 1 456 1234 do_sys_poll 0 S app_process",
                    "/system/bin/cat /proc/123/cmdline" => "app_process\0" +
                        (scenario == "wrong-process" ? "local.unrelated.CaptureServer" : "com.driver.clustermirror.rs.CaptureServer") + "\0",
                    _ => ""
                };
                if (command.StartsWith("if [ -L "))
                {
                    string path = Regex.Match(command, @"-L (\S+)").Groups[1].Value;
                    output = files.TryGetValue(path, out var bytes) ? Md5(bytes) + "  " + path : "CM_ABSENT";
                }
                if (command.StartsWith("stat -c"))
                {
                    output = Executed && scenario == "bad-permissions" ? "600 2000 2000" : "644 0 0";
                    if (Rebooted && scenario == "final-report-locked" && command.EndsWith(ClusterInstaller.Xml)) LockReport();
                }
                if (command.StartsWith("cat /system/")) output = Encoding.UTF8.GetString(files[command[4..]]);
                if (command.StartsWith("sha256sum "))
                {
                    string name = command.Split('/')[^1];
                    output = AppState.HashFile(Path.Combine(folder, name == "ClusterMirrorRS.apk" ? "app.apk" : name)) + "  " + command[10..];
                }
                if (command.StartsWith("if [ -d ")) output = LockOwner ?? "";
                if (command.StartsWith("if mkdir "))
                {
                    output = LockOwner == null ? "CM_LOCKED" : "CM_BUSY";
                    if (LockOwner == null) LockOwner = Regex.Match(command, @"printf '%s' '([^']+)'").Groups[1].Value;
                }
                if (command.StartsWith("if [ \"$(cat ") || command.StartsWith("[ \"$(cat ")) LockOwner = null;
                if (command == "sh /data/local/tmp/install_new_car.sh")
                {
                    ExecutionCount++;
                    InstallFiles();
                    if (scenario == "error-report-locked")
                    { LockReport(); return new(1, "original script failure", "connection closed"); }
                    if (scenario == "script-timeout") throw new TimeoutException("script timeout");
                    if (scenario == "script-disconnect") throw new InvalidOperationException("车机命令未返回完整的执行结果。");
                    if (scenario == "script-exit") return new(1, "[partial script output]", "connection closed");
                    output = scenario == "script" ? "[FAIL] failure" : "自检结果：通过 15 项，失败 0 项";
                }
                if (command.StartsWith("dumpsys package")) output = "versionName=1.37-only-ok" +
                    (scenario == "version-prefix" ? "-unexpected" : "") + "\nversionCode=29";
                if (command.StartsWith("dumpsys package") && scenario == "hidden-package-version")
                    output = "versionName=1.36\nversionCode=28\nHidden system packages:\nversionName=1.37-only-ok\nversionCode=29";
            }
            return new(0, output, "");
        }
    }
}
