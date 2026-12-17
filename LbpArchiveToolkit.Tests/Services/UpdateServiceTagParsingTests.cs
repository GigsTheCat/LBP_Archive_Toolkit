using System;
using LbpArchiveToolkit.Services;
using Xunit;

namespace LbpArchiveToolkit.Tests.Services;

/// <summary>
/// Regression tests for update tag parsing: tags with pre-release or build-metadata
/// suffixes (e.g. "v2.0.1-beta", "v2.0.1+build123") must be handled instead of falling
/// through Version.TryParse and being silently ignored.
/// </summary>
public class UpdateServiceTagParsingTests
{
    [Theory]
    [InlineData("v2.0.1", "2.0.0.0", true)]
    [InlineData("v2.0.0", "2.0.0.0", false)]
    [InlineData("v2.0", "2.0.0.0", false)]          // normalized 2.0 must not skew vs 2.0.0.0
    [InlineData("v2.0.1-beta", "2.0.0.0", true)]     // prerelease with newer core is an update
    [InlineData("v2.0.1-rc.1+build5", "2.0.0.0", true)]
    [InlineData("v2.0.0-beta", "2.0.0.0", false)]   // never "upgrade" 2.0.0 to 2.0.0-beta
    [InlineData("v2.0.1+build123", "2.0.0.0", true)] // build metadata suffix
    [InlineData("", "2.0.0.0", false)]
    [InlineData(null, "2.0.0.0", false)]
    [InlineData("latest", "2.0.0.0", false)]
    public void IsNewerReleaseTag_ParsesSuffixesAndNormalizesComponents(string? tag, string current, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsNewerReleaseTag(tag, new Version(current)));
    }

    [Fact]
    public void IsNewerReleaseTag_NullOrEmptyCurrentVersion_ReturnsFalse()
    {
        Assert.False(UpdateService.IsNewerReleaseTag("v2.0.1", null));
        Assert.False(UpdateService.IsNewerReleaseTag(null, new Version("1.0.0.0")));
    }

    [Fact]
    public void TryParseTagVersion_StripsPrefixMetadataAndPrerelease()
    {
        Assert.True(UpdateService.TryParseTagVersion("v2.0.1-beta", out Version? core, out bool isPrerelease));
        Assert.Equal(2, core!.Major);
        Assert.Equal(0, core.Minor);
        Assert.Equal(1, core.Build);      // "2.0.1" parses with Build=1, Revision=-1
        Assert.Equal(0, core.Revision);  // Revision is normalized from -1 up to 0
        Assert.True(isPrerelease);

        Assert.True(UpdateService.TryParseTagVersion("V2.0.1+build42", out core, out isPrerelease));
        Assert.Equal(2, core!.Major);
        Assert.Equal(0, core.Minor);
        Assert.Equal(1, core.Build);
        Assert.Equal(0, core.Revision);
        Assert.False(isPrerelease);
    }
}