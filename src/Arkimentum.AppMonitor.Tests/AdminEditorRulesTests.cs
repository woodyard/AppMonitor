using Arkimentum.AppMonitor.Admin.Services;
using Arkimentum.AppMonitor.Admin.ViewModels;
using Arkimentum.AppMonitor.Configuration;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>The console's rules without a window: unknown settings survive, late answers are dropped, a sign-in ends.</summary>
public class AdminEditorRulesTests
{
    private const string Json = """
        { "description": "d",
          "global": { "ScanIntervalMinutes": 120, "FutureGlobal": "x" },
          "apps": { "git": { "FutureApp": 5, "Enabled": 1 } } }
        """;

    // ---------------------------------------------------------------- settings this build does not know

    [Fact]
    public void Unknown_settings_are_found_and_put_back_unchanged()
    {
        var document = SettingsDocument.FromJson(Json);
        var global = UnknownSettings.Of(document.Global, SettingsSchema.FindGlobal);
        var app = UnknownSettings.Of(document.Apps["git"], SettingsSchema.FindApp);
        Assert.Equal(["FutureGlobal"], global.Keys);
        Assert.Equal(["FutureApp"], app.Keys);

        // As the editor writes a document: what it has rows for, then what it does not know.
        var written = UnknownSettings.KnownPartOf(document);
        UnknownSettings.AddTo(written.Global, global);
        UnknownSettings.AddTo(written.Apps["git"], app);
        Assert.Equal(document.ToJson(), written.ToJson());
    }

    [Fact]
    public void Only_the_known_part_is_judged_here()
    {
        var known = UnknownSettings.KnownPartOf(SettingsDocument.FromJson(Json));
        Assert.Equal("d", known.Description);
        Assert.Equal(["ScanIntervalMinutes"], known.Global.Keys);
        Assert.Equal(["Enabled"], known.Apps["git"].Keys);
    }

    // ---------------------------------------------------------------- overlapping requests

    [Fact]
    public void Only_the_newest_request_may_show_its_answer()
    {
        var requests = new LatestRequest();
        var first = requests.Begin();
        Assert.True(requests.IsCurrent(first));
        var second = requests.Begin();
        Assert.False(requests.IsCurrent(first));
        Assert.True(requests.IsCurrent(second));
    }

    // ---------------------------------------------------------------- the browser sign-in

    [Fact]
    public async Task A_sign_in_that_answers_returns_its_answer()
    {
        Assert.Equal(3, await SignInTimeLimit.RunAsync(_ => Task.FromResult(3), TimeSpan.FromMinutes(1), "late", CancellationToken.None));
    }

    [Fact]
    public async Task A_sign_in_nobody_finishes_ends_with_the_time_limit_even_when_it_ignores_the_token()
    {
        var never = new TaskCompletionSource<int>();
        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            SignInTimeLimit.RunAsync(_ => never.Task, TimeSpan.FromMilliseconds(50), "late", CancellationToken.None));
        Assert.Equal("late", error.Message);
    }

    [Fact]
    public async Task A_cancelled_sign_in_is_cancelled_not_late_whatever_it_throws()
    {
        using var cancel = new CancellationTokenSource();
        var running = SignInTimeLimit.RunAsync<int>(async ct =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { throw new InvalidOperationException("its own exception"); }
            return 0;
        }, TimeSpan.FromMinutes(1), "late", cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task A_sign_in_that_fails_by_itself_keeps_its_own_error()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => SignInTimeLimit.RunAsync<int>(
            _ => Task.FromException<int>(new InvalidOperationException("no")), TimeSpan.FromMinutes(1), "late", CancellationToken.None));
    }
}
