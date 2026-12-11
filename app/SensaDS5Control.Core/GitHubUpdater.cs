using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SensaDS5Control.Core;

public sealed record DirectReleaseCheckResult(string TagName, string? AppDownloadUrl, string? Notes);

public static class GitHubUpdater
{
    public const string RepoOwner = "Yamerooo-hd";
    public const string RepoName = "SensaDS5Direct";
    public const string AppVersion = "1.0";

    public static async Task<DirectReleaseCheckResult?> CheckLatestReleaseAsync(CancellationToken ct)
    {
        using var http = CreateClient();
        var url = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
        using var resp = await http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        string? notes = root.TryGetProperty("body", out var b) ? b.GetString() : null;
        string? appExeUrl = null;
        string? appZipUrl = null;

        if (root.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.GetProperty("name").GetString() ?? "";
                string dl = a.GetProperty("browser_download_url").GetString() ?? "";
                if (name.Equals("SensaDS5Direct.exe", StringComparison.OrdinalIgnoreCase))
                    appExeUrl = dl;
                else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    appZipUrl = dl;
            }
        }
        return new DirectReleaseCheckResult(tag, appExeUrl ?? appZipUrl, notes);
    }

    public static async Task<(byte[]? ExeBytes, string? TagName, string? ErrorMessage)> DownloadLatestReleaseExeBytesAsync(
        CancellationToken ct)
    {
        try
        {
            var rel = await CheckLatestReleaseAsync(ct);
            if (rel == null)
                return (null, null, "No public GitHub release published yet.");
            if (string.IsNullOrWhiteSpace(rel.AppDownloadUrl))
                return (null, rel.TagName, $"Release {rel.TagName} has no Windows app binary.");

            using var http = CreateClient();
            var bytes = await http.GetByteArrayAsync(rel.AppDownloadUrl, ct);
            var exe = rel.AppDownloadUrl.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? bytes
                : ExtractFirstMatchingFromZip(bytes, ".exe");
            if (exe == null || exe.Length < 100_000)
                return (null, rel.TagName, $"Release {rel.TagName} did not contain a valid SensaDS5Direct.exe.");
            return (exe, rel.TagName, null);
        }
        catch (Exception ex)
        {
            return (null, null, ex.Message);
        }
    }

    private static byte[]? ExtractFirstMatchingFromZip(byte[] zipBytes, string extension)
    {
        using var ms = new MemoryStream(zipBytes);
        using var zf = new ZipArchive(ms, ZipArchiveMode.Read);
        var entry = zf.Entries.FirstOrDefault(e => e.Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return null;
        using var es = entry.Open();
        using var outMs = new MemoryStream();
        es.CopyTo(outMs);
        return outMs.ToArray();
    }

    private static HttpClient CreateClient()
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SensaDS5Direct", "1.0"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }
}
