using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Arkimentum.AppMonitor.Security;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Cloud;

public sealed class DeviceCredential
{
    public required Guid OrganizationId { get; set; }
    public required Guid DeviceId { get; set; }
    public required string DeviceKey { get; set; }
    public required string ServerUrl { get; set; }
    public string? OrganizationName { get; set; }
    public DateTimeOffset EnrolledUtc { get; set; }
}

/// <summary>
/// Persists the device credential returned by enrollment, DPAPI-protected for the machine (LocalMachine scope) and
/// stored in a file that only SYSTEM and Administrators can read. Lives in the state directory (ProgramData).
/// </summary>
public sealed class DeviceCredentialStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Arkimentum.AppMonitor.DeviceCredential.v1");
    private readonly ILogger _logger;
    private readonly string _path;
    private readonly object _currentLock = new();
    private DeviceCredential? _current;
    private DateTime? _currentStamp;

    public DeviceCredentialStore(ILogger<DeviceCredentialStore> logger, string stateDirectory)
    {
        _logger = logger;
        _path = Path.Combine(stateDirectory, "device.credential");
    }

    public string Path_ => _path;

    /// <summary>
    /// As <see cref="Load"/>, but reads and decrypts the file only when it has changed, for a caller that asks at every
    /// configuration read.
    /// </summary>
    public DeviceCredential? Current()
    {
        lock (_currentLock)
        {
            DateTime? stamp = File.Exists(_path) ? File.GetLastWriteTimeUtc(_path) : null;
            if (stamp is null) _current = null;
            else if (stamp != _currentStamp || _current is null) _current = Load();
            _currentStamp = stamp;
            return _current;
        }
    }

    public DeviceCredential? Load()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            var protectedBytes = File.ReadAllBytes(_path);
            var json = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.LocalMachine);
            return JsonSerializer.Deserialize<DeviceCredential>(json, CloudJson.Options);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Device credential at {Path} could not be read; the device will re-enroll", _path);
            return null;
        }
    }

    public void Save(DeviceCredential credential)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(credential, CloudJson.Options);
        var protectedBytes = ProtectedData.Protect(json, Entropy, DataProtectionScope.LocalMachine);
        try
        {
            // Restricted from its creation on, so there is no moment at which the content is in a file others may read.
            AtomicFile.Write(_path, protectedBytes, RestrictedSecurity());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Without a credential the device would enroll again at every start, so it is stored even so.
            _logger.LogWarning(ex, "Could not store {Path} with access for SYSTEM and administrators only; it gets the permissions of its folder", _path);
            AtomicFile.Write(_path, protectedBytes);
        }
        _logger.LogInformation("Device credential stored at {Path} (device {DeviceId}, organization {OrganizationId})", _path, credential.DeviceId, credential.OrganizationId);
    }

    public void Delete()
    {
        try { if (File.Exists(_path)) File.Delete(_path); } catch (Exception ex) { _logger.LogWarning(ex, "Could not delete {Path}", _path); }
    }

    /// <summary>
    /// SYSTEM and Administrators. A process that is neither (<c>--user-config</c> testing) adds its own user, who must keep
    /// access to what it wrote; an elevated administrator has it through the group and leaves no personal entry behind.
    /// </summary>
    private static FileSecurity RestrictedSecurity()
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, AccessControlType.Allow));
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem && identity.Groups?.Contains(administrators) != true && identity.User is not null)
            acl.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
        return acl;
    }
}
