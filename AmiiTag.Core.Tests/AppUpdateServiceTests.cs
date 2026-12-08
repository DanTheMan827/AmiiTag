using System.Text;
using AmiiTag.Core.Services;
using Xunit;

namespace AmiiTag.Core.Tests;

public class AppUpdateServiceTests
{
    [Fact]
    public void Manifest_IsGitHubsLatestReleaseResponse()
    {
        var release = AppUpdateService.ParseManifest(Encoding.UTF8.GetBytes(
            """{"tag_name":"v1.2.0","name":"AmiiTag 1.2","html_url":"https://github.com/DanTheMan827/AmiiTag/releases/tag/v1.2.0","draft":false,"prerelease":false,"assets":[]}"""));

        Assert.NotNull(release);
        Assert.Equal("v1.2.0", release.Version);
        Assert.Equal("https://github.com/DanTheMan827/AmiiTag/releases/tag/v1.2.0", release.Url);
        Assert.Equal("AmiiTag 1.2", release.Name);
    }

    [Fact]
    public void Manifest_IgnoresDraftsAndPrereleases_AndKeepsLinksOnGitHub()
    {
        Assert.Null(AppUpdateService.ParseManifest("""{"tag_name":"v2.0.0","draft":true}"""u8));
        Assert.Null(AppUpdateService.ParseManifest("""{"tag_name":"v2.0.0","prerelease":true}"""u8));
        Assert.Null(AppUpdateService.ParseManifest("""{"message":"Not Found"}"""u8));

        var elsewhere = AppUpdateService.ParseManifest("""{"tag_name":"v2.0.0","html_url":"https://example.com/"}"""u8);
        Assert.Equal(AppUpdateService.ReleasesPage, elsewhere?.Url);
    }

    [Theory]
    [InlineData("v1.2.0", "1.1.9", true)]
    [InlineData("v1.10.0", "1.9.0", true)]
    [InlineData("v1.2.0", "1.2.0.0", false)]
    [InlineData("v1.2", "1.2.0", false)]
    [InlineData("v1.2.0", "1.3", false)]
    [InlineData("v1.2.0-beta", "1.1.0", true)]
    [InlineData("nightly", "1.0.0", false)]
    [InlineData("v1.2.0", null, false)]
    public void IsNewer_ComparesTheNumbers(string latest, string? installed, bool expected) =>
        Assert.Equal(expected, AppUpdateService.IsNewer(latest, installed));
}
