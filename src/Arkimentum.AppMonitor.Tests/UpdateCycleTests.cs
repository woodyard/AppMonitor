using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Service.Policy;
using Xunit;
using FakeTray = Arkimentum.AppMonitor.Tests.UserInstallHarness.FakeTray;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// What the user asked for belongs to the version they asked it for: "Install now" ends with the update cycle, and an
/// install turn that finds the update gone or changed closes nothing.
/// </summary>
public sealed class UpdateCycleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(4);

    private static PendingUpdate Requested(UpdateState state = UpdateState.Scheduled) => new()
    {
        AppId = "app", Context = InstallContext.System, InstalledVersion = "1.0", AvailableVersion = "2.0", FirstDetectedUtc = T0.AddDays(-1),
        State = state, InstallRequested = true, PrioritizedUtc = T0.AddMinutes(-5),
    };

    private static void Scan(PendingUpdate u, DateTimeOffset at, UpdateCheckResult result, Action<AppPolicy>? _ = null, bool autoInstall = false)
    {
        var policy = new AppPolicy { AppId = "app", DisplayName = "App", AutoInstall = autoInstall };
        var state = new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase) { [u.Key] = u };
        PolicyEngine.Merge(state, [new ScanOutcome(result, policy, InstallContext.System, null)], new HashSet<string> { u.Key }, at);
        Assert.Same(u, Assert.Single(state).Value);
    }

    private static void AssertNotRequested(PendingUpdate u)
    {
        Assert.Equal((UpdateState.Available, false, null), (u.State, u.InstallRequested, u.PrioritizedUtc));
        // Neither installed nor asked about: the user is told about the new version, as about any other.
        foreach (var blocking in new[] { false, true })
            Assert.Equal(PolicyActionKind.Notify, PolicyEngine.Decide(u, T0.AddDays(1), Interval, blocking).Kind);
    }

    [Theory]
    [InlineData(UpdateState.Scheduled)]
    [InlineData(UpdateState.WaitingForClose)]
    [InlineData(UpdateState.Available)]
    public void An_install_now_that_still_waits_ends_with_a_newer_version(UpdateState waiting)
    {
        var u = Requested(waiting);
        Scan(u, T0, FakeTray.Offers("1.0", "2.1"));
        AssertNotRequested(u);
    }

    [Fact]
    public void An_update_done_outside_of_the_agent_ends_the_request_for_it()
    {
        var u = Requested(UpdateState.WaitingForClose);
        Scan(u, T0, FakeTray.UpToDate("2.0"));
        Assert.Equal((UpdateState.Installed, false), (u.State, u.InstallRequested));
        Scan(u, T0.AddHours(12), FakeTray.Offers("2.0", "3.0"));
        AssertNotRequested(u);
    }

    /// <summary>The same version again is a new cycle, too: something put the old one back.</summary>
    [Theory]
    [InlineData("3.0")]
    [InlineData("2.0")]
    public void An_installed_update_of_an_older_state_file_does_not_hand_its_request_on(string offered)
    {
        var u = Requested(UpdateState.Installed);
        u.InstalledAtUtc = T0.AddHours(-5);
        Scan(u, T0, FakeTray.Offers("1.0", offered));
        AssertNotRequested(u);
    }

    [Fact]
    public void An_automatic_update_goes_on_by_itself_with_the_newer_version()
    {
        var u = Requested();
        Scan(u, T0, FakeTray.Offers("1.0", "2.1"), autoInstall: true);
        Assert.False(u.InstallRequested);
        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, T0, Interval, false).Kind);
    }

    [Theory]
    [InlineData("2.0")]
    [InlineData(null)]
    public void The_same_version_or_none_leaves_the_request_alone(string? available)
    {
        var u = Requested();
        Scan(u, T0, FakeTray.Offers("1.0", "2.0") with { AvailableVersion = available });
        Assert.Equal((UpdateState.Scheduled, true, "2.0"), (u.State, u.InstallRequested, u.AvailableVersion));
        Assert.NotNull(u.PrioritizedUtc);
    }

    // ---------------------------------------------------------------- the install turn

    /// <summary>
    /// The turn may close the application (the user has just chosen that), and at its last look before that, a whole scan
    /// goes by. The application must survive both an update that is gone and one of another version.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_turn_closes_nothing_for_an_update_a_scan_has_just_changed(bool removed)
    {
        if (ThrowAwayProcess.Session == 0) return; // never looked at for blocking processes
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        using var app = ThrowAwayProcess.Start(folder.Path, name);
        await using var service = new UserInstallHarness(u => { u.ProcessNames = [name]; u.ForceCloseRequestedUtc = DateTimeOffset.UtcNow; });
        var tray = await service.ConnectAsync();
        tray.Scan = removed ? FakeTray.Missing : FakeTray.Offers("1.0", "2.1");
        var scans = 0;
        service.Coordinator.WindowsInstallerBusy = () =>
        {
            if (Interlocked.Increment(ref scans) == 1) service.ScanAsync().GetAwaiter().GetResult();
            return false;
        };

        await service.TickAsync();
        await UserInstallHarness.Until(() => scans > 0 && !service.Coordinator.InstallTurnsPending, "the end of the turn");

        Assert.True(app.IsRunning);
        Assert.Empty(service.Errors);
        Assert.DoesNotContain(tray.Received, m => m is Ipc.RunUserInstallMessage or Ipc.PromptCloseMessage);
        if (removed) Assert.Null(service.Update);
        else Assert.Equal(("2.1", UpdateState.Available, false), (service.Update!.AvailableVersion, service.Update.State, service.Update.InstallRequested));
    }
}
