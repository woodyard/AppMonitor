using System.Linq;
using System.Threading;
using System.Windows.Threading;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Tray.Resources;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Tray.Services;

/// <summary>
/// Sends what the user answered on a toast. An answer the service cannot take right now is kept
/// (<see cref="PendingToastAnswers"/>) and carried out after the first state message of the next connection; one that
/// cannot be delivered in time is reported to the user instead of vanishing. Everything here runs on the UI thread.
/// </summary>
public sealed class ToastAnswerService : IHostedService
{
    /// <summary>How often kept answers are checked for having waited too long.</summary>
    private static readonly TimeSpan ExpiryCheck = TimeSpan.FromSeconds(5);

    private readonly ILogger<ToastAnswerService> _log;
    private readonly IpcClientService _ipc;
    private readonly AgentStateStore _store;
    private readonly Dispatcher _dispatcher;
    private readonly PendingToastAnswers _pending = new();
    private DispatcherTimer? _expiry;
    private bool _stateReceived;

    public ToastAnswerService(ILogger<ToastAnswerService> log, IpcClientService ipc, AgentStateStore store, Dispatcher dispatcher)
    {
        _log = log;
        _ipc = ipc;
        _store = store;
        _dispatcher = dispatcher;
    }

    /// <summary>
    /// True when the service is connected and has said on this connection how its updates stand. Before that nothing may be
    /// closed: the install that is to follow could not be asked for, and the update may be gone.
    /// </summary>
    public bool IsServiceReady => _ipc.IsConnected && _stateReceived;

    /// <summary>
    /// Carries out a kept "Close apps and update", given the time of the click: only what ran then is closed. Set by
    /// <see cref="CloseAppsCoordinator"/>. False: nothing to act on.
    /// </summary>
    public Func<string, DateTimeOffset, bool>? CloseAndUpdate { get; set; }

    /// <summary>An answer could not be delivered: the title and the body to tell the user.</summary>
    public event Action<string, string?>? NotDelivered;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ipc.MessageReceived += OnMessage;
        _ipc.ConnectionChanged += OnConnectionChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _ipc.MessageReceived -= OnMessage;
        _ipc.ConnectionChanged -= OnConnectionChanged;
        return Task.CompletedTask;
    }

    public void Install(string key) => Give(new ToastAnswer(key, ToastAnswerKind.Install, 0, DateTimeOffset.UtcNow));

    public void Defer(string key, int minutes) => Give(new ToastAnswer(key, ToastAnswerKind.Defer, minutes, DateTimeOffset.UtcNow));

    /// <summary>
    /// Keeps an answer for the next state message without trying to send it now. <paramref name="givenUtc"/> is when the
    /// user gave it, if that was not just now.
    /// </summary>
    public void Keep(string key, ToastAnswerKind kind, int minutes = 0, DateTimeOffset? givenUtc = null) =>
        Keep(new ToastAnswer(key, kind, minutes, givenUtc ?? DateTimeOffset.UtcNow));

    /// <summary>The user has answered otherwise ("Not now"): a kept answer for the update no longer counts.</summary>
    public void Forget(string key) => _pending.Forget(key);

    /// <summary>True when a kept answer already says what a close-apps prompt for this update would ask.</summary>
    public bool AnswersClosePrompt(string key) => _pending.AnswersClosePrompt(key);

    private void Give(ToastAnswer answer)
    {
        _pending.Forget(answer.Key);
        _ = SendAsync(answer);
    }

    private async Task SendAsync(ToastAnswer answer)
    {
        var sent = false;
        try
        {
            sent = answer.Kind == ToastAnswerKind.Defer
                ? await _ipc.DeferAsync(answer.Key, answer.Minutes).ConfigureAwait(true)
                : await _ipc.InstallNowAsync(answer.Key, prioritize: true).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Sending the answer {Kind} for {Key} failed", answer.Kind, answer.Key);
        }
        if (!sent) Keep(answer);
    }

    private void Keep(ToastAnswer answer)
    {
        _pending.Keep(answer);
        _log.LogInformation("The service cannot be reached; keeping the answer {Kind} for {Key} for up to {Seconds:F0} s",
            answer.Kind, answer.Key, PendingToastAnswers.Lifetime.TotalSeconds);
        if (_expiry is null)
        {
            _expiry = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = ExpiryCheck };
            _expiry.Tick += (_, _) => ReportExpired();
        }
        _expiry.Start();
        // Reconnected meanwhile, with the state message that would have carried this out already behind us: ask for one.
        if (IsServiceReady) _ = _ipc.RequestStateAsync();
    }

    private void OnConnectionChanged(bool connected) => _stateReceived = false;

    private void OnMessage(IpcMessage message)
    {
        if (message is not StateMessage) return;
        _stateReceived = true;
        if (_pending.Count == 0 || !_ipc.IsConnected) return;

        var due = _pending.TakeDue(_store.Updates, DateTimeOffset.UtcNow, out var moot);
        foreach (var answer in moot)
            _log.LogInformation("Dropping the kept answer {Kind} for {Key}: the update has moved on", answer.Kind, answer.Key);
        foreach (var answer in due) CarryOut(answer);
    }

    private void CarryOut(ToastAnswer answer)
    {
        _log.LogInformation("The service is back; carrying out the kept answer {Kind} for {Key}, given {Seconds:F0} s ago",
            answer.Kind, answer.Key, (DateTimeOffset.UtcNow - answer.GivenUtc).TotalSeconds);
        if (answer.Kind == ToastAnswerKind.CloseAndUpdate)
        {
            if (CloseAndUpdate?.Invoke(answer.Key, answer.GivenUtc) != true)
                _log.LogInformation("Nothing left to close or update for {Key}", answer.Key);
            return;
        }
        // The toast of an earlier agent run may not have carried the length; the update's first option is what it offered.
        if (answer.Kind == ToastAnswerKind.Defer && answer.Minutes <= 0)
        {
            var minutes = _store.Find(answer.Key)?.DeferralOptionsMinutes.FirstOrDefault(m => m > 0) ?? 0;
            if (minutes <= 0)
            {
                _log.LogWarning("The kept deferral for {Key} has no length and the update offers none; dropping it", answer.Key);
                return;
            }
            answer = answer with { Minutes = minutes };
        }
        _ = SendAsync(answer);
    }

    private void ReportExpired()
    {
        var expired = _pending.TakeExpired(DateTimeOffset.UtcNow);
        if (_pending.Count == 0) _expiry?.Stop();
        if (expired.Count == 0) return;
        foreach (var answer in expired)
            _log.LogWarning("The answer {Kind} for {Key} could not be sent: no connection to the service within {Seconds:F0} s",
                answer.Kind, answer.Key, PendingToastAnswers.Lifetime.TotalSeconds);
        // After a cold start the agent has never heard of the update, and its key is nothing to show a user.
        var names = expired.Select(a => _store.Find(a.Key)?.DisplayName).OfType<string>().Where(n => n.Length > 0).ToList();
        NotDelivered?.Invoke(Strings.AnswerNotSentTitle, Strings.AnswerNotSentBody(names));
    }
}
