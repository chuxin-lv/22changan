using System.IO;
using CarTool.Services;

namespace CarTool;

internal static class PackageCacheTests
{
    internal static object Run(string root)
    {
        var state = new AppState(Path.Combine(root, "cache-test"));
        var library = new PackageLibrary(state, new ApkService(state));
        Directory.CreateDirectory(state.Downloads);
        string fixture = Path.Combine(state.Downloads, "fixture");
        File.WriteAllText(fixture, "cached fixture bytes");
        string hash = AppState.HashFile(fixture);
        string apk = Path.Combine(state.Downloads, $"v0.2.32-{hash[..12]}-dica-release.apk");
        File.Move(fixture, apk);
        var valid = new Dictionary<string, object?>
        {
            ["tag"] = "v0.2.32", ["version"] = "0.2.32-hud-release", ["sha256"] = hash,
            ["size"] = new FileInfo(apk).Length, ["package"] = PackageLibrary.OfficialPackage,
            ["version_code"] = 1, ["publisher_checksum"] = true
        };
        string manifest = Path.Combine(state.Downloads, "latest.json");
        AppState.WriteJson(manifest, valid);
        if (library.Cached()?.Sha256 != hash) throw new Exception("Valid cache was rejected");
        int rejected = 0;
        foreach (string field in valid.Keys)
        {
            var broken = new Dictionary<string, object?>(valid) { [field] = null };
            AppState.WriteJson(manifest, broken);
            if (library.Cached() != null) throw new Exception("Null cache field accepted: " + field);
            rejected++;
        }
        foreach (string malformed in new[] { "null", "[]", "{}", "{\"tag\":" })
        {
            File.WriteAllText(manifest, malformed);
            if (library.Cached() != null) throw new Exception("Malformed cache accepted");
            rejected++;
        }
        AppState.WriteJson(manifest, valid);
        File.WriteAllText(apk, "changed package bytes");
        if (library.Cached() != null) throw new Exception("Changed cache file accepted");
        return new { passed = true, validCacheAccepted = true, invalidCasesRejected = rejected + 1 };
    }
}
