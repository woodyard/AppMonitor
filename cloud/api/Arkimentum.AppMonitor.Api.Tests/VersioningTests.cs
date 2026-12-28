using System.Text.RegularExpressions;
using Arkimentum.AppMonitor.Api.Services;
using Xunit;
using CoreVersioning = Arkimentum.AppMonitor.Versioning;

namespace Arkimentum.AppMonitor.Api.Tests;

public sealed partial class VersionComparerParityTests
{
    /// <summary>
    /// Every form of version the agent's comparer knows a rule for. Each is compared with each, so a rule that only one of
    /// the two copies has shows up without anyone having thought of the pair that reveals it.
    /// </summary>
    private static readonly string?[] Forms =
    [
        null, "", "   ", "unknown", "Unknown", "< 1.0", "> 2.0", "beta", "r12", "version",
        // plain numbers, and missing segments
        "1.1", "1.1.0", "1.1.0.0", "1.1.0.1", "1.1.1", "1.1.1.0", "1.1.1.1", "1.1.2", "1.10", "2", "v1.1.1", "V1.1.2", " 1.1.1 ",
        "26.02.00.0", "26.2.0", "2024-10-01", "2024-09-30", "153.0.8010.37", "20260915120000", "99999999999999999999999999999999999999",
        // labels: build metadata and a parenthesised suffix
        "9.0.1", "9.0.1.0", "9.0.2", "9.0.1 (x64)", "9.0.1(x64)", "9.0.1 (x64 en-US)", "1.1+x7", "1.1 (x64)",
        "7.7.0", "7.7.0+abc123", "7.7.0+3c1e3a.x", "7.7.0-preview.1", "7.7.0-preview.1+abc123 (x64)", "(x64)", "+abc",
        // a plain number in the same place is a segment
        "21.0.5", "21.0.5+11", "21.0.5+12", "21.0.5+11-LTS", "6.2.0", "6.2.0 (46690)", "6.2.0 (46700)", "7.1.1", "7.1.1-43", "7.1.1-44",
        // a revision letter
        "1.1.1w", "1.1.1v", "1.1.1W", "1.1a", "1.1a.1", "1.1.0a", "1.1.a", "1.0.9z",
        // pre-releases, with and without a hyphen
        "1.1.1-beta", "1.1.1-beta.2", "1.1.1-rc1", "1.1.1-rc2", "1.1.1rc1", "1.1.1 Beta 2", "1.1.1-a", "1.1.1-g1a2b", "1.1rc1", "1.1b1",
        "3.13.0", "3.13.0a7", "3.13.0b1", "3.13.0b2", "3.13.0-insider", "3.13.0 nightly",
        // a word that marks no pre-release
        "9.0.1 x64", "9.0.1x64", "10.0.1", "10 Pro", "140.3.0", "140.3.0esr", "140.4.0esr", "2.56.1", "2.56.1.windows.1", "2.56.1.windows.2",
    ];

    [Fact]
    public void Every_form_of_version_compares_as_it_does_in_the_agent()
    {
        var differences = new List<string>();
        foreach (var a in Forms)
        {
            if (CoreVersioning.VersionComparer.IsUnknown(a) != VersionComparer.IsUnknown(a)) differences.Add($"IsUnknown('{a}')");
            if (CoreVersioning.VersionComparer.Normalize(a) != VersionComparer.Normalize(a)) differences.Add($"Normalize('{a}')");
            foreach (var b in Forms)
            {
                var (agent, api) = (Math.Sign(CoreVersioning.VersionComparer.Compare(a, b)), Math.Sign(VersionComparer.Compare(a, b)));
                if (agent != api) differences.Add($"Compare('{a}', '{b}'): agent {agent}, API {api}");
                var (newer, apiNewer) = (CoreVersioning.VersionComparer.IsNewer(a, b), VersionComparer.IsNewer(a, b));
                if (newer != apiNewer) differences.Add($"IsNewer('{a}', '{b}'): agent {newer}, API {apiNewer}");
            }
        }

        Assert.True(differences.Count == 0, $"{differences.Count} difference(s), e.g. {string.Join("; ", differences.Take(10))}");
    }

    /// <summary>The list above can only hold the rules known today. The code of the two copies is the same apart from the comments.</summary>
    [Fact]
    public void The_copy_is_the_agents_code()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Arkimentum.AppMonitor.slnx"))) folder = folder.Parent;
        Assert.NotNull(folder);

        Assert.Equal(
            Code("src", "Arkimentum.AppMonitor.Core", "Versioning", "VersionComparer.cs"),
            Code("cloud", "api", "Arkimentum.AppMonitor.Api", "Services", "VersionComparer.cs"));

        string Code(params string[] path)
        {
            var text = File.ReadAllText(Path.Combine([folder.FullName, .. path]));
            text = text[text.IndexOf("public static partial class", StringComparison.Ordinal)..];
            return SpaceRegex().Replace(CommentRegex().Replace(text, string.Empty), " ").Trim();
        }
    }

    [GeneratedRegex(@"(?m)(^|\s)//.*$")]
    private static partial Regex CommentRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRegex();

    public static TheoryData<string?, string?> Pairs => new()
    {
        { "1.2.3", "1.2.3" },
        { "1.2", "1.2.0" },
        { "1.2.3", "1.2.4" },
        { "1.10.0", "1.9.0" },
        { "v8.7.1", "8.7.1" },
        { "1.2.3", "1.2.3-beta" },
        { "2024.1", "2023.12" },
        { "153.0.8010.37", "153.0.8010.5" },
        { "26.02.00.0", "26.2.0" },
        { "1.0", "unknown" },
        { null, "1.0" },
        { "", "" },
        { "20260915120000", "20260915110000" },
    };

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Compare_MatchesCore(string? a, string? b)
    {
        Assert.Equal(Math.Sign(CoreVersioning.VersionComparer.Compare(a, b)), Math.Sign(VersionComparer.Compare(a, b)));
        Assert.Equal(Math.Sign(CoreVersioning.VersionComparer.Compare(b, a)), Math.Sign(VersionComparer.Compare(b, a)));
        Assert.Equal(CoreVersioning.VersionComparer.IsNewer(a, b), VersionComparer.IsNewer(a, b));
        Assert.Equal(CoreVersioning.VersionComparer.IsUnknown(a), VersionComparer.IsUnknown(a));
    }

    [Fact]
    public void NewestFirstOrdering()
    {
        string[] versions = ["1.9.0", "1.10.0", "1.2.3-beta", "1.2.3", "2.0"];
        Assert.Equal(
            ["2.0", "1.10.0", "1.9.0", "1.2.3", "1.2.3-beta"],
            versions.OrderByDescending(v => v, VersionComparer.Instance).ToArray());
    }
}

public sealed class ConfigVersioningTests
{
    [Fact]
    public void NextIncrementsTheSequenceAndHashesTheDocument()
    {
        var first = ConfigVersioning.Next(null, "{\"a\":1}");
        Assert.Equal("1", first.Split('-')[0]);

        var second = ConfigVersioning.Next(first, "{\"a\":2}");
        Assert.Equal("2", second.Split('-')[0]);
        Assert.NotEqual(first.Split('-')[1], second.Split('-')[1]);

        // The same document always produces the same tail.
        Assert.Equal(first.Split('-')[1], ConfigVersioning.Next("0-00000000", "{\"a\":1}").Split('-')[1]);
    }

    [Theory]
    [InlineData(null, 0L)]
    [InlineData("", 0L)]
    [InlineData("0-00000000", 0L)]
    [InlineData("42-deadbeef", 42L)]
    [InlineData("not-a-version", 0L)]
    public void ParseSequence(string? version, long expected) =>
        Assert.Equal(expected, ConfigVersioning.ParseSequence(version));

    [Theory]
    [InlineData("5-abcd", "5-abcd")]
    [InlineData("\"5-abcd\"", "5-abcd")]
    [InlineData("W/\"5-abcd\"", "5-abcd")]
    [InlineData("  \"5-abcd\"  ", "5-abcd")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Unquote(string? etag, string? expected) =>
        Assert.Equal(expected, ConfigVersioning.Unquote(etag));
}
