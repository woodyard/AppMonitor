using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Native;
using Arkimentum.AppMonitor.Tray.Infrastructure;
using Arkimentum.AppMonitor.Tray.Resources;
using Arkimentum.AppMonitor.Tray.ViewModels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Toolkit.Uwp.Notifications;
using Windows.UI.Notifications;

namespace Arkimentum.AppMonitor.Tray.Services;

/// <summary>
/// Owns the "Close apps to update X" prompts - at most one per update key, each a toast with the dialog's old choices
/// as buttons - and performs the session-bound process closing the service asks for. A prompt nobody answers within
/// <see cref="CloseAppsPrompt.AnswerTimeout"/> is taken as "Not now" and removed; the rules are in
/// <see cref="CloseAppsPrompt"/>.
/// </summary>
public sealed class CloseAppsCoordinator : IHostedService, ICloseAppsLauncher
{
    private static readonly TimeSpan GracefulWait = TimeSpan.FromSeconds(30);

    /// <summary>Windows drops the "your apps are being closed now" toast after this, should nothing replace it.</summary>
    private static readonly TimeSpan ClosingToastLifetime = TimeSpan.FromMinutes(10);

    private readonly ILogger<CloseAppsCoordinator> _log;
    private readonly IpcClientService _ipc;
    private readonly AgentStateStore _store;
    private readonly IWindowService _windows;
    private readonly AppIconProvider _icons;
    private readonly ToastAnswerService _answers;
    private readonly Dispatcher _dispatcher;
    private readonly UiTeardown _teardown;
    private readonly Dictionary<string, OpenPrompt> _prompts = new(StringComparer.Ordinal);

    /// <summary>
    /// After "Close apps and update" the card keeps saying "Closing apps…" until the service's state shows the install
    /// request, at most this long: an install request the service never acts on must not hide the button for good.
    /// </summary>
    private static readonly TimeSpan ServiceAnswerWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Updates whose "Close apps and update" is being carried out right now: closing, then the install request, then
    /// until the service's state no longer shows the update waiting for its applications.
    /// </summary>
    private readonly HashSet<string> _closing = new(StringComparer.Ordinal);

    /// <summary>Updates whose install request went out, each with the timer that gives up waiting for the service's state.</summary>
    private readonly Dictionary<string, DispatcherTimer> _awaitingService = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();

    /// <summary>One prompt on screen, waiting for its answer.</summary>
    private sealed class OpenPrompt(PendingUpdate update, CloseAppsPromptContent content, DispatcherTimer timer)
    {
        public PendingUpdate Update { get; set; } = update;

        public CloseAppsPromptContent Content { get; } = content;

        /// <summary>Runs out after <see cref="CloseAppsPrompt.AnswerTimeout"/>: no answer is "Not now".</summary>
        public DispatcherTimer Timer { get; } = timer;

        /// <summary>The toast as shown, so exactly this one is removed - never a newer toast with the same tag.</summary>
        public ToastNotification? Toast { get; set; }
    }

    public CloseAppsCoordinator(
        ILogger<CloseAppsCoordinator> log,
        IpcClientService ipc,
        AgentStateStore store,
        IWindowService windows,
        AppIconProvider icons,
        ToastAnswerService answers,
        Dispatcher dispatcher)
    {
        _log = log;
        _ipc = ipc;
        _store = store;
        _windows = windows;
        _icons = icons;
        _answers = answers;
        _dispatcher = dispatcher;
        _teardown = new UiTeardown(TakeDownPrompts, dispatcher.CheckAccess, action => dispatcher.BeginInvoke(action));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ipc.MessageReceived += OnMessage;
        _answers.CloseAndUpdate = (key, clickedUtc) => Resolve(key, CloseAppsPromptEnd.Button, CloseAppsChoice.CloseAndUpdate, clickedUtc: clickedUtc);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _ipc.MessageReceived -= OnMessage;
        _cts.Cancel();
        _teardown.Request();
        return Task.CompletedTask;
    }

    /// <summary>Takes the prompts down; the application calls it on the UI thread before it waits for the host to stop.</summary>
    public void TearDownUi() => _teardown.Run();

    /// <summary>
    /// The agent is going away, not the user declining: the prompts go without an answer. The service asks the next agent
    /// again (it re-sends outstanding prompts when an agent connects).
    /// </summary>
    private void TakeDownPrompts()
    {
        foreach (var key in _prompts.Keys.ToList()) Withdraw(key, "the agent is stopping");
        foreach (var timer in _awaitingService.Values) timer.Stop();
        _awaitingService.Clear();
    }

    private void OnMessage(IpcMessage message)
    {
        switch (message)
        {
            case PromptCloseMessage prompt:
                Show(prompt.Update);
                break;
            case CloseProcessesMessage close:
                _ = CloseProcessesAsync(close);
                break;
            case StateMessage:
                PruneFinishedPrompts();
                SettleAwaitedInstalls();
                break;
        }
    }

    /// <summary>
    /// "Close apps and update" chosen outside the prompt's toast: the update card's button. It is the toast's own
    /// answer, carried out at once - an open prompt is taken down as answered (its timer stopped, its toast removed),
    /// and with no prompt open the apps are closed and the update installed all the same. The user is never asked a
    /// second time for what the button already says.
    /// </summary>
    public bool CloseAndUpdate(string updateKey) =>
        Resolve(updateKey, CloseAppsPromptEnd.Card, CloseAppsChoice.CloseAndUpdate);

    /// <summary>
    /// Shows the service's prompt, or leaves the one already on screen alone when the service merely repeats it and it
    /// would say the same thing. A prompt whose text changed - a forced close newly scheduled, a process that started in
    /// another session - pops up again (and restarts its half minute).
    /// </summary>
    private void Show(PendingUpdate? update)
    {
        if (update is null) { _log.LogWarning("Ignoring a request to show the close-apps prompt for a null update"); return; }
        var key = update.Key;
        var now = DateTimeOffset.UtcNow;

        // The user already chose "Close apps and update" (on the card, or on a toast just now) and the apps are being
        // closed: a prompt sent meanwhile - the service's tick saw them still running - would ask again for what is
        // under way, and an answer to it ("Not now" after half a minute) would contradict the choice. The install
        // request that follows the close answers the service. (No prompt is open then: the choice took it down.)
        if (_closing.Contains(key))
        {
            _log.LogInformation("Not showing the close-apps prompt for {App}: its applications are being closed at the user's request", update.DisplayName);
            return;
        }

        // The same for an answer given while the service was away, which is carried out with the state message to come.
        if (_answers.AnswersClosePrompt(key))
        {
            _log.LogInformation("Not showing the close-apps prompt for {App}: the user has answered it already", update.DisplayName);
            return;
        }

        CloseAppsPromptContent content;
        try
        {
            content = CloseAppsPrompt.Compose(update, AppInfo.SessionId, ProcessDisplay.Friendly, now);
        }
        catch (Exception ex)
        {
            // Never leave the service without an answer: an unanswered prompt parks the update in WaitingForClose.
            _log.LogError(ex, "Could not compose the close-apps prompt for {Key} ({App}); blocking detail: {Detail}",
                key, update.DisplayName, Describe(update));
            NotNow(update, CloseAppsPromptEnd.NotShown);
            return;
        }

        if (_prompts.TryGetValue(key, out var open))
        {
            open.Update = update;
            if (open.Content.Signature == content.Signature)
            {
                _log.LogDebug("The close-apps prompt for {App} is already on screen and unchanged", update.DisplayName);
                return;
            }
            Withdraw(key, "what it says changed");
        }

        var timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = CloseAppsPrompt.AnswerTimeout };
        var prompt = new OpenPrompt(update, content, timer);
        timer.Tick += (_, _) =>
        {
            // Only this prompt's own timer may end it; a newer prompt for the same key has a timer of its own.
            if (_prompts.TryGetValue(key, out var current) && ReferenceEquals(current, prompt)) Resolve(key, CloseAppsPromptEnd.Timeout);
            else timer.Stop();
        };
        _prompts[key] = prompt;

        if (!TryShowToast(prompt))
        {
            Resolve(key, CloseAppsPromptEnd.NotShown);
            return;
        }
        timer.Start();
        _log.LogInformation("Showing the close-apps prompt for {App} (blocking: {Processes}{Force}); no answer within {Seconds:F0} s counts as Not now",
            update.DisplayName, Describe(update),
            content.ForceCloseAtUtc is { } at ? $"; forced close at {TimeFormat.Clock(at)}" : string.Empty,
            CloseAppsPrompt.AnswerTimeout.TotalSeconds);
    }

    /// <summary>
    /// Shows the prompt's toast. The reminder scenario keeps it on screen until it is answered or this agent removes it,
    /// so the half minute is spent in front of the user rather than in the notification centre.
    /// </summary>
    private bool TryShowToast(OpenPrompt prompt)
    {
        var update = prompt.Update;
        var content = prompt.Content;
        var key = update.Key;

        try
        {
            // Toasts switched off for the agent (in Settings or by policy) are dropped silently by Windows; say so in
            // the log, because the user is then never asked and every prompt ends as "Not now".
            var setting = ToastNotificationManagerCompat.CreateToastNotifier().Setting;
            if (setting != NotificationSetting.Enabled)
            {
                _log.LogWarning("Cannot show the close-apps prompt for {App}: Windows reports the agent's notifications as {Setting}",
                    update.DisplayName, setting);
                return false;
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not read the notification setting; showing the close-apps prompt anyway");
        }

        try
        {
            var builder = new ToastContentBuilder()
                .AddArgument(ToastAction.ArgumentAction, ToastAction.PromptOpen)
                .AddArgument(ToastAction.ArgumentKey, key)
                .AddText(content.Title)
                .AddText(content.Body);
            if (content.Detail is { } detail) builder.AddText(detail);
            NotificationService.AddAppLogo(builder, update, _icons, _log);

            builder.AddButton(new ToastButton()
                .SetContent(Strings.ToastButtonCloseAndUpdate)
                .AddArgument(ToastAction.ArgumentAction, ToastAction.PromptCloseAndUpdate));

            if (content.DeferAsSelection)
            {
                builder.AddComboBox(ToastAction.InputDeferMinutes,
                    content.DeferralMinutes[0].ToString(CultureInfo.InvariantCulture),
                    [.. content.DeferralMinutes.Select(m => (m.ToString(CultureInfo.InvariantCulture), TimeFormat.Duration(m)))]);
                builder.AddButton(new ToastButton()
                    .SetContent(Strings.Defer)
                    .AddArgument(ToastAction.ArgumentAction, ToastAction.PromptDefer));
            }
            else if (content.DeferralMinutes.Count == 1)
            {
                var minutes = content.DeferralMinutes[0];
                builder.AddButton(new ToastButton()
                    .SetContent(Strings.ToastButtonDefer(TimeFormat.Duration(minutes)))
                    .AddArgument(ToastAction.ArgumentAction, ToastAction.PromptDefer)
                    .AddArgument(ToastAction.ArgumentMinutes, minutes));
            }

            if (content.ShowNotNow)
                builder.AddButton(new ToastButton()
                    .SetContent(Strings.CloseAppsNotNow)
                    .AddArgument(ToastAction.ArgumentAction, ToastAction.PromptNotNow));

            builder.SetToastScenario(ToastScenario.Reminder);

            builder.Show(toast =>
            {
                toast.Tag = NotificationService.TagFor(key);
                toast.Group = NotificationService.ToastGroup;
                // A backstop only: the agent removes the toast itself when the half minute is up.
                toast.ExpirationTime = DateTimeOffset.Now + CloseAppsPrompt.ToastExpiry;
                toast.Dismissed += (sender, e) => OnToastDismissed(key, sender, e.Reason);
                toast.Failed += (sender, e) => OnToastFailed(key, sender, e.ErrorCode);
                prompt.Toast = toast;
            });
            return true;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not show the close-apps prompt for {Key} ({App}); blocking detail: {Detail}",
                key, update.DisplayName, Describe(update));
            return false;
        }
    }

    /// <summary>
    /// The X on the toast (or a swipe) is an answer like the dialog's X was: "Not now". Removals by this agent
    /// (<see cref="ToastDismissalReason.ApplicationHidden"/>) and Windows' own expiry are not the user saying anything.
    /// </summary>
    private void OnToastDismissed(string key, ToastNotification toast, ToastDismissalReason reason)
    {
        if (reason != ToastDismissalReason.UserCanceled) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (_prompts.TryGetValue(key, out var prompt) && ReferenceEquals(prompt.Toast, toast))
                Resolve(key, CloseAppsPromptEnd.ToastClosed);
        });
    }

    private void OnToastFailed(string key, ToastNotification toast, Exception? error)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (!_prompts.TryGetValue(key, out var prompt) || !ReferenceEquals(prompt.Toast, toast)) return;
            _log.LogWarning("Windows failed to show the close-apps prompt for {App}: {Error}", prompt.Update.DisplayName, error?.Message ?? "no detail");
            Resolve(key, CloseAppsPromptEnd.NotShown);
        });
    }

    /// <summary>
    /// A click on one of the prompt's toasts, routed here by <see cref="NotificationService"/>. <paramref name="minutes"/>
    /// is the deferral the button carries, or the one picked in the selection box; 0 when neither is there. Returns
    /// false when the click had nothing to act on (no prompt waiting and nothing left to carry out).
    /// </summary>
    public bool OnToastAction(string action, string key, int minutes)
    {
        switch (action)
        {
            case ToastAction.PromptCloseAndUpdate:
                return Resolve(key, CloseAppsPromptEnd.Button, CloseAppsChoice.CloseAndUpdate);
            case ToastAction.PromptDefer:
                return Resolve(key, CloseAppsPromptEnd.Button, CloseAppsChoice.Defer, minutes);
            case ToastAction.PromptNotNow:
                return Resolve(key, CloseAppsPromptEnd.Button, CloseAppsChoice.NotNow);
            case ToastAction.PromptOpen:
                // Opening the window to look is no answer, and taking it as "Not now" dismissed an optional update (and
                // the "Update all" that queued it): the card then offered "Update", which brought this same prompt back
                // at the install turn. The prompt goes without an answer instead; the update keeps waiting for its
                // applications and the card in the window just opened offers "Close apps and update".
                _windows.ShowMain();
                Withdraw(key, "the user opened the main window from it, where the update's card offers Close apps and update");
                return true;
            default:
                _log.LogWarning("Unknown close-apps prompt action {Action} for {Key}", action, key);
                return false;
        }
    }

    /// <summary>
    /// Ends the prompt for <paramref name="key"/> with exactly one answer. The toast is removed, the timer stopped, and
    /// the answer carried out - every way that is not a button (the toast's or the card's) being "Not now"
    /// (<see cref="CloseAppsPrompt.ChoiceFor"/>). With no prompt waiting, an explicit choice is still carried out
    /// (<see cref="CloseAppsPrompt.CarriesOutWithoutPrompt"/>). Returns false when there was nothing to act on.
    /// <paramref name="clickedUtc"/> is the time of a click that had to wait for the service; null for one made just now.
    /// </summary>
    private bool Resolve(string key, CloseAppsPromptEnd end, CloseAppsChoice? clicked = null, int minutes = 0, DateTimeOffset? clickedUtc = null)
    {
        var now = DateTimeOffset.UtcNow;
        var given = clickedUtc ?? now;
        if (CloseAppsPrompt.WaitsForService(end, clicked, _answers.IsServiceReady))
        {
            // Nothing is closed for an install that cannot be asked for. The answer is kept and comes back here once the
            // service has answered; the prompt goes, or its half minute would end as "Not now" after all.
            if (_prompts.Remove(key, out var answered))
            {
                answered.Timer.Stop();
                Hide(answered);
                if (minutes <= 0) minutes = answered.Content.DeferralMinutes.FirstOrDefault();
            }
            _answers.Keep(key, clicked == CloseAppsChoice.Defer ? ToastAnswerKind.Defer : ToastAnswerKind.CloseAndUpdate, minutes, given);
            return true;
        }
        if (end == CloseAppsPromptEnd.Button && clicked == CloseAppsChoice.NotNow) _answers.Forget(key);

        if (!_prompts.Remove(key, out var prompt))
        {
            var late = _store.Find(key);
            if (CloseAppsPrompt.CarriesOutWithoutPrompt(end, clicked, late, now))
            {
                _log.LogInformation("Close-apps choice {Choice} for {App} ({Where}) arrived with no prompt waiting; carrying it out",
                    clicked, late!.DisplayName, Where(end));
                // A prompt that went unanswered may have left its forced-close notice ("your apps will be closed at …")
                // in the notification centre, and nothing else takes it down before that time. Removed by tag, which is
                // safe here: no prompt is open, and an update still waiting for its applications has no "Installing"
                // toast that could share the tag.
                if (late.State == UpdateState.WaitingForClose) RemoveLeftoverToast(key);
                Carry(late, clicked!.Value, end, minutes, late.DeferralOptionsMinutes, given);
                return true;
            }
            _log.LogInformation("Ignoring {End} for {Key}: no close-apps prompt is waiting for it", end, key);
            return false;
        }

        prompt.Timer.Stop();
        Hide(prompt);
        // The prompt's own copy is the newest there is: the message that brought it replaced it, and so has every state
        // message since (PruneFinishedPrompts). The store only has the last state message, which may be from before the
        // prompt and then lacks the forced close it announced.
        var update = prompt.Update;
        var choice = CloseAppsPrompt.ChoiceFor(end, clicked);
        Carry(update, choice, end, minutes, prompt.Content.DeferralMinutes, given);

        if (CloseAppsPrompt.LeavesForcedCloseNotice(update, end, now)) ShowForcedCloseNotice(update);
        return true;
    }

    /// <summary>Where an answer was given, for a log line.</summary>
    private static string Where(CloseAppsPromptEnd end) => end == CloseAppsPromptEnd.Card ? "on its update card" : "on the prompt";

    private void Carry(PendingUpdate update, CloseAppsChoice choice, CloseAppsPromptEnd end, int minutes, IReadOnlyList<int> offered, DateTimeOffset givenUtc)
    {
        switch (choice)
        {
            case CloseAppsChoice.CloseAndUpdate:
                _ = CloseAndUpdateAsync(update, end, givenUtc);
                break;
            case CloseAppsChoice.Defer:
                // The selection box always has a value, but a toast from an older agent may carry neither it nor minutes.
                if (minutes <= 0) minutes = offered.FirstOrDefault();
                if (minutes <= 0)
                {
                    _log.LogWarning("A deferral for {App} came without a length; taking it as Not now", update.DisplayName);
                    NotNow(update, end);
                    break;
                }
                _log.LogInformation("User deferred {App} by {Minutes} minutes from the close-apps prompt", update.DisplayName, minutes);
                _answers.Defer(update.Key, minutes);
                break;
            default:
                NotNow(update, end);
                break;
        }
    }

    /// <summary>
    /// "Not now" - pressed, or any other way the prompt ended without a choice. The log says which, so a timeout is
    /// never mistaken for a click; what is sent is the same either way.
    /// </summary>
    private void NotNow(PendingUpdate update, CloseAppsPromptEnd end)
    {
        switch (end)
        {
            case CloseAppsPromptEnd.Button:
                _log.LogInformation("User chose Not now for {App}", update.DisplayName);
                break;
            case CloseAppsPromptEnd.Timeout:
                _log.LogInformation("No answer to the close-apps prompt for {App} within {Seconds:F0} s; taking it as Not now",
                    update.DisplayName, CloseAppsPrompt.AnswerTimeout.TotalSeconds);
                break;
            case CloseAppsPromptEnd.ToastClosed:
                _log.LogInformation("User closed the close-apps prompt for {App}; taking it as Not now", update.DisplayName);
                break;
            default:
                _log.LogWarning("The close-apps prompt for {App} could not be shown; taking it as Not now", update.DisplayName);
                break;
        }

        // Mandatory updates cannot be dismissed; the prompt simply goes away until the service asks again at the
        // notification interval. A scheduled forced close is not touched either way.
        if (CloseAppsPrompt.NotNowSendsDismissal(update)) _ = _ipc.DismissAsync(update.Key);
        else _log.LogDebug("{App} is mandatory: nothing to dismiss; the service asks again at the notification interval", update.DisplayName);
    }

    /// <summary>
    /// What is left on screen after an unanswered prompt with a forced close on its way: a silent entry in the
    /// notification centre saying when, with the button to do it now. It expires when the close happens.
    /// </summary>
    private void ShowForcedCloseNotice(PendingUpdate update)
    {
        if (update.ForceCloseAtUtc is not { } at) return;
        try
        {
            var builder = new ToastContentBuilder()
                .AddArgument(ToastAction.ArgumentAction, ToastAction.Details)
                .AddArgument(ToastAction.ArgumentKey, update.Key)
                .AddText(Strings.CloseAppsTitle(string.IsNullOrWhiteSpace(update.DisplayName) ? update.AppId : update.DisplayName))
                .AddText($"{Strings.CloseAppsForcedCloseAt(TimeFormat.Clock(at))} {Strings.CloseAppsSaveHint}");
            NotificationService.AddAppLogo(builder, update, _icons, _log);
            builder.AddButton(new ToastButton()
                .SetContent(Strings.ToastButtonCloseAndUpdate)
                .AddArgument(ToastAction.ArgumentAction, ToastAction.PromptCloseAndUpdate));
            builder.Show(toast =>
            {
                toast.Tag = NotificationService.TagFor(update.Key);
                toast.Group = NotificationService.ToastGroup;
                // Straight to the notification centre: the prompt has just been on screen for half a minute.
                toast.SuppressPopup = true;
                toast.ExpirationTime = at.ToLocalTime();
            });
            _log.LogInformation("Left a notice for {App}: its apps are closed automatically at {At}", update.DisplayName, TimeFormat.Clock(at));
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not leave the forced-close notice for {App}", update.DisplayName);
        }
    }

    /// <summary>The service is closing the apps for a forced close: the moment they vanish is announced, not silent.</summary>
    private void ShowClosingNow(string updateKey)
    {
        var update = _store.Find(updateKey);
        try
        {
            var builder = new ToastContentBuilder()
                .AddArgument(ToastAction.ArgumentAction, ToastAction.Details)
                .AddArgument(ToastAction.ArgumentKey, updateKey)
                .AddText(Strings.CloseAppsTitle(update is null ? updateKey : string.IsNullOrWhiteSpace(update.DisplayName) ? update.AppId : update.DisplayName))
                .AddText(Strings.CloseAppsCountdownElapsed);
            NotificationService.AddAppLogo(builder, update, _icons, _log);
            builder.Show(toast =>
            {
                toast.Tag = NotificationService.TagFor(updateKey);
                toast.Group = NotificationService.ToastGroup;
                toast.ExpirationTime = DateTimeOffset.Now + ClosingToastLifetime;
            });
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not announce the forced close of {Key}", updateKey);
        }
    }

    /// <summary>Takes a prompt down without answering it: its update moved on, it is being replaced, or the agent stops.</summary>
    private void Withdraw(string key, string reason)
    {
        if (!_prompts.Remove(key, out var prompt)) return;
        prompt.Timer.Stop();
        Hide(prompt);
        _log.LogInformation("Took down the close-apps prompt for {App}: {Reason}", prompt.Update.DisplayName, reason);
    }

    /// <summary>
    /// Removes exactly the toast this prompt showed. By tag would be wrong: the update's next toast ("Installing")
    /// shares the tag and may already have replaced it.
    /// </summary>
    private void Hide(OpenPrompt prompt)
    {
        if (prompt.Toast is not { } toast) return;
        prompt.Toast = null;
        try { ToastNotificationManagerCompat.CreateToastNotifier().Hide(toast); }
        catch (Exception ex) { _log.LogDebug(ex, "Removing the close-apps prompt for {Key} failed (it is probably gone already)", prompt.Update.Key); }
    }

    /// <summary>Removes whatever toast for this update is in the notification centre: only called with no prompt open.</summary>
    private void RemoveLeftoverToast(string key)
    {
        try { ToastNotificationManagerCompat.History.Remove(NotificationService.TagFor(key), NotificationService.ToastGroup); }
        catch (Exception ex) { _log.LogDebug(ex, "Could not remove a leftover toast for {Key}", key); }
    }

    /// <summary>Takes down prompts whose update has moved on (installing, installed, gone, or deferred meanwhile).</summary>
    private void PruneFinishedPrompts()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var key in _prompts.Keys.ToList())
        {
            var latest = _store.Find(key);
            // The update moved on by itself, or the user answered elsewhere; the prompt is not declined, so send nothing.
            if (CloseAppsPrompt.IsWithdrawn(latest, now)) Withdraw(key, "the update moved on");
            else _prompts[key].Update = latest!;
        }
    }

    /// <summary>What the service said is blocking this update, for a log line. Never throws.</summary>
    private static string Describe(PendingUpdate update)
    {
        try
        {
            var names = string.Join(", ", BlockingProcessSummary.NamesFor(update));
            var detail = update.BlockingDetails is { Count: > 0 } d ? BlockingProcessInfo.Describe(d) : "none";
            return $"{(names.Length == 0 ? "none" : names)} [{detail}]";
        }
        catch (Exception ex) { return $"unreadable ({ex.GetType().Name})"; }
    }

    // ---------------------------------------------------------------- service-driven closing

    private async Task CloseProcessesAsync(CloseProcessesMessage message)
    {
        var wait = TimeSpan.FromSeconds(Math.Max(1, message.GracefulWaitSeconds));
        // A prompt is on screen for this update: the user is being asked nicely, so never kill from here.
        var prompting = _prompts.ContainsKey(message.UpdateKey);
        var force = message.Force && !prompting;
        if (message.Force && !force)
            _log.LogInformation("Downgrading a forced close of {Key} to graceful: the user has the close-apps prompt on screen", message.UpdateKey);
        // Deadline enforcement: the apps are about to vanish, so the user is told now, whatever answer they gave before.
        // A prompt still on screen already says so.
        if (message.Force && !prompting) ShowClosingNow(message.UpdateKey);

        _log.LogInformation("Closing {Processes} in session {Session} (force={Force}, wait={Wait}s)",
            string.Join(", ", message.ProcessNames), AppInfo.SessionId, force, wait.TotalSeconds);

        IReadOnlyList<string> stillRunning;
        try
        {
            stillRunning = await Task.Run(
                () => ProcessHelper.CloseAsync(message.ProcessNames, AppInfo.SessionId, wait, force, _cts.Token),
                _cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            _log.LogError(ex, "Closing processes for {Key} failed", message.UpdateKey);
            stillRunning = ProcessHelper.GetRunning(message.ProcessNames, AppInfo.SessionId);
        }

        _log.LogInformation("Close attempt for {Key} finished; still running: {StillRunning}",
            message.UpdateKey, stillRunning.Count == 0 ? "none" : string.Join(", ", stillRunning));

        await _ipc.SendAsync(new ProcessesClosedMessage
        {
            UpdateKey = message.UpdateKey,
            StillRunning = stillRunning.Select(ProcessSelector.DisplayName).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Declined = false,
        }).ConfigureAwait(true);
    }

    // ---------------------------------------------------------------- "Close apps and update"

    /// <summary>
    /// Carries out "Close apps and update", from the prompt's toast or from the update card - the same steps either way:
    /// a graceful close, then terminating what ignored it, then the install request that lets the service close the
    /// rest. All of it covers what was running at the click (<paramref name="clickedUtc"/>), and nothing opened since
    /// (<see cref="CloseRequestScope"/>); the service asks about that. While it runs, and until the service's state shows
    /// the request, the card says "Closing apps…" instead of offering the button again.
    /// </summary>
    private async Task CloseAndUpdateAsync(PendingUpdate update, CloseAppsPromptEnd end, DateTimeOffset clickedUtc)
    {
        var key = update.Key;
        var names = BlockingProcessSummary.NamesFor(update).ToList();
        if (!_closing.Add(key))
        {
            _log.LogInformation("User chose Close apps and update for {App} ({Where}) again; its applications are already being closed",
                update.DisplayName, Where(end));
            return;
        }
        _log.LogInformation("User chose Close apps and update for {App} ({Where}): {Processes}",
            update.DisplayName, Where(end), string.Join(", ", names));
        _store.SetLocalStatus(key, Strings.CloseAppsClosing);
        var sent = false;
        try
        {
            // Executables an installer named are path entries of the update: close only those very files, not every
            // process of that name (another product's grep).
            sent = await CloseThenInstallAsync(update, [.. ProcessSelector.Qualify(names, update.ProcessesToClose())], clickedUtc).ConfigureAwait(true);
        }
        finally
        {
            // The install request is only written to the pipe; until the service's state answers it the update still
            // reads WaitingForClose, so the card would offer the button again for a round trip (a second click = a second
            // run) and a prompt the service sent before it read the request would ask again. Both stay held until then.
            if (sent && _store.Find(key)?.State == UpdateState.WaitingForClose) AwaitService(key);
            else EndClosing(key);
        }
    }

    /// <summary>Holds "Closing apps…" until the service's state shows the install request, or <see cref="ServiceAnswerWait"/> passes.</summary>
    private void AwaitService(string key)
    {
        if (_awaitingService.Remove(key, out var previous)) previous.Stop();
        var timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = ServiceAnswerWait };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_awaitingService.TryGetValue(key, out var current) || !ReferenceEquals(current, timer)) return;
            _log.LogWarning("The service still shows {Key} waiting for its applications {Seconds:F0} s after the install request; offering Close apps and update again",
                key, ServiceAnswerWait.TotalSeconds);
            EndClosing(key);
        };
        _awaitingService[key] = timer;
        timer.Start();
    }

    /// <summary>Ends the hold once the service's state no longer shows the update waiting for its applications (or it is gone).</summary>
    private void SettleAwaitedInstalls()
    {
        foreach (var key in _awaitingService.Keys.ToList())
            if (_store.Find(key)?.State != UpdateState.WaitingForClose) EndClosing(key);
    }

    private void EndClosing(string key)
    {
        if (_awaitingService.Remove(key, out var timer)) timer.Stop();
        _closing.Remove(key);
        // Only this agent's own status: a user-context install may have set its own for the key meanwhile.
        if (_store.GetLocalStatus(key) == Strings.CloseAppsClosing) _store.SetLocalStatus(key, null);
    }

    /// <summary>Returns true once the install request is on its way to the service.</summary>
    private async Task<bool> CloseThenInstallAsync(PendingUpdate update, List<string> names, DateTimeOffset clickedUtc)
    {
        IReadOnlyList<string> stillRunning;
        try
        {
            // Ask nicely first: a window that has unsaved work gets its chance to say so. Then mean what the button says. A
            // console process (pwsh in Windows Terminal, for instance) has no main window to close, so WM_CLOSE alone never
            // ends it and the prompt used to come straight back. One call for both: the kill is for the very processes that
            // were asked, never for others looked up again by name half a minute later.
            stillRunning = await Task.Run(
                () => ProcessHelper.CloseAsync(names, AppInfo.SessionId, GracefulWait, force: true, _cts.Token, startedBy: clickedUtc,
                    forcing: ignored => _log.LogInformation("{Count} application(s) ignored the close request for {Key}; terminating them: {StillRunning}",
                        ignored.Count, update.Key, string.Join(", ", ignored))),
                _cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            _log.LogError(ex, "Closing applications for {Key} failed", update.Key);
            stillRunning = ProcessHelper.GetRunning(names, AppInfo.SessionId);
        }

        // Anything left runs elevated or in another user's session: this agent has no rights over either, so it hands
        // the job to the service, which runs as LocalSystem. Never ask the user again for the impossible.
        if (stillRunning.Count > 0)
            _log.LogWarning("{Count} application(s) are out of this agent's reach for {Key}; asking the service to close them: {StillRunning}",
                stillRunning.Count, update.Key, string.Join(", ", stillRunning));

        if (await _ipc.InstallNowAsync(update.Key, closeBlockingProcesses: true, closeRequestedUtc: clickedUtc).ConfigureAwait(true)) return true;

        // The connection went while the applications closed. What this agent could close is closed; the install is asked for
        // once the service is back - as a plain install, so an application opened again since is asked about, not closed.
        // What could not be closed is still covered by the click, and by its time.
        if (stillRunning.Count > 0) _answers.Keep(update.Key, ToastAnswerKind.CloseAndUpdate, givenUtc: clickedUtc);
        else _answers.Keep(update.Key, ToastAnswerKind.Install);
        return false;
    }
}
