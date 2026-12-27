using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Native;

namespace Arkimentum.AppMonitor.Service.Policy;

/// <summary>
/// The executables a per-user install names as holding its files (<see cref="InstallResult.ProcessesInUsePaths"/>): they
/// come from the user's tray agent and join what the service asks to be closed, and may close itself, so only the user's own
/// processes count. Pure apart from the lookup of what runs, so the rule is testable.
/// </summary>
public static class UserProcessPaths
{
    /// <summary>No installer names more than a handful; the rest would only be looked up for nothing.</summary>
    public const int MaxPaths = 32;

    /// <summary>
    /// Those of <paramref name="paths"/> that are a full path (<see cref="ProcessSelector.IsPathEntry"/>) of an executable
    /// running now in the user's session, every instance of it owned by <paramref name="userName"/> and not elevated. A
    /// process whose owner or elevation cannot be read does not count as the user's.
    /// </summary>
    /// <param name="runningInSession">The running instances of an executable in the user's session (<see cref="ProcessHelper.GetRunningDetails(IEnumerable{string}, int?)"/>).</param>
    public static IReadOnlyList<string> Own(IEnumerable<string?>? paths, string? userName, Func<string, IReadOnlyList<BlockingProcessInfo>> runningInSession)
    {
        var own = new List<string>();
        if (string.IsNullOrWhiteSpace(userName)) return own;
        foreach (var raw in (paths ?? []).Take(MaxPaths))
        {
            if (raw?.Trim() is not { Length: > 0 } path || !ProcessSelector.IsPathEntry(path) || own.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            var running = runningInSession(path);
            if (running.Count > 0 && running.All(p => p.Elevated == false && string.Equals(p.UserName, userName, StringComparison.OrdinalIgnoreCase)))
                own.Add(path);
        }
        return own;
    }

    /// <summary>
    /// What the service may close for a per-user update: what is in its way (<see cref="PendingUpdate.ProcessesToClose"/>) without the executables an installer named
    /// (<see cref="PendingUpdate.InUseProcessPaths"/>) that are no longer the user's own (<paramref name="own"/>). The
    /// configured names stay as they are.
    /// </summary>
    public static IReadOnlyList<string> Closable(PendingUpdate u, IReadOnlyList<string> configured, IReadOnlyList<string> own) =>
        u.ProcessesToClose().Where(n => !u.InUseProcessPaths.Contains(n, StringComparer.OrdinalIgnoreCase)
                                  || own.Contains(n, StringComparer.OrdinalIgnoreCase) || configured.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
}
