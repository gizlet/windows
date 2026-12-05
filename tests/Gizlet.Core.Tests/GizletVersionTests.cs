namespace Gizlet.Core.Tests;

/// <summary>
/// Gizlet versions order as the Store's <c>compareVersions</c> (gizlet/gizlet <c>src/schema.ts</c>)
/// orders them. The expected signs below are that function's answers.
/// </summary>
public class GizletVersionTests
{
    [Theory]
    // SemVer precedence, the Store's own example.
    [InlineData("1.2.3", "1.2.4-rc.2", -1)]
    [InlineData("1.2.4-rc.2", "1.2.4-rc.10", -1)]
    [InlineData("1.2.4-rc.10", "1.2.4", -1)]
    // Development releases sit below the release they lead to and above the one before.
    [InlineData("0.4.58-dev.1", "0.4.58", -1)]
    [InlineData("0.4.57", "0.4.58-dev.1", -1)]
    [InlineData("0.2.3-dev.41", "0.2.2", 1)]
    [InlineData("0.1.0-dev.18", "0.1.0", -1)]
    [InlineData("0.2.3-dev.9", "0.2.3-dev.10", -1)]
    [InlineData("0.2.3-dev.41", "0.2.3-dev.41", 0)]
    // Numeric identifiers rank below alphanumeric ones; longer prerelease lists rank higher.
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", -1)]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.beta", -1)]
    [InlineData("1.0.0-alpha.beta", "1.0.0-beta", -1)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.11", -1)]
    [InlineData("1.0.0-rc.1", "1.0.0", -1)]
    [InlineData("1.0.0-1", "1.0.0-a", -1)]
    [InlineData("1.0.0-9", "1.0.0-10", -1)]
    [InlineData("1.0.0-Z", "1.0.0-a", -1)]
    [InlineData("1.0.0-dev-2", "1.0.0-dev-10", 1)]
    [InlineData("1.0.0-01", "1.0.0-1", -1)]
    [InlineData("1.0.0-", "1.0.0", -1)]
    [InlineData("1.0.0-", "1.0.0-0", 1)]
    // Any number of numeric core parts; missing ones count as 0.
    [InlineData("1.2", "1.2.0", 0)]
    [InlineData("1.2.0.0", "1.2", 0)]
    [InlineData("1.2.3.4", "1.2.3", 1)]
    [InlineData("1.2.3.4", "1.2.3.10", -1)]
    [InlineData("2026.12.5", "2026.2.30", 1)]
    [InlineData("0.10.0", "0.9.9", 1)]
    [InlineData("1", "0.99.99", 1)]
    [InlineData("1.2.3.4-dev.1", "1.2.3.4", -1)]
    // A leading v and build metadata are ignored; a core part counts as its leading digits.
    [InlineData("v1.2.3", "1.2.3", 0)]
    [InlineData("1.2.3+build.5", "1.2.3+build.9", 0)]
    [InlineData("1.2.3-dev.1+abc", "1.2.3-dev.1", 0)]
    [InlineData("1.2.3+build-1", "1.2.3", 0)]
    [InlineData("1.x.0", "1.0.0", 0)]
    [InlineData("1.2abc.0", "1.2.0", 0)]
    [InlineData("", "0", 0)]
    [InlineData("1.007", "1.7", 0)]
    public void OrdersAsTheStoreDoes(string a, string b, int expected)
    {
        Assert.Equal(expected, Math.Sign(GizletVersion.Compare(a, b)));
        Assert.Equal(-expected, Math.Sign(GizletVersion.Compare(b, a)));
    }

    [Fact]
    public void SortsSemVersExampleAndDevelopmentReleases()
    {
        string[] expected =
        [
            "0.9.9", "1.0.0-1", "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2",
            "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0", "1.0.1-dev.2", "1.0.1-dev.10", "1.0.1", "1.0.1.1", "1.0.2", "1.10.0", "10.0.0",
        ];
        var shuffled = expected.Reverse().ToList();
        (shuffled[3], shuffled[11]) = (shuffled[11], shuffled[3]);
        shuffled.Sort(GizletVersion.Compare);
        Assert.Equal(expected, shuffled);
    }

    [Fact]
    public void ComparesLargeNumbersExactly()
    {
        // Beyond what SemVersion (three int parts) can hold.
        Assert.True(GizletVersion.Compare("3000000000.0.0", "2999999999.9.9") > 0);
        Assert.True(GizletVersion.Compare("1.0.0-dev.99999999999999999999", "1.0.0-dev.99999999999999999998") > 0);
        Assert.False(SemVersion.TryParse("3000000000.0.0", out _));
        Assert.False(SemVersion.TryParse("1.2.3.4", out _));
    }

    [Theory]
    [InlineData("0.1.0-dev.18", true)]
    [InlineData("v0.1.0-rc.1", true)]
    [InlineData("1.0.0-", true)]
    [InlineData("0.1.0", false)]
    [InlineData("v0.1.0", false)]
    [InlineData("1.0.0+build-1", false)]
    [InlineData("1.2.3.4", false)]
    public void TellsDevelopmentReleases(string version, bool prerelease) =>
        Assert.Equal(prerelease, GizletVersion.IsPrerelease(version));
}
