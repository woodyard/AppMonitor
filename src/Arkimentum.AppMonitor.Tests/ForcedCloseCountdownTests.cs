using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Service.Policy;
using Arkimentum.AppMonitor.Service.State;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using FakeTray = Arkimentum.AppMonitor.Tests.UserInstallHarness.FakeTray;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// The time a user is promised before an application is closed is time the device was awake: a countdown that ran out while
/// it slept, or while the service was gone, closes nothing and is announced again in full.
/// </summary>
public sealed class ForcedCloseCountdownTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static PendingUpdate Overdue(Action<PendingUpdate>? configure = null)
    {
        var u = new PendingUpdate
        {
            AppId = "app", Context = InstallContext.System, InstalledVersion = "1.0", AvailableVersion = "2.0", FirstDetectedUtc = T0.AddDays(-5),
            Mandatory = true, DeadlineUtc = T0.AddDays(-1), ForceCloseAtDeadline = true, CloseGracePeriodMinutes = 15,
        };
        configure?.Invoke(u);
        return u;
    }

    // ---------------------------------------------------------------- the rules

    [Fact]
    public void The_service_is_awake_from_its_start_until_a_gap_between_two_beats()
    {
        var heartbeat = new ServiceHeartbeat(T0);
        for (var s = 5; s <= 300; s += 5) Assert.Equal(T0, heartbeat.Beat(T0.AddSeconds(s)));
        // A timer that comes late on a busy device is no sleep.
        Assert.Equal(T0, heartbeat.Beat(T0.AddSeconds(300) + ServiceHeartbeat.MaxGap));

        var resumed = T0.AddHours(8);
        Assert.Equal(resumed, heartbeat.Beat(resumed));
        Assert.Equal(resumed, heartbeat.Beat(resumed.AddSeconds(5)));
        // Set back: what is announced now lies after the wake-up all the same.
        Assert.Equal(T0, heartbeat.Beat(T0));
        Assert.Equal(T0, heartbeat.Beat(T0.AddSeconds(5)));
    }

    [Fact]
    public void Only_a_countdown_the_service_was_awake_for_is_kept()
    {
        var u = Overdue();
        PolicyEngine.MarkWaitingForClose(u, ["app"], T0, scheduleForcedClose: true);
        Assert.Equal((T0, T0.AddMinutes(15)), (u.ForceCloseSinceUtc, u.ForceCloseAtUtc));

        Assert.False(PolicyEngine.ClearLostCountdown(u, T0.AddHours(-1)));
        Assert.False(PolicyEngine.ClearLostCountdown(u, T0));
        Assert.NotNull(u.ForceCloseAtUtc);
        Assert.True(PolicyEngine.ClearLostCountdown(u, T0.AddMinutes(1)));
        Assert.Null(u.ForceCloseAtUtc);

        // The next prompt does not wait for the notification interval, and promises the whole time again.
        u.LastNotifiedUtc = T0;
        Assert.Equal(PolicyActionKind.PromptClose, PolicyEngine.Decide(u, T0.AddMinutes(20), TimeSpan.FromHours(4), true).Kind);
        PolicyEngine.MarkWaitingForClose(u, ["app"], T0.AddMinutes(20), scheduleForcedClose: true);
        Assert.Equal(T0.AddMinutes(35), u.ForceCloseAtUtc);
    }

    [Fact]
    public void A_countdown_of_an_older_agent_has_no_beginning_and_is_announced_again() =>
        Assert.True(PolicyEngine.ClearLostCountdown(Overdue(x => x.ForceCloseAtUtc = T0.AddMinutes(-1)), T0.AddDays(-30)));

    [Theory]
    [InlineData(UpdateState.Installing)]
    [InlineData(UpdateState.WaitingForClose)]
    [InlineData(UpdateState.Scheduled)]
    public void A_restarted_service_never_closes_for_a_countdown_from_before(UpdateState state)
    {
        var dir = Directory.CreateTempSubdirectory("appmon-count-").FullName;
        try
        {
            var settings = new AgentSettings { StateDirectory = dir };
            var store = new StateStore(NullLogger<StateStore>.Instance);
            var saved = new ServiceState();
            var u = Overdue(x => { x.State = state; x.InstallRequested = true; x.ForceCloseSinceUtc = T0; x.ForceCloseAtUtc = T0.AddMinutes(15); });
            saved.Updates[u.Key] = u;
            store.Save(settings, saved);

            var loaded = Assert.Single(store.Load(settings).Updates.Values);

            Assert.Null(loaded.ForceCloseAtUtc);
            Assert.True(loaded.InstallRequested);
            Assert.False(PolicyEngine.MayServiceForceClose(loaded, T0.AddHours(1), []));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // ---------------------------------------------------------------- the coordinator, with a real application

    private static UserInstallHarness Enforced(string name) => new(u =>
    {
        u.State = UpdateState.Available;
        u.InstallRequested = false;
        u.ProcessNames = [name];
        u.Mandatory = u.ForceCloseAtDeadline = true;
        u.DeadlineUtc = DateTimeOffset.UtcNow.AddDays(-1);
        u.CloseGracePeriodMinutes = 1;
    });

    /// <summary>The time passes while the service ticks, or all at once.</summary>
    private static async Task PassAsync(UserInstallHarness service, TimeSpan time, bool awake)
    {
        if (!awake) { service.Ahead += time; return; }
        for (var passed = TimeSpan.Zero; passed < time; passed += TimeSpan.FromSeconds(10))
        {
            await service.TickAsync();
            service.Ahead += TimeSpan.FromSeconds(10);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_application_is_closed_after_a_grace_period_the_device_was_awake_for_and_only_then(bool awake)
    {
        if (ThrowAwayProcess.Session == 0) return; // never looked at for blocking processes
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        using var app = ThrowAwayProcess.Start(folder.Path, name);
        await using var service = Enforced(name);
        var tray = await service.ConnectAsync();

        await service.TickAsync();
        var first = (await tray.NextAsync<PromptCloseMessage>()).Update.ForceCloseAtUtc!.Value;
        await PassAsync(service, TimeSpan.FromSeconds(70), awake);
        await service.TickAsync();

        if (awake)
        {
            await tray.NextAsync<RunUserInstallMessage>();
            Assert.False(app.IsRunning);
            return;
        }
        var again = (await tray.NextAsync<PromptCloseMessage>()).Update.ForceCloseAtUtc!.Value;
        Assert.True(again >= first.AddSeconds(70), $"{again:O} is not a whole grace period after {first:O}");
        Assert.True(app.IsRunning);
        Assert.False(service.Coordinator.InstallTurnsPending);
    }

    /// <summary>The time left when the lid went down is not what is left when it goes up again: the user is told so at once.</summary>
    [Fact]
    public async Task A_sleep_shorter_than_the_countdown_starts_it_again_with_the_next_tick()
    {
        if (ThrowAwayProcess.Session == 0) return;
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        using var app = ThrowAwayProcess.Start(folder.Path, name);
        await using var service = Enforced(name);
        var tray = await service.ConnectAsync();
        await service.TickAsync();
        var first = (await tray.NextAsync<PromptCloseMessage>()).Update.ForceCloseAtUtc!.Value;

        await PassAsync(service, TimeSpan.FromSeconds(40), awake: false);
        await service.TickAsync();

        Assert.True(service.Update!.ForceCloseAtUtc >= first.AddSeconds(40));
        Assert.True((await tray.NextAsync<PromptCloseMessage>()).Update.ForceCloseAtUtc >= first.AddSeconds(40));
    }

    /// <summary>
    /// Too late to spare the application: it is being closed when a scan drops the update or finds a newer version. The turn
    /// ends cleanly, or goes on with the version there is, instead of asking the user to close the application once more.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_scan_that_changes_the_update_during_the_close_does_not_break_the_turn(bool removed)
    {
        if (ThrowAwayProcess.Session == 0) return;
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        using var app = ThrowAwayProcess.Start(folder.Path, name);
        await using var service = Enforced(name);
        var tray = await service.ConnectAsync();
        tray.Scan = removed ? FakeTray.Missing : FakeTray.Offers("1.0", "2.1");
        tray.WhileClosing = () => service.ScanAsync();

        await service.TickAsync();
        await PassAsync(service, TimeSpan.FromSeconds(70), awake: true);
        await service.TickAsync();

        if (!removed)
        {
            var request = await tray.NextAsync<RunUserInstallMessage>();
            Assert.Equal("2.1", request.Update.AvailableVersion);
            await tray.AnswerAsync(request.RequestId, InstallResult.Ok() with { InstalledVersion = "2.1" });
        }
        await UserInstallHarness.Until(() => !service.Coordinator.InstallTurnsPending, "the end of the turn");
        Assert.Contains(tray.Received, m => m is CloseProcessesMessage);
        Assert.Empty(service.Errors);
        if (removed)
        {
            Assert.Null(service.Update);
            Assert.DoesNotContain(tray.Received, m => m is RunUserInstallMessage);
        }
        else
        {
            var entry = Assert.Single(service.History);
            Assert.Equal((true, "2.1"), (entry.Succeeded, entry.ToVersion));
        }
    }

    [Fact]
    public async Task An_install_turn_the_device_slept_through_asks_again_instead_of_closing()
    {
        if (ThrowAwayProcess.Session == 0) return;
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        using var app = ThrowAwayProcess.Start(folder.Path, name);
        await using var service = Enforced(name);
        var tray = await service.ConnectAsync();
        // The countdown runs out with the device awake, so the turn is allowed to close; then, while it looks whether Windows
        // Installer is free, the lid goes down for the night.
        var slept = 0;
        service.Coordinator.WindowsInstallerBusy = () =>
        {
            if (Interlocked.Exchange(ref slept, 1) == 0) service.Ahead += TimeSpan.FromHours(8);
            return false;
        };

        await service.TickAsync();
        await tray.NextAsync<PromptCloseMessage>();
        await PassAsync(service, TimeSpan.FromSeconds(70), awake: true);
        await service.TickAsync();
        var again = (await tray.NextAsync<PromptCloseMessage>()).Update;
        await UserInstallHarness.Until(() => !service.Coordinator.InstallTurnsPending, "the end of the turn");

        Assert.Equal(1, slept);
        Assert.True(app.IsRunning);
        Assert.True(again.ForceCloseAtUtc > DateTimeOffset.UtcNow.AddHours(8));
        Assert.Equal(UpdateState.WaitingForClose, service.Update!.State);
        Assert.DoesNotContain(tray.Received, m => m is CloseProcessesMessage);
    }
}
