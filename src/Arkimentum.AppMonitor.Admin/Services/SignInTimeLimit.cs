namespace Arkimentum.AppMonitor.Admin.Services;

/// <summary>
/// Runs a sign-in that waits for the user's browser with an end to the waiting: the caller's cancellation (the Cancel
/// button) or a time limit. Either way the returned task ends, also when the operation is slow to notice.
/// </summary>
public static class SignInTimeLimit
{
    /// <summary>
    /// Cancelled by the caller: <see cref="OperationCanceledException"/>. Out of time: <see cref="TimeoutException"/> with
    /// <paramref name="timeoutMessage"/>, so the page can say which of the two it was.
    /// </summary>
    public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, TimeSpan limit, string timeoutMessage, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        var running = operation(timeout.Token);
        try
        {
            return await running.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (timeout.IsCancellationRequested)
        {
            // The abandoned operation may still fail later; nobody waits for it any more.
            _ = running.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            // Whatever the operation throws when it is stopped (MSAL has its own exception types), it was stopped.
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ex.Message, ex, ct);
            throw new TimeoutException(timeoutMessage, ex);
        }
    }
}
