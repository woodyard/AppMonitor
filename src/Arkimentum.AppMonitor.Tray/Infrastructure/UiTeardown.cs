using System.Threading;

namespace Arkimentum.AppMonitor.Tray.Infrastructure;

/// <summary>
/// The part of a service's stop that belongs to the UI thread (an icon, toasts, timers), carried out once. The application
/// runs it on the UI thread before it waits for the host to stop; a stop that comes from another thread only posts it.
/// Nothing here ever waits for the UI thread: during the shutdown that thread is waiting for the stop, and the two would
/// wait for each other for good.
/// </summary>
/// <param name="teardown">What to take down; runs on the UI thread.</param>
/// <param name="onUiThread">True when the caller is on the UI thread (<c>Dispatcher.CheckAccess</c>).</param>
/// <param name="post">Queues to the UI thread without waiting (<c>Dispatcher.BeginInvoke</c>).</param>
public sealed class UiTeardown(Action teardown, Func<bool> onUiThread, Action<Action> post)
{
    private int _done;

    /// <summary>Takes the UI parts down now, unless that has happened. On the UI thread.</summary>
    public void Run()
    {
        if (Interlocked.Exchange(ref _done, 1) == 0) teardown();
    }

    /// <summary>The same from any thread, without waiting.</summary>
    public void Request()
    {
        if (Volatile.Read(ref _done) != 0) return;
        if (onUiThread()) Run();
        else post(Run);
    }
}
