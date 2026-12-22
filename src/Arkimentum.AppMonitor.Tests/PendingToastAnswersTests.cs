using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Tray.Services;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// An answer on a toast while the service is away (restarting, or not yet connected after the click started the agent) is
/// kept for two minutes and carried out against the update as it then stands - and nothing is closed before that.
/// </summary>
public class PendingToastAnswersTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static PendingUpdate Update(string appId = "app", UpdateState state = UpdateState.Available, Action<PendingUpdate>? configure = null)
    {
        var u = new PendingUpdate
        {
            AppId = appId,
            DisplayName = appId,
            InstalledVersion = "1.0",
            AvailableVersion = "1.1",
            Source = UpdateSource.Winget,
            Context = InstallContext.System,
            State = state,
            FirstDetectedUtc = Now.AddHours(-2),
            LastSeenUtc = Now,
            DeferralOptionsMinutes = [60, 240],
            MaxDeferrals = 3,
        };
        configure?.Invoke(u);
        return u;
    }

    private static ToastAnswer Answer(PendingUpdate update, ToastAnswerKind kind, double secondsAgo = 5, int minutes = 0) =>
        new(update.Key, kind, minutes, Now.AddSeconds(-secondsAgo));

    [Theory]
    [InlineData(ToastAnswerKind.Install)]
    [InlineData(ToastAnswerKind.Defer)]
    [InlineData(ToastAnswerKind.CloseAndUpdate)]
    public void A_kept_answer_is_due_once_when_the_update_is_still_there(ToastAnswerKind kind)
    {
        var update = Update(state: UpdateState.WaitingForClose);
        var pending = new PendingToastAnswers();
        var answer = Answer(update, kind, minutes: 60);
        pending.Keep(answer);

        Assert.Equal([answer], pending.TakeDue([update], Now, out var moot));
        Assert.Empty(moot);
        Assert.Empty(pending.TakeDue([update], Now, out _));
        Assert.Empty(pending.TakeExpired(Now.AddHours(1)));
    }

    [Fact]
    public void The_latest_answer_for_an_update_wins()
    {
        var update = Update();
        var pending = new PendingToastAnswers();
        pending.Keep(Answer(update, ToastAnswerKind.Install, secondsAgo: 20));
        pending.Keep(Answer(update, ToastAnswerKind.Defer, secondsAgo: 10, minutes: 60));
        // The send of the first one fails only now; it must not replace what the user said after it.
        pending.Keep(Answer(update, ToastAnswerKind.Install, secondsAgo: 20));

        var due = Assert.Single(pending.TakeDue([update], Now, out _));
        Assert.Equal(ToastAnswerKind.Defer, due.Kind);
    }

    [Fact]
    public void Answers_for_different_updates_are_kept_side_by_side()
    {
        var a = Update("a");
        var b = Update("b");
        var pending = new PendingToastAnswers();
        pending.Keep(Answer(a, ToastAnswerKind.Install));
        pending.Keep(Answer(b, ToastAnswerKind.Install));

        Assert.Equal(2, pending.TakeDue([a, b], Now, out _).Count);
    }

    [Theory]
    [InlineData(ToastAnswerKind.Install)]
    [InlineData(ToastAnswerKind.Defer)]
    [InlineData(ToastAnswerKind.CloseAndUpdate)]
    public void An_answer_is_dropped_when_its_update_is_gone_or_under_way(ToastAnswerKind kind)
    {
        foreach (var updates in new PendingUpdate[][] { [], [Update(state: UpdateState.Installing)], [Update(state: UpdateState.Installed)] })
        {
            var pending = new PendingToastAnswers();
            pending.Keep(Answer(Update(), kind));
            Assert.Empty(pending.TakeDue(updates, Now, out var moot));
            Assert.Single(moot);
            Assert.Equal(0, pending.Count);
        }
    }

    [Fact]
    public void Install_now_still_counts_for_a_deferred_update_but_closing_its_applications_does_not()
    {
        var update = Update(state: UpdateState.Deferred, configure: u => u.DeferredUntilUtc = Now.AddHours(1));
        var pending = new PendingToastAnswers();

        pending.Keep(Answer(update, ToastAnswerKind.Install));
        Assert.Single(pending.TakeDue([update], Now, out _));

        pending.Keep(Answer(update, ToastAnswerKind.CloseAndUpdate));
        Assert.Empty(pending.TakeDue([update], Now, out _));

        pending.Keep(Answer(update, ToastAnswerKind.Defer, minutes: 60));
        Assert.Empty(pending.TakeDue([update], Now, out _));
    }

    [Fact]
    public void A_deferral_the_update_no_longer_allows_is_dropped()
    {
        var update = Update(configure: u => u.DeferralCount = 3);
        var pending = new PendingToastAnswers();
        pending.Keep(Answer(update, ToastAnswerKind.Defer, minutes: 60));
        Assert.Empty(pending.TakeDue([update], Now, out var moot));
        Assert.Single(moot);
    }

    [Fact]
    public void After_two_minutes_an_answer_is_reported_and_never_carried_out()
    {
        var update = Update();
        var pending = new PendingToastAnswers();
        pending.Keep(Answer(update, ToastAnswerKind.CloseAndUpdate, secondsAgo: 0));

        Assert.Empty(pending.TakeExpired(Now.AddSeconds(119)));
        Assert.Empty(pending.TakeDue([update], Now.AddMinutes(2), out var moot));
        Assert.Empty(moot);
        Assert.Single(pending.TakeExpired(Now.AddMinutes(2)));
        Assert.Equal(0, pending.Count);
    }

    [Fact]
    public void A_forgotten_answer_is_gone()
    {
        var update = Update();
        var pending = new PendingToastAnswers();
        pending.Keep(Answer(update, ToastAnswerKind.CloseAndUpdate));
        pending.Forget(update.Key);
        Assert.Empty(pending.TakeDue([update], Now, out _));
    }

    [Fact]
    public void Only_a_deferral_or_closing_the_applications_answers_the_close_prompt()
    {
        var update = Update();
        var pending = new PendingToastAnswers();
        Assert.False(pending.AnswersClosePrompt(update.Key));
        pending.Keep(Answer(update, ToastAnswerKind.Install, secondsAgo: 9));
        Assert.False(pending.AnswersClosePrompt(update.Key));
        pending.Keep(Answer(update, ToastAnswerKind.CloseAndUpdate, secondsAgo: 8));
        Assert.True(pending.AnswersClosePrompt(update.Key));
        pending.Keep(Answer(update, ToastAnswerKind.Defer, secondsAgo: 7));
        Assert.True(pending.AnswersClosePrompt(update.Key));
    }

    // ---------------------------------------------------------------- which choices wait for the service

    [Theory]
    [InlineData(CloseAppsPromptEnd.Button, CloseAppsChoice.CloseAndUpdate, true)]
    [InlineData(CloseAppsPromptEnd.Card, CloseAppsChoice.CloseAndUpdate, true)]
    [InlineData(CloseAppsPromptEnd.Button, CloseAppsChoice.Defer, true)]
    [InlineData(CloseAppsPromptEnd.Button, CloseAppsChoice.NotNow, false)]
    [InlineData(CloseAppsPromptEnd.Timeout, null, false)]
    [InlineData(CloseAppsPromptEnd.ToastClosed, null, false)]
    [InlineData(CloseAppsPromptEnd.NotShown, null, false)]
    public void Only_a_choice_that_needs_the_service_waits_for_it(CloseAppsPromptEnd end, CloseAppsChoice? clicked, bool waits)
    {
        Assert.Equal(waits, CloseAppsPrompt.WaitsForService(end, clicked, serviceReady: false));
        Assert.False(CloseAppsPrompt.WaitsForService(end, clicked, serviceReady: true));
    }
}
