using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Service.Policy;
using Xunit;
using FakeTray = Arkimentum.AppMonitor.Tests.UserInstallHarness.FakeTray;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// With WingetIncludeUnknown, winget offers an application whose installed version nobody can read at every scan, also right
/// after it has been installed: once installed, the same version is not installed again.
/// </summary>
public sealed class UnknownVersionHoldTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static MergeSummary Scan(Dictionary<string, PendingUpdate> state, DateTimeOffset at, UpdateCheckResult result)
    {
        var o = new ScanOutcome(result, new AppPolicy { AppId = "app", DisplayName = "App", AutoInstall = true }, InstallContext.System, null);
        return PolicyEngine.Merge(state, [o], new HashSet<string> { o.Key }, at);
    }

    private static (Dictionary<string, PendingUpdate> State, PendingUpdate Update) InstalledAt(DateTimeOffset at, string? readBack)
    {
        var state = new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase);
        Scan(state, at.AddMinutes(-1), FakeTray.Offers("Unknown", "2.0"));
        var u = state.Values.Single();
        PolicyEngine.MarkInstalled(u, InstallResult.Ok() with { InstalledVersion = readBack }, at);
        return (state, u);
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData(null)]   // nothing could be read back at all
    public void The_same_version_is_not_installed_again(string? readBack)
    {
        var (state, u) = InstalledAt(T0, readBack);

        for (var at = T0.AddHours(1); at < T0.AddDays(5); at = at.AddHours(4))
        {
            var summary = Scan(state, at, FakeTray.Offers("Unknown", "2.0"));
            Assert.Equal((0, 0), (summary.Added, summary.Updated));
        }

        Assert.Same(u, Assert.Single(state.Values));
        Assert.Equal((UpdateState.Installed, 0), (u.State, u.FailureCount));
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData(null)]
    public void A_scan_that_did_not_look_does_not_forget_it(string? readBack)
    {
        var (state, u) = InstalledAt(T0, readBack);
        Scan(state, T0.AddHours(1), FakeTray.Offers("Unknown", "2.0"));

        PolicyEngine.Merge(state, [], new HashSet<string>(), T0.AddDays(5));
        Assert.Same(u, Assert.Single(state.Values));
        Scan(state, T0.AddDays(5).AddHours(1), FakeTray.Offers("Unknown", "2.0"));
        Assert.Equal(UpdateState.Installed, u.State);
    }

    [Theory]
    [InlineData("Unknown", "3.0")]   // a newer version
    [InlineData("1.0", "2.0")]       // the installed version can be read by now, and it is an old one
    public void Something_new_is_offered(string installed, string available)
    {
        var (state, u) = InstalledAt(T0, "Unknown");

        Scan(state, T0.AddDays(1), FakeTray.Offers(installed, available));

        Assert.Equal((UpdateState.Available, available), (u.State, u.AvailableVersion));
    }
}
