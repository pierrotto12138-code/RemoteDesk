using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RemoteDesk.WinUI;

internal sealed record UpdateManifest(string Version, string Installer, string Sha256, string Notes);

internal sealed record UpdateCheck(UpdateManifest Manifest, bool IsNewer);

internal static class UpdateService
{
    /// <summary>默认更新源：发布到 GitHub Releases 的 update.json（latest 永远指向最新一版）。</summary>
    public const string DefaultSource =
        "https://github.com/pierrotto12138-code/RemoteDesk/releases/latest/download/update.json";

    public static string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.3.0";

    public static async Task<UpdateCheck> CheckAsync(string source, CancellationToken cancellationToken = default)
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

        if (!Path.IsPathRooted(manifest.Installer) &&
            !Uri.TryCreate(manifest.Installer, UriKind.Absolute, out _))
        {
            string resolved;
            if (Uri.TryCreate(source, UriKind.Absolute, out Uri? baseUri) &&
                (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps))
                resolved = new Uri(baseUri, manifest.Installer).ToString();
            else
                resolved = Path.Combine(Path.GetDirectoryName(source) ?? "", manifest.Installer);
            manifest = manifest with { Installer = resolved };
        }

        return new UpdateCheck(manifest, Compare(manifest.Version, CurrentVersion) > 0);
    }

    public static async Task<string> DownloadAsync(UpdateManifest manifest, CancellationToken cancellationToken = default)
    {
        string destination = Path.Combine(Path.GetTempPath(), "RemoteDesk-Setup-" + Guid.NewGuid().ToString("N") + ".exe");
        if (File.Exists(manifest.Installer))
        {
            File.Copy(manifest.Installer, destination, true);
        }
        else
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            await using (var input = await client.GetStreamAsync(manifest.Installer, cancellationToken))
            await using (var output = File.Create(destination))
                await input.CopyToAsync(output, cancellationToken);
        }

        string actual = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(destination, cancellationToken)));
        if (!string.Equals(actual, manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(destination);
            throw new InvalidOperationException("update_checksum_mismatch");
        }
        return destination;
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


