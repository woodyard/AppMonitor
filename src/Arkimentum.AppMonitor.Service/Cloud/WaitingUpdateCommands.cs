using System.Text.Json;
using Arkimentum.AppMonitor.Security;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Service.Cloud;

/// <summary>An "Update agent" command from the console that has not been carried out yet.</summary>
public sealed class WaitingUpdateCommand
{
    public required Guid CommandId { get; set; }
    /// <summary>The command's argument: a ceiling for this one update, like AgentTargetVersion.</summary>
    public string? TargetVersion { get; set; }
    public string? IssuedBy { get; set; }
    /// <summary>When this device got it; an administrator may have sent it days before, while the device was off.</summary>
    public DateTimeOffset ReceivedUtc { get; set; }
}

/// <summary>
/// The one "Update agent" command that waits until the device can carry it out, kept in the state directory so a restart
/// does not lose it. It has a file of its own: <see cref="ProcessedCommands"/>' list is also read by older agents, which
/// would throw a list they cannot read away and carry every command in it out once more. An older agent ignores this file.
/// </summary>
public sealed class WaitingUpdateCommands
{
    private readonly ILogger _logger;
    private readonly string _path;
    private readonly object _lock = new();
    private WaitingUpdateCommand? _current;

    public WaitingUpdateCommands(ILogger logger, string stateDirectory)
    {
        _logger = logger;
        _path = Path.Combine(stateDirectory, "cloud-update-command.json");
        try
        {
            if (File.Exists(_path)) _current = JsonSerializer.Deserialize<WaitingUpdateCommand>(File.ReadAllText(_path));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The waiting agent update command at {Path} could not be read and is dropped", _path);
        }
    }

    public string FilePath => _path;

    public WaitingUpdateCommand? Current { get { lock (_lock) return _current; } }

    /// <summary>Keeps a command, also across a restart, and returns the one it takes the place of.</summary>
    public WaitingUpdateCommand? Keep(WaitingUpdateCommand command)
    {
        lock (_lock)
        {
            var superseded = _current is { } old && old.CommandId != command.CommandId ? old : null;
            _current = command;
            try { AtomicFile.Write(_path, JsonSerializer.SerializeToUtf8Bytes(command)); }
            catch (Exception ex) { _logger.LogWarning(ex, "The agent update command could not be written to {Path}; it is lost if the service restarts before it is carried out", _path); }
            return superseded;
        }
    }

    /// <summary>Forgets a command that has been carried out or given up; one that has taken its place meanwhile stays.</summary>
    public void Remove(Guid commandId)
    {
        lock (_lock)
        {
            if (_current?.CommandId != commandId) return;
            _current = null;
            try { File.Delete(_path); }
            catch (Exception ex) { _logger.LogWarning(ex, "The agent update command at {Path} could not be removed; a restarted service may carry it out again", _path); }
        }
    }
}
