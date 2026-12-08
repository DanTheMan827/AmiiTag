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

    /// <summary>
    /// The release file's name on GitHub ("2.16.0_OLED.zip"), to find it in the mirror.
    /// </summary>
    public string? AssetName { get; init; }

    /// <summary>
    /// The copy on AmiiTag's site (see <see cref="FirmwareCatalog.PixlMirrorManifestUrl"/>), tried first; the only
    /// one a browser can download.
    /// </summary>
    public Uri? MirrorUrl { get; init; }

    /// <summary>
    /// The mirror's SHA-256 of the file, checked when GitHub publishes none.
    /// </summary>
    public string? MirrorSha256 { get; init; }
}

/// <summary>
/// A Flashiibo Pro release: the build for Gen 1 and 2, and the Gen 3 build when the release has one.
/// </summary>
public sealed record FlashiiboProRelease(string Version, FirmwareRelease Standard, FirmwareRelease? Gen3);

/// <summary>
/// Lists and downloads firmware: Flashiibo's firmware-config.json (served with CORS for any origin) and the Pixl.js
/// GitHub releases (whose downloads aren't, so they can't be fetched from a browser).
/// </summary>
/// <remarks>
/// The Pixl.js releases are always listed from GitHub. AmiiTag's site mirrors their files (refreshed daily by the web
/// workflow) with a manifest saying which it has: a release found there is downloaded from there first, which is what
/// lets a browser download it at all; the apps fall back to GitHub.
/// </remarks>
public sealed class FirmwareCatalog
{
    public const string FlashiiboConfigUrl = "https://www.flashiibo.com/downloads/firmware-config.json";

    public const string PixlReleasesUrl = "https://api.github.com/repos/solosky/pixl.js/releases";

    /// <summary>
    /// The mirror of the Pixl.js release files on AmiiTag's site (served by GitHub Pages, with CORS for any origin).
    /// </summary>
    public const string PixlMirrorManifestUrl = "https://dantheman827.github.io/AmiiTag/firmware/solosky/pixl.js/manifest.json";

    /// <summary>
    /// How long to wait for the mirror's manifest before going on without it.
    /// </summary>
    private static readonly TimeSpan MirrorTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly Func<string, CancellationToken, Task<byte[]>>? _gitHubReleases;
    private readonly string? _pixlMirror;

    /// <param name="http">For everything that can be fetched directly.</param>
    /// <param name="gitHubReleases">Reads a GitHub releases API URL (through a cache, or as JSONP where it can't be
    /// fetched directly); null to fetch it with <paramref name="http"/> every time.</param>
    /// <param name="pixlMirrorManifestUrl">The Pixl.js mirror's manifest; null not to use a mirror.</param>
    public FirmwareCatalog(HttpClient http, Func<string, CancellationToken, Task<byte[]>>? gitHubReleases = null, string? pixlMirrorManifestUrl = PixlMirrorManifestUrl)
    {
        _http = http;
        _gitHubReleases = gitHubReleases;
        _pixlMirror = pixlMirrorManifestUrl;
    }

    /// <summary>
    /// False where this product's releases can't even be listed: the Pixl.js in a browser without a way to read
    /// GitHub's API.
    /// </summary>
    public bool CanListReleases(FirmwareProduct product) =>
        !(OperatingSystem.IsBrowser() && FirmwareProducts.IsPixl(product) && _gitHubReleases == null);

    /// <summary>
    /// False where this release can't be downloaded: a Pixl.js release in a browser that the mirror doesn't have.
    /// </summary>
    public static bool CanDownload(FirmwareRelease release) =>
        !(OperatingSystem.IsBrowser() && FirmwareProducts.IsPixl(release.Product)) || release.MirrorUrl != null;

    /// <summary>
    /// The releases, newest first. (In a browser the Pixl.js ones are listed through the API's JSONP; only those in
    /// the mirror can be downloaded: see <see cref="CanDownload"/>.)
    /// </summary>
    public async Task<IReadOnlyList<FirmwareRelease>> GetReleasesAsync(FirmwareProduct product, CancellationToken cancellationToken = default)
    {
        if (!CanListReleases(product))
        {
            throw new NotSupportedException("Pixl.js releases can't be listed in this browser. See them on GitHub instead.");
        }

        if (FirmwareProducts.IsPixl(product))
        {
            var json = _gitHubReleases != null
                ? await _gitHubReleases(PixlReleasesUrl, cancellationToken)
                : await FetchGitHubReleasesAsync(_http, PixlReleasesUrl, cancellationToken);
            return await WithPixlMirrorAsync(ParsePixlReleases(json, product), cancellationToken);
        }

        var config = await _http.GetByteArrayAsync(FlashiiboConfigUrl, cancellationToken);
        return ParseFlashiiboConfig(config, product);
    }

    /// <summary>
    /// The releases with their mirror copies; as they are if the mirror's manifest can't be read.
    /// </summary>
    private async Task<IReadOnlyList<FirmwareRelease>> WithPixlMirrorAsync(IReadOnlyList<FirmwareRelease> releases, CancellationToken cancellationToken)
    {
        if (_pixlMirror == null)
        {
            return releases;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(MirrorTimeout);
            var manifest = await _http.GetByteArrayAsync(_pixlMirror, timeout.Token);
            return ApplyMirror(releases, manifest, new Uri(_pixlMirror));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            System.Diagnostics.Debug.WriteLine($"Firmware: the mirror's manifest couldn't be read: {ex.Message}");
            return releases;
        }
    }

    /// <summary>
    /// Adds each release's mirror copy from the mirror's manifest.json: its releases by tag_name, each with assets
    /// (name, path relative to the manifest, size, sha256). A copy whose size or SHA-256 disagrees with GitHub's is
    /// stale and left out, as is a path outside the manifest's folder.
    /// </summary>
    public static IReadOnlyList<FirmwareRelease> ApplyMirror(IReadOnlyList<FirmwareRelease> releases, ReadOnlySpan<byte> manifest, Uri manifestUrl)
    {
        var copies = new Dictionary<(string Tag, string Name), (Uri Url, string? Sha256, long? Size)>();
        using (var document = JsonDocument.Parse(manifest.ToArray()))
        {
            if (!document.RootElement.TryGetProperty("releases", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return releases;
            }

            var folder = new Uri(manifestUrl, ".");
            foreach (var release in list.EnumerateArray())
            {
                var tag = GetString(release, "tag_name");
                if (tag == null || !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var asset in assets.EnumerateArray())
                {
                    var name = GetString(asset, "name");
                    var path = GetString(asset, "path");
                    if (name == null || path == null || !Uri.TryCreate(folder, path, out var url) ||
                        !url.AbsoluteUri.StartsWith(folder.AbsoluteUri, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    long? size = asset.TryGetProperty("size", out var bytes) && bytes.TryGetInt64(out var value) ? value : null;
                    copies.TryAdd((tag.ToUpperInvariant(), name.ToUpperInvariant()), (url, GetString(asset, "sha256"), size));
                }
            }
        }

        return releases.Select(release =>
        {
            if (release.AssetName == null ||
                !copies.TryGetValue((release.Version.ToUpperInvariant(), release.AssetName.ToUpperInvariant()), out var copy) ||
                (release.Size is { } size && copy.Size is { } copySize && size != copySize) ||
                (release.Sha256 != null && copy.Sha256 != null && !release.Sha256.Equals(copy.Sha256, StringComparison.OrdinalIgnoreCase)))
            {
                return release;
            }

            return release with { MirrorUrl = copy.Url, MirrorSha256 = copy.Sha256 };
        }).ToList();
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
    /// Downloads a release (from the mirror first when it has it; outside a browser, from GitHub if that fails), checks
    /// its hash where one is published and reads the DFU package from it.
    /// </summary>
    /// <param name="progress">Bytes downloaded (the total when the server reports it).</param>
    public async Task<SecureDfuPackage> DownloadAsync(FirmwareRelease release, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (release.MirrorUrl is { } mirror)
        {
            try
            {
                return await DownloadAsync(mirror, release.Sha256 ?? release.MirrorSha256, release.Size, progress, cancellationToken);
            }
            catch (Exception ex) when (!OperatingSystem.IsBrowser() && ex is HttpRequestException or InvalidDataException)
            {
                System.Diagnostics.Debug.WriteLine($"Firmware: the mirror's copy of {release.Version} failed ({ex.Message}); downloading it from GitHub");
            }
        }

        return await DownloadAsync(release.DownloadUrl, release.Sha256, release.Size, progress, cancellationToken);
    }

    private async Task<SecureDfuPackage> DownloadAsync(Uri url, string? sha256, long? size, IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? size ?? 0;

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
        VerifyHash(data, sha256);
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
                    AssetName = name,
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
