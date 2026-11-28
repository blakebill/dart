using Dart.Core.Models;
using Dart.Core.Runtime;
using Xunit;

namespace Dart.Tests;

public sealed class AppVersionTests
{
    [Fact]
    public void AppVersion_ReadsDynamicAssemblyVersionWithoutBuildMetadata()
    {
        Assert.False(string.IsNullOrWhiteSpace(AppConstants.AppVersion));
        Assert.DoesNotContain('+', AppConstants.AppVersion);
        Assert.False(AppConstants.AppVersion.StartsWith('v'));
        Assert.False(AppConstants.AppVersion.StartsWith('V'));
        Assert.Equal(0, UpdateService.CompareVersionTags(AppConstants.AppVersion, AppConstants.AppVersion));
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("1.2.3+abcdef0123456789", "1.2.3")]
    [InlineData("v1.2.3-beta.1+deadbeef", "1.2.3-beta.1")]
    [InlineData("V2.0.0-dart.3+sha123", "2.0.0-dart.3")]
    [InlineData("1.4.2.0", "1.4.2")]
    [InlineData("  1.5.0  ", "1.5.0")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("+onlymeta", null)]
    [InlineData("v", null)]
    public void NormalizeVersionString_HandlesInformationalAndFileVersions(string input, string? expected)
    {
        Assert.Equal(expected, AppConstants.NormalizeVersionString(input));
    }
}
