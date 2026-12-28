namespace Arkimentum.AppMonitor.Providers;

/// <summary>
/// The installer versions the mislabeled-package check has read, by installer URL (see
/// <see cref="WingetProvider.CheckInstallerVersionAsync"/>). One instance serves the whole process
/// (<see cref="Shared"/>): every install turn makes a provider of its own, and an update can come to its turn every ten
/// minutes while Windows Installer is busy. A URL is no proof of its content - some vendors publish every release under the
/// same one, and a manifest can be out before the file - so a version is only good for <see cref="VersionLifetime"/>. A
/// read that gave no version is no answer: it is only remembered for <see cref="FailureLifetime"/>, so that not every turn
/// downloads up to <see cref="InstallerVersionProbe.MaxBytes"/> again for nothing.
/// </summary>
internal sealed class InstallerVersionCache(TimeProvider? time = null)
{
    /// <summary>How long a version that was read counts.</summary>
    internal static readonly TimeSpan VersionLifetime = TimeSpan.FromHours(4);

    /// <summary>How long the check does without an answer after a read that gave none.</summary>
    internal static readonly TimeSpan FailureLifetime = TimeSpan.FromHours(1);

    private const int MaxEntries = 500;

    /// <summary>The process's cache.</summary>
    internal static InstallerVersionCache Shared { get; } = new();

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, (string? Version, long ReadAt, DateTimeOffset ReadAtUtc)> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the URL was read within the lifetime of what came out; <paramref name="version"/> is null when that was
    /// nothing, and <paramref name="readAtUtc"/> tells whether the user asked since. The lifetime is timed by the monotonic
    /// clock, so a corrected system clock neither keeps nor drops an entry.
    /// </summary>
    public bool TryGet(string url, out string? version, out DateTimeOffset readAtUtc)
    {
        lock (_entries)
        {
            version = null;
            readAtUtc = default;
            if (!_entries.TryGetValue(url, out var entry)) return false;
            if (IsExpired(entry)) { _entries.Remove(url); return false; }
            version = entry.Version;
            readAtUtc = entry.ReadAtUtc;
            return true;
        }
    }

    /// <summary>Records a read. A read that gave nothing never replaces a version that still counts.</summary>
    public void Set(string url, string? version)
    {
        lock (_entries)
        {
            if (version is null && _entries.TryGetValue(url, out var known) && known.Version is not null && !IsExpired(known)) return;
            if (_entries.Count >= MaxEntries)
            {
                foreach (var old in _entries.Where(e => IsExpired(e.Value)).Select(e => e.Key).ToList()) _entries.Remove(old);
                if (_entries.Count >= MaxEntries) _entries.Clear();
            }
            _entries[url] = (version, _time.GetTimestamp(), _time.GetUtcNow());
        }
    }

    private bool IsExpired((string? Version, long ReadAt, DateTimeOffset ReadAtUtc) entry) =>
        _time.GetElapsedTime(entry.ReadAt) >= (entry.Version is null ? FailureLifetime : VersionLifetime);
}
