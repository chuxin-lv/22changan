using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace CarTool.Services;

internal sealed record ApkInfo(string Package, string Version, int VersionCode, int? MinSdk,
    bool? Verified, bool V1, bool V2, bool V3, string Fingerprint, bool HasPrivateAssets);

internal sealed record ToolLocations(string? JavaHome = null, string? BuildTools = null);
internal sealed record SigningKey(string File, string Alias, string StorePassword, string KeyPassword);

internal sealed class ApkService(AppState state)
{
    private readonly Lazy<string> aapt = new(() => Path.Combine(
        state.Runtime("Reader", "apk-reader", ["aapt2.exe", "libwinpthread-1.dll"]), "aapt2.exe"));

    private sealed record Tools(string? Java, string? Keytool, string? Zipalign, string? Apksigner)
    {
        public bool CanVerify => Java != null && Apksigner != null;
    }

    private Tools Resolve(ToolLocations? locations)
    {
        string? javaHome = Nonempty(locations?.JavaHome) ?? Nonempty(state.Setting("java_home"))
            ?? Environment.GetEnvironmentVariable("JAVA_HOME");
        string? java = FindExe(javaHome == null ? null : Path.Combine(javaHome, "bin"), "java.exe");
        string? keytool = FindExe(java == null ? null : Path.GetDirectoryName(java), "keytool.exe");
        var locationsToSearch = new List<string>();
        string? build = Nonempty(locations?.BuildTools) ?? Nonempty(state.Setting("build_tools"))
            ?? Environment.GetEnvironmentVariable("ANDROID_BUILD_TOOLS");
        if (build != null) locationsToSearch.Add(build);
        foreach (var sdk in new[]
        {
            state.Setting("android_home"), Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Environment.GetEnvironmentVariable("ANDROID_HOME"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk")
        })
        {
            if (string.IsNullOrWhiteSpace(sdk)) continue;
            string directory = Path.Combine(sdk, "build-tools");
            if (Directory.Exists(directory))
                locationsToSearch.AddRange(Directory.EnumerateDirectories(directory)
                    .OrderByDescending(path => Version.TryParse(Path.GetFileName(path), out var version) ? version : new Version()));
        }
        string? pair = locationsToSearch.FirstOrDefault(path =>
            File.Exists(Path.Combine(path, "zipalign.exe")) && File.Exists(Path.Combine(path, "lib", "apksigner.jar")));
        return new(java, keytool, pair == null ? null : Path.Combine(pair, "zipalign.exe"),
            pair == null ? null : Path.Combine(pair, "lib", "apksigner.jar"));
    }

    private static string? Nonempty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? FindExe(string? directory, string name)
    {
        if (directory != null && File.Exists(Path.Combine(directory, name)))
            return Path.GetFullPath(Path.Combine(directory, name));
        if (directory != null) return null;
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(path => path.Trim('"', ' ')).Where(Path.IsPathFullyQualified)
            .Select(path => Path.Combine(path, name)).FirstOrDefault(File.Exists);
    }

    private static async Task<CommandResult> Signer(Tools tools, string[] args,
        IReadOnlyDictionary<string, string>? env = null, IReadOnlyList<string>? secrets = null)
    {
        if (!tools.CanVerify)
            throw new InvalidOperationException("请选择 JDK 目录和含 zipalign、apksigner 的 Android SDK Build-Tools 目录。");
        return await Commands.Run(tools.Java!, new[] { "-jar", tools.Apksigner! }.Concat(args), 90, env, secrets);
    }

    public Task<ApkInfo> Inspect(string file, ToolLocations? tools = null) => Inspect(file, Resolve(tools));

    private async Task<ApkInfo> Inspect(string file, Tools tools)
    {
        if (!File.Exists(file) || !Path.GetExtension(file).Equals(".apk", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择一个有效的 .apk 文件。");
        bool privateAssets;
        bool hasLegacySignature;
        using (var archive = ZipFile.OpenRead(file))
        {
            if (archive.GetEntry("AndroidManifest.xml") == null)
                throw new InvalidOperationException("APK 缺少 AndroidManifest.xml。");
            privateAssets = archive.Entries.Any(entry => entry.FullName.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)
                && (entry.FullName.Contains("/offline-mfi/", StringComparison.OrdinalIgnoreCase) ||
                    new[] { ".jks", ".keystore", ".p12", ".pfx", ".pk8", ".p7b", ".key", ".pem" }.Contains(
                        Path.GetExtension(entry.Name), StringComparer.OrdinalIgnoreCase)));
            hasLegacySignature = archive.Entries.Any(entry => entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)
                && entry.Name.EndsWith(".SF", StringComparison.OrdinalIgnoreCase));
        }
        var badging = await Commands.Run(aapt.Value, ["dump", "badging", file], 30);
        badging.RequireSuccess("读取 APK 信息");
        var package = Regex.Match(badging.Output, @"(?m)^package: name='([^']+)' versionCode='(\d+)' versionName='([^']*)'([^\r\n]*)");
        if (!package.Success || !int.TryParse(package.Groups[2].Value, out int versionCode))
            throw new InvalidOperationException("无法读取 APK 包名或版本。");
        if (Regex.IsMatch(package.Groups[4].Value, @"\bsplit='[^']+'"))
            throw new InvalidOperationException("请选择完整的单 APK 文件。");
        var minSdk = Regex.Match(badging.Output, @"(?m)^(?:minSdkVersion|sdkVersion):?'(\d+)'");
        int? min = int.TryParse(minSdk.Groups[1].Value, out int api) ? api : null;
        var info = new ApkInfo(package.Groups[1].Value, package.Groups[3].Value, versionCode, min,
            null, false, false, false, "", privateAssets);
        if (!tools.CanVerify) return info;

        var verification = await Signer(tools, ["verify", "--verbose", "--print-certs", file]);
        bool v1 = HasScheme(verification.Output, "v1");
        if (verification.ExitCode == 0 && !v1 && hasLegacySignature)
        {
            var legacy = await Signer(tools, ["verify", "--verbose", "--min-sdk-version", "23", file]);
            v1 = legacy.ExitCode == 0 && HasScheme(legacy.Output, "v1");
        }
        return info with
        {
            Verified = verification.ExitCode == 0, V1 = v1,
            V2 = HasScheme(verification.Output, "v2"), V3 = HasScheme(verification.Output, "v3"),
            Fingerprint = Regex.Match(verification.Output, @"Signer #1 certificate SHA-256 digest:\s*([a-fA-F0-9]+)").Groups[1].Value.ToLowerInvariant()
        };
    }

    private static bool HasScheme(string output, string scheme) =>
        Regex.IsMatch(output, $@"(?m)Verified using {scheme} scheme[^\r\n]*:\s*true");

    public async Task Verify(PackageItem item, ToolLocations locations)
    {
        if (item.Path == null || !item.IsLocal) throw new InvalidOperationException("请先导入本地 APK。");
        using var source = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (AppState.HashFile(item.Path) != item.Sha256)
            throw new InvalidOperationException("源 APK 已变化，请重新导入。");
        var info = await Inspect(item.Path, locations);
        if (info.Verified == null)
            throw new InvalidOperationException("尚未验证签名。请选择 JDK 和含 apksigner 的 Build-Tools 目录。");
        if (info.Verified == false)
            throw new InvalidOperationException("APK 未签名或签名无效。自有 APK 可生成新签名，正式版请重新下载。");
    }

    public async Task CreateKey(SigningKey key, ToolLocations locations)
    {
        if (string.IsNullOrWhiteSpace(key.Alias) || key.StorePassword.Length < 6)
            throw new InvalidOperationException("创建密钥需要别名和至少 6 位的仓库密码。");
        var tools = Resolve(locations);
        if (tools.Keytool == null) throw new InvalidOperationException("找不到 keytool。请选择 JDK 目录。");
        string destination = Path.GetFullPath(key.File);
        if (File.Exists(destination)) throw new IOException("请选择新的密钥仓库文件名。");
        string work = CreateStaging(destination);
        try
        {
            string output = Path.Combine(work, "key.p12");
            var result = await Commands.Run(tools.Keytool, ["-genkeypair", "-keystore", output,
                "-storetype", "PKCS12", "-alias", key.Alias, "-keyalg", "RSA", "-keysize", "4096",
                "-validity", "9125", "-dname", "CN=Local APK Developer", "-storepass:env", "CAR_APK_STORE_PASS",
                "-keypass:env", "CAR_APK_STORE_PASS", "-noprompt"], 90, Secrets(key), [key.StorePassword]);
            result.RequireSuccess("创建签名仓库");
            File.Move(output, destination);
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    public async Task<ApkInfo> Sign(PackageItem item, string destination, SigningKey key,
        ToolLocations locations, Action<string> log)
    {
        if (item.Path == null || !item.IsLocal)
            throw new InvalidOperationException("请先导入自有 APK。");
        if (!File.Exists(key.File) || string.IsNullOrWhiteSpace(key.Alias) || key.StorePassword.Length == 0)
            throw new InvalidOperationException("请填写有效的签名仓库、别名和仓库密码。");
        destination = Path.GetFullPath(destination);
        if (!Path.GetExtension(destination).Equals(".apk", StringComparison.OrdinalIgnoreCase) || File.Exists(destination))
            throw new IOException("请使用新的 .apk 文件名。");

        var tools = Resolve(locations);
        if (!tools.CanVerify || tools.Zipalign == null)
            throw new InvalidOperationException("请选择 JDK 目录和含 zipalign、apksigner 的 Android SDK Build-Tools 目录。");
        using var source = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (AppState.HashFile(item.Path) != item.Sha256)
            throw new InvalidOperationException("源 APK 已变化，请重新导入。");
        var before = await Inspect(item.Path, tools);
        if (before.Package is PackageLibrary.OfficialPackage or ClusterRelease.Package || before.HasPrivateAssets)
            throw new InvalidOperationException("请使用自有、且不含认证凭据的 APK。九月季正式版可从软件库安装。");

        string work = CreateStaging(destination);
        try
        {
            string aligned = Path.Combine(work, "aligned.apk");
            string signed = Path.Combine(work, "signed.apk");
            log("正在执行九月季兼容配置的 16 KB 对齐与 v1/v2 签名。");
            (await Commands.Run(tools.Zipalign, ["-P", "16", "-f", "4", item.Path, aligned], 75)).RequireSuccess("对齐 APK");
            (await Signer(tools, ["sign", "--ks", key.File, "--ks-key-alias", key.Alias, "--ks-pass", "env:CAR_APK_STORE_PASS",
                "--key-pass", "env:CAR_APK_KEY_PASS", "--v1-signing-enabled", "true", "--v2-signing-enabled", "true",
                "--v3-signing-enabled", "false", "--v4-signing-enabled", "false", "--out", signed, aligned],
                Secrets(key), [key.StorePassword, key.KeyPassword])).RequireSuccess("签名 APK");
            (await Commands.Run(tools.Zipalign, ["-c", "-P", "16", "4", signed], 45)).RequireSuccess("复核 APK 对齐");
            var after = await Inspect(signed, tools);
            if (after.Verified != true || !after.V1 || !after.V2 || after.V3 || after.Package != before.Package
                || after.VersionCode != before.VersionCode || after.Version != before.Version)
                throw new InvalidOperationException("签名、包名或版本复核失败。");
            File.Move(signed, destination);
            return after;
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static Dictionary<string, string> Secrets(SigningKey key) => new()
    {
        ["CAR_APK_STORE_PASS"] = key.StorePassword,
        ["CAR_APK_KEY_PASS"] = key.KeyPassword.Length == 0 ? key.StorePassword : key.KeyPassword
    };

    private static string CreateStaging(string destination)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".apk-sign-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        return temporary;
    }
}
