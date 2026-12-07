using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AmiiTag.Bluetooth.Devices;

namespace AmiiTag.Dfu.Firmware;

/// <summary>
/// A firmware release that can be downloaded.
/// </summary>
/// <param name="Version">As the device reports it ("26.12.4", "2.16.0").</param>
/// <param name="DownloadUrl">The zip: a DFU package, or (Pixl.js) a release holding one.</param>
/// <param name="Sha256">The zip's SHA-256 in hex, when published.</param>
/// <param name="NotesUrl">The release's page.</param>
public sealed record FirmwareRelease(FirmwareProduct Product, string Version, Uri DownloadUrl, string? Sha256, Uri? NotesUrl = null, DateTimeOffset? Published = null)
{
    public long? Size { get; init; }
}

/// <summary>
/// A Flashiibo Pro release: the build for Gen 1 and 2, and the Gen 3 build when the release has one.
/// </summary>
public sealed record FlashiiboProRelease(string Version, FirmwareRelease Standard, FirmwareRelease? Gen3);

/// <summary>
/// Lists and downloads firmware: Flashiibo's firmware-config.json (served with CORS for any origin) and the Pixl.js
/// GitHub releases (whose downloads aren't, so they can't be fetched from a browser).
/// </summary>
public sealed class FirmwareCatalog
{
    public const string FlashiiboConfigUrl = "https://www.flashiibo.com/downloads/firmware-config.json";

    public const string PixlReleasesUrl = "https://api.github.com/repos/solosky/pixl.js/releases";

    private readonly HttpClient _http;
    private readonly Func<string, CancellationToken, Task<byte[]>>? _gitHubReleases;

    /// <param name="http">For everything that can be fetched directly.</param>
    /// <param name="gitHubReleases">Reads a GitHub releases API URL (through a cache, or as JSONP where it can't be
    /// fetched directly); null to fetch it with <paramref name="http"/> every time.</param>
    public FirmwareCatalog(HttpClient http, Func<string, CancellationToken, Task<byte[]>>? gitHubReleases = null)
    {
        _http = http;
        _gitHubReleases = gitHubReleases;
    }

    /// <summary>
    /// False where this product's releases can't even be listed: the Pixl.js in a browser without a way to read
    /// GitHub's API.
    /// </summary>
    public bool CanListReleases(FirmwareProduct product) =>
        !(OperatingSystem.IsBrowser() && FirmwareProducts.IsPixl(product) && _gitHubReleases == null);

    /// <summary>
    /// False where this product's firmware can't be downloaded: the Pixl.js in a browser.
    /// </summary>
    public static bool CanDownload(FirmwareProduct product) => !(OperatingSystem.IsBrowser() && FirmwareProducts.IsPixl(product));

    /// <summary>
    /// The releases, newest first. (In a browser the Pixl.js ones can be listed, through the API's JSONP, but not
    /// downloaded: see <see cref="CanDownload"/>.)
    /// </summary>
    public async Task<IReadOnlyList<FirmwareRelease>> GetReleasesAsync(FirmwareProduct product, CancellationToken cancellationToken = default)
    {
        if (!CanListReleases(product))
        {
            throw new NotSupportedException("Pixl.js releases can't be listed in this browser. See them on GitHub instead.");
        }

        if (FirmwareProducts.IsPixl(product) && _gitHubReleases != null)
        {
            return ParsePixlReleases(await _gitHubReleases(PixlReleasesUrl, cancellationToken), product);
        }

        if (FirmwareProducts.IsPixl(product))
        {
            return ParsePixlReleases(await FetchGitHubReleasesAsync(_http, PixlReleasesUrl, cancellationToken), product);
        }

        var json = await _http.GetByteArrayAsync(FlashiiboConfigUrl, cancellationToken);
        return ParseFlashiiboConfig(json, product);
    }

    /// <summary>
    /// Reads a GitHub releases API URL over HTTP: the JSON array of releases.
    /// </summary>
    public static async Task<byte[]> FetchGitHubReleasesAsync(HttpClient http, string apiUrl, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        // GitHub's API refuses requests without a user agent (browsers send their own).
        if (!OperatingSystem.IsBrowser())
        {
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("AmiiTag", "1.0"));
        }

        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    /// <summary>
    /// The Flashiibo Pro releases with both builds, newest first: which one a device takes is only known once it's in
    /// its bootloader (by name).
    /// </summary>
    public async Task<IReadOnlyList<FlashiiboProRelease>> GetFlashiiboProReleasesAsync(CancellationToken cancellationToken = default) =>
        PairFlashiiboProReleases(await _http.GetByteArrayAsync(FlashiiboConfigUrl, cancellationToken));

    public static IReadOnlyList<FlashiiboProRelease> PairFlashiiboProReleases(ReadOnlySpan<byte> json)
    {
        var gen3 = new Dictionary<string, FirmwareRelease>(StringComparer.OrdinalIgnoreCase);
        foreach (var release in ParseFlashiiboConfig(json, FirmwareProduct.FlashiiboProGen3))
        {
            gen3.TryAdd(release.Version, release);
        }

        return ParseFlashiiboConfig(json, FirmwareProduct.FlashiiboPro)
            .Select(standard => new FlashiiboProRelease(standard.Version, standard, gen3.GetValueOrDefault(standard.Version)))
            .ToList();
    }

    /// <summary>
    /// Downloads a release, checks its hash where one is published and reads the DFU package from it.
    /// </summary>
    /// <param name="progress">Bytes downloaded (the total when the server reports it).</param>
    public async Task<SecureDfuPackage> DownloadAsync(FirmwareRelease release, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? release.Size ?? 0;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = total > 0 ? new MemoryStream((int)Math.Min(total, int.MaxValue)) : new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            buffer.Write(chunk, 0, read);
            progress?.Report(new TransferProgress((int)buffer.Length, (int)Math.Min(total, int.MaxValue)));
        }

        var data = buffer.ToArray();
        VerifyHash(data, release.Sha256);
        return SecureDfuPackage.Load(data);
    }

    /// <exception cref="InvalidDataException">The download doesn't match the published hash.</exception>
    public static void VerifyHash(byte[] data, string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return;
        }

        var actual = Convert.ToHexString(SHA256.HashData(data));
        if (!actual.Equals(sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The firmware download is damaged (its SHA-256 doesn't match the published one). Try again.");
        }
    }

    /// <summary>
    /// Releases from Flashiibo's firmware-config.json: "pro2" (each with the standard build in url/sha256 and, in later
    /// releases, the Gen 3 build in gen3_url/gen3_sha256) and "fob2".
    /// </summary>
    public static IReadOnlyList<FirmwareRelease> ParseFlashiiboConfig(ReadOnlySpan<byte> json, FirmwareProduct product)
    {
        var (key, urlName, hashName) = product switch
        {
            FirmwareProduct.FlashiiboPro => ("pro2", "url", "sha256"),
            FirmwareProduct.FlashiiboProGen3 => ("pro2", "gen3_url", "gen3_sha256"),
            FirmwareProduct.FlashiiboFob => ("fob2", "url", "sha256"),
            _ => throw new ArgumentException($"{product} isn't a Flashiibo product.", nameof(product)),
        };

        var releases = new List<FirmwareRelease>();
        using var document = JsonDocument.Parse(json.ToArray());
        if (!document.RootElement.TryGetProperty(key, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return releases;
        }

        var notes = new Uri(FirmwareProducts.ReleasesPage(product));
        foreach (var entry in list.EnumerateArray())
        {
            var version = GetString(entry, "version");
            var url = GetString(entry, urlName);
            if (version == null || url == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                continue;
            }

            releases.Add(new FirmwareRelease(product, version, uri, GetString(entry, hashName), notes));
        }

        return SortNewestFirst(releases);
    }

    /// <summary>
    /// Releases from the GitHub releases API: each release has a zip per screen ("2.16.0_OLED.zip",
    /// "OLED_2.9.1.zip"), holding the DFU package and hex files. Drafts, pre-releases and releases from before there
    /// were separate builds are left out.
    /// </summary>
    public static IReadOnlyList<FirmwareRelease> ParsePixlReleases(ReadOnlySpan<byte> json, FirmwareProduct product)
    {
        var board = product switch
        {
            FirmwareProduct.PixlOled => "OLED",
            FirmwareProduct.PixlLcd => "LCD",
            _ => throw new ArgumentException($"{product} isn't a Pixl.js product.", nameof(product)),
        };

        var releases = new List<FirmwareRelease>();
        using var document = JsonDocument.Parse(json.ToArray());
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return releases;
        }

        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (GetBool(release, "draft") || GetBool(release, "prerelease") ||
                !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var version = GetString(release, "tag_name") ?? GetString(release, "name");
            if (version == null)
            {
                continue;
            }

            foreach (var asset in assets.EnumerateArray())
            {
                var name = GetString(asset, "name") ?? string.Empty;
                var url = GetString(asset, "browser_download_url");
                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetFileNameWithoutExtension(name).Split('_', '-', ' ', '.').Contains(board, StringComparer.OrdinalIgnoreCase) ||
                    url == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    continue;
                }

                // GitHub publishes "sha256:<hex>" for newer uploads.
                var digest = GetString(asset, "digest");
                var sha256 = digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true ? digest[7..] : null;
                Uri.TryCreate(GetString(release, "html_url"), UriKind.Absolute, out var page);
                DateTimeOffset? published = DateTimeOffset.TryParse(GetString(release, "published_at"), out var date) ? date : null;
                releases.Add(new FirmwareRelease(product, version, uri, sha256, page, published)
                {
                    Size = asset.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : null,
                });
                break;
            }
        }

        return SortNewestFirst(releases);
    }

    /// <summary>
    /// Compares versions numerically ("26.10.4" before "26.10.13"); null when either isn't a version number.
    /// </summary>
    public static int? CompareVersions(string? a, string? b) =>
        TryParseVersion(a, out var left) && TryParseVersion(b, out var right) ? left.CompareTo(right) : null;

    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        // "v2.16.0", "2.16.0 (RAM)".
        var trimmed = text.Trim().TrimStart('v', 'V').Split(' ', '-', '_')[0];
        if (!trimmed.Contains('.'))
        {
            return false;
        }

        if (!Version.TryParse(trimmed, out var parsed))
        {
            return false;
        }

        version = parsed;
        return true;
    }

    private static IReadOnlyList<FirmwareRelease> SortNewestFirst(List<FirmwareRelease> releases) =>
        releases
            .Select((release, index) => (release, index))
            .OrderByDescending(r => TryParseVersion(r.release.Version, out var v) ? v : new Version())
            .ThenBy(r => r.index)
            .Select(r => r.release)
            .ToList();

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
