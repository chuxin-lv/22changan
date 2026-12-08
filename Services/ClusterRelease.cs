using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CarTool.Services;

internal sealed record ClusterDetails(string Tag, string Notes, string ApkName, string Md5,
    int VersionCode, IReadOnlyDictionary<string, string> Assets)
{
    public PackageItem Item => new("ClusterMirror 仪表投屏 RS", "九月季 · 专用部署", Tag.TrimStart('v'),
        0, null, ClusterRelease.Package, "", IsOnline: true);
}

internal sealed class ClusterRelease(AppState state, ApkService apk)
{
    public const string Package = "com.driver.clustermirror.rs";
    public const string Page = "https://gitee.com/jiuyueji/car-cluster-mirror/releases";
    public static PackageItem Placeholder => new("ClusterMirror 仪表投屏 RS", "九月季 · 专用部署", "待查询",
        0, null, Package, "", IsOnline: true);
    public static string Rules => "发布者当前仅实测长安 UNI-V 2022 款尊贵版（spm8666p1_64_car，Android 9）。\n\n" +
        "完整部署需要 adb root、写入 /system 的 priv-app 和权限白名单、修改 init.aee.rc，并重启车机。" +
        "操作前需准备完整备份和系统恢复手段。安装后需切换到 U 盘模式使用。\n\n" +
        "请先检测车型和权限，再确认系统级完整安装。工具会备份原文件到电脑，并在重启后自检。";

    public async Task<ClusterDetails> Query()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var response = await PackageLibrary.Request(
            new Uri("https://gitee.com/api/v5/repos/jiuyueji/car-cluster-mirror/releases/latest"), "application/json", deadline.Token);
        await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var memory = new MemoryStream();
        await PackageLibrary.CopyLimited(input, memory, 1024 * 1024, deadline.Token);
        using var json = JsonDocument.Parse(memory.ToArray());
        return Parse(json.RootElement);
    }

    internal static ClusterDetails Parse(JsonElement root)
    {
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Regex.IsMatch(tag, @"^v\d+\.\d+(?:\.\d+)?(?:-[A-Za-z0-9-]+)?$") ||
            root.GetProperty("prerelease").GetBoolean())
            throw new InvalidOperationException("ClusterMirror 没有返回可识别的正式版本。");
        string name = $"ClusterMirror-{tag}.apk";
        string notes = root.GetProperty("body").GetString() ?? "";
        var md5 = Regex.Match(notes, Regex.Escape(name) + @"[^\r\n]{0,160}md5\s*\x60?([a-f0-9]{32})\b", RegexOptions.IgnoreCase);
        var code = Regex.Match(notes, @"versionCode\s+(\d+)", RegexOptions.IgnoreCase);
        if (!notes.Contains(Package, StringComparison.Ordinal) || !md5.Success || !code.Success)
            throw new InvalidOperationException("发布信息缺少包名、版本或 APK MD5，请查看发布页。");
        string prefix = $"https://gitee.com/jiuyueji/car-cluster-mirror/releases/download/{tag}/";
        var assets = root.GetProperty("assets").EnumerateArray()
            .Where(asset => asset.GetProperty("browser_download_url").GetString()?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .ToDictionary(asset => asset.GetProperty("name").GetString()!,
                asset => asset.GetProperty("browser_download_url").GetString()!, StringComparer.Ordinal);
        string[] required = [name, "install.bat", "install_new_car.sh", "diag_daemon.sh", "uninstall_all.bat",
            "uninstall_all.sh", "安装指南.md", "发布说明.md"];
        foreach (string file in required)
            if (!assets.ContainsKey(file) || assets[file] != prefix + Uri.EscapeDataString(file))
                throw new InvalidOperationException("发布页缺少完整安装附件：" + file);
        return new(tag, notes, name, md5.Groups[1].Value.ToLowerInvariant(), int.Parse(code.Groups[1].Value),
            required.ToDictionary(file => file, file => assets[file]));
    }

    public async Task<string> Download(ClusterDetails release, Action<string> log)
    {
        string root = Path.Combine(state.Downloads, "cluster-mirror");
        Directory.CreateDirectory(root);
        string staging = Path.Combine(root, ".download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var hashes = new Dictionary<string, string>();
            foreach (var asset in release.Assets)
            {
                log("下载 ClusterMirror 附件 · " + asset.Key);
                using var response = await PackageLibrary.Request(new Uri(asset.Value), "application/octet-stream", deadline.Token);
                string file = Path.Combine(staging, asset.Key);
                await using (var input = await response.Content.ReadAsStreamAsync(deadline.Token))
                await using (var output = File.Create(file))
                    await PackageLibrary.CopyLimited(input, output, asset.Key == release.ApkName ? 128 * 1024 * 1024 : 2 * 1024 * 1024,
                        deadline.Token);
                if (new FileInfo(file).Length == 0) throw new IOException("附件为空：" + asset.Key);
                hashes.Add(asset.Key, AppState.HashFile(file));
            }
            string apkFile = Path.Combine(staging, release.ApkName);
            using (var stream = File.OpenRead(apkFile))
                if (!Convert.ToHexStringLower(MD5.HashData(stream)).Equals(release.Md5, StringComparison.Ordinal))
                    throw new IOException("ClusterMirror APK 与发布者 MD5 不匹配。");
            var meta = await apk.Inspect(apkFile);
            if (meta.Package != Package || meta.Version != release.Tag.TrimStart('v') ||
                meta.VersionCode != release.VersionCode || meta.Verified == false)
                throw new IOException("ClusterMirror APK 包名、版本或签名校验失败。");
            File.WriteAllText(Path.Combine(staging, "版本核对说明.txt"),
                Rules + "\n\n发布页 " + Page + "\n发布者 APK MD5 " + release.Md5 +
                "\n其余附件 SHA-256 为本地记录，可用于后续检查文件变化。\n" +
                "这些是发布者原始附件。直接运行其中的安装脚本不包含本工具的失败恢复保护；建议使用工具内的确认完整安装。");
            AppState.WriteJson(Path.Combine(staging, "附件SHA256.json"), hashes);
            string target = Path.Combine(root, release.Tag + "-" + DateTime.Now.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.Move(staging, target);
            return target;
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }
}
