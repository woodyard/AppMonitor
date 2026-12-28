using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Tray.Services;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>What the tray agent does with its installs when the service goes away and comes back.</summary>
public sealed class UserInstallRunsTests
{
    private readonly UserInstallRuns _installs = new();

    private static RunUserInstallMessage Request(string? id, string version = "2.0") =>
        new() { RequestId = id, Update = new PendingUpdate { AppId = "app", Context = InstallContext.User, UserSid = "S-1", AvailableVersion = version } };

    [Fact]
    public void The_same_install_asked_for_again_is_not_run_twice_and_answers_both_requests()
    {
        var run = _installs.Begin(Request("a"));
        Assert.NotNull(run);
        Assert.Null(_installs.Begin(Request("b")));
        Assert.Equal(["a", "b"], _installs.End(run, InstallResult.Ok()).Select(m => m.RequestId));
        Assert.NotNull(_installs.Begin(Request("c"))); // the first is over
    }

    [Fact]
    public void Another_version_is_an_install_of_its_own()
    {
        Assert.NotNull(_installs.Begin(Request("a")));
        Assert.NotNull(_installs.Begin(Request("b", "2.1")));
    }

    [Fact]
    public void A_result_is_kept_for_a_service_that_can_place_it_and_only_for_that()
    {
        var known = Assert.Single(_installs.End(_installs.Begin(Request("a"))!, InstallResult.Ok()));
        var unknown = Assert.Single(_installs.End(_installs.Begin(Request(null))!, InstallResult.Ok()));

        Assert.True(_installs.Keep(known));
        Assert.False(_installs.Keep(unknown));
        Assert.Same(known, Assert.Single(_installs.TakeUnsent()));
        Assert.Empty(_installs.TakeUnsent());
    }

    [Fact]
    public void An_install_cut_off_by_the_agents_own_end_has_no_result() => Assert.Empty(_installs.End(_installs.Begin(Request("a"))!, null));

    [Fact]
    public void What_still_runs_is_told_with_the_removal_a_take_over_announced()
    {
        var run = _installs.Begin(Request("a"))!;
        _installs.Begin(Request(null, "2.1"));
        _installs.Removing(run, new OwedReinstall { WingetId = "Vendor.App" });

        var told = Assert.Single(_installs.StillRunning());
        Assert.Equal(("a", true, "Vendor.App"), (told.StillRunningRequestId, told.RemovingInstall, told.ReinstallOwed?.WingetId));
    }

    [Fact]
    public void A_hand_over_the_connection_cut_off_is_no_failure_and_not_waited_for()
    {
        var run = _installs.Begin(Request("a"))!;
        _installs.HandingOver(run, true);
        _installs.Disconnected();
        _installs.HandingOver(run, false);

        Assert.Empty(_installs.StillRunning());
        Assert.NotNull(_installs.Begin(Request("b"))); // a new request does not wait for one that will not answer
        Assert.Empty(_installs.End(run, InstallResult.Fail("no answer")));
    }

    [Fact]
    public void A_connection_lost_during_the_agents_own_install_changes_nothing()
    {
        var run = _installs.Begin(Request("a"))!;
        _installs.Disconnected();
        Assert.Single(_installs.StillRunning());
        Assert.False(Assert.Single(_installs.End(run, InstallResult.Fail("exit code 1"))).Result.Success);
    }

    [Fact]
    public void The_request_id_travels_and_an_older_peer_does_without()
    {
        var sent = Assert.IsType<UserInstallResultMessage>(IpcJson.Deserialize(IpcJson.Serialize(new UserInstallResultMessage { UpdateKey = "k", Result = InstallResult.Ok(), RequestId = "a" })));
        Assert.Equal("a", sent.RequestId);
        var request = IpcJson.Serialize(Request("a")).Replace("requestId", "somethingNew", StringComparison.OrdinalIgnoreCase);
        Assert.Null(Assert.IsType<RunUserInstallMessage>(IpcJson.Deserialize(request)).RequestId);
    }
}
