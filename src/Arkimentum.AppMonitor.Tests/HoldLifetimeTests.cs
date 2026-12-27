using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Service.Policy;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// How long the holds and counts on a tracked update last: the long holds past the retention of installed entries, a
/// forced-close time never past the attempt it was announced for, failure counts never past the version that failed.
/// </summary>
public sealed class HoldLifetimeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly AppPolicy Policy = new() { AppId = "app", DisplayName = "App", WingetId = "Vendor.App" };

    private static PendingUpdate Update() => new()
    {
        AppId = "app", Context = InstallContext.System, Source = UpdateSource.Winget, InstalledVersion = "1.0", AvailableVersion = "2.0", FirstDetectedUtc = T0.AddDays(-1),
    };

    private static ScanOutcome Offer(string available = "2.0", string? error = null) => new(new UpdateCheckResult
    {
        AppId = "app", Source = UpdateSource.Winget, IsInstalled = error is null, UpdateAvailable = error is null, InstalledVersion = "1.0", AvailableVersion = available, Error = error,
    }, Policy, InstallContext.System, null);

    private static (Dictionary<string, PendingUpdate> State, PendingUpdate Update) Installed(InstallResult result)
    {
        var u = Update();
        PolicyEngine.MarkInstalled(u, result, T0);
        return (new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase) { [u.Key] = u }, u);
    }

    private static MergeSummary Scan(Dictionary<string, PendingUpdate> state, DateTimeOffset at, params ScanOutcome[] outcomes) =>
        PolicyEngine.Merge(state, outcomes, outcomes.Select(o => o.Key).ToHashSet(StringComparer.OrdinalIgnoreCase), at);

    private static InstallResult AppRestart => InstallResult.Ok() with { InstalledVersion = "1.0", AppRestartPending = true };
    private static InstallResult Nothing => InstallResult.Ok() with { InstalledVersion = "2.0", NothingInstalled = true };

    [Fact]
    public void A_scan_that_failed_or_did_not_look_ends_no_long_hold()
    {
        foreach (var result in new[] { AppRestart, Nothing })
        {
            var (state, u) = Installed(result);
            Assert.Empty(Scan(state, T0.AddDays(2), Offer(error: "winget timed out")).AppRestartsEnded!);
            Assert.Empty(Scan(state, T0.AddDays(3)).AppRestartsEnded!);
            Assert.Same(u, Assert.Single(state).Value);

            // The next answer still finds the hold: nothing new, nothing installed again.
            Assert.Equal(0, Scan(state, T0.AddDays(4), Offer()).Added);
            Assert.Equal(UpdateState.Installed, u.State);
        }
    }

    [Fact]
    public void A_wait_for_the_application_restart_that_expires_unseen_is_reported()
    {
        var (state, u) = Installed(AppRestart);

        var summary = Scan(state, T0 + PolicyEngine.AppRestartPendingHold);

        Assert.Empty(state);
        Assert.Equal([u.Key], summary.AppRestartsEnded);
    }

    [Fact]
    public void Other_installed_entries_still_go_after_the_retention()
    {
        var (state, _) = Installed(InstallResult.Ok() with { InstalledVersion = "2.0" });
        Assert.Empty(Scan(state, T0 + PolicyEngine.InstalledRetention).AppRestartsEnded!);
        Assert.Single(state);
        Assert.Empty(Scan(state, T0 + PolicyEngine.InstalledRetention + TimeSpan.FromMinutes(1)).AppRestartsEnded!);
        Assert.Empty(state);
    }

    public static TheoryData<string> Holds => new() { "installer busy", "network", "processes in use", "mislabeled" };

    [Theory]
    [MemberData(nameof(Holds))]
    public void A_postponed_attempt_ends_the_announced_forced_close(string hold)
    {
        var u = Update();
        u.State = UpdateState.Installing;
        u.Mandatory = u.ForceCloseAtDeadline = true;
        u.DeadlineUtc = T0.AddDays(-1);
        u.CloseGracePeriodMinutes = 15;
        u.ForceCloseAtUtc = T0.AddMinutes(-1);
        u.ForceCloseRequestedUtc = T0.AddMinutes(-1);

        switch (hold)
        {
            case "installer busy": PolicyEngine.MarkInstallerBusy(u, T0); break;
            case "network": PolicyEngine.MarkNetworkUnavailable(u, "offline", T0); break;
            case "processes in use": PolicyEngine.MarkProcessesInUse(u, [], "in use", T0); break;
            default: PolicyEngine.MarkMislabeled(u, "1.0", "mislabeled", T0); break;
        }

        Assert.Null(u.ForceCloseAtUtc);
        // What the user chose for the processes they were shown stays, for its own hour, except for processes they were not shown.
        Assert.Equal(hold == "processes in use", u.ForceCloseRequestedUtc is null);
        u.ForceCloseRequestedUtc = null;
        var later = T0.AddHours(3);
        Assert.Equal(PolicyActionKind.PromptClose, PolicyEngine.Decide(u, later, TimeSpan.FromHours(4), blockingProcessesRunning: true).Kind);
        PolicyEngine.MarkWaitingForClose(u, ["app"], later, scheduleForcedClose: true);
        Assert.Equal(later.AddMinutes(15), u.ForceCloseAtUtc);
    }

    [Theory]
    [InlineData(UpdateState.Available)]
    [InlineData(UpdateState.Deferred)]
    [InlineData(UpdateState.WaitingForClose)]
    [InlineData(UpdateState.Failed)]
    public void A_newer_version_starts_without_the_failures_of_the_last_one(UpdateState before)
    {
        var u = Update();
        for (var i = 0; i < 3; i++) PolicyEngine.MarkFailed(u, "exit code 1", T0);
        u.State = before;
        var state = new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase) { [u.Key] = u };

        Scan(state, T0.AddHours(1), Offer("3.0"));

        Assert.Equal("3.0", u.AvailableVersion);
        Assert.Equal(0, u.FailureCount);
        Assert.Null(u.FailedAtUtc);
        // A wait for the user to close something was for the old version; whether this one asks is decided anew.
        Assert.Equal(before is UpdateState.Failed or UpdateState.WaitingForClose ? UpdateState.Available : before, u.State);
    }

    [Fact]
    public void The_same_version_keeps_its_failures_until_it_is_installed()
    {
        var u = Update();
        PolicyEngine.MarkFailed(u, "exit code 1", T0);
        var state = new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase) { [u.Key] = u };
        Scan(state, T0.AddHours(1), Offer());
        Assert.Equal((UpdateState.Available, 1), (u.State, u.FailureCount));

        PolicyEngine.MarkInstalled(u, InstallResult.Ok() with { InstalledVersion = "2.0" }, T0.AddHours(2));

        Assert.Equal(0, u.FailureCount);
        Assert.Null(u.FailedAtUtc);
    }
}
