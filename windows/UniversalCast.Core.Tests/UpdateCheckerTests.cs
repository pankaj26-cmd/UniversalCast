using UniversalCast.Core.Updates;

namespace UniversalCast.Core.Tests;

public class UpdateCheckerTests
{
    [Fact]
    public void ParseReleaseJson_DetectsNewerVersion()
    {
        var json = """
            {
              "tag_name": "v0.3.0",
              "html_url": "https://github.com/pankaj26-cmd/UniversalCast/releases/tag/v0.3.0",
              "body": "Performance improvements and bug fixes.",
              "assets": [
                { "name": "UniversalCast-v0.3.0-win-x64.exe", "browser_download_url": "https://example.com/app.exe" },
                { "name": "UniversalCast-v0.3.0-android-release.apk", "browser_download_url": "https://example.com/app.apk" }
              ]
            }
            """;

        var info = UpdateChecker.ParseReleaseJson(json, "0.2.0");
        Assert.NotNull(info);
        Assert.True(info!.IsUpdateAvailable);
        Assert.Equal("0.3.0", info.LatestVersion);
        Assert.Equal("https://example.com/app.exe", info.WindowsAssetUrl);
        Assert.Equal("https://example.com/app.apk", info.AndroidAssetUrl);
        Assert.Contains("releases/tag/v0.3.0", info.ReleaseUrl);
    }

    [Theory]
    [InlineData("v0.2.0", "0.2.0")]
    [InlineData("v0.1.9", "0.2.0")]
    [InlineData("0.2.0-beta1", "0.2.0")]
    public void ParseReleaseJson_DoesNotNotifyWhenUpToDateOrOlder(string tag, string current)
    {
        var json = "{\"tag_name\":\"" + tag + "\",\"html_url\":\"https://example.com\",\"body\":\"\"}";
        var info = UpdateChecker.ParseReleaseJson(json, current);
        Assert.NotNull(info);
        Assert.False(info!.IsUpdateAvailable);
    }

    [Fact]
    public void ParseReleaseJson_ReturnsNullOnMalformedJson()
    {
        Assert.Null(UpdateChecker.ParseReleaseJson("{not-json", "0.2.0"));
        Assert.Null(UpdateChecker.ParseReleaseJson("{}", "0.2.0"));
    }
}
