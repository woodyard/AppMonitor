using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;

namespace Arkimentum.AppMonitor.Tray.Services;

/// <summary>
/// The installs this agent runs for the service, and the results the service has not had yet. An install outlives the
/// connection it was asked for on: the service may ask again for one that still runs (it is not run twice, both requests
/// get the one result), and a result that could not be sent waits for the next connection. Kept free of WPF and of the
/// pipe so the rules are testable; <see cref="UserContextExecutor"/> runs and sends. Thread-safe.
/// </summary>
public sealed class UserInstallRuns
{
    /// <summary>One install, queued or running.</summary>
    public sealed class Run
    {
        internal Run(string key, string? version) => (Key, Version) = (key, version);

        internal string Key { get; }
        internal string? Version { get; }
        /// <summary>The requests it answers; null for one of a service that sends no id.</summary>
        internal List<string?> RequestIds { get; } = [];
        internal bool HandingOver { get; set; }
        internal bool Cut { get; set; }
        internal bool? Removing { get; set; }
        internal OwedReinstall? Owed { get; set; }
    }

    private readonly Lock _lock = new();
    private readonly List<Run> _runs = [];
    private readonly List<UserInstallResultMessage> _unsent = [];

    /// <summary>
    /// The run to start for a request, or null when the same version of the same update is queued or running already: that
    /// run answers this request, too.
    /// </summary>
    public Run? Begin(RunUserInstallMessage request)
    {
        lock (_lock)
        {
            var (key, version) = (request.Update.Key, request.Update.AvailableVersion);
            var run = _runs.FirstOrDefault(r => !r.Cut && string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase) && string.Equals(r.Version, version, StringComparison.OrdinalIgnoreCase));
            var joined = run is not null;
            if (run is null) _runs.Add(run = new Run(key, version));
            if (!run.RequestIds.Contains(request.RequestId)) run.RequestIds.Add(request.RequestId);
            return joined ? null : run;
        }
    }

    /// <summary>
    /// The run is over; returns what to tell the service, one message per request. Nothing for a run without a result
    /// (<paramref name="result"/> null: this agent is stopping and cancelled it), and nothing for one that failed because the
    /// connection dropped while the service itself was installing (<see cref="Disconnected"/>): the service knows better how
    /// that ended, and takes the silence of an agent that went away for "look again", not for a failure.
    /// </summary>
    public IReadOnlyList<UserInstallResultMessage> End(Run run, InstallResult? result)
    {
        lock (_lock)
        {
            _runs.Remove(run);
            if (result is null || (run.Cut && !result.Success)) return [];
            return [.. run.RequestIds.Select(id => new UserInstallResultMessage { UpdateKey = run.Key, Result = result, RequestId = id })];
        }
    }

    /// <summary>
    /// Keeps a result that could not be sent. False, and not kept, without a request id: a service that sends none goes by
    /// the update alone and would take the late result for whatever attempt it is waiting for by then.
    /// </summary>
    public bool Keep(UserInstallResultMessage unsent)
    {
        if (unsent.RequestId is null) return false;
        lock (_lock) _unsent.Add(unsent);
        return true;
    }

    /// <summary>Removes and returns the kept results; the ones that still cannot be sent go back with <see cref="Keep"/>.</summary>
    public IReadOnlyList<UserInstallResultMessage> TakeUnsent()
    {
        lock (_lock)
        {
            List<UserInstallResultMessage> unsent = [.. _unsent];
            _unsent.Clear();
            return unsent;
        }
    }

    /// <summary>What to tell a service that is back about the installs still queued or running, so it waits for their results.</summary>
    public IReadOnlyList<UserInstallProgressMessage> StillRunning()
    {
        lock (_lock)
        {
            return [.. _runs.Where(r => !r.Cut).SelectMany(r => r.RequestIds.Where(id => id is not null).Select(id =>
                new UserInstallProgressMessage { UpdateKey = r.Key, StillRunningRequestId = id, RemovingInstall = r.Removing, ReinstallOwed = r.Owed }))];
        }
    }

    /// <summary>The service has been asked to install for this run (<see cref="RequestSystemInstallMessage"/>), or has answered.</summary>
    public void HandingOver(Run run, bool waiting)
    {
        lock (_lock) run.HandingOver = waiting;
    }

    /// <summary>What the take-over last said about the installed copy, repeated to a service that was away when it did.</summary>
    public void Removing(Run run, OwedReinstall? owed)
    {
        lock (_lock) (run.Removing, run.Owed) = (owed is not null, owed);
    }

    /// <summary>The connection dropped. A run that was waiting for the service's own install will never hear how it ended.</summary>
    public void Disconnected()
    {
        lock (_lock)
        {
            foreach (var run in _runs.Where(r => r.HandingOver)) run.Cut = true;
        }
    }
}
