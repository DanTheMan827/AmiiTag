using System.Text;
using System.Text.Json;
using AmiiTag.Core.Interfaces;
using Microsoft.JSInterop;

namespace AmiiTag.WebAssembly.Services;

/// <summary>
/// GitHub's releases API read as JSONP (?callback=), which a page can load from any origin. Responses are cached by
/// the shared GitHubReleasesCache, as in the apps.
/// </summary>
public sealed class JsonpGitHubReleasesFeed : IGitHubReleasesFeed
{
    private readonly IJSRuntime _js;

    public JsonpGitHubReleasesFeed(IJSRuntime js)
    {
        _js = js;
    }

    /// <summary>
    /// The releases from the JSONP payload: { "meta": { "status": 200, ... }, "data": [ ... ] }.
    /// </summary>
    public async Task<byte[]> GetReleasesJsonAsync(string apiUrl, CancellationToken cancellationToken = default)
    {
        var text = await _js.InvokeAsync<string>("amiitag.jsonp", cancellationToken, apiUrl, 15000);
        using var payload = JsonDocument.Parse(text);
        var status = payload.RootElement.TryGetProperty("meta", out var meta) && meta.TryGetProperty("status", out var code) && code.TryGetInt32(out var value)
            ? value
            : 0;
        if (status != 200 || !payload.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            throw new HttpRequestException($"GitHub didn't return the releases (status {status}).");
        }

        return Encoding.UTF8.GetBytes(data.GetRawText());
    }
}
