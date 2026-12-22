using PhoneDeck.Core;
using Xunit;

namespace PhoneDeck.Core.Tests;

public class AppVersionTests
{
    [Theory]
    [InlineData("v1.8.0", "1.8.0")]
    [InlineData("1.8.0", "1.8.0")]
    [InlineData("v1.9.0-beta1", "1.9.0-beta1")]
    [InlineData("v1.8.0-3-gc0636cc", "1.8.0 + 3 commits (c0636cc)")]
    [InlineData("v1.8.0-1-gc0636cc", "1.8.0 + 1 commit (c0636cc)")]
    [InlineData("v1.9.0-beta1-12-gabcdef12", "1.9.0-beta1 + 12 commits (abcdef12)")]
    [InlineData("v1.8.0-3-gc0636cc-dirty", "1.8.0 + 3 commits (c0636cc), modified")]
    [InlineData("v1.8.0-dirty", "1.8.0, modified")]
    [InlineData(" v1.8.0\n", "1.8.0")]
    public void DescribesWhatTheBuildRecorded(string recorded, string shown)
        => Assert.Equal(shown, AppVersion.Describe(recorded));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1.0.0")]
    public void WithoutAVersionItIsADevelopmentBuild(string? recorded)
        => Assert.Equal(AppVersion.Development, AppVersion.Describe(recorded));
}
