using Arkimentum.AppMonitor.Models;

namespace Arkimentum.AppMonitor.Native;

/// <summary>
/// Which running processes a user's "Close apps and update" covers. The click is a licence to end what was running when
/// the user gave it, not what the user opens afterwards: an install can wait many minutes for its turn, and an
/// application reopened meanwhile (with new, unsaved work in it) used to be terminated without a question.
/// Pure, so the rule is testable; the service and the tray agent apply the same one.
/// </summary>
public static class CloseRequestScope
{
    /// <summary>
    /// Those of <paramref name="running"/> the request made at <paramref name="requestedUtc"/> does not cover: started after
    /// it, or with a start time that could not be read (then the user is asked rather than surprised).
    /// <para>
    /// One kind of later process is covered: a descendant of a covered process in the same list. A browser the tray agent
    /// could not close (elevated, or another user's) keeps starting processes of its own name for its tabs; they are part
    /// of the application the user agreed to close, and end with it anyway, since a kill takes the whole process tree. The
    /// parent must have started no later than the child, or its pid was reused.
    /// </para>
    /// </summary>
    public static IReadOnlyList<BlockingProcessInfo> NotCovered(IEnumerable<BlockingProcessInfo> running, DateTimeOffset requestedUtc)
    {
        var covered = new Dictionary<int, DateTimeOffset>();
        var open = new List<BlockingProcessInfo>();
        foreach (var p in running)
        {
            if (p.StartedUtc is { } started && started <= requestedUtc) covered[p.ProcessId] = started;
            else open.Add(p);
        }

        // Generation by generation: a child counts once its parent does.
        while (open.FirstOrDefault(IsChildOfCovered) is { } child)
        {
            covered[child.ProcessId] = child.StartedUtc!.Value;
            open.Remove(child);
        }
        return open;

        bool IsChildOfCovered(BlockingProcessInfo p) =>
            p.StartedUtc is { } started && p.ParentProcessId is { } parent && parent != p.ProcessId
            && covered.TryGetValue(parent, out var parentStarted) && parentStarted <= started;
    }
}
