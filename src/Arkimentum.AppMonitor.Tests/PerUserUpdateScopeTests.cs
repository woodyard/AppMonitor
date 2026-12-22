using System.Diagnostics;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Inventory;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Prerequisites;
using Arkimentum.AppMonitor.Service;
using Arkimentum.AppMonitor.Service.Policy;
using Arkimentum.AppMonitor.Service.State;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// A per-user update belongs to its user's session: while that user has no tray agent it waits, tracked and untouched, and
/// never looks at (or closes) another user's processes.
/// </summary>
public sealed class PerUserUpdateScopeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static PendingUpdate Update(InstallContext context) => new()
    {
        AppId = "app", Context = context, UserSid = context == InstallContext.User ? "S-1-5-21-1" : null,
        Source = UpdateSource.Winget, InstalledVersion = "1.0", AvailableVersion = "2.0", FirstDetectedUtc = Now.AddDays(-9),
    };

    [Fact]
    public void A_machine_wide_update_looks_in_every_session_and_a_per_user_one_only_in_its_users()
    {
        Assert.True(PolicyEngine.TryGetProcessScope(Update(InstallContext.System), null, out var session));
        Assert.Null(session);
        Assert.True(PolicyEngine.TryGetProcessScope(Update(InstallContext.System), 3, out session));
        Assert.Null(session);
        Assert.True(PolicyEngine.TryGetProcessScope(Update(InstallContext.User), 3, out session));
        Assert.Equal(3, session);
    }

    [Fact]
    public void A_per_user_update_without_an_agent_has_no_scope_instead_of_every_session() =>
        Assert.False(PolicyEngine.TryGetProcessScope(Update(InstallContext.User), null, out _));

    [Fact]
    public void A_forced_close_time_that_passed_while_the_user_was_away_is_forgotten_and_a_running_one_kept()
    {
        var u = Update(InstallContext.User);
        Assert.False(PolicyEngine.ClearForceCloseWhileAway(u, Now));

        u.ForceCloseAtUtc = Now.AddMinutes(3);
        Assert.False(PolicyEngine.ClearForceCloseWhileAway(u, Now));
        Assert.NotNull(u.ForceCloseAtUtc);

        Assert.True(PolicyEngine.ClearForceCloseWhileAway(u, Now.AddMinutes(3)));
        Assert.Null(u.ForceCloseAtUtc);

        var machine = Update(InstallContext.System);
        machine.ForceCloseAtUtc = Now;
        Assert.False(PolicyEngine.ClearForceCloseWhileAway(machine, Now.AddHours(1)));
    }

    [Fact]
    public void The_returning_user_is_asked_again_with_a_new_grace_period()
    {
        var u = Update(InstallContext.User);
        u.State = UpdateState.WaitingForClose;
        u.Mandatory = u.ForceCloseAtDeadline = true;
        u.DeadlineUtc = Now.AddDays(-2);
        u.CloseGracePeriodMinutes = 15;
        u.ForceCloseAtUtc = Now.AddHours(-1);
        u.LastNotifiedUtc = Now.AddMinutes(-1);
        Assert.Equal(PolicyActionKind.ForceClose, PolicyEngine.Decide(u, Now, TimeSpan.FromHours(4), true).Kind);

        PolicyEngine.ClearForceCloseWhileAway(u, Now);

        Assert.Equal(PolicyActionKind.PromptClose, PolicyEngine.Decide(u, Now, TimeSpan.FromHours(4), true).Kind);
        PolicyEngine.MarkWaitingForClose(u, ["app"], Now, scheduleForcedClose: true);
        Assert.Equal(Now.AddMinutes(15), u.ForceCloseAtUtc);
    }

    [Theory]
    [InlineData(UpdateState.Installing, UpdateState.Scheduled)]
    [InlineData(UpdateState.Scheduled, UpdateState.Scheduled)]
    [InlineData(UpdateState.Available, UpdateState.Available)]
    [InlineData(UpdateState.WaitingForClose, UpdateState.WaitingForClose)]
    public void A_turn_without_the_users_agent_keeps_the_update_queued_and_ends_the_countdown(UpdateState before, UpdateState after)
    {
        var u = Update(InstallContext.User);
        u.State = before;
        u.InstallRequested = true;
        u.ForceCloseAtUtc = Now;
        u.InstallStartedUtc = Now;
        u.WaitingForInstallerSinceUtc = Now;

        PolicyEngine.MarkUserAway(u);

        Assert.Equal(after, u.State);
        Assert.True(u.InstallRequested);
        Assert.Null(u.ForceCloseAtUtc);
        Assert.Null(u.InstallStartedUtc);
        Assert.Null(u.WaitingForInstallerSinceUtc);
        Assert.Equal(0, u.FailureCount);
    }

    [Fact]
    public async Task The_policy_tick_leaves_a_signed_out_users_overdue_update_alone()
    {
        var dir = Directory.CreateTempSubdirectory("appmon-tick-").FullName;
        try
        {
            var settings = new AgentSettings { StateDirectory = dir, Apps = [new AppPolicy { AppId = "app", WingetId = "Vendor.App", Context = InstallContext.User }] };
            var store = new StateStore(NullLogger<StateStore>.Instance);
            var u = Update(InstallContext.User);
            u.State = UpdateState.Scheduled;
            u.Mandatory = u.ForceCloseAtDeadline = u.InstallRequested = true;
            u.DeadlineUtc = DateTimeOffset.UtcNow.AddDays(-1);
            // Something that certainly runs in this session: it must not be counted as blocking the absent user's update.
            u.ProcessNames = [Process.GetCurrentProcess().ProcessName];
            var state = new ServiceState();
            state.Updates[u.Key] = u;
            store.Save(settings, state);

            var reader = new RegistryConfigurationReader(NullLogger<RegistryConfigurationReader>.Instance, catalog: null, Microsoft.Win32.Registry.CurrentUser);
            var provider = new SettingsProvider(reader, NullLogger<SettingsProvider>.Instance) { Overrides = _ => settings };
            var pipe = new PipeServer(NullLogger<PipeServer>.Instance, "appmon-test-" + Guid.NewGuid().ToString("N"));
            await using var coordinator = new UpdateCoordinator(NullLogger<UpdateCoordinator>.Instance, NullLoggerFactory.Instance, provider, store, pipe,
                new InstalledAppScanner(NullLogger<InstalledAppScanner>.Instance), new TrayLauncher(NullLogger<TrayLauncher>.Instance, pipe),
                new PrerequisiteManager(NullLogger<PrerequisiteManager>.Instance)) { WindowsInstallerBusy = () => false };
            coordinator.LoadStateForCli();
            coordinator.AgentUpdateCheckSettled();
            var before = File.ReadAllText(StateStore.PathFor(settings));

            await coordinator.EvaluatePoliciesAsync(CancellationToken.None);
            await Task.Delay(300, CancellationToken.None);

            var after = Assert.Single(coordinator.TrackedUpdates());
            Assert.Equal(UpdateState.Scheduled, after.State);
            Assert.Empty(after.BlockingProcesses);
            Assert.Null(after.ForceCloseAtUtc);
            Assert.Equal(before, File.ReadAllText(StateStore.PathFor(settings)));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
