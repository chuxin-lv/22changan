using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CarTool.Services;

internal interface IClusterTransport
{
    Task<CommandResult> Run(string[] args, int seconds = 25, CancellationToken cancellationToken = default);
}

internal sealed class ClusterTransport(AdbService adb, string password, Action<string>? log = null) : IClusterTransport
{
    public async Task<CommandResult> Run(string[] args, int seconds = 25, CancellationToken cancellationToken = default)
    {
        await adb.CheckedOwner(cancellationToken);
        bool shell = args.Length == 4 && args[2] == "shell";
        string marker = "CM_" + Guid.NewGuid().ToString("N");
        var actualArgs = args.ToArray();
        if (shell)
            actualArgs[3] = $"printf '\\n{marker}_BEGIN\\n'; {{ {args[3]}; }}; cm_rc=$?; printf '\\n{marker}_END:%s\\n' \"$cm_rc\"; exit \"$cm_rc\"";
        bool script = args.LastOrDefault() == "sh /data/local/tmp/install_safe_car.sh";
        string Hide(string value) => password.Length == 0 ? value : value.Replace(password, "[已隐藏]", StringComparison.Ordinal);
        var result = await Commands.Run(adb.Executable, new[] { "-P", adb.Port.ToString() }.Concat(actualArgs), seconds,
            input: args.Contains("shell") && password.Length > 0 ? password + "\n" : null,
            cancellationToken: cancellationToken,
            onOutput: script && log != null ? line =>
            {
                if (!line.Contains(marker, StringComparison.Ordinal)) log(Hide(line));
            } : null);
        var parsed = shell ? ReadShellResult(result, marker) : result;
        // Hashes and identifiers must retain their original bytes for comparisons.
        // Only error details and UI log output are redacted.
        return parsed with { Output = parsed.ExitCode == 0 ? parsed.Output : Hide(parsed.Output), Error = Hide(parsed.Error) };
    }

    internal static CommandResult ReadShellResult(CommandResult result, string marker)
    {
        string output = result.Output.Replace("\r\n", "\n");
        string begin = marker + "_BEGIN\n";
        var end = Regex.Match(output, @"(?m)^" + Regex.Escape(marker) + @"_END:(\d+)\s*$");
        int start = output.IndexOf(begin, StringComparison.Ordinal);
        if (start < 0 || !end.Success || end.Index < start + begin.Length || !int.TryParse(end.Groups[1].Value, out int code))
            throw new InvalidOperationException("车机命令未返回完整的执行结果，请检查调试验证和连接状态。");
        if (result.ExitCode != 0) code = result.ExitCode;
        return new(code, output[(start + begin.Length)..end.Index].TrimEnd('\n'), result.Error);
    }
}

internal sealed record ClusterCheck(string Serial, string Fingerprint, string BootId, string Summary);
internal sealed record ClusterBackup(bool Present, string? Local = null, string? Md5 = null, string? Sha256 = null,
    string? Metadata = null);

internal sealed class ClusterInstaller(AppState state, IClusterTransport transport, Action<string> log)
{
    internal const string ScriptHash = "f38111473ca232266cb8ee548bbae80ee3f5f3c6d30a9eda2523b64cc0d4ac30";
    internal const string Init = "/system/etc/init/hw/init.aee.rc";
    internal const string SysApk = "/system/priv-app/ClusterMirrorRS/ClusterMirrorRS.apk";
    internal const string Xml = "/system/etc/permissions/privapp-permissions-clustermirror-rs.xml";
    private const string Lock = "/data/local/tmp/.clustermirror-tool-install.lock";
    private const string ContextPattern = @"(?:Disabled|[A-Za-z0-9_.-]+:[A-Za-z0-9_.-]+:[A-Za-z0-9_.-]+:s\d+(?::[A-Za-z0-9_,.-]+)?)";
    private static readonly SemaphoreSlim Installation = new(1, 1);
    internal const string Header = """
        service clustermirror /system/bin/app_process -Djava.class.path=/system/priv-app/ClusterMirrorRS/ClusterMirrorRS.apk /system/bin com.driver.clustermirror.rs.CaptureServer socket 24680 1920 720 30
            user root
            group root graphics input
            disabled

        on boot
            start clustermirror

        on property:sys.boot_completed=1
            start clustermirror
        """;
    private readonly string[] paths = [Init, SysApk, Xml];

    private async Task<CommandResult> Command(string[] args, int seconds = 25, CancellationToken token = default)
    {
        var result = await transport.Run(args, seconds, token);
        result.RequireSuccess("ClusterMirror " + args[0]);
        return result;
    }

    private Task<CommandResult> Shell(string serial, string command, int seconds = 20, CancellationToken token = default) =>
        Command(["-s", serial, "shell", command], seconds, token);

    private async Task<string> Property(string serial, string name, CancellationToken token = default) =>
        (await Shell(serial, "getprop " + name, token: token)).Output.Trim();

    private async Task<string> SingleDevice(CancellationToken token = default)
    {
        var listing = (await Command(["devices", "-l"], token: token)).Output.Split('\n')
            .Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith("List of devices") &&
                !line.StartsWith('*')).Select(line => Regex.Split(line, @"\s+")).ToArray();
        if (listing.Length != 1 || listing[0].Length < 2 || listing[0][1] != "device")
            throw new InvalidOperationException("请仅连接一台已授权的车机。");
        return listing[0][0];
    }

    public async Task<ClusterCheck> Check()
    {
        string serial = await SingleDevice();
        string model = await Property(serial, "ro.product.model");
        string device = await Property(serial, "ro.product.device");
        string sdk = await Property(serial, "ro.build.version.sdk");
        string type = await Property(serial, "ro.build.type");
        string tags = await Property(serial, "ro.build.tags");
        if ((model != "spm8666p1_64_car" && device != "spm8666p1_64_car") || sdk != "28" ||
            type != "userdebug" || !tags.Split(',').Contains("test-keys"))
            throw new InvalidOperationException($"与发布者实测平台不符，已暂停。型号 {model} / {device}，API {sdk}，{type}，{tags}。");
        string fingerprint = await Property(serial, "ro.build.fingerprint");
        if (fingerprint.Length == 0) throw new InvalidOperationException("无法读取系统指纹。");
        string initialBoot = (await Shell(serial, "cat /proc/sys/kernel/random/boot_id")).Output.Trim();
        if (!ValidBoot(initialBoot)) throw new InvalidOperationException("无法读取有效的启动标识。");
        log("车型平台符合，正在请求 adb root 并检测实际权限。");
        await Command(["-s", serial, "root"]);
        await Command(["-s", serial, "wait-for-device"], 35);
        if (await SingleDevice() != serial) throw new InvalidOperationException("车机连接已变化，请重新检测。");
        if (!Regex.IsMatch((await Shell(serial, "id")).Output, @"\buid=0\b"))
            throw new InvalidOperationException("ADB shell 未取得 root。请检查车机调试权限和验证密码。");
        (await Shell(serial, $"test -r {Init} && test -d /system/priv-app && test -d /system/etc/permissions && test -w /data/local/tmp"))
            .RequireSuccess("检查系统路径");
        string boot = (await Shell(serial, "cat /proc/sys/kernel/random/boot_id")).Output.Trim();
        if (boot != initialBoot || await Property(serial, "ro.build.fingerprint") != fingerprint)
            throw new InvalidOperationException("获取 root 后车机启动状态或指纹变化。");
        return new(serial, fingerprint, boot,
            $"平台 {model} / {device}\nAndroid 9 / API 28 · userdebug / test-keys\nADB shell 已取得 root\n系统路径可读，临时目录可写。\n" +
            "系统可写性将在确认后 remount 并进行临时写入测试。\n年款与配置仍需车主确认。");
    }

    internal static void ValidateFiles(ClusterDetails release, string folder)
    {
        if (release.Tag != "v1.37-only-ok" || release.VersionCode != 29 || Path.GetFileName(release.ApkName) != release.ApkName)
            throw new InvalidOperationException("此版本的完整安装脚本尚未审查，请刷新工具版本后再安装。");
        if (AppState.HashFile(Path.Combine(folder, "install_new_car.sh")) != ScriptHash)
            throw new InvalidOperationException("安装脚本与已审查版本不一致，已暂停。");
        using var file = File.OpenRead(Path.Combine(folder, release.ApkName));
        if (Convert.ToHexStringLower(MD5.HashData(file)) != release.Md5)
            throw new InvalidOperationException("APK MD5 校验失败。");
    }

    public async Task Install(ClusterCheck approved, ClusterDetails release, string folder)
    {
        if (!await Installation.WaitAsync(0)) throw new InvalidOperationException("另一项 ClusterMirror 安装正在进行。");
        try { await InstallCore(approved, release, folder); }
        finally { Installation.Release(); }
    }

    private async Task InstallCore(ClusterCheck approved, ClusterDetails release, string folder)
    {
        using var apkLock = new FileStream(Path.Combine(folder, release.ApkName), FileMode.Open, FileAccess.Read, FileShare.Read);
        using var scriptLock = new FileStream(Path.Combine(folder, "install_new_car.sh"), FileMode.Open, FileAccess.Read, FileShare.Read);
        ValidateFiles(release, folder);
        string safeScript = Path.Combine(state.Runtime("Installer", "cluster-installer", ["install_safe_car.sh"]), "install_safe_car.sh");
        using var safeScriptLock = new FileStream(safeScript, FileMode.Open, FileAccess.Read, FileShare.Read);
        var current = await Check();
        if (current.Serial != approved.Serial || current.Fingerprint != approved.Fingerprint || current.BootId != approved.BootId)
            throw new InvalidOperationException("检测后车机状态已变化，请重新检测并确认。");
        string backup = Path.Combine(state.Root, "cluster-backups", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(backup);
        var report = new Dictionary<string, object> { ["serial"] = current.Serial, ["fingerprint"] = current.Fingerprint,
            ["bootId"] = current.BootId, ["version"] = release.Tag, ["stage"] = "backup", ["folder"] = backup,
            ["systemChangesStarted"] = false, ["installerSha256"] = AppState.HashFile(safeScript),
            ["upstreamInstallerSha256"] = ScriptHash };
        string serial = current.Serial;
        bool writing = false, locked = false, scriptMayBeRunning = false, recoveryRequired = false;
        string owner = current.BootId + ":" + Guid.NewGuid().ToString("N");
        var snapshot = new Dictionary<string, ClusterBackup>();
        try
        {
            AppState.WriteJson(Path.Combine(backup, "install.json"), report);
            await AcquireLock(current, owner);
            locked = true;
            foreach (var path in paths)
            {
                string? before = await FileHash(serial, path);
                if (before == null && path == Init) throw new IOException("缺少 init.aee.rc。");
                if (before == null)
                {
                    snapshot[path] = new(false);
                    AppState.WriteJson(Path.Combine(backup, "原文件清单.json"), snapshot);
                    continue;
                }
                string output = Path.Combine(backup, Path.GetFileName(path));
                string metadata = await RecoveryMetadata(serial, path);
                await Command(["-s", serial, "pull", path, output], 45);
                using var input = File.OpenRead(output);
                if (Convert.ToHexStringLower(MD5.HashData(input)) != before || await FileHash(serial, path) != before)
                    throw new IOException("车机原文件备份校验失败：" + path);
                snapshot[path] = new(true, output, before, AppState.HashFile(output), metadata);
                AppState.WriteJson(Path.Combine(backup, "原文件清单.json"), snapshot);
            }
            AppState.WriteJson(Path.Combine(backup, "原文件清单.json"), snapshot);
            string expectedInit = ExpectedInit(File.ReadAllText(snapshot[Init].Local!));
            log("系统原文件已备份并校验到电脑：" + backup);
            foreach (var (localFile, remote) in new[] { (Path.Combine(folder, release.ApkName), "/data/local/tmp/ClusterMirrorRS.apk"),
                         (safeScript, "/data/local/tmp/install_safe_car.sh") })
            {
                await Command(["-s", serial, "push", localFile, remote], 60);
                string actual = (await Shell(serial, "sha256sum " + remote)).Output.Trim();
                if (!Regex.IsMatch(actual, "^" + AppState.HashFile(localFile) + @"\s+\*?" + Regex.Escape(remote) + "$"))
                    throw new IOException("推送文件校验失败：" + Path.GetFileName(localFile));
            }
            if (await SingleDevice() != serial) throw new IOException("目标车机变化。");
            if (await Property(serial, "ro.build.fingerprint") != approved.Fingerprint) throw new IOException("系统指纹已变化。");
            if ((await Shell(serial, "cat /proc/sys/kernel/random/boot_id")).Output.Trim() != approved.BootId)
                throw new IOException("备份后车机已重启，请重新检测。");
            foreach (var path in paths)
                if (await FileHash(serial, path) != snapshot[path].Md5 ||
                    snapshot[path].Present && (AppState.HashFile(snapshot[path].Local!) != snapshot[path].Sha256 ||
                        await RecoveryMetadata(serial, path) != snapshot[path].Metadata))
                    throw new IOException("备份后原文件或电脑副本已变化：" + path);
            writing = true;
            report["systemChangesStarted"] = true;
            report["stage"] = "remount";
            AppState.WriteJson(Path.Combine(backup, "install.json"), report);
            log("开始 remount。随后写入 priv-app、权限白名单和 init 启动配置。");
            var remount = await transport.Run(["-s", serial, "remount"]);
            log(remount.Detail);
            if (await SingleDevice() != serial || await Property(serial, "ro.build.fingerprint") != approved.Fingerprint ||
                (await Shell(serial, "cat /proc/sys/kernel/random/boot_id")).Output.Trim() != approved.BootId)
                throw new IOException("remount 后车机状态已变化，已暂停。");
            foreach (var path in paths)
                if (await FileHash(serial, path) != snapshot[path].Md5 ||
                    snapshot[path].Present && await RecoveryMetadata(serial, path) != snapshot[path].Metadata)
                    throw new IOException("remount 后系统原文件已变化，已暂停：" + path);
            // Keep the upstream pin, but execute the embedded installer with atomic replacement.
            report["stage"] = "safe-installer";
            AppState.WriteJson(Path.Combine(backup, "install.json"), report);
            // Persist the original file state before any installer process can change it.
            await SaveRecoveryState(current, owner, Path.GetFileName(backup), snapshot);
            recoveryRequired = true;
            scriptMayBeRunning = true;
            var installed = await transport.Run(["-s", serial, "shell", "sh /data/local/tmp/install_safe_car.sh"], 150);
            // ClusterTransport only returns a shell result after its completion marker.
            scriptMayBeRunning = false;
            if (installed.ExitCode == 1 && await ConfirmRollback(current, snapshot))
                recoveryRequired = false;
            installed.RequireSuccess("安全安装脚本");
            if (installed.Detail.Contains("[FAIL]", StringComparison.Ordinal) ||
                !Regex.IsMatch(installed.Detail, @"自检结果：通过 \d+ 项，失败 0 项"))
                throw new IOException("安装脚本自检未完全通过。请保留日志和电脑备份，检查车机状态。");
            await VerifySystemFiles(serial, release, expectedInit);
            if (await SingleDevice() != serial || await Property(serial, "ro.build.fingerprint") != approved.Fingerprint ||
                (await Shell(serial, "cat /proc/sys/kernel/random/boot_id")).Output.Trim() != approved.BootId)
                throw new IOException("重启前车机状态已变化。");
            report["stage"] = "reboot";
            report["rebootRequested"] = true;
            AppState.WriteJson(Path.Combine(backup, "install.json"), report);
            log("脚本自检通过，正在重启车机，等待开机及守护进程就绪（最长约 4 分钟）。");
            try
            {
                var reboot = await transport.Run(["-s", serial, "reboot"]);
                if (reboot.ExitCode != 0) log("重启命令返回连接异常，正在核对实际启动状态。");
            }
            catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException)
            { log("重启响应未确认，正在核对实际启动状态。"); }
            await WaitForBoot(current, release, expectedInit);
            recoveryRequired = false;
            report["stage"] = "complete";
            try { AppState.WriteJson(Path.Combine(backup, "install.json"), report); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { log("车机安装及重启自检已通过，但最终报告写入失败：" + error.Message); }
            log("完整安装成功。init.svc.clustermirror = running。电脑备份：" + backup);
        }
        catch (Exception error)
        {
            report["error"] = error.Message;
            report["systemChangesStarted"] = writing;
            report["remoteScriptMayBeRunning"] = scriptMayBeRunning;
            report["recoveryRequired"] = recoveryRequired;
            try { AppState.WriteJson(Path.Combine(backup, "install.json"), report); }
            catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException)
            { log("无法更新安装报告：" + writeError.Message); }
            string recovery = recoveryRequired ? "\n已保留车机安装锁。请先核对系统状态和原始备份，勿重复安装或盲目重启。" : "";
            string uncertain = scriptMayBeRunning ? "\n车机端脚本可能仍在运行。" : "";
            throw new InvalidOperationException(error.Message + uncertain + recovery + "\n电脑备份及安装报告：" + backup, error);
        }
        finally
        {
            if (locked && !recoveryRequired)
                try { await ReleaseLock(serial, owner); }
                catch (Exception error) { log("安装锁未能清理，请保留安装报告：" + error.Message); }
        }
    }

    private async Task<string?> FileHash(string serial, string path, CancellationToken token = default)
    {
        string command = $"if [ -L {path} ]; then echo CM_UNSUPPORTED; " +
            $"elif [ -f {path} ]; then md5sum {path}; " +
            $"elif [ -e {path} ]; then echo CM_UNSUPPORTED; else echo CM_ABSENT; fi";
        string output = (await Shell(serial, command, token: token)).Output.Trim();
        if (output == "CM_ABSENT") return null;
        var match = Regex.Match(output, @"^([a-fA-F0-9]{32})\s+\*?" + Regex.Escape(path) + @"$");
        if (!match.Success) throw new IOException("无法确认系统文件状态或摘要：" + path);
        return match.Groups[1].Value.ToLowerInvariant();
    }

    internal static bool ValidBoot(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;

    private async Task<string> RecoveryMetadata(string serial, string path)
    {
        string result = (await Shell(serial, $"stat -c '%a %u %g' {path} && " +
            $"case \"$(getenforce)\" in Disabled) echo Disabled ;; Enforcing|Permissive) ls -Zd {path} ;; *) false ;; esac")).Output.Trim();
        var match = Regex.Match(result, @"\A([0-7]{3,4} \d+ \d+)\r?\n(" + ContextPattern + @")(?:[ \t]+[^\r\n]+)?\z");
        if (!match.Success) throw new IOException("无法读取文件权限或 SELinux 安全标签：" + path);
        return match.Groups[1].Value + " " + match.Groups[2].Value;
    }

    internal static string ExpectedInit(string original)
    {
        var lines = original.Replace("\r\n", "\n").Split('\n');
        // Mirror the pinned script's strip_head, then ensure it only removed a known ClusterMirror header.
        const string removable = @"^(?:service clustermirror .*|[ \t]*user[ \t]+root[ \t]*|[ \t]*group[ \t]+root[ \t]+graphics[ \t]+input[ \t]*|[ \t]*disabled[ \t]*|[ \t]*oneshot[ \t]*|[ \t]*on[ \t]+boot[ \t]*|[ \t]*on[ \t]+property:sys\.boot_completed=1[ \t]*|[ \t]*start[ \t]+clustermirror[ \t]*|[ \t]*)$";
        int removed = 0;
        while (removed < lines.Length && Regex.IsMatch(lines[removed], removable)) removed++;
        string prefix = string.Join('\n', lines.Take(removed)).Trim();
        if (prefix.Length > 0 && prefix != Header.Trim() &&
            prefix != Header.Replace("    disabled", "    disabled\n    oneshot").Trim())
            throw new IOException("原 init 文件的起始布局不符，官方脚本可能移除其他启动配置，已暂停。");
        string body = string.Join('\n', lines.Skip(removed));
        int bodyLines = body.Split('\n').Length - (body.EndsWith('\n') ? 1 : 0);
        if (bodyLines < 5 || body.Contains("service clustermirror", StringComparison.Ordinal))
            throw new IOException("原 init 文件布局异常或存在其他 ClusterMirror 服务定义。");
        return (Header + "\n\n" + body).TrimEnd('\n', '\r');
    }

    private async Task AcquireLock(ClusterCheck check, string owner)
    {
        string existing = (await Shell(check.Serial,
            $"if [ -d {Lock} ]; then cat {Lock}/owner && printf '\\n' && " +
            $"if [ -e {Lock}/recovery ] || [ -L {Lock}/recovery ]; then printf 'CM_RECOVERY\\n' && cat {Lock}/recovery; fi; fi")).Output.Trim();
        if (existing.Length > 0)
        {
            string[] lines = existing.Split('\n');
            string previous = lines[0].TrimEnd('\r');
            if (!Regex.IsMatch(previous, @"\A[a-f0-9-]{36}:[a-f0-9]{32}\z") ||
                !ValidBoot(previous[..36]) || previous[..36] == check.BootId)
                throw new IOException("车机存在正在进行或状态未知的安装。请先检查上次安装报告和备份。");

            // A reboot ends old processes but cannot prove that their writes were undone.
            if (lines.Length > 1)
            {
                if (lines.Length != paths.Length + 3 || lines[1] != "CM_RECOVERY" || !Regex.IsMatch(lines[2], @"\A[0-9]{8}-[0-9]{6}-[a-f0-9]{8}\z"))
                    throw new IOException("车机的安装恢复记录不完整，请保留上次安装报告和备份。");
                var original = new Dictionary<string, ClusterBackup>();
                for (int i = 0; i < paths.Length; i++)
                {
                    string entry = lines[i + 3];
                    if (entry == "absent" && paths[i] != Init)
                    {
                        original[paths[i]] = new(false);
                        continue;
                    }
                    var match = Regex.Match(entry, @"\A([a-f0-9]{32}) ([0-7]{3,4} \d+ \d+ " + ContextPattern + @")\z");
                    if (!match.Success) throw new IOException("车机的原文件校验记录无效，请保留上次安装报告和备份。");
                    original[paths[i]] = new(true, Md5: match.Groups[1].Value, Metadata: match.Groups[2].Value);
                }
                if (!await ConfirmRollback(check, original))
                    throw new IOException("上次安装的系统文件尚未恢复，已阻止重复安装。请核对原始备份：" + lines[2]);
                log("已核对上次安装的原始系统文件，可以重新安装。");
            }
            await ReleaseLock(check.Serial, previous);
        }
        string result = (await Shell(check.Serial,
            $"if mkdir {Lock} 2>/dev/null; then if printf '%s' '{owner}' > {Lock}/owner; then echo CM_LOCKED; " +
            $"else rm -f {Lock}/owner; rmdir {Lock}; echo CM_LOCK_FAILED; fi; else echo CM_BUSY; fi")).Output.Trim();
        if (result != "CM_LOCKED")
            throw new IOException("车机存在另一项安装或上次执行状态未知。请保留日志和原始备份，检查车机状态。");
    }

    private Task<CommandResult> ReleaseLock(string serial, string owner) => Shell(serial,
        $"if [ \"$(cat {Lock}/owner 2>/dev/null)\" = '{owner}' ] && mkdir {Lock}/releasing; then " +
        $"if [ \"$(cat {Lock}/owner 2>/dev/null)\" = '{owner}' ]; then " +
        $"rm -f {Lock}/recovery {Lock}/recovery.new && rm {Lock}/owner && rmdir {Lock}/releasing {Lock}; " +
        $"else rmdir {Lock}/releasing && false; fi; else false; fi");

    private Task<CommandResult> SaveRecoveryState(ClusterCheck check, string owner, string backupName,
        IReadOnlyDictionary<string, ClusterBackup> snapshot)
    {
        // File entries contain validated digests, numeric permissions and safe context tokens.
        string entries = string.Join(' ', paths.Select(path => snapshot[path] is { Present: true } item
            ? $"'{item.Md5} {item.Metadata}'" : "'absent'"));
        return Shell(check.Serial, $"[ \"$(cat {Lock}/owner)\" = '{owner}' ] && " +
            $"printf '%s\\n' '{backupName}' {entries} > {Lock}/recovery.new && " +
            $"mv -f {Lock}/recovery.new {Lock}/recovery && sync", 45);
    }

    private async Task<bool> ConfirmRollback(ClusterCheck check, IReadOnlyDictionary<string, ClusterBackup> original)
    {
        try
        {
            if (await SingleDevice() != check.Serial || await Property(check.Serial, "ro.build.fingerprint") != check.Fingerprint ||
                (await Shell(check.Serial, "cat /proc/sys/kernel/random/boot_id")).Output.Trim() != check.BootId)
                return false;
            foreach (var path in paths)
            {
                var item = original[path];
                if (await FileHash(check.Serial, path) != item.Md5 || item.Present &&
                    await RecoveryMetadata(check.Serial, path) != item.Metadata)
                    return false;
            }
            return (await Shell(check.Serial, "cat /proc/sys/kernel/random/boot_id")).Output.Trim() == check.BootId;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
        {
            log("无法核对系统文件恢复状态：" + error.Message);
            return false;
        }
    }

    private async Task VerifySystemFiles(string serial, ClusterDetails release, string expectedInit, CancellationToken token = default)
    {
        if (await FileHash(serial, SysApk, token) != release.Md5) throw new IOException("系统 APK 摘要不匹配。");
        string init = (await Shell(serial, "cat " + Init, token: token)).Output.Replace("\r\n", "\n").TrimEnd('\r', '\n');
        if (init != expectedInit) throw new IOException("init 配置与预期不一致，已暂停后续操作。");
        string xml = (await Shell(serial, "cat " + Xml, token: token)).Output;
        var permissions = System.Xml.Linq.XDocument.Parse(xml).Root;
        if (permissions?.Name.LocalName != "permissions" ||
            !permissions.Elements("privapp-permissions").Any(entry => (string?)entry.Attribute("package") == ClusterRelease.Package &&
                entry.Elements("permission").Any(item => (string?)item.Attribute("name") == "android.permission.CAPTURE_VIDEO_OUTPUT")))
            throw new IOException("权限白名单内容不正确。");
        foreach (var path in paths)
            if ((await Shell(serial, $"stat -c '%a %u %g' {path}", token: token)).Output.Trim() != "644 0 0")
                throw new IOException("安装文件权限或属主不正确：" + path);
    }

    internal async Task WaitForBoot(ClusterCheck approved, ClusterDetails release, string expectedInit,
        TimeSpan? timeout = null, TimeSpan? interval = null)
    {
        using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(4));
        string last = "等待车机重新连接。";
        try
        {
            while (true)
            {
                await Task.Delay(interval ?? TimeSpan.FromSeconds(4), deadline.Token);
                try
                {
                    string serial = approved.Serial;
                    if (await SingleDevice(deadline.Token) != serial ||
                        await Property(serial, "ro.build.fingerprint", deadline.Token) != approved.Fingerprint)
                        throw new InvalidOperationException("车机或系统指纹已变化。");
                    string boot = (await Shell(serial, "cat /proc/sys/kernel/random/boot_id", 8, deadline.Token)).Output.Trim();
                    if (!ValidBoot(boot) || boot == approved.BootId)
                        throw new IOException("尚未读到有效的新启动标识。");
                    if (await Property(serial, "sys.boot_completed", deadline.Token) != "1" ||
                        await Property(serial, "init.svc.clustermirror", deadline.Token) != "running")
                    { last = "车机尚未完成开机或守护进程未就绪。"; continue; }
                    // adbd may return to shell privileges after a reboot. Both
                    // process verification and lock cleanup need access to root files.
                    if (!Regex.IsMatch((await Shell(serial, "id", token: deadline.Token)).Output, @"\buid=0\b"))
                    {
                        await Command(["-s", serial, "root"], 10, deadline.Token);
                        await Command(["-s", serial, "wait-for-device"], 15, deadline.Token);
                        if (await SingleDevice(deadline.Token) != serial ||
                            await Property(serial, "ro.build.fingerprint", deadline.Token) != approved.Fingerprint ||
                            (await Shell(serial, "cat /proc/sys/kernel/random/boot_id", token: deadline.Token)).Output.Trim() != boot ||
                            !Regex.IsMatch((await Shell(serial, "id", token: deadline.Token)).Output, @"\buid=0\b"))
                            throw new IOException("重连后无法确认目标车机及 root 权限。");
                    }
                    string version = (await Shell(serial, "dumpsys package " + ClusterRelease.Package, token: deadline.Token)).Output;
                    // Disabled system-package history can follow the active package in dumpsys.
                    string active = version.Split("Hidden system packages:", 2, StringSplitOptions.None)[0];
                    string versionName = Regex.Match(active, @"(?m)^\s*versionName=([^\r\n]*)").Groups[1].Value.Trim();
                    string versionCode = Regex.Match(active, @"\bversionCode=(\d+)\b").Groups[1].Value;
                    if (versionName != release.Tag.TrimStart('v') || versionCode != release.VersionCode.ToString())
                        throw new IOException("重启后应用版本不匹配。");
                    string processes = (await Shell(serial, "ps -A", token: deadline.Token)).Output;
                    bool captureServer = false;
                    foreach (Match process in Regex.Matches(processes, @"(?m)^root\s+(\d+)\s+[^\r\n]*(?:app_process|CaptureServer)[^\r\n]*$"))
                    {
                        string commandLine = (await Shell(serial, "/system/bin/cat /proc/" + process.Groups[1].Value +
                            "/cmdline", token: deadline.Token)).Output;
                        if (commandLine.Split('\0', StringSplitOptions.RemoveEmptyEntries).Contains("com.driver.clustermirror.rs.CaptureServer"))
                        { captureServer = true; break; }
                    }
                    if (!captureServer) throw new IOException("未找到以 root 运行的目标 CaptureServer。");
                    await VerifySystemFiles(serial, release, expectedInit, deadline.Token);
                    // All acceptance evidence must belong to the same completed boot.
                    if (await SingleDevice(deadline.Token) != serial ||
                        await Property(serial, "ro.build.fingerprint", deadline.Token) != approved.Fingerprint ||
                        await Property(serial, "sys.boot_completed", deadline.Token) != "1" ||
                        await Property(serial, "init.svc.clustermirror", deadline.Token) != "running" ||
                        (await Shell(serial, "cat /proc/sys/kernel/random/boot_id", token: deadline.Token)).Output.Trim() != boot)
                        throw new IOException("验收期间车机连接、启动状态或守护进程发生变化。");
                    return;
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException or System.Xml.XmlException)
                { last = error.Message; }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        { throw new TimeoutException("重启后自检未完成：" + last); }
    }
}
