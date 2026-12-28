namespace Arkimentum.AppMonitor.Admin.Services;

/// <summary>
/// Asks before the Connect page takes the session away from the organization whose configuration is being edited: the
/// unpublished changes belong to that organization and are gone with it. Applications added on the Inventory page are such
/// changes too, and going from there to the Connect page asks nothing, so the question has to come here.
/// <para>
/// Choosing the same organization again, or connecting to the same server, takes nothing away and asks nothing.
/// </para>
/// </summary>
/// <param name="confirmLeave">Asks when there are unpublished changes; true when there are none or they may go.</param>
public sealed class OrganizationLeaveGuard(CloudSession session, Func<bool> confirmLeave)
{
    /// <summary>Whether the session may be pointed at this server. A server that does not answer is a way out as well.</summary>
    public bool MayConnect(string serverUrl) => !session.LeavesServer(serverUrl) || confirmLeave();

    public bool MaySelect(Guid organizationId) => !session.LeavesOrganization(organizationId) || confirmLeave();

    /// <summary>Whether a new organization may be created, which is then selected. Asked before it exists.</summary>
    public bool MayCreate() => session.OrganizationId is null || confirmLeave();

    public bool MaySignOut() => session.OrganizationId is null || confirmLeave();
}
