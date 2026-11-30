namespace Arkimentum.AppMonitor.Native;

/// <summary>
/// The processes an update waits for, as <see cref="Models.PendingUpdate.ProcessNames"/> lists them: plain names
/// ("pwsh", "chrome.exe"), which match a process of that name anywhere, and full executable paths
/// (<c>C:\Program Files\Git\usr\bin\grep.exe</c>), which match only a process running that very file. Path entries are what
/// the agent learns from an installer that refused to run while processes used its files (see
/// <see cref="Providers.InstallFailureClassifier.ParseProcessesInUse"/>): such names are as generic as "grep" or "tail", and
/// closing every grep on the device (MSYS2's, Cygwin's) for Git's update would be wrong. Pure apart from the image-path
/// delegate, so the rule is testable.
/// </summary>
public sealed class ProcessSelector
{
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _pathsByName = new(StringComparer.OrdinalIgnoreCase);

    public ProcessSelector(IEnumerable<string>? entries)
    {
        var list = new List<string>();
        foreach (var raw in entries ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var entry = raw.Trim();
            if (IsPathEntry(entry))
            {
                var name = Path.GetFileNameWithoutExtension(entry);
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!_pathsByName.TryGetValue(name, out var paths)) _pathsByName[name] = paths = [];
                if (!paths.Contains(entry, StringComparer.OrdinalIgnoreCase)) { paths.Add(entry); list.Add(entry); }
            }
            else
            {
                var name = ProcessHelper.Normalize(entry);
                if (name.Length > 0 && _names.Add(name)) list.Add(name);
            }
        }
        Entries = list;
    }

    /// <summary>Every entry once: plain names normalized (no ".exe"), path entries as given.</summary>
    public IReadOnlyList<string> Entries { get; }

    public bool IsEmpty => Entries.Count == 0;

    /// <summary>A full path with a drive or a UNC root, not a bare name.</summary>
    public static bool IsPathEntry(string entry) =>
        entry.IndexOfAny(['\\', '/']) >= 0 && Path.IsPathFullyQualified(entry);

    /// <summary>
    /// The entry a process of <paramref name="processName"/> matches, or null: its plain name when that is listed, else a
    /// path entry equal to the process's image path. <paramref name="imagePath"/> is only asked when a path entry has the
    /// process's name.
    /// </summary>
    public string? Matches(string processName, Func<string?> imagePath)
    {
        var name = ProcessHelper.Normalize(processName);
        if (_names.Contains(name)) return name;
        if (!_pathsByName.TryGetValue(name, out var paths)) return null;
        var image = imagePath();
        if (string.IsNullOrWhiteSpace(image)) return null;
        return paths.FirstOrDefault(p => string.Equals(p, image.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The entries to close for <paramref name="runningNames"/> (process names as a detection reported them, "grep"): the
    /// path entries of that name, or the name itself when it is listed plainly or not at all. So a close request carries the
    /// qualified entry and closes only what the detection found. Pure.
    /// </summary>
    public static IReadOnlyList<string> Qualify(IEnumerable<string> runningNames, IEnumerable<string>? entries)
    {
        var selector = new ProcessSelector(entries);
        var result = new List<string>();
        foreach (var raw in runningNames)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var name = ProcessHelper.Normalize(raw.Trim());
            var add = !selector._names.Contains(name) && selector._pathsByName.TryGetValue(name, out var paths) ? paths : [name];
            foreach (var entry in add)
                if (!result.Contains(entry, StringComparer.OrdinalIgnoreCase)) result.Add(entry);
        }
        return result;
    }

    /// <summary>"grep" for a path entry, the entry itself for a name: what a user is shown.</summary>
    public static string DisplayName(string entry) =>
        IsPathEntry(entry.Trim()) ? Path.GetFileNameWithoutExtension(entry.Trim()) : ProcessHelper.Normalize(entry);
}
