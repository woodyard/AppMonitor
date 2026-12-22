using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Arkimentum.AppMonitor.Tray.Infrastructure;

/// <summary>
/// Work started on the thread pool that a stop has to see the end of. Only the pool part is tracked, never what continues
/// on the UI thread afterwards: during a shutdown that thread is waiting itself.
/// </summary>
public sealed class RunningWork
{
    private readonly ConcurrentDictionary<Task, byte> _running = new();

    /// <summary><see cref="Task.Run{TResult}(Func{Task{TResult}}, CancellationToken)"/>, remembered until it ends.</summary>
    public Task<T> Run<T>(Func<Task<T>> work, CancellationToken ct)
    {
        var task = Task.Run(work, ct);
        _running[task] = 0;
        _ = task.ContinueWith(t => _running.TryRemove(t, out _), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    /// <summary>Waits until everything has ended, however it ended; false when <paramref name="limit"/> passed first.</summary>
    public async Task<bool> WaitAsync(TimeSpan limit)
    {
        var all = Task.WhenAll(_running.Keys);
        await Task.WhenAny(all, Task.Delay(limit)).ConfigureAwait(false);
        _ = all.Exception;   // observed: the callers of Run report the failures
        return all.IsCompleted;
    }
}
