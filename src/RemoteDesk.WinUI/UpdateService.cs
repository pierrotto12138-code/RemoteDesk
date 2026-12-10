using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RemoteDesk.WinUI;

internal sealed record UpdateDelta(string From, string Url, string Sha256, long Size = 0);

internal sealed record UpdateManifest(string Version, string Installer, string Sha256, string Notes,
    UpdateDelta[]? Deltas = null, string? Channel = null, string? MinSupported = null);

/// <summary>检查结果：有新版时，若存在与当前版本匹配的差量包就优先用它。</summary>
internal sealed record UpdateCheck(UpdateManifest Manifest, bool IsNewer, UpdateDelta? Delta, bool Required = false)
{
    public bool HasDelta => Delta != null;
}

internal static class UpdateService
{
    /// <summary>默认更新源：发布到 GitHub Releases 的 update.json（latest 永远指向最新一版）。</summary>
    public const string DefaultSource =
        "https://github.com/pierrotto12138-code/RemoteDesk/releases/latest/download/update.json";

    public static string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    public static async Task<UpdateCheck> CheckAsync(string source, string? channel = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source))
            throw new InvalidOperationException("update_source_empty");

        string json;
        if (File.Exists(source))
            json = await File.ReadAllTextAsync(source, cancellationToken);
        else
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            json = await client.GetStringAsync(source, cancellationToken);
        }

        UpdateManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<UpdateManifest>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("update_manifest_invalid");
        }

        if (manifest == null || string.IsNullOrWhiteSpace(manifest.Version) ||
            string.IsNullOrWhiteSpace(manifest.Installer) || string.IsNullOrWhiteSpace(manifest.Sha256))
            throw new InvalidOperationException("update_manifest_invalid");

        manifest = manifest with
        {
            Installer = Resolve(source, manifest.Installer),
            Deltas = manifest.Deltas?
                .Where(d => d != null && !string.IsNullOrWhiteSpace(d.Url))
                .Select(d => d with { Url = Resolve(source, d.Url) })
                .ToArray(),
        };

        // 渠道不匹配就当没有更新（dev 与 stable 互不串台）
        string wanted = string.IsNullOrWhiteSpace(channel) ? "dev" : channel.Trim().ToLowerInvariant();
        bool channelOk = string.IsNullOrWhiteSpace(manifest.Channel) ||
                         string.Equals(manifest.Channel.Trim(), wanted, StringComparison.OrdinalIgnoreCase);

        bool newer = channelOk && Compare(manifest.Version, CurrentVersion) > 0;
        UpdateDelta? delta = newer
            ? manifest.Deltas?.FirstOrDefault(d => SameVersion(d.From, CurrentVersion))
            : null;
        bool required = newer && !string.IsNullOrWhiteSpace(manifest.MinSupported) &&
                        Compare(CurrentVersion, manifest.MinSupported!) < 0;

        return new UpdateCheck(manifest, newer, delta, required);
    }

    /// <summary>下载到临时文件并校验 SHA256；支持断点续传与进度回调。</summary>
    public static Task<string> DownloadAsync(string url, string sha256, CancellationToken cancellationToken = default)
        => DownloadAsync(url, sha256, null, cancellationToken);

    public static async Task<string> DownloadAsync(string url, string sha256, IProgress<double>? progress, CancellationToken cancellationToken = default)
    {
        string extension = url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ".zip" : ".exe";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16].ToLowerInvariant();
        string destination = Path.Combine(Path.GetTempPath(), "RemoteDesk-update-" + key + extension);
        string partial = destination + ".part";

        if (File.Exists(url))
        {
            File.Copy(url, destination, true);
            progress?.Report(1);
            return Verify(destination, sha256);
        }

        long existing = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        bool resume = existing > 0 && response.StatusCode == System.Net.HttpStatusCode.PartialContent;
        if (!resume) existing = 0;

        long total = 0;
        long? length = response.Content.Headers.ContentLength;
        if (length.HasValue) total = resume ? existing + length.Value : length.Value;

        response.EnsureSuccessStatusCode();
        using (var output = new FileStream(partial, resume ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
        using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
        {
            byte[] buffer = new byte[81920];
            long received = existing;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                received += read;
                if (total > 0) progress?.Report(Math.Min(1d, (double)received / total));
            }
        }

        if (File.Exists(destination)) File.Delete(destination);
        File.Move(partial, destination);
        progress?.Report(1);
        return Verify(destination, sha256);
    }

    private static string Verify(string path, string sha256)
    {
        string actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        if (!string.Equals(actual, sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(path); } catch (IOException) { }
            throw new InvalidOperationException("update_checksum_mismatch");
        }
        return path;
    }

    /// <summary>安装目录里的维护程序（既能卸载，也能应用差量包）。</summary>
    public static string MaintenanceExe =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "RemoteDesk-Update.exe"));

    private static string Resolve(string source, string target)
    {
        if (Path.IsPathRooted(target)) return target;
        if (Uri.TryCreate(target, UriKind.Absolute, out _)) return target;
        if (Uri.TryCreate(source, UriKind.Absolute, out Uri? baseUri) &&
            (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps))
            return new Uri(baseUri, target).ToString();
        return Path.Combine(Path.GetDirectoryName(source) ?? "", target);
    }

    private static bool SameVersion(string left, string right)
    {
        static string Normalize(string value)
        {
            string trimmed = (value ?? "").Trim().TrimStart('v', 'V');
            int dash = trimmed.IndexOf('-');
            return dash >= 0 ? trimmed[..dash] : trimmed;
        }
        return string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
    }

    private static int Compare(string left, string right)
    {
        static Version Parse(string value)
        {
            string trimmed = value.Trim().TrimStart('v', 'V');
            int dash = trimmed.IndexOf('-');
            if (dash >= 0) trimmed = trimmed[..dash];
            return Version.TryParse(trimmed, out Version? version) ? version : new Version(0, 0);
        }
        return Parse(left).CompareTo(Parse(right));
    }
}