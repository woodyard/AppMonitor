using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Providers;
using Arkimentum.AppMonitor.Service.Policy;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// An MSIX package provisioned for all users is listed by SYSTEM's winget and by that of every user who has it registered,
/// so the same update was queued twice (Oh My Posh on H-PARALLELSVM, 2026-12-27: installed as SYSTEM at 18:16:47Z, "already
/// up to date" for the user at 18:16:50Z). The machine-wide update now stands for both, as long as it can deliver.
/// </summary>
public class MsixPackageInBothContextsTests
{
    private const string Sid = "S-1-12-1-1-2-3-4";
    private const string OtherSid = "S-1-12-1-5-6-7-8";
    private const string Posh = "ohmyposh.cli_33.4.2.0_arm64__96v55e8n804z4";
    private const string PoshFamily = "ohmyposh.cli_96v55e8n804z4";
    private const string Claude = "Claude_19.9903.1.0_arm64__pzs8sxrjxfjjc";
    private static readonly DateTimeOffset T0 = new(2026, 12, 27, 18, 15, 45, TimeSpan.Zero);

    private static WingetRow Row(string name, string version, string id = "x") => new(name, id, version, "99.0", "winget");

    // ---------------------------------------------------------------- recognising the package

    [Fact]
    public void A_package_row_names_its_family_and_the_users_who_have_it()
    {
        var index = MsixBundleIndex.FromFullNames([Posh, Claude], registrations: [(Sid, Posh), (OtherSid, Claude)]);

        var posh = index.MatchPackage(Row("ohmyposh.cli", "33.4.2.0"));

        Assert.Equal(PoshFamily, posh?.Family);
        Assert.True(posh!.IsRegisteredFor(Sid, "33.4.2.0"));
        Assert.False(posh.IsRegisteredFor(OtherSid, "33.4.2.0"));
        Assert.False(posh.IsRegisteredFor(Sid, "33.4.1.0"));
        Assert.False(posh.IsRegisteredFor(Sid, null));
        Assert.Equal("Claude_pzs8sxrjxfjjc", index.MatchPackage(Row("Claude", "19.9903.1.0"))?.Family);
        Assert.Equal(PoshFamily, index.MatchPackage(Row("ohmypo…", "33.4.2.0"))?.Family);
    }

    [Theory]
    [InlineData("Claude", "18.0")] // a classic install of the same name, at a version of its own
    [InlineData("Oh My Posh", "33.4.2.0")]
    [InlineData("Git", "2.56.1")]
    public void Any_other_row_is_no_package(string name, string version) =>
        Assert.Null(MsixBundleIndex.FromFullNames([Posh, Claude]).MatchPackage(Row(name, version)));

    [Fact]
    public void Two_publishers_with_the_same_name_and_version_are_not_guessed_between() =>
        Assert.Null(MsixBundleIndex.FromFullNames([Claude, "Claude_19.9903.1.0_x64__aaaaaaaaaaaaa"]).MatchPackage(Row("Claude", "19.9903.1.0")));

    [Fact]
    public async Task The_enumeration_reads_registrations_and_packages_that_are_only_provisioned()
    {
        // The user has moved on to 33.5; the machine still provisions 33.4.2.
        const string newer = "ohmyposh.cli_33.5.0.0_arm64__96v55e8n804z4";
        var index = await MsixBundleIndex.LoadAsync(NullLogger.Instance, CancellationToken.None,
            runner: (_, _, _, _) => Task.FromResult(new ProcessRunResult(0, $"P {newer}\r\nU {Sid} {newer}\r\nU nonsense {newer}\r\n", string.Empty)),
            provisioned: () => [Posh]);

        var package = index.MatchPackage(Row("ohmyposh.cli", "33.4.2.0"));

        Assert.Equal(new MsixUserRegistration(Sid, "33.5.0.0"), Assert.Single(package!.Registrations));
        Assert.Equal("33.5.0.0", index.HighestPackageVersion(PoshFamily));
        Assert.DoesNotContain('"', MsixBundleIndex.Script);
    }

    // ---------------------------------------------------------------- the service's check

    private static readonly AppPolicy PoshPolicy = new()
    {
        AppId = "JanDeDobbeleer.OhMyPosh", DisplayName = "Oh My Posh", WingetId = "JanDeDobbeleer.OhMyPosh", DetectDisplayNameRegex = "^Oh My Posh",
    };

    private static readonly AppPolicy ClaudePolicy = new()
    {
        AppId = "Anthropic.Claude", DisplayName = "Claude", WingetId = "Anthropic.Claude", DetectDisplayNameRegex = "^Claude$",
    };

    private static Task<ProcessRunResult> Winget(string available) => Task.FromResult(new ProcessRunResult(0,
        "Name   Id               Version     Available  Source\r\n" +
        "-----------------------------------------------------\r\n" +
        $"Claude Anthropic.Claude 19.9903.1.0 {available,-10} winget\r\n", string.Empty));

    [Theory]
    [InlineData(true, "19.39161.7", 1)]
    [InlineData(true, "", 0)] // nothing to install: nothing to enumerate
    [InlineData(false, "19.39161.7", 0)] // a user's own check never does
    public async Task Only_a_machine_wide_offer_looks_the_package_up(bool system, string available, int loads)
    {
        var loaded = 0;
        var provider = new WingetProvider(NullLogger<WingetProvider>.Instance, new ProviderOptions())
        {
            LookupRunner = (_, _, _, _) => Winget(available),
            InstallRunner = (_, _, _, _) => Winget(available),
            MsixBundleIndexRunner = _ => { loaded++; return Task.FromResult(MsixBundleIndex.FromFullNames([Claude], registrations: [(Sid, Claude)])); },
        };
        var context = system ? ExecutionContextInfo.System : new ExecutionContextInfo { IsSystem = false, UserSid = Sid, SessionId = 1 };

        var result = await provider.CheckAsync(ClaudePolicy, null, context, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(available.Length > 0, result.UpdateAvailable);
        Assert.Equal(loads, loaded);
        Assert.Equal(loads == 1 ? "Claude_pzs8sxrjxfjjc" : null, result.MsixPackage?.Family);
    }

    // ---------------------------------------------------------------- one update, not two

    private static ScanOutcome Offer(string? sid = null, string installed = "33.4.2.0", string available = "33.6.1", bool msix = true) =>
        new(new UpdateCheckResult
        {
            AppId = PoshPolicy.AppId, Source = UpdateSource.Winget, IsInstalled = true, InstalledVersion = installed, AvailableVersion = available,
            UpdateAvailable = true, WingetId = PoshPolicy.WingetId,
            MsixPackage = sid is null && msix ? new MsixPackageCopy(PoshFamily, [new MsixUserRegistration(Sid, "33.4.2.0")]) : null,
        }, PoshPolicy, sid is null ? InstallContext.System : InstallContext.User, sid);

    private static Dictionary<string, PendingUpdate> NoState() => new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the coordinator does with a scan's outcomes.</summary>
    private static MergeSummary Scan(Dictionary<string, PendingUpdate> state, DateTimeOffset at, params ScanOutcome[] outcomes)
    {
        var covered = PolicyEngine.CoveredBySystemUpdate(state, outcomes, at);
        return PolicyEngine.Merge(state, outcomes.Except(covered).ToList(), outcomes.Select(o => o.Key).ToHashSet(StringComparer.OrdinalIgnoreCase), at);
    }

    private static PendingUpdate Tracked(string? sid, UpdateState state = UpdateState.Available, string available = "33.6.1") => new()
    {
        AppId = PoshPolicy.AppId, Context = sid is null ? InstallContext.System : InstallContext.User, UserSid = sid, State = state,
        InstalledVersion = "33.4.2.0", AvailableVersion = available, FirstDetectedUtc = T0.AddHours(-1), LastSeenUtc = T0.AddHours(-1),
    };

    private static Dictionary<string, PendingUpdate> State(params PendingUpdate[] updates)
    {
        var state = NoState();
        foreach (var u in updates) state[u.Key] = u;
        return state;
    }

    [Fact]
    public void The_same_package_is_tracked_once_machine_wide()
    {
        var state = NoState();

        var summary = Scan(state, T0, Offer(), Offer(Sid));

        Assert.Equal(1, summary.Added);
        Assert.Equal(InstallContext.System, Assert.Single(state.Values).Context);
    }

    [Fact]
    public void A_twin_queued_by_an_older_agent_goes()
    {
        var state = State(Tracked(null), Tracked(Sid, UpdateState.Scheduled));

        Scan(state, T0, Offer(), Offer(Sid));

        Assert.Equal(InstallContext.System, Assert.Single(state.Values).Context);
    }

    [Fact]
    public void Copies_that_are_not_proven_the_same_package_are_both_updated()
    {
        // No package on the machine side; another user's registration only; a user copy at a version that is not the registered one;
        // a user copy that is offered more than the machine-wide update brings.
        Assert.Empty(PolicyEngine.CoveredBySystemUpdate(NoState(), [Offer(msix: false), Offer(Sid)], T0));
        Assert.Empty(PolicyEngine.CoveredBySystemUpdate(NoState(), [Offer(), Offer(OtherSid)], T0));
        Assert.Empty(PolicyEngine.CoveredBySystemUpdate(NoState(), [Offer(), Offer(Sid, installed: "33.4.1")], T0));
        Assert.Empty(PolicyEngine.CoveredBySystemUpdate(NoState(), [Offer(), Offer(Sid, available: "33.7.0")], T0));
        Assert.Empty(PolicyEngine.CoveredBySystemUpdate(NoState(), [Offer(Sid)], T0));
    }

    [Fact]
    public void The_users_copy_is_offered_once_the_machine_wide_install_did_not_move_it()
    {
        var state = NoState();
        Scan(state, T0, Offer(), Offer(Sid));
        PolicyEngine.MarkInstalled(state.Values.Single(), InstallResult.Ok() with { InstalledVersion = "33.6.1.0" }, T0.AddMinutes(1));

        // A scan that began before the install finished read the old version: that proves nothing.
        Assert.Single(PolicyEngine.CoveredBySystemUpdate(state, [Offer(), Offer(Sid)], T0.AddSeconds(30)));

        // The next one finds the machine's package current and the user's still old.
        var current = Offer() with { Result = Offer().Result with { InstalledVersion = "33.6.1.0", AvailableVersion = null, UpdateAvailable = false, MsixPackage = null } };
        Scan(state, T0.AddHours(1), current, Offer(Sid));

        var users = Assert.Single(state.Values, u => u.Context == InstallContext.User);
        Assert.Equal((UpdateState.Available, 0), (users.State, users.FailureCount));
        // The same when SYSTEM's listing lags behind.
        Assert.Empty(PolicyEngine.CoveredBySystemUpdate(State(state.Values.First(u => u.Context == InstallContext.System)), [Offer(), Offer(Sid)], T0.AddHours(1)));
    }

    [Fact]
    public void A_machine_wide_update_that_cannot_deliver_covers_nothing()
    {
        var retried = Tracked(null);
        retried.FailureCount = 1;
        var refused = Tracked(null);
        refused.TechnologyMismatchVersion = "33.6.1";
        foreach (var u in new[] { Tracked(null, UpdateState.Failed), retried, refused })
            Assert.Empty(PolicyEngine.CoveredBySystemUpdate(State(u), [Offer(), Offer(Sid)], T0));

        // The failure belonged to the version before.
        Assert.Single(PolicyEngine.CoveredBySystemUpdate(State(Tracked(null, UpdateState.Failed, available: "33.5.0")), [Offer(), Offer(Sid)], T0));
    }

    [Fact]
    public void An_install_that_waits_for_a_restart_still_covers_the_user()
    {
        var staged = Tracked(null, UpdateState.Installed);
        staged.InstalledAtUtc = T0.AddMinutes(-30);
        staged.AppRestartPending = true;

        Assert.Single(PolicyEngine.CoveredBySystemUpdate(State(staged), [Offer(), Offer(Sid)], T0));
    }

    [Fact]
    public void What_the_user_asked_for_or_is_under_way_stays()
    {
        var asked = Tracked(Sid);
        asked.InstallRequested = true;
        foreach (var u in new[] { asked, Tracked(Sid, UpdateState.Installing), Tracked(Sid, UpdateState.WaitingForClose), Tracked(Sid, UpdateState.Installed) })
            Assert.Empty(PolicyEngine.CoveredBySystemUpdate(State(u), [Offer(), Offer(Sid)], T0));

        // Installed (or found up to date) at the version before: the next version is one update again.
        Assert.Single(PolicyEngine.CoveredBySystemUpdate(State(Tracked(Sid, UpdateState.Installed, available: "33.5.0")), [Offer(), Offer(Sid)], T0));
    }
}
