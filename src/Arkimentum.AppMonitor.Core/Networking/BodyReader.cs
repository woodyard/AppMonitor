using System.Globalization;

namespace Arkimentum.AppMonitor.Networking;

/// <summary>
/// Reads a response body that is not buffered by <see cref="HttpClient"/> (<see cref="HttpCompletionOption.ResponseHeadersRead"/>).
/// <see cref="HttpClient.Timeout"/> ends with the headers there, so a connection that goes silent afterwards - a dropped
/// Wi-Fi, a proxy that lost its upstream - would be waited for without end, holding the install turn or the scan lock.
/// </summary>
public static class BodyReader
{
    /// <summary>
    /// How long a download may stay silent. The time between two reads, not the length of the download: a slow one that
    /// still moves goes on. Generous, because a proxy that scans downloads may hold data back for a while.
    /// </summary>
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// As <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/>, but throws <see cref="TimeoutException"/> when nothing arrives
    /// for <paramref name="idleTimeout"/>. Not a cancellation: callers let those pass only when it was
    /// <paramref name="ct"/> that ended the read, and a stall is an ordinary failure of the download.
    /// </summary>
    public static async ValueTask<int> ReadAsync(Stream body, Memory<byte> buffer, TimeSpan idleTimeout, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(idleTimeout);
        try
        {
            return await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (idle.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The download stalled: no data arrived for {idleTimeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} seconds.", ex);
        }
    }
}
