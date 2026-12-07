using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmiiTag.Core.Interfaces;

namespace AmiiTag.Core.Services;

/// <summary>
/// Keeps GitHub releases API responses for <see cref="Lifetime"/>, in every app and build and however they're fetched
/// (HTTP, or JSONP on the web): GitHub allows only a few dozen unauthenticated API requests an hour per address. An older
/// response is used when GitHub can't be reached or turns the request down. Debug builds can skip the cache (Settings >
/// Developer), still keeping each response as the fallback.
/// </summary>
public sealed class GitHubReleasesCache
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly IAppStorage _storage;
    private readonly Func<string, CancellationToken, Task<byte[]>> _fetch;
    private readonly Func<bool>? _skipCache;
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <param name="fetch">Reads a releases API URL from GitHub.</param>
    /// <param name="skipCache">True to ask GitHub every time; only honoured in debug builds.</param>
    public GitHubReleasesCache(IAppStorage storage, Func<string, CancellationToken, Task<byte[]>> fetch, Func<bool>? skipCache = null)
    {
        _storage = storage;
        _fetch = fetch;
        _skipCache = skipCache;
    }

    /// <summary>
    /// True in debug builds, where the cache can be skipped.
    /// </summary>
    public static bool CanSkip =>
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>
    /// The JSON array of releases for a releases API URL, from the cache while it's under <see cref="Lifetime"/> old.
    /// </summary>
    public async Task<byte[]> GetAsync(string apiUrl, CancellationToken cancellationToken = default)
    {
        // One request at a time, so screens asking together share one response.
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var name = CacheName(apiUrl);
            var cached = await ReadAsync(name);
            var skip = CanSkip && _skipCache?.Invoke() == true;
            if (!skip && cached != null && DateTimeOffset.UtcNow - cached.FetchedAt is var age && age >= TimeSpan.Zero && age < Lifetime)
            {
                return cached.Data;
            }

            byte[] data;
            try
            {
                data = await _fetch(apiUrl, cancellationToken);
            }
            catch (Exception ex) when (cached != null && !cancellationToken.IsCancellationRequested)
            {
                Debug.WriteLine($"GitHub: using releases from {cached.FetchedAt:u}, as {apiUrl} failed: {ex.Message}");
                return cached.Data;
            }

            await WriteAsync(name, data);
            return data;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static string CacheName(string apiUrl) =>
        "github-releases/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiUrl)))[..16] + ".json";

    private sealed record Entry(DateTimeOffset FetchedAt, byte[] Data);

    /// <summary>
    /// A stored response: { "fetchedAt": "...", "releases": [ ... ] }.
    /// </summary>
    private async Task<Entry?> ReadAsync(string name)
    {
        try
        {
            var stored = await _storage.ReadAsync(name);
            if (stored == null)
            {
                return null;
            }

            using var document = JsonDocument.Parse(stored);
            var root = document.RootElement;
            return new Entry(root.GetProperty("fetchedAt").GetDateTimeOffset(), Encoding.UTF8.GetBytes(root.GetProperty("releases").GetRawText()));
        }
        catch
        {
            return null;
        }
    }

    private async Task WriteAsync(string name, byte[] releases)
    {
        try
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("fetchedAt", DateTimeOffset.UtcNow);
                writer.WritePropertyName("releases");
                writer.WriteRawValue(releases);
                writer.WriteEndObject();
            }

            await _storage.WriteAsync(name, buffer.ToArray());
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"GitHub: couldn't cache the releases: {ex.Message}");
        }
    }
}
