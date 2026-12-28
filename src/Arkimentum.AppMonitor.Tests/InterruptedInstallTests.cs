using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Service.Policy;
using Arkimentum.AppMonitor.Service.State;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using FakeTray = Arkimentum.AppMonitor.Tests.UserInstallHarness.FakeTray;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// A per-user install whose tray agent goes away in the middle (sign-out, crash, lost connection): nobody knows how it
/// ended, so it is neither a failure nor simply repeated. The rules, and the real coordinator with an agent at the other end.
/// </summary>
public sealed class InterruptedInstallTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(4);
    private static readonly AppPolicy Policy = new() { AppId = "app", DisplayName = "App", WingetId = "Vendor.App" };
    private static InstallResult Installed => InstallResult.Ok("ok") with { InstalledVersion = "2.0" };

    private static PendingUpdate Interrupted()
    {
        var u = new PendingUpdate { AppId = "app", Context = InstallContext.User, UserSid = "S-1", InstalledVersion = "1.0", AvailableVersion = "2.0", InstallRequested = true, FirstDetectedUtc = T0.AddDays(-1) };
        PolicyEngine.MarkInstalling(u, T0, requestId: "r1");
        PolicyEngine.MarkInterrupted(u, "lost", T0);
        return u;
    }

    private static MergeSummary Scan(PendingUpdate u, DateTimeOffset at, UpdateCheckResult result, out Dictionary<string, PendingUpdate> state)
    {
        state = new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase) { [u.Key] = u };
        return PolicyEngine.Merge(state, [new ScanOutcome(result, Policy, InstallContext.User, "S-1")], new HashSet<string> { u.Key }, at);
    }

    // ---------------------------------------------------------------- the rules

    [Fact]
    public void An_interrupted_install_is_no_failure_and_waits_for_a_scan()
    {
        var u = Interrupted();

        Assert.Equal((UpdateState.Available, 0, 1), (u.State, u.FailureCount, u.Interruptions));
        Assert.True(u.InstallRequested);
        foreach (var blocking in new[] { false, true })
            Assert.Equal(PolicyActionKind.None, PolicyEngine.Decide(u, T0.AddDays(3), Interval, blocking).Kind);

        Scan(u, T0.AddMinutes(1), FakeTray.Offers("1.0", "2.0"), out _);
        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, T0.AddMinutes(1), Interval, false).Kind);
        Assert.Null(u.LastError);
        Assert.Equal(1, u.Interruptions);
    }

    [Fact]
    public void A_scan_begun_before_the_interruption_says_nothing()
    {
        foreach (var early in new[] { FakeTray.Offers("1.0", "2.0"), FakeTray.Missing, FakeTray.UpToDate("2.0") })
        {
            var u = Interrupted();
            var summary = Scan(u, T0.AddSeconds(-30), early, out var state);
            Assert.Same(u, Assert.Single(state).Value);
            Assert.Equal(UpdateState.Available, u.State);
            Assert.True(u.IsHeldAsInterrupted(T0));
            Assert.Empty(summary.InterruptedFinished!);
        }
    }

    [Fact]
    public void A_scan_that_could_not_look_lets_the_update_be_tried_again()
    {
        var u = Interrupted();
        Scan(u, T0.AddMinutes(1), UpdateCheckResult.Failed("app", UpdateSource.Winget, "winget timed out"), out _);
        Assert.False(u.IsHeldAsInterrupted(T0.AddMinutes(1)));
        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, T0.AddMinutes(1), Interval, false).Kind);
    }

    [Theory]
    [InlineData("2.0", null)]
    [InlineData("2.0", "2.1")]
    public void A_scan_that_finds_the_new_version_reports_the_install_as_finished(string installed, string? newer)
    {
        var u = Interrupted();
        var summary = Scan(u, T0.AddMinutes(1), newer is null ? FakeTray.UpToDate(installed) : FakeTray.Offers(installed, newer), out _);

        var done = Assert.Single(summary.InterruptedFinished!);
        Assert.Equal(("1.0", "2.0"), (done.Before.InstalledVersion, done.InstalledVersion));
        Assert.Equal((0, null, false), (u.Interruptions, u.UserInstallRequestId, u.InstallRequested));
        Assert.Equal(newer is null ? UpdateState.Installed : UpdateState.Available, u.State);
    }

    [Fact]
    public void An_offer_that_was_merely_withdrawn_is_not_a_finished_install() =>
        Assert.Empty(Scan(Interrupted(), T0.AddMinutes(1), FakeTray.UpToDate("1.0"), out _).InterruptedFinished!);

    [Fact]
    public void The_user_asking_again_does_not_wait_for_the_scan()
    {
        var u = Interrupted();
        PolicyEngine.RequestInstall(u);
        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, T0.AddMinutes(1), Interval, false).Kind);
    }

    [Fact]
    public void A_clock_set_back_does_not_hold_the_update_until_it_has_caught_up() => Assert.False(Interrupted().IsHeldAsInterrupted(T0.AddHours(-2)));

    [Fact]
    public void Interruptions_in_a_row_end_in_a_failure_and_the_count_ends_with_an_outcome()
    {
        var u = Interrupted();
        for (var i = 2; i <= PolicyEngine.MaxInterruptions; i++)
        {
            Assert.True(PolicyEngine.HoldsForInterruption(u));
            PolicyEngine.MarkInstalling(u, T0, requestId: "r" + i);
            PolicyEngine.MarkInterrupted(u, "lost", T0);
        }
        Assert.False(PolicyEngine.HoldsForInterruption(u));

        PolicyEngine.MarkFailed(u, "gone 4 times", T0);
        Assert.Equal((UpdateState.Failed, 0, "gone 4 times"), (u.State, u.Interruptions, u.LastError));
        Assert.False(u.IsHeldAsInterrupted(T0));
    }

    [Fact]
    public void A_service_that_stopped_during_a_per_user_install_looks_before_it_repeats_it()
    {
        var user = Interrupted();
        PolicyEngine.MarkInstalling(user, T0, requestId: "r2");
        Assert.True(PolicyEngine.ReleaseInterrupted(user, T0));
        Assert.True(user.IsHeldAsInterrupted(T0));
        Assert.Equal("r2", user.UserInstallRequestId);

        // A machine-wide one ran in the service itself and is gone with it.
        var machine = new PendingUpdate { AppId = "app", Context = InstallContext.System, State = UpdateState.Installing };
        Assert.True(PolicyEngine.ReleaseInterrupted(machine, T0));
        Assert.Equal((UpdateState.Available, null), (machine.State, machine.InterruptedAtUtc));
    }

    [Theory]
    [InlineData(UpdateState.Available, false)]
    [InlineData(UpdateState.Installing, false)]
    [InlineData(UpdateState.Installing, true)]
    public void Loading_the_state_interrupts_what_was_being_installed_and_nothing_else(UpdateState saved, bool readOnly)
    {
        var dir = Directory.CreateTempSubdirectory("appmon-cut-").FullName;
        try
        {
            var settings = new AgentSettings { StateDirectory = dir };
            var store = new StateStore(NullLogger<StateStore>.Instance);
            var state = new ServiceState();
            var u = Interrupted();
            u.InterruptedAtUtc = null;
            u.State = saved;
            state.Updates[u.Key] = u;
            store.Save(settings, state);

            var loaded = Assert.Single(store.Load(settings, readOnly).Updates.Values);

            var interrupted = saved == UpdateState.Installing && !readOnly;
            Assert.Equal(UpdateState.Available, loaded.State);
            Assert.Equal((interrupted, interrupted ? 2 : 1), (loaded.InterruptedAtUtc is not null, loaded.Interruptions));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // ---------------------------------------------------------------- the coordinator

    [Fact]
    public async Task A_sign_out_during_the_install_is_no_failure_and_the_scan_after_the_return_finds_it_finished()
    {
        await using var service = new UserInstallHarness();
        var (tray, request) = await service.StartInstallAsync();
        Assert.False(string.IsNullOrEmpty(request.RequestId));

        await service.DisconnectAsync(tray);
        var held = service.Update!;
        Assert.Equal((UpdateState.Available, 0, 1), (held.State, held.FailureCount, held.Interruptions));
        Assert.Empty(service.History);

        var back = await service.ConnectAsync();
        Assert.True(service.Coordinator.ScanRequested); // although the last scan is only seconds old
        back.Scan = FakeTray.UpToDate("2.0");
        await service.ScanAsync();

        Assert.Equal(UpdateState.Installed, service.Update!.State);
        var entry = Assert.Single(service.History);
        Assert.Equal((true, "1.0", "2.0"), (entry.Succeeded, entry.FromVersion, entry.ToVersion));
        Assert.Single(service.Coordinator.DrainEvents(), e => e is { Kind: Cloud.ReportedEventKind.InstallSucceeded, FromVersion: "1.0", ToVersion: "2.0" });
    }

    [Fact]
    public async Task A_result_that_arrives_after_the_connection_was_lost_settles_its_own_install_once()
    {
        await using var service = new UserInstallHarness();
        var (tray, request) = await service.StartInstallAsync();
        await service.DisconnectAsync(tray);

        var back = await service.ConnectAsync();
        await back.AnswerAsync(request.RequestId, Installed);
        await UserInstallHarness.Until(() => service.Update!.State == UpdateState.Installed, "the late result");
        back.Scan = FakeTray.UpToDate("2.0");
        await service.ScanAsync();

        Assert.Equal((true, "2.0"), (Assert.Single(service.History).Succeeded, service.History[0].ToVersion));
    }

    [Fact]
    public async Task A_late_result_never_settles_a_newer_attempt()
    {
        await using var service = new UserInstallHarness();
        var (tray, first) = await service.StartInstallAsync();
        await service.DisconnectAsync(tray);

        var back = await service.ConnectAsync();
        await back.SendAsync(new InstallNowMessage { UpdateKey = service.Key });
        var second = await back.NextAsync<RunUserInstallMessage>();
        Assert.NotEqual(first.RequestId, second.RequestId);
        await back.AnswerAsync(first.RequestId, InstallResult.Fail("exit code 1"));
        await back.SettleAsync();
        Assert.Equal((UpdateState.Installing, 0), (service.Update!.State, service.Update.FailureCount));

        await back.AnswerAsync(second.RequestId, Installed);
        await UserInstallHarness.Until(() => service.Update!.State == UpdateState.Installed, "the second result");
        await UserInstallHarness.Until(() => !service.Coordinator.InstallTurnsPending, "the end of the turn");
        Assert.True(Assert.Single(service.History).Succeeded);
    }

    [Fact]
    public async Task An_agent_that_sends_no_request_id_still_answers_the_install_on_its_connection()
    {
        await using var service = new UserInstallHarness();
        var (tray, _) = await service.StartInstallAsync();
        await tray.AnswerAsync(null, Installed);
        await UserInstallHarness.Until(() => service.Update!.State == UpdateState.Installed, "the result");
    }

    [Fact]
    public async Task While_the_agent_still_runs_the_install_no_scan_settles_it()
    {
        await using var service = new UserInstallHarness();
        var (tray, request) = await service.StartInstallAsync();
        await service.DisconnectAsync(tray);

        var back = await service.ConnectAsync();
        await back.SendAsync(new UserInstallProgressMessage { UpdateKey = service.Key, StillRunningRequestId = request.RequestId });
        await back.SettleAsync();
        back.Scan = FakeTray.Missing; // read between the old version's removal and the new one's installation
        await service.ScanAsync();
        Assert.True(service.Update!.IsHeldAsInterrupted(DateTimeOffset.UtcNow));

        // Gone again without a result: now a scan has the say, from here on.
        var firstCut = service.Update.InterruptedAtUtc;
        await service.DisconnectAsync(back);
        await UserInstallHarness.Until(() => service.Update!.InterruptedAtUtc > firstCut, "the new interruption");
        var last = await service.ConnectAsync();
        last.Scan = FakeTray.UpToDate("2.0");
        await service.ScanAsync();
        Assert.Equal(UpdateState.Installed, service.Update!.State);
    }

    [Fact]
    public async Task An_interrupted_take_over_keeps_the_record_of_the_removed_application_and_installs_it_again()
    {
        await using var service = new UserInstallHarness();
        var (tray, _) = await service.StartInstallAsync();
        await tray.SendAsync(new UserInstallProgressMessage { UpdateKey = service.Key, RemovingInstall = true, ReinstallOwed = new OwedReinstall { WingetId = "Vendor.App" } });
        await UserInstallHarness.Until(() => service.Update!.ReinstallOwed is not null, "the record");
        await service.DisconnectAsync(tray);
        Assert.NotNull(service.Update!.ReinstallOwed);
        Assert.Equal(0, service.Update.FailureCount);

        var back = await service.ConnectAsync();
        back.Scan = FakeTray.Missing;
        await service.ScanAsync(); // and the policy after it
        var again = await back.NextAsync<RunUserInstallMessage>();
        Assert.NotNull(again.Update.ReinstallOwed);
        await back.AnswerAsync(again.RequestId, Installed);
        await UserInstallHarness.Until(() => service.Update!.State == UpdateState.Installed, "the installed application");
        Assert.Null(service.Update!.ReinstallOwed);
    }

    /// <summary>The agent removed the old version while nobody listened, and says so when it is back; then it is gone for good.</summary>
    [Fact]
    public async Task A_removal_during_the_lost_connection_is_recorded_when_the_agent_is_back()
    {
        await using var service = new UserInstallHarness();
        var (tray, request) = await service.StartInstallAsync();
        await service.DisconnectAsync(tray);
        Assert.Null(service.Update!.ReinstallOwed);

        var back = await service.ConnectAsync();
        await back.SendAsync(new UserInstallProgressMessage
        {
            UpdateKey = service.Key, StillRunningRequestId = request.RequestId, RemovingInstall = true, ReinstallOwed = new OwedReinstall { WingetId = "Vendor.App" },
        });
        await UserInstallHarness.Until(() => service.Update!.ReinstallOwed is not null, "the record");
        await service.DisconnectAsync(back);

        var last = await service.ConnectAsync();
        last.Scan = FakeTray.Missing;
        await service.ScanAsync();
        Assert.Equal("Vendor.App", service.Update?.ReinstallOwed?.WingetId);
    }

    [Fact]
    public async Task A_result_that_was_taken_is_not_taken_again()
    {
        await using var service = new UserInstallHarness();
        var (tray, request) = await service.StartInstallAsync();
        var offline = InstallResult.Fail("no network") with { NetworkUnavailable = true };
        await tray.AnswerAsync(request.RequestId, offline);
        await UserInstallHarness.Until(() => service.Update!.State == UpdateState.Available && !service.Coordinator.InstallTurnsPending, "the hold");

        await tray.AnswerAsync(request.RequestId, InstallResult.Fail("exit code 1"));
        await tray.SettleAsync();
        await tray.SettleAsync();
        Assert.Equal((UpdateState.Available, 0), (service.Update!.State, service.Update.FailureCount));
        Assert.Empty(service.History);
    }

    [Fact]
    public async Task An_install_that_loses_its_agent_every_time_is_reported_as_failed_in_the_end()
    {
        await using var service = new UserInstallHarness(u =>
        {
            u.Interruptions = PolicyEngine.MaxInterruptions;
            u.ReinstallOwed = new OwedReinstall { WingetId = "Vendor.App", SinceUtc = DateTimeOffset.UtcNow.AddMinutes(-5) };
        });
        var (tray, _) = await service.StartInstallAsync();
        await service.DisconnectAsync(tray);

        Assert.Equal((UpdateState.Failed, 1), (service.Update!.State, service.Update.FailureCount));
        Assert.Contains("4 times in a row", service.Update.LastError);
        Assert.NotNull(service.Update.ReinstallOwed);
        Assert.False(Assert.Single(service.History).Succeeded);
    }
}
