using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Service.Cloud;

/// <summary>
/// The cloud commands this device has already carried out, kept in the state directory. The server hands a command out
/// again until a report acknowledges it, and a device whose reporting is switched off never sends one, so without this
/// record every restart of the service would carry the same commands out once more. Bounded: the newest
/// <see cref="Capacity"/> ids are kept.
/// </summary>
public sealed class ProcessedCommands
{
    public const int Capacity = 500;

    private readonly ILogger _logger;
    private readonly string _path;
    private readonly List<Guid> _ids = [];

    public ProcessedCommands(ILogger logger, string stateDirectory)
    {
        _logger = logger;
        _path = Path.Combine(stateDirectory, "cloud-commands.json");
        try
        {
            if (File.Exists(_path)) _ids.AddRange((JsonSerializer.Deserialize<List<Guid>>(File.ReadAllText(_path)) ?? []).TakeLast(Capacity));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The list of processed cloud commands at {Path} could not be read; starting a new one", _path);
        }
    }

    public string FilePath => _path;

    /// <summary>
    /// Records a command; false when it was carried out before. Written to disk before the command runs, because a command
    /// can end this very process (an agent update).
    /// </summary>
    public bool Add(Guid commandId)
    {
        if (_ids.Contains(commandId)) return false;
        _ids.Add(commandId);
        if (_ids.Count > Capacity) _ids.RemoveRange(0, _ids.Count - Capacity);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_ids));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The list of processed cloud commands could not be written to {Path}", _path);
        }
        return true;
    }
}
