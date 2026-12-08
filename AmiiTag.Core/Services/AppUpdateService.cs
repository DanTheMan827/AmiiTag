using AmiiTag.Core.Data;
using AmiiTag.Core.Interfaces;
using System.Diagnostics;
using System.Text.Json;

namespace AmiiTag.Core.Services;

/// <summary>
/// The newest published AmiiTag release, as GitHub's releases API describes it.
/// </summary>
/// <param name="Version">The tag ("v1.2.0").</param>
/// <param name="Url">The release's page on GitHub.</param>
public sealed record AppRelease(string Version, string Url, string? Name);

/// <summary>
/// When the desktop and mobile apps start, checks whether a newer AmiiTag is out and offers the releases page to
/// download it. The web version is always current, so it doesn't check.
/// </summary>
/// <remarks>
/// The release comes from <see cref="ManifestUrl"/> on the website: GitHub's "latest release" API response, saved by the
/// web workflow whenever a release changes (so the apps don't use up GitHub's few unauthenticated API requests). Drafts
/// and prereleases are never "latest". Debug builds don't check.
/// </remarks>
public sealed class AppUpdateService
{
    public const string ManifestUrl = "https://dantheman827.github.io/AmiiTag/latest-release.json";

    public const string ReleasesPage = "https://github.com/DanTheMan827/AmiiTag/releases/latest";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

#if DEBUG
    private static readonly bool Enabled = false;
#else
    private static readonly bool Enabled = true;
#endif

    private readonly AppEnvironment _environment;
    private readonly IDialogService _dialogs;
    private readonly IAppNavigator _navigator;
    private int _checked;

    public AppUpdateService(AppEnvironment environment, IDialogService dialogs, IAppNavigator navigator)
    {
        _environment = environment;
        _dialogs = dialogs;
        _navigator = navigator;
    }

    /// <summary>
    /// Once per app launch: if a newer release is out, says so and offers to open its page. Quietly does nothing when
    /// offline, when the manifest can't be read, or when this build's version isn't known.
    /// </summary>
    public async Task CheckOnStartAsync()
    {
        if (!Enabled || OperatingSystem.IsBrowser() || _environment.Platform == AppEnvironment.PlatformType.WebAssembly ||
            Interlocked.Exchange(ref _checked, 1) != 0)
        {
            return;
        }

        var installed = _environment.AppVersion;
        if (!TryParseVersion(installed, out _))
        {
            return;
        }

        AppRelease? latest;
        try
        {
            latest = ParseManifest(await Http.GetByteArrayAsync(ManifestUrl));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Updates: couldn't read {ManifestUrl}: {ex.Message}");
            return;
        }

        if (latest == null || !IsNewer(latest.Version, installed))
        {
            return;
        }

        var shown = latest.Version.TrimStart('v', 'V');
        Debug.WriteLine($"Updates: AmiiTag {shown} is available (this is {installed})");
        if (await _dialogs.ConfirmAsync(
                "Update available",
                $"AmiiTag {shown} is available; you have {installed}. Download it from the releases page on GitHub?",
                "Open Releases", "Not Now"))
        {
            await _navigator.OpenExternalAsync(latest.Url);
        }
    }

    /// <summary>
    /// Reads a GitHub releases API release object; null for a draft, a prerelease, or one without a tag.
    /// </summary>
    public static AppRelease? ParseManifest(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || IsTrue(root, "draft") || IsTrue(root, "prerelease"))
        {
            return null;
        }

        var tag = GetString(root, "tag_name");
        if (tag == null)
        {
            return null;
        }

        var url = GetString(root, "html_url");
        if (url == null || !url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            url = ReleasesPage;
        }

        return new AppRelease(tag, url, GetString(root, "name"));
    }

    /// <summary>
    /// Whether <paramref name="latest"/> is a higher version than <paramref name="installed"/>, comparing the numbers only
    /// and treating missing ones as 0 ("v1.2" is "1.2.0.0", the same as an app reporting "1.2.0.0").
    /// </summary>
    public static bool IsNewer(string? latest, string? installed) =>
        TryParseVersion(latest, out var a) && TryParseVersion(installed, out var b) && a > b;

    /// <summary>
    /// "v1.2.0", "1.2.0-beta" and "1.2.0.0" as four numbers (missing ones 0).
    /// </summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var numbers = text.Trim().TrimStart('v', 'V').Split('-', '+', ' ')[0].Split('.');
        if (numbers.Length is < 1 or > 4)
        {
            return false;
        }

        var parts = new int[4];
        for (var i = 0; i < numbers.Length; i++)
        {
            if (!int.TryParse(numbers[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out parts[i]))
            {
                return false;
            }
        }

        version = new Version(parts[0], parts[1], parts[2], parts[3]);
        return true;
    }

    private static bool IsTrue(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}
