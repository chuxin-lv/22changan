using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CarTool.Services;

internal sealed class AppState
{
    public static readonly string[] AdbFiles = ["adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll", "libwinpthread-1.dll"];
    private readonly object runtimeLock = new();
    public string Root { get; }
    public string Downloads => Path.Combine(Root, "downloads");
    public string Logs => Path.Combine(Root, "logs");
    public int Port { get; }
    private readonly Dictionary<string, string> settings = new(StringComparer.Ordinal);

    public AppState(string? root = null, int? port = null)
    {
        Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QiyuanCarTool");
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "settings.json")));
            if (json.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var setting in json.RootElement.EnumerateObject())
                    if (setting.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        settings[setting.Name] = setting.Value.ToString();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        Port = port ?? (int.TryParse(Setting("adb_port"), out int saved) && saved is >= 1024 and <= 65535 ? saved : 5038);
    }

    public string? Setting(string name) => settings.GetValueOrDefault(name);

    public static Stream Resource(string name) =>
        Assembly.GetExecutingAssembly().GetManifestResourceStream("Payload." + name)
        ?? throw new InvalidOperationException("找不到内置资源 " + name);

    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public string Runtime(string category, string folder, IReadOnlyList<string> files)
    {
        lock (runtimeLock)
        {
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var file in files)
            {
                using var stream = Resource(category + "." + file);
                byte[] hash = SHA256.HashData(stream);
                combined.AppendData(hash);
                hashes.Add(file, Convert.ToHexStringLower(hash));
            }
            var basePath = Path.Combine(Root, "runtime", folder);
            var target = Path.Combine(basePath, Convert.ToHexStringLower(combined.GetHashAndReset()));
            if (!Directory.Exists(target))
            {
                var staging = Path.Combine(basePath, ".copy-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    foreach (var file in files)
                    {
                        using var source = Resource(category + "." + file);
                        using var output = File.Create(Path.Combine(staging, file));
                        source.CopyTo(output);
                    }
                    try { Directory.Move(staging, target); }
                    catch (IOException) when (Directory.Exists(target)) { }
                }
                finally
                {
                    if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                }
            }
            foreach (var file in files)
            {
                var path = Path.Combine(target, file);
                if (!File.Exists(path) || HashFile(path) != hashes[file])
                    throw new IOException("内置组件缓存校验失败：" + path);
            }
            return target;
        }
    }

    public static void WriteJson<T>(string path, T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

internal sealed record CommandResult(int ExitCode, string Output, string Error)
{
    public string Detail => string.Join("\n", new[] { Error.Trim(), Output.Trim() }.Where(text => text.Length > 0));
    public void RequireSuccess(string operation)
    {
        if (ExitCode != 0) throw new InvalidOperationException($"{operation}失败（{ExitCode}）。\n{Detail}");
    }
}

internal static class Commands
{
    public static async Task<CommandResult> Run(string file, IEnumerable<string> args, int seconds = 25,
        IReadOnlyDictionary<string, string>? environment = null, IReadOnlyList<string>? secrets = null, string? input = null,
        CancellationToken cancellationToken = default, Action<string>? onOutput = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            RedirectStandardInput = input != null
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        info.Environment.Remove("ADB_SERVER_SOCKET");
        info.Environment.Remove("ANDROID_ADB_SERVER_ADDRESS");
        if (environment != null)
            foreach (var variable in environment) info.Environment[variable.Key] = variable.Value;
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 " + file);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        string Redact(string value)
        {
            foreach (string secret in secrets ?? [])
                if (secret.Length > 0) value = value.Replace(secret, "[已隐藏]", StringComparison.Ordinal);
            return value;
        }
        async Task<string> Read(StreamReader reader)
        {
            var text = new StringBuilder();
            while (await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false) is string line)
            {
                string safe = Redact(line);
                text.AppendLine(safe);
                onOutput?.Invoke(safe);
            }
            return text.ToString();
        }
        var stdout = Read(process.StandardOutput);
        var stderr = Read(process.StandardError);
        try
        {
            if (input != null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), deadline.Token).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            var pending = new List<Task> { process.WaitForExitAsync(deadline.Token), stdout, stderr };
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                await completed.ConfigureAwait(false);
                pending.Remove(completed);
            }
            string output = await stdout.WaitAsync(deadline.Token).ConfigureAwait(false);
            string errorText = await stderr.WaitAsync(deadline.Token).ConfigureAwait(false);
            return new(process.ExitCode, output, errorText);
        }
        catch (Exception error)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception killError) when (killError is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            deadline.Cancel();
            // Observe both readers before disposing their streams; preserve the original failure.
            try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception) { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception cleanupError) when (cleanupError is InvalidOperationException or TimeoutException) { }
            if (error is not OperationCanceledException) throw;
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(file)} 执行超时。");
        }
    }
}
