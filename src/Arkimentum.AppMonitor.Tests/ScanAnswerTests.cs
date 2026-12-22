using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Service;
using Arkimentum.AppMonitor.Service.Policy;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// What a scan counts as an answer: only what a tray agent said about an application it was asked about, plus the contexts
/// the scan itself rules out.
/// </summary>
public sealed class ScanAnswerTests
{
    private const string Anna = "S-1-5-21-1";
    private const string Bo = "S-1-5-21-2";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static AppPolicy App(string id, InstallContext context = InstallContext.Auto) => new() { AppId = id, DisplayName = id, Context = context };

    private static PendingUpdate Tracked(string id, string? sid) => new()
    {
        AppId = id, Context = sid is null ? InstallContext.System : InstallContext.User, UserSid = sid, InstalledVersion = "1.0", AvailableVersion = "2.0",
        FirstDetectedUtc = Now.AddDays(-1), DeferralCount = 2,
    };

    private static Dictionary<string, PendingUpdate> State(params PendingUpdate[] updates) => updates.ToDictionary(u => u.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>The merge of one user's answer, the way the scan builds it.</summary>
    private static MergeSummary MergeAnswer(Dictionary<string, PendingUpdate> state, IReadOnlyList<AppPolicy> asked, IReadOnlyList<UpdateCheckResult?>? results)
    {
        var answered = PolicyEngine.AnsweredApps(asked, results);
        return PolicyEngine.Merge(state, [.. answered.Select(a => new ScanOutcome(a.Result, a.App, InstallContext.User, Anna))],
            answered.Select(a => PendingUpdate.MakeKey(a.App.AppId, InstallContext.User, Anna)).ToHashSet(StringComparer.OrdinalIgnoreCase), Now);
    }

    [Fact]
    public void An_answer_without_results_leaves_everything_tracked()
    {
        foreach (var results in new List<UpdateCheckResult?>?[] { null, [], [null] })
        {
            var state = State(Tracked("a", Anna), Tracked("b", Anna));
            Assert.Equal(0, MergeAnswer(state, [App("a"), App("b")], results).Removed);
            Assert.Equal(2, state.Count);
            Assert.All(state.Values, u => Assert.Equal(2, u.DeferralCount));
        }
    }

    [Fact]
    public void Only_the_applications_answered_for_change()
    {
        var state = State(Tracked("gone", Anna), Tracked("failed", Anna), Tracked("missing", Anna), Tracked("gone", Bo));

        var summary = MergeAnswer(state, [App("gone"), App("failed"), App("missing")],
        [
            new UpdateCheckResult { AppId = "GONE", Source = UpdateSource.Winget, IsInstalled = false },
            new UpdateCheckResult { AppId = "failed", Source = UpdateSource.Winget, Error = "winget timed out" },
            new UpdateCheckResult { AppId = "not asked for", Source = UpdateSource.Winget, IsInstalled = true, UpdateAvailable = true, AvailableVersion = "9" },
        ]);

        Assert.Equal(1, summary.Removed);
        Assert.Equal(0, summary.Added);
        Assert.Equal(["failed|User|" + Anna, "gone|User|" + Bo, "missing|User|" + Anna], state.Keys.Order());
    }

    [Fact]
    public void Of_two_results_for_one_application_the_first_counts() =>
        Assert.Equal("2.0", Assert.Single(PolicyEngine.AnsweredApps([App("a")],
            [new UpdateCheckResult { AppId = "a", Source = UpdateSource.Winget, AvailableVersion = "2.0" }, new UpdateCheckResult { AppId = "a", Source = UpdateSource.Winget, AvailableVersion = "3.0" }])).Result.AvailableVersion);

    private static IReadOnlyList<string> RuledOut(AppPolicy app, bool machine, string[] users, string[] connected) =>
        PolicyEngine.RuledOutKeys([Tracked("app", null), Tracked("app", Anna), Tracked("app", Bo), Tracked("other", null), Tracked("other", Anna)], app, machine, users, connected);

    [Fact]
    public void A_context_the_policy_no_longer_names_is_ruled_out_for_everyone()
    {
        Assert.Equal(["app|User|" + Anna, "app|User|" + Bo], RuledOut(App("APP", InstallContext.System), false, [], []));
        Assert.Equal(["app|System|-"], RuledOut(App("app", InstallContext.User), false, [], [Anna]));
    }

    [Fact]
    public void On_auto_the_context_the_inventory_does_not_show_is_ruled_out_for_connected_users_only()
    {
        Assert.Equal(["app|User|" + Anna], RuledOut(App("app"), true, [], [Anna]));
        Assert.Equal(["app|System|-"], RuledOut(App("app"), false, [Anna], [Anna]));
        Assert.Equal(["app|System|-", "app|User|" + Bo], RuledOut(App("app"), false, [Anna], [Anna, Bo]));
        Assert.Empty(RuledOut(App("app"), true, [Anna, Bo], [Anna, Bo]));
    }

    [Fact]
    public void On_auto_an_application_the_inventory_shows_nowhere_rules_nothing_out() =>
        Assert.Empty(RuledOut(App("app"), false, [], [Anna, Bo]));

    [Fact]
    public void A_per_user_copy_replaced_by_a_machine_wide_one_goes_with_the_next_scan()
    {
        var staged = Tracked("app", Anna);
        staged.State = UpdateState.Installed;
        staged.InstalledAtUtc = Now.AddHours(-1);
        staged.AppRestartPending = true;
        var state = State(staged, Tracked("app", null));
        var keys = PolicyEngine.RuledOutKeys(state.Values, App("app"), true, [], [Anna]).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var summary = PolicyEngine.Merge(state, [], keys, Now);

        Assert.Equal(["app|System|-"], state.Keys);
        Assert.Equal(1, summary.Removed);
        Assert.Equal(["app|User|" + Anna], summary.AppRestartsEnded);
    }

    [Fact]
    public void The_application_fingerprint_changes_with_what_a_scan_would_look_for_and_with_nothing_else()
    {
        AgentSettings With(params AppPolicy[] apps) => new() { Apps = [.. apps] };
        var before = UpdateCoordinator.AppFingerprint(With(App("a"), App("b")));

        Assert.Equal(before, UpdateCoordinator.AppFingerprint(With(App("b"), App("a") with { MaxDeferrals = 9 }, App("c") with { Enabled = false })));
        Assert.NotEqual(before, UpdateCoordinator.AppFingerprint(With(App("a"), App("b"), App("c"))));
        Assert.NotEqual(before, UpdateCoordinator.AppFingerprint(With(App("a"), App("b", InstallContext.User))));
        Assert.NotEqual(before, UpdateCoordinator.AppFingerprint(With(App("a"), App("b") with { WingetId = "Vendor.B" })));
    }
}
