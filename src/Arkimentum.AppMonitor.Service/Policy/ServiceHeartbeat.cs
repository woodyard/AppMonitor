namespace Arkimentum.AppMonitor.Service.Policy;

/// <summary>
/// Since when the service has been awake without a break, which is what a countdown the user was promised is measured
/// against (<see cref="PolicyEngine.ClearLostCountdown"/>). A timer of its own beats every <see cref="Interval"/>: the policy
/// tick is no measure, since it is configured in minutes and stands still for the length of a scan. A break is a gap between
/// two beats longer than <see cref="MaxGap"/>: the device slept or hibernated, or the process was suspended. A clock that was
/// set forward looks the same and is treated the same, because the time it jumped over was not given to the user either.
/// Thread-safe.
/// </summary>
public sealed class ServiceHeartbeat(DateTimeOffset start)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Shorter breaks are not noticed: a busy device can hold a timer up for some seconds, and a countdown is announced to the
    /// minute.
    /// </summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(30);

    private readonly Lock _lock = new();
    private DateTimeOffset _last = start;
    private DateTimeOffset _awakeSince = start;

    /// <summary>
    /// Notes that the service runs at <paramref name="now"/>, and returns since when it has without a break. Whoever decides
    /// about a forced close beats first: right after a resume the timer may not have come round yet.
    /// </summary>
    public DateTimeOffset Beat(DateTimeOffset now)
    {
        lock (_lock)
        {
            if (now - _last > MaxGap) _awakeSince = now;
            // The clock was set back: no break, but nothing announced from now on may count as before the wake-up.
            else if (now < _awakeSince) _awakeSince = now;
            _last = now;
            return _awakeSince;
        }
    }
}
