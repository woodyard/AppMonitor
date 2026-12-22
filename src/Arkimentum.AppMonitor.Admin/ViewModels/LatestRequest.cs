namespace Arkimentum.AppMonitor.Admin.ViewModels;

/// <summary>
/// Tells the answer to the newest of several overlapping requests from the late answer to an earlier one, which must not
/// be shown over it: a slow search for "a" after the one for "ab", the details of a device that is no longer selected.
/// Used on the UI thread only.
/// </summary>
public sealed class LatestRequest
{
    private int _latest;

    /// <summary>Starts a request; every earlier one is out of date from here on.</summary>
    public int Begin() => ++_latest;

    public bool IsCurrent(int request) => request == _latest;
}
