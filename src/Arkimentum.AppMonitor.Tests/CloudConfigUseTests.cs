using System.Security.Principal;
using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>The cached organization configuration counts only for the organization the device is configured for and enrolled with.</summary>
public sealed class CloudConfigUseTests : IDisposable
{
    private const string Url = "https://api.example.invalid";
    private static readonly Guid Organization = Guid.NewGuid();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "AppMonitorTests", Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_directory, true); } catch { } }

    private static CachedCloudConfig Cached(Guid? organization = null) =>
        new() { OrganizationId = organization ?? Organization, ConfigVersion = "1", Settings = new SettingsDocument() };

    private static DeviceCredential Credential(Guid? organization = null, string url = Url) =>
        new() { OrganizationId = organization ?? Organization, DeviceId = Guid.NewGuid(), DeviceKey = "k", ServerUrl = url };

    [Fact]
    public void Used_when_configured_enrolled_and_cached_agree()
    {
        Assert.Null(CloudConfigCache.RejectionReason(Cached(), Credential(), Url, Organization.ToString("D")));
        Assert.Null(CloudConfigCache.RejectionReason(Cached(), Credential(url: Url + "/"), Url.ToUpperInvariant() + "/", Organization.ToString("B")));
    }

    [Fact]
    public void Not_used_when_any_of_them_differs_or_is_missing()
    {
        var id = Organization.ToString();
        Assert.NotNull(CloudConfigCache.RejectionReason(Cached(), null, Url, id));
        Assert.NotNull(CloudConfigCache.RejectionReason(Cached(), Credential(), "", id));
        Assert.NotNull(CloudConfigCache.RejectionReason(Cached(), Credential(), Url, ""));
        Assert.NotNull(CloudConfigCache.RejectionReason(Cached(Guid.NewGuid()), Credential(), Url, id));
        Assert.NotNull(CloudConfigCache.RejectionReason(Cached(), Credential(Guid.NewGuid()), Url, id));
        Assert.NotNull(CloudConfigCache.RejectionReason(Cached(), Credential(url: "https://other.example.invalid"), Url, id));
    }

    [Fact]
    public void A_rejected_configuration_reads_as_none_until_the_reason_is_gone()
    {
        string? reason = "not enrolled";
        var cache = new CloudConfigCache(NullLogger<CloudConfigCache>.Instance, _directory, _ => reason);
        cache.Save(new DeviceConfigResponse { OrganizationId = Organization, OrganizationName = "o", ConfigVersion = "7", Settings = new SettingsDocument() });
        Assert.Null(cache.Load());
        Assert.Null(cache.CurrentSettings());
        reason = null;
        Assert.Equal("7", cache.Load()?.ConfigVersion);
        // Without a rule (the admin console, --user-config testing) it is returned as it is.
        Assert.Equal("7", new CloudConfigCache(NullLogger<CloudConfigCache>.Instance, _directory).Load()?.ConfigVersion);
        Assert.Single(Directory.GetFiles(_directory));
        // A rule that fails is no permission.
        Assert.Null(new CloudConfigCache(NullLogger<CloudConfigCache>.Instance, _directory, _ => throw new InvalidOperationException("x")).Load());
    }

    [Fact]
    public void Credential_is_stored_restricted_and_reread_only_when_it_changes()
    {
        var store = new DeviceCredentialStore(NullLogger<DeviceCredentialStore>.Instance, _directory);
        Assert.Null(store.Current());
        var credential = Credential();
        store.Save(credential);

        Assert.Equal(credential.DeviceId, store.Current()?.DeviceId);
        Assert.Same(store.Current(), store.Current());
        Assert.Equal(credential.DeviceId, store.Load()?.DeviceId);
        var acl = new FileInfo(store.Path_).GetAccessControl();
        Assert.True(acl.AreAccessRulesProtected);
        using var identity = WindowsIdentity.GetCurrent();
        var allowed = new[] { "S-1-5-18", "S-1-5-32-544", identity.User!.Value };
        Assert.All(acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>(),
            r => Assert.Contains(r.IdentityReference.Value, allowed));
        Assert.Single(Directory.GetFiles(_directory));

        store.Delete();
        Assert.Null(store.Current());
    }
}
