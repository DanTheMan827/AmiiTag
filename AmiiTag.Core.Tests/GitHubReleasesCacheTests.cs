using System.Text;
using AmiiTag.Core.Interfaces;
using AmiiTag.Core.Services;
using Xunit;

namespace AmiiTag.Core.Tests;

public class GitHubReleasesCacheTests
{
    private const string Url = "https://api.github.com/repos/solosky/pixl.js/releases";

    [Fact]
    public async Task ResponseIsReusedWithinTheHour()
    {
        var storage = new MemoryStorage();
        var fetches = 0;
        var cache = new GitHubReleasesCache(storage, (_, _) =>
        {
            fetches++;
            return Task.FromResult(Encoding.UTF8.GetBytes($"[{{\"tag_name\":\"{fetches}\"}}]"));
        });

        var first = await cache.GetAsync(Url);
        var second = await cache.GetAsync(Url);

        Assert.Equal(1, fetches);
        Assert.Equal("[{\"tag_name\":\"1\"}]", Encoding.UTF8.GetString(first));
        Assert.Equal(first, second);

        // Another instance (the app restarted) still uses the stored copy.
        var restarted = new GitHubReleasesCache(storage, (_, _) => throw new InvalidOperationException("Shouldn't be asked."));
        Assert.Equal(first, await restarted.GetAsync(Url));
    }

    [Fact]
    public async Task OlderResponseIsUsedWhenGitHubFails()
    {
        var storage = new MemoryStorage();
        await new GitHubReleasesCache(storage, (_, _) => Task.FromResult("[]"u8.ToArray())).GetAsync(Url);

        // Skipping the cache (debug builds) asks GitHub; when that fails, the stored copy is still used.
        var failing = new GitHubReleasesCache(storage, (_, _) => throw new HttpRequestException("rate limited"), () => true);
        if (GitHubReleasesCache.CanSkip)
        {
            Assert.Equal("[]"u8.ToArray(), await failing.GetAsync(Url));
        }
    }

    [Fact]
    public async Task FailureWithNothingCachedIsReported()
    {
        var cache = new GitHubReleasesCache(new MemoryStorage(), (_, _) => throw new HttpRequestException("offline"));
        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync(Url));
    }

    private sealed class MemoryStorage : IAppStorage
    {
        private readonly Dictionary<string, byte[]> _items = new();

        public Task<byte[]?> ReadAsync(string name) => Task.FromResult(_items.TryGetValue(name, out var data) ? data : null);

        public Task WriteAsync(string name, byte[] data)
        {
            _items[name] = data;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string name)
        {
            _items.Remove(name);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListAsync(string prefix) =>
            Task.FromResult<IReadOnlyList<string>>(_items.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList());
    }
}
