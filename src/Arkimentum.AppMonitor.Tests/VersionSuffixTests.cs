using Arkimentum.AppMonitor.Versioning;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>Suffixes of vendor versions: which are labels, which are part of the version, and which mark a pre-release.</summary>
public class VersionSuffixTests
{
    [Theory]
    // labels
    [InlineData("9.0.1 (x64)", "9.0.1", 0)]
    [InlineData("157.0.1 (x64 en-US)", "157.0.1", 0)]
    [InlineData("9.0.1(x64)", "9.0.2", -1)]
    [InlineData("7.7.0+abc123", "7.7.0", 0)]
    [InlineData("10.0.5+3c1e3a.x", "10.0.5", 0)]
    [InlineData("7.7.0-preview.1+abc123 (x64)", "7.7.0-preview.1", 0)]
    // a plain number is a segment, as before
    [InlineData("21.0.5+11", "21.0.5+12", -1)]
    [InlineData("21.0.5+11-LTS", "21.0.5+12-LTS", -1)]
    [InlineData("6.2.0 (46690)", "6.2.0 (46700)", -1)]
    // a revision letter
    [InlineData("1.1.1w", "1.1.1", 1)]
    [InlineData("1.1.1w", "1.1.1.0", 1)]
    [InlineData("1.1.1w", "1.1.1v", 1)]
    [InlineData("1.1.1w", "1.1.2", -1)]
    [InlineData("1.1.1w", "1.1.1.1", -1)]
    // pre-releases
    [InlineData("1.1.1-beta", "1.1.1w", -1)]
    [InlineData("1.2.3-beta", "1.2.3.0", -1)]
    [InlineData("1.2.3-g1a2b", "1.2.3", -1)]
    [InlineData("3.0.0rc1", "3.0.0", -1)]
    [InlineData("3.0 Beta 2", "3.0", -1)]
    [InlineData("3.0.0rc2", "3.0.0-rc1", 1)]
    [InlineData("3.13.0b1", "3.13.0", -1)]
    // a hyphen before a number is only a separator
    [InlineData("7.1.1-43", "7.1.1", 1)]
    [InlineData("7.1.1-43", "7.1.1-44", -1)]
    [InlineData("2024-10-01", "2024-09-30", 1)]
    public void Compare_WeighsTheSuffix(string a, string b, int expectedSign)
    {
        Assert.Equal(expectedSign, Math.Sign(VersionComparer.Compare(a, b)));
        Assert.Equal(-expectedSign, Math.Sign(VersionComparer.Compare(b, a)));
    }

    [Theory]
    [InlineData("1.1.1w", "1.1.1", true)]
    [InlineData("1.1.1", "1.1.1w", false)]
    [InlineData("9.0.1", "9.0.1 (x64)", false)]
    [InlineData("9.0.1", "9.0.1 x64", false)]
    [InlineData("9.0.1.0", "9.0.1 x64", false)]
    [InlineData("9.0.2", "9.0.1 (x64)", true)]
    [InlineData("9.0.2", "9.0.1 x64", true)]
    [InlineData("10.0.1", "10 Pro", true)]
    [InlineData("3.13.0", "3.13.0b1", true)]
    [InlineData("7.7.0", "7.7.0+abc123", false)]
    [InlineData("1.2.3", "1.2.3-beta", true)]
    // a word only the available version carries: it installs without it
    [InlineData("140.3.0esr", "140.3.0", false)]
    [InlineData("2.56.1.windows.1", "2.56.1", false)]
    [InlineData("2.56.1.windows.1", "2.56.1.0", false)]
    [InlineData("140.4.0esr", "140.3.0", true)]
    [InlineData("2.56.1.windows.2", "2.56.1.windows.1", true)]
    public void IsNewer_IsNotMisledByASuffix(string available, string installed, bool expected) =>
        Assert.Equal(expected, VersionComparer.IsNewer(available, installed));

    [Fact]
    public void The_order_is_consistent_over_every_combination()
    {
        string[] versions = ["1.1", "1.1.0", "1.1-beta", "1.1-beta.2", "1.1rc1", "1.1a", "1.1b1", "1.1 x64", "1.1.a", "1.1a.1", "1.1.0a", "1.1.0.1", "1.1.1", "1.1.0-3", "1.1+7", "1.1+x7", "1.1 (x64)", "1.1.0-rc", "1.0.9z", "beta", "r12"];
        int Sign(string a, string b) => Math.Sign(VersionComparer.Compare(a, b));

        foreach (var a in versions)
            foreach (var b in versions)
            {
                Assert.Equal(Sign(a, b), -Sign(b, a));
                foreach (var c in versions)
                    if (Sign(a, b) <= 0 && Sign(b, c) <= 0)
                        Assert.True(Sign(a, c) <= 0 && (Sign(a, c) < 0 || (Sign(a, b) == 0 && Sign(b, c) == 0)), $"{a} <= {b} <= {c}");
            }
    }
}
