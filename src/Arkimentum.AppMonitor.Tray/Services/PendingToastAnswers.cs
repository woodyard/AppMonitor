using System.Linq;
using Arkimentum.AppMonitor.Models;

namespace Arkimentum.AppMonitor.Tray.Services;

/// <summary>What a toast answer asks for.</summary>
public enum ToastAnswerKind
{
    /// <summary>"Install now".</summary>
    Install,
    /// <summary>A deferral by <see cref="ToastAnswer.Minutes"/>.</summary>
    Defer,
    /// <summary>"Close apps and update": nothing has been closed yet.</summary>
    CloseAndUpdate,
}

/// <summary>One answer to a toast. <paramref name="Minutes"/> is 0 when the toast carried no length for the deferral.</summary>
public sealed record ToastAnswer(string Key, ToastAnswerKind Kind, int Minutes, DateTimeOffset GivenUtc);

/// <summary>
/// Toast answers given while the service could not be reached (it was restarting, or the click itself had just started the
/// agent). They are kept for <see cref="Lifetime"/> at most, one per update, and acted on once the service has said how
/// its updates stand now. Kept free of WPF and of the pipe so the rules are testable; <see cref="ToastAnswerService"/>
/// does the sending. Used on the UI thread only.
/// </summary>
public sealed class PendingToastAnswers
{
    /// <summary>
    /// How long an answer stays good. Long enough for a service restart and the pipe client's longest pause between two
    /// attempts (a minute); short enough that nobody's applications close for a click they have forgotten about.
    /// </summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private readonly Dictionary<string, ToastAnswer> _answers = new(StringComparer.Ordinal);

    public int Count => _answers.Count;

    /// <summary>Keeps an answer; the latest one given for an update is the one that counts.</summary>
    public void Keep(ToastAnswer answer)
    {
        if (_answers.TryGetValue(answer.Key, out var other) && other.GivenUtc > answer.GivenUtc) return;
        _answers[answer.Key] = answer;
    }

    public void Forget(string key) => _answers.Remove(key);

    /// <summary>True when the user has already answered what a close-apps prompt for this update would ask.</summary>
    public bool AnswersClosePrompt(string key) =>
        _answers.TryGetValue(key, out var answer) && answer.Kind is ToastAnswerKind.Defer or ToastAnswerKind.CloseAndUpdate;

    /// <summary>Removes and returns the answers that have waited too long; the user has to be told about these.</summary>
    public IReadOnlyList<ToastAnswer> TakeExpired(DateTimeOffset now)
    {
        var expired = _answers.Values.Where(a => now - a.GivenUtc >= Lifetime).ToList();
        foreach (var answer in expired) _answers.Remove(answer.Key);
        return expired;
    }

    /// <summary>
    /// Removes and returns the answers to act on, given the service's current updates; <paramref name="moot"/> holds the
    /// ones that have nothing left to act on: the update is gone, installing or installed, or - for anything but
    /// "Install now" - deferred meanwhile, or can no longer be deferred. Answers out of time stay for <see cref="TakeExpired"/>.
    /// </summary>
    public IReadOnlyList<ToastAnswer> TakeDue(IReadOnlyList<PendingUpdate> updates, DateTimeOffset now, out IReadOnlyList<ToastAnswer> moot)
    {
        var due = new List<ToastAnswer>();
        var dropped = new List<ToastAnswer>();
        foreach (var answer in _answers.Values.Where(a => now - a.GivenUtc < Lifetime).ToList())
        {
            _answers.Remove(answer.Key);
            var update = updates.FirstOrDefault(u => string.Equals(u.Key, answer.Key, StringComparison.Ordinal));
            (StillApplies(answer, update, now) ? due : dropped).Add(answer);
        }
        moot = dropped;
        return due;
    }

    private static bool StillApplies(ToastAnswer answer, PendingUpdate? update, DateTimeOffset now) => answer.Kind switch
    {
        ToastAnswerKind.Install => update is not null && update.State is not (UpdateState.Installing or UpdateState.Installed),
        ToastAnswerKind.Defer => !CloseAppsPrompt.IsWithdrawn(update, now) && update!.CanDefer(now),
        _ => !CloseAppsPrompt.IsWithdrawn(update, now),
    };
}
