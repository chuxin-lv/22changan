using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CarTool.Services;

internal sealed record PackageItem(string Name, string Source, string Version, long Size, string? Path,
    string Package, string Sha256, bool IsLocal = false, bool NeedsSignature = false, bool IsOnline = false,
    bool SignatureUnknown = false)
{
    public string SizeLabel => Size > 0 ? $"{Size / 1048576d:0.0} MB" : "—";
    public string VersionLabel => IsLocal ? Version : Version.Split('-', 2)[0];
    public string Summary => Package == ClusterRelease.Package ? "专用车型 · 系统级部署" :
        Path == null ? "从发布页获取并校验" : $"{Version}  ·  {SizeLabel}" +
            (SignatureUnknown ? " · 签名未验证" : NeedsSignature ? " · 签名无效" : "");
}

internal sealed class PackageLibrary(AppState state, ApkService apk)
{
    public const string OfficialPackage = "com.shihab.diplay.hudtest";
    private const string Asset = "dica-release.apk";
    private const string Repo = "https://gitee.com/jiuyueji/diplay_changan/releases/download/";
    private const string Api = "https://gitee.com/api/v5/repos/jiuyueji/diplay_changan/releases/latest";
    private const int MaxSize = 128 * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(24)
    };

    public PackageItem Bundled()
    {
        using var manifest = JsonDocument.Parse(AppState.Resource("Packages.manifest.json"));
        var package = manifest.RootElement.GetProperty("packages")[0];
        string file = package.GetProperty("filename").GetString()!;
        string folder = state.Runtime("Packages", "offline-packages", [file]);
        string apkPath = Path.Combine(folder, file);
        string hash = package.GetProperty("sha256").GetString()!;
        if (AppState.HashFile(apkPath) != hash)
            throw new IOException("内置 DiPlay 安装包摘要不匹配。");
        return new("DiPlay 离线备用版", "内置正式版", package.GetProperty("version").GetString()!,
            new FileInfo(apkPath).Length, apkPath, OfficialPackage, hash);
    }

    public static PackageItem Online => new("DiPlay 最新正式版", "九月季 · 在线", "待查询", 0, null, OfficialPackage, "", IsOnline: true);

    public PackageItem? Cached()
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(state.Downloads, "latest.json")));
            var entry = json.RootElement;
            string tag = entry.GetProperty("tag").GetString() ?? "";
            string version = entry.GetProperty("version").GetString() ?? "";
            string hash = entry.GetProperty("sha256").GetString() ?? "";
            long size = entry.GetProperty("size").GetInt64();
            if (!ValidTag(tag) || !Regex.IsMatch(hash, "^[a-f0-9]{64}$") || size is <= 0 or > MaxSize ||
                VersionCore(version) != tag.TrimStart('v') ||
                entry.GetProperty("package").GetString() != OfficialPackage ||
                entry.GetProperty("version_code").GetInt32() <= 0 ||
                entry.GetProperty("publisher_checksum").ValueKind != JsonValueKind.True)
                return null;
            var path = AssetPath(tag, hash);
            if (!File.Exists(path) || new FileInfo(path).Length != size || AppState.HashFile(path) != hash)
                return null;
            return new("DiPlay 已下载正式版", "下载缓存", version, size, path, OfficialPackage, hash);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentNullException)
        { return null; }
    }

    private string AssetPath(string tag, string hash) => Path.Combine(state.Downloads, $"{tag}-{hash[..12]}-{Asset}");

    public async Task<PackageItem> Download(Action<string> log)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        using var details = await Request(new Uri(Api), "application/json", deadline.Token);
        await using var jsonStream = await details.Content.ReadAsStreamAsync(deadline.Token);
        using var jsonData = new MemoryStream();
        await CopyLimited(jsonStream, jsonData, 1024 * 1024, deadline.Token);
        jsonData.Position = 0;
        using var json = await JsonDocument.ParseAsync(jsonData, cancellationToken: deadline.Token);
        var entry = json.RootElement;
        string tag = entry.GetProperty("tag_name").GetString() ?? "";
        if (!ValidTag(tag) || entry.TryGetProperty("prerelease", out var preview) && preview.ValueKind == JsonValueKind.True)
            throw new InvalidOperationException("Gitee 没有返回可识别的 DiPlay 正式版本。");
        string endpoint = Repo + tag + "/" + Asset;
        if (!entry.GetProperty("assets").EnumerateArray().Any(asset => asset.GetProperty("name").GetString() == Asset
            && asset.GetProperty("browser_download_url").GetString() == endpoint))
            throw new InvalidOperationException($"发布页 {tag} 暂未提供正式 APK。");
        string expected = PublisherChecksum(entry.GetProperty("body").GetString() ?? "");
        if (Cached() is { } cached && VersionCore(cached.Version) == tag.TrimStart('v')
            && cached.Sha256.StartsWith(expected, StringComparison.Ordinal))
            return cached;

        Directory.CreateDirectory(state.Downloads);
        string folder = Path.Combine(state.Downloads, ".download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string temporary = Path.Combine(folder, Asset);
            log($"正在下载九月季 DiPlay {tag}…");
            using var response = await Request(new Uri(endpoint), "application/octet-stream", deadline.Token);
            await using (var input = await response.Content.ReadAsStreamAsync(deadline.Token))
            await using (var output = File.Create(temporary))
                await CopyLimited(input, output, MaxSize, deadline.Token);
            long length = new FileInfo(temporary).Length;
            if (length == 0 || response.Content.Headers.ContentLength is long announced && length != announced)
                throw new IOException("下载的 APK 文件不完整。");
            string sha = AppState.HashFile(temporary);
            if (!sha.StartsWith(expected, StringComparison.Ordinal))
                throw new InvalidOperationException("APK 与九月季发布的 SHA-256 不匹配。");
            var meta = await apk.Inspect(temporary);
            if (meta.Package != OfficialPackage || VersionCore(meta.Version) != tag.TrimStart('v') || meta.Verified == false)
                throw new InvalidOperationException("APK 的包名、版本或签名与正式发布信息不一致。");
            string destination = AssetPath(tag, sha);
            File.Move(temporary, destination, overwrite: true);
            AppState.WriteJson(Path.Combine(state.Downloads, "latest.json"), new
            {
                tag, version = meta.Version, version_code = meta.VersionCode, label = "DiPlay 已下载正式版",
                package = OfficialPackage, size = length, sha256 = sha, publisher_checksum = true
            });
            return new("DiPlay 已下载正式版", "下载缓存", meta.Version, length, destination, OfficialPackage, sha);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    public static string PublisherChecksum(string notes)
    {
        var hashes = new List<string>();
        string[] patterns =
        [
            @"^\s*\|\s*dica-release\.apk\s*\|\s*([^|]*?)\s*\|?\s*$",
            @"^\s*SHA-?256\s*\(\s*dica-release\.apk\s*\)\s*=\s*(\S+)\s*$",
            @"^\s*(\S+)\s+\*?(?:\./)?dica-release\.apk\s*$",
            @"^\s*dica-release\.apk\s*[:=]\s*(\S+)\s*$"
        ];
        foreach (var line in notes.Replace("\x60", "").Split('\n'))
        {
            foreach (var pattern in patterns)
            {
                var match = Regex.Match(line, pattern, RegexOptions.IgnoreCase);
                if (!match.Success) continue;
                string value = match.Groups[1].Value.Trim();
                if (!Regex.IsMatch(value, @"^(?:[a-f0-9]{64}|[a-f0-9]{16,63}(?:…|\.{3}))$", RegexOptions.IgnoreCase))
                    throw new InvalidOperationException("发布页中的正式 APK 摘要格式无效。");
                hashes.Add(value.TrimEnd('.', '…').ToLowerInvariant());
                break;
            }
        }
        string mostComplete = hashes.OrderByDescending(hash => hash.Length).FirstOrDefault()
            ?? throw new InvalidOperationException("发布页缺少正式 APK 的 SHA-256。");
        if (hashes.Any(hash => !mostComplete.StartsWith(hash, StringComparison.Ordinal)))
            throw new InvalidOperationException("发布页提供的正式 APK 摘要相互矛盾。");
        return mostComplete;
    }

    internal static async Task<HttpResponseMessage> Request(Uri uri, string accept, CancellationToken token)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
                uri.Host is not ("gitee.com" or "foruda.gitee.com") || uri.UserInfo.Length != 0)
                throw new InvalidOperationException("Gitee 返回了非预期的下载地址。");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("QiyuanCarTool/3.0");
            request.Headers.Accept.ParseAdd(accept);
            var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                    && response.Headers.Location is Uri next)
                {
                    uri = next.IsAbsoluteUri ? next : new Uri(uri, next);
                    continue;
                }
                throw new HttpRequestException($"Gitee 请求失败（HTTP {(int)response.StatusCode}）。");
            }
        }
        throw new HttpRequestException("下载地址重定向次数过多。");
    }

    internal static async Task CopyLimited(Stream input, Stream output, int maximum, CancellationToken token)
    {
        var buffer = new byte[128 * 1024];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) != 0)
        {
            if (output.Length + count > maximum) throw new IOException("发布附件超过大小限制。");
            await output.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }

    private static bool ValidTag(string value) => Regex.IsMatch(value, @"^v?\d+(?:\.\d+){2}$");
    private static string VersionCore(string value) => value.Split('-', 2)[0];

    public async Task<PackageItem> Import(string path, ToolLocations? tools = null)
    {
        var full = Path.GetFullPath(path);
        using var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        var info = await apk.Inspect(full, tools);
        if (info.HasPrivateAssets && info.Package != OfficialPackage)
            throw new InvalidOperationException("该 APK 包含私密凭据文件，请选择不含凭据的完整应用。");
        return new(Path.GetFileName(full), "自定义 APK", info.Version, input.Length, full, info.Package,
            AppState.HashFile(full), IsLocal: true, NeedsSignature: info.Verified == false,
            SignatureUnknown: info.Verified == null);
    }
}
