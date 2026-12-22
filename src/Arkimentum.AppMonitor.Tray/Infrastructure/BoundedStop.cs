using System.Threading.Tasks;

namespace Arkimentum.AppMonitor.Tray.Infrastructure;

/// <summary>Runs a stop away from the calling thread and waits for it only so long.</summary>
public static class BoundedStop
{
    /// <summary>
    /// True when <paramref name="stop"/> ended within <paramref name="limit"/>; a failure counts as ended and is returned in
    /// <paramref name="error"/>. The stop runs on the thread pool, so its continuations never need the waiting thread.
    /// </summary>
    public static bool Run(Func<Task> stop, TimeSpan limit, out Exception? error)
    {
        var running = Task.Run(stop);
        try
        {
            error = null;
            return running.Wait(limit);
        }
        catch (AggregateException ex)
        {
            error = ex.InnerExceptions.Count == 1 ? ex.InnerException : ex;
            return true;
        }
    }
}
