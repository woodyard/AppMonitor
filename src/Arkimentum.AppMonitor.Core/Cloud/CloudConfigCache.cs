using System.Text.Json;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Security;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Cloud;

/// <summary>The last organization configuration fetched from the cloud, kept on disk so it survives restarts and offline periods.</summary>
public sealed class CachedCloudConfig
{
    public required Guid OrganizationId { get; set; }
    public string? OrganizationName { get; set; }
    public required string ConfigVersion { get; set; }
    public DateTimeOffset FetchedUtc { get; set; }
    public DateTimeOffset? UpdatedUtc { get; set; }
    public string? UpdatedBy { get; set; }
    public required SettingsDocument Settings { get; set; }
}

/// <summary>
/// Stores the organization configuration under the state directory (<c>cloud-config.json</c>). The configuration reader
/// layers it between the policy key and the local preferences; see <see cref="RegistryConfigurationReader"/>.
/// </summary>
public sealed class CloudConfigCache
{
    private readonly ILogger _logger;
    private readonly string _path;
    private readonly object _lock = new();
    private CachedCloudConfig? _memory;
    private DateTime _memoryStamp;
    private readonly Func<CachedCloudConfig, string?>? _rejection;
    private string? _loggedRejection;

    /// <param name="rejection">
    /// Why the cached configuration must not be used here (see <see cref="RejectionReason"/>), or null when it may; asked at
    /// every <see cref="Load"/>. Without it whatever is cached is returned, which is what the admin console shows.
    /// </param>
    public CloudConfigCache(ILogger<CloudConfigCache> logger, string stateDirectory, Func<CachedCloudConfig, string?>? rejection = null)
    {
        _logger = logger;
        _rejection = rejection;
        _path = Path.Combine(stateDirectory, "cloud-config.json");
    }

    public string FilePath => _path;

    /// <summary>
    /// The cached configuration belongs to the organization this device is configured for and enrolled with. Anything else -
    /// left from an earlier organization, or not from the cloud at all - is no configuration for this device; the next poll
    /// fetches the right one. The enrollment does not need the network, so an offline start keeps its configuration. Pure.
    /// </summary>
    public static string? RejectionReason(CachedCloudConfig cached, DeviceCredential? credential, string? configuredServerUrl, string? configuredOrganizationId)
    {
        if (string.IsNullOrWhiteSpace(configuredServerUrl) || !Guid.TryParse(configuredOrganizationId, out var organization)) return "no cloud organization is configured";
        if (credential is null) return "the device is not enrolled";
        if (cached.OrganizationId != organization) return $"it belongs to organization {cached.OrganizationId}, not to the configured {organization}";
        if (credential.OrganizationId != organization) return $"the device is enrolled with organization {credential.OrganizationId}, not with the configured {organization}";
        return string.Equals(credential.ServerUrl.TrimEnd('/'), configuredServerUrl.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            ? null
            : $"the device is enrolled with {credential.ServerUrl}, not with the configured {configuredServerUrl}";
    }

    /// <summary>Returns the cached configuration, or null when there is none or it may not be used here. Cheap: re-reads the file only when its timestamp changed.</summary>
    public CachedCloudConfig? Load()
    {
        var cached = Read();
        if (cached is null || _rejection is null) return cached;
        string? reason;
        try { reason = _rejection(cached); }
        catch (Exception ex) { reason = "it could not be checked: " + ex.Message; }
        if (reason is not null && reason != _loggedRejection)
            _logger.LogWarning("The cached organization configuration {Version} at {Path} is not used: {Reason}", cached.ConfigVersion, _path, reason);
        _loggedRejection = reason;
        return reason is null ? cached : null;
    }

    private CachedCloudConfig? Read()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_path)) { _memory = null; return null; }
                var stamp = File.GetLastWriteTimeUtc(_path);
                if (_memory is not null && stamp == _memoryStamp) return _memory;
                _memory = JsonSerializer.Deserialize<CachedCloudConfig>(File.ReadAllText(_path), CloudJson.Options);
                _memoryStamp = stamp;
                return _memory;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Cached organization configuration at {Path} is unreadable and will be ignored", _path);
                return null;
            }
        }
    }

    public void Save(DeviceConfigResponse response)
    {
        var cached = new CachedCloudConfig
        {
            OrganizationId = response.OrganizationId,
            OrganizationName = response.OrganizationName,
            ConfigVersion = response.ConfigVersion,
            FetchedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = response.UpdatedUtc,
            UpdatedBy = response.UpdatedBy,
            Settings = response.Settings,
        };
        lock (_lock)
        {
            AtomicFile.Write(_path, JsonSerializer.SerializeToUtf8Bytes(cached, CloudJson.Options));
            _memory = cached;
            _memoryStamp = File.GetLastWriteTimeUtc(_path);
        }
        _logger.LogInformation("Organization configuration {Version} from {Org} cached ({Globals} global value(s), {Apps} app(s))",
            response.ConfigVersion, response.OrganizationName, response.Settings.Global.Count, response.Settings.Apps.Count);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _memory = null;
            try { if (File.Exists(_path)) File.Delete(_path); } catch (Exception ex) { _logger.LogWarning(ex, "Could not delete {Path}", _path); }
        }
    }

    /// <summary>Settings document for the configuration reader's cloud layer, or null when nothing is cached.</summary>
    public SettingsDocument? CurrentSettings() => Load()?.Settings;
}
