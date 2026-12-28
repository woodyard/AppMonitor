using System.Text.Json;
using System.Text.Json.Serialization;
using Arkimentum.AppMonitor.Models;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Service.State;

public sealed class ServiceState
{
    /// <summary>
    /// The tracked updates. Adding or removing entries is done on a copy that then replaces the whole dictionary, because
    /// state messages and reports enumerate it on other threads without the policy lock.
    /// </summary>
    public Dictionary<string, PendingUpdate> Updates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset? LastScanUtc { get; set; }
    public DateTimeOffset? NextScanUtc { get; set; }
    public string? LastScanSummary { get; set; }

    /// <summary>
    /// What the last check found for every configured application, keyed like <see cref="PendingUpdate.Key"/>
    /// (app, context and - for per-user installs - the user's SID). Added after 1.1.4 and additive: a state file
    /// written by an older service simply has none, and the first scan fills it in. It is what lets the tray list
    /// only the applications that actually exist on this device instead of the whole configuration.
    /// </summary>
    public Dictionary<string, AppPresence> AppPresence { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Finished install attempts, newest first, at most <see cref="State.InstallHistory.MaxEntries"/> (added after
    /// 1.1.20 and additive: an older state file has none). Kept apart from <see cref="Updates"/>, whose installed entries
    /// are purged after the retention period. Replaced as a whole on every append, never edited in place, because the
    /// state message is built from it on pipe threads without the policy lock.
    /// </summary>
    public List<InstallHistoryEntry> InstallHistory { get; set; } = [];

    /// <summary>
    /// Set once the history has been rebuilt from the service log (for installs made before the history existed), so
    /// the backfill runs a single time per device.
    /// </summary>
    public bool InstallHistoryBackfilled { get; set; }
}

/// <summary>
/// Persists <see cref="ServiceState"/> as JSON so deadlines and deferrals survive restarts: written to a temporary file,
/// flushed to disk and moved over the old one, which is kept as <c>state.json.bak</c>. A state file that cannot be read is
/// put aside as <c>state.json.unreadable</c> and the backup is used instead, so one bad write (a power loss) does not cost
/// every deadline, deferral and hold. A state file that is simply not there means a fresh start, backup or not: removing
/// it is how the state is reset by hand.
/// </summary>
public sealed class StateStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ILogger<StateStore> _logger;
    private readonly object _lock = new();

    public StateStore(ILogger<StateStore> logger) => _logger = logger;

    public static string PathFor(AgentSettings settings) => Path.Combine(settings.StateDirectory, "state.json");

    /// <summary>The state as it was before the last save.</summary>
    public static string BackupPathFor(AgentSettings settings) => PathFor(settings) + ".bak";

    /// <summary>Where a state file that could not be read is kept for a look at it (the last one only).</summary>
    public static string UnreadablePathFor(AgentSettings settings) => PathFor(settings) + ".unreadable";

    /// <summary>The state file could not be read nor put aside: the next save must not turn it into the backup.</summary>
    private bool _skipNextBackup;

    /// <param name="readOnly">
    /// For the one-shot command-line modes, which run next to the service that owns these files: nothing is put aside,
    /// restored or cleaned up.
    /// </param>
    public ServiceState Load(AgentSettings settings, bool readOnly = false)
    {
        var path = PathFor(settings);
        if (!readOnly) DeleteLeftoverTempFiles(path);
        if (!File.Exists(path)) return new ServiceState();
        try { return Read(path, readOnly); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load state from {Path}; trying the state before its last save", path);
        }

        if (!readOnly) PutAside(path, UnreadablePathFor(settings));
        var backup = BackupPathFor(settings);
        try
        {
            if (File.Exists(backup))
            {
                var state = Read(backup, readOnly);
                // Back in its place at once: a service that stops before its first save must not find no state at all.
                if (!readOnly && !File.Exists(path))
                {
                    try { File.Copy(backup, path); }
                    catch (Exception ex) { _logger.LogDebug(ex, "Could not restore {Path} from its backup; the next save writes it", path); }
                }
                return state;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load state from {Path} either", backup);
        }
        _logger.LogWarning("No readable state in {Directory}; starting empty", settings.StateDirectory);
        return new ServiceState();
    }

    private ServiceState Read(string path, bool readOnly)
    {
        var state = JsonSerializer.Deserialize<ServiceState>(ReadText(path), Json) ?? new ServiceState();
        state.Updates = new Dictionary<string, PendingUpdate>(state.Updates, StringComparer.OrdinalIgnoreCase);
        state.AppPresence = new Dictionary<string, AppPresence>(state.AppPresence, StringComparer.OrdinalIgnoreCase);
        state.InstallHistory = InstallHistory.Normalize(state.InstallHistory);
        foreach (var u in state.Updates.Values)
        {
            // An install that was in flight when the service stopped cannot be trusted; one in a user's session may have gone
            // on without the service, so the next scan has to look first. (Read only, the service that waits for it still runs.)
            Policy.PolicyEngine.ReleaseInterrupted(u, readOnly ? null : DateTimeOffset.UtcNow);
            // Nor can its progress: it describes an installer that is gone.
            Policy.PolicyEngine.ClearInstallProgress(u);
            // A countdown to a forced close ran on while nobody could see it, or close anything: it is announced again, with
            // the whole grace period (PolicyEngine.ClearLostCountdown).
            u.ForceCloseAtUtc = null;
        }
        _logger.LogInformation("Loaded state from {Path}: {Count} tracked update(s), {Presence} known application(s)",
            path, state.Updates.Count, state.AppPresence.Count);
        return state;
    }

    /// <summary>Reads the file, trying again for about a second while something else (a backup, a virus scan) has it open.</summary>
    private static string ReadText(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (IOException ex) when (attempt < 5 && ex is not (FileNotFoundException or DirectoryNotFoundException)) { Thread.Sleep(250); }
        }
    }

    private void PutAside(string path, string aside)
    {
        try
        {
            ClearReadOnly(aside);
            File.Move(path, aside, overwrite: true);
            _logger.LogWarning("The state file that could not be read is kept as {Path}", aside);
        }
        catch (Exception ex)
        {
            _skipNextBackup = true;
            _logger.LogWarning(ex, "Could not put the unreadable {Path} aside; the next save replaces it", path);
        }
    }

    /// <summary>Temporary files of a save that was cut off (only this store's own: the folder holds other files too).</summary>
    private void DeleteLeftoverTempFiles(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path)!;
            if (!Directory.Exists(directory)) return;
            var name = Path.GetFileName(path);
            foreach (var file in Directory.EnumerateFiles(directory, name + ".*.tmp").Append(path + ".tmp").Where(File.Exists).ToList())
            {
                try { File.Delete(file); }
                catch (Exception ex) { _logger.LogDebug(ex, "Could not delete the leftover {Path}", file); }
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Could not look for leftover temporary state files"); }
    }

    /// <summary>Keeps the file about to be replaced as the backup. Best effort: a save never fails for want of a backup.</summary>
    private void KeepPrevious(string path, string backup)
    {
        if (_skipNextBackup) { _skipNextBackup = false; return; }
        try
        {
            if (!File.Exists(path)) return;
            ClearReadOnly(backup);
            File.Copy(path, backup, overwrite: true);
            ClearReadOnly(backup); // copied along with the file
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Could not keep the previous state as {Path}", backup); }
    }

    private static void ClearReadOnly(string path)
    {
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
    }

    /// <summary>Writes the text and has Windows put it on the disk before this returns.</summary>
    private static void WriteFlushed(string path, string text, FileMode mode)
    {
        using var stream = new FileStream(path, mode, FileAccess.Write, FileShare.None);
        stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
        stream.Flush(flushToDisk: true);
    }

    public void Save(AgentSettings settings, ServiceState state)
    {
        var path = PathFor(settings);
        lock (_lock)
        {
            // A name of its own for every save, and never an existing file.
            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                var json = JsonSerializer.Serialize(state, Json);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                WriteFlushed(tmp, json, FileMode.CreateNew);
                KeepPrevious(path, BackupPathFor(settings));
                try
                {
                    File.Move(tmp, path, overwrite: true);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // Replacing the file can be refused while the old one is open elsewhere or carries the read-only
                    // attribute (seen after a self-update: every save failed with "access denied" although the same
                    // account had written the file minutes before, and the ACL was correct). Losing deadlines and
                    // deferrals is worse than a non-atomic write, so fall back to writing in place - after making sure
                    // this thread really is the service account and saying what the file looks like.
                    var wasImpersonating = Arkimentum.AppMonitor.Native.ImpersonationGuard.RevertIfImpersonating(_logger, "state save");
                    Describe(path, ex, wasImpersonating);
                    if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                    if (wasImpersonating) File.Move(tmp, path, overwrite: true);
                    else WriteFlushed(path, json, FileMode.Create);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not save state to {Path}", path);
            }
            finally
            {
                // Gone after a move; left behind by the in-place write and by a save that failed.
                try { File.Delete(tmp); } catch { /* the next start cleans it up */ }
            }
        }
    }

    private bool _describedReplaceFailure;

    /// <summary>Logs, once per process, why the atomic replace was refused: attributes, owner and access rules of the file.</summary>
    private void Describe(string path, Exception ex, bool wasImpersonating)
    {
        if (_describedReplaceFailure) return;
        _describedReplaceFailure = true;
        try
        {
            var info = new FileInfo(path);
            var security = info.GetAccessControl();
            var owner = security.GetOwner(typeof(System.Security.Principal.NTAccount))?.Value ?? "?";
            var rules = security.GetAccessRules(true, true, typeof(System.Security.Principal.NTAccount))
                .Cast<System.Security.AccessControl.FileSystemAccessRule>()
                .Select(r => $"{r.IdentityReference.Value}:{r.AccessControlType}:{r.FileSystemRights}");
            _logger.LogWarning(ex, "Replacing {Path} was refused ({Message}); {Action}. Thread identity now: {Identity}; was impersonating: {Impersonating}. Attributes={Attributes}, owner={Owner}, rules=[{Rules}]",
                path, ex.Message, wasImpersonating ? "retrying as the service account" : "writing it in place instead",
                Arkimentum.AppMonitor.Native.ImpersonationGuard.DescribeCurrentIdentity(), wasImpersonating, info.Attributes, owner, string.Join("; ", rules));
        }
        catch (Exception inner)
        {
            _logger.LogWarning(ex, "Replacing {Path} was refused ({Message}); writing it in place instead (details unavailable: {Inner})", path, ex.Message, inner.Message);
        }
    }
}
