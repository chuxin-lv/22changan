using System.IO;
using CarTool.Services;

namespace CarTool;

internal static class DownloadBoundaryTests
{
    internal static async Task<object> Run()
    {
        int rejected = 0;
        foreach (string address in new[] { "http://gitee.com/a", "https://example.com/a", "https://gitee.com.evil.test/a",
                     "https://gitee.com:444/a", "https://user@gitee.com/a", "file:///C:/fixture" })
        {
            try
            {
                using var response = await PackageLibrary.Request(new Uri(address), "application/json", CancellationToken.None);
                throw new Exception("Unsafe download address accepted");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("下载地址")) { rejected++; }
        }
        using var input = new MemoryStream(new byte[1025]);
        using var output = new MemoryStream();
        try
        {
            await PackageLibrary.CopyLimited(input, output, 1024, CancellationToken.None);
            throw new Exception("Oversized attachment accepted");
        }
        catch (IOException error) when (error.Message.Contains("大小限制")) { }
        if (output.Length > 1024) throw new Exception("Attachment exceeded disk limit");
        input.Position = 0;
        await PackageLibrary.CopyLimited(input, output, 1025, CancellationToken.None);
        if (output.Length != 1025) throw new Exception("Exact size limit rejected");
        foreach (string notes in new[] { "", "SHA256 (dica-release.apk) = bad", "dica-release.apk: 1234…",
                     "dica-release.apk: " + new string('a', 64) + "\ndica-release.apk: " + new string('b', 64) })
        {
            try { PackageLibrary.PublisherChecksum(notes); throw new Exception("Invalid publisher digest accepted"); }
            catch (InvalidOperationException) { rejected++; }
        }
        return new { passed = true, rejectedInputs = rejected, exactSizeAccepted = true, oversizedAttachmentBlocked = true };
    }
}
