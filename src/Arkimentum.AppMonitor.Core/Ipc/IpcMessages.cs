using System.Text.Json;
using System.Text.Json.Serialization;
using Arkimentum.AppMonitor.Models;

namespace Arkimentum.AppMonitor.Ipc;

/// <summary>
/// Messages exchanged between the service (pipe server) and tray agents (pipe clients) as newline-delimited JSON.
/// The "$type" discriminator selects the concrete class.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
// client -> server
[JsonDerivedType(typeof(HelloMessage), "hello")]
[JsonDerivedType(typeof(GetStateMessage), "getState")]
[JsonDerivedType(typeof(RequestScanMessage), "requestScan")]
[JsonDerivedType(typeof(InstallNowMessage), "installNow")]
[JsonDerivedType(typeof(DeferMessage), "defer")]
[JsonDerivedType(typeof(DismissMessage), "dismiss")]
[JsonDerivedType(typeof(UserInstallProgressMessage), "userInstallProgress")]
[JsonDerivedType(typeof(UserInstallResultMessage), "userInstallResult")]
[JsonDerivedType(typeof(UserScanResultMessage), "userScanResult")]
[JsonDerivedType(typeof(UserPackageListResultMessage), "userPackageListResult")]
[JsonDerivedType(typeof(ProcessesClosedMessage), "processesClosed")]
[JsonDerivedType(typeof(RepairPrerequisitesMessage), "repairPrerequisites")]
[JsonDerivedType(typeof(UpdateAgentMessage), "updateAgent")]
[JsonDerivedType(typeof(RequestSystemInstallMessage), "requestSystemInstall")]
[JsonDerivedType(typeof(UserPrefetchResultMessage), "userPrefetchResult")]
// server -> client
[JsonDerivedType(typeof(StateMessage), "state")]
[JsonDerivedType(typeof(NotifyMessage), "notify")]
[JsonDerivedType(typeof(PromptCloseMessage), "promptClose")]
[JsonDerivedType(typeof(RunUserInstallMessage), "runUserInstall")]
[JsonDerivedType(typeof(RunUserScanMessage), "runUserScan")]
[JsonDerivedType(typeof(RunUserPackageListMessage), "runUserPackageList")]
[JsonDerivedType(typeof(CloseProcessesMessage), "closeProcesses")]
[JsonDerivedType(typeof(AckMessage), "ack")]
[JsonDerivedType(typeof(SystemInstallResultMessage), "systemInstallResult")]
[JsonDerivedType(typeof(RegisterPackageMessage), "registerPackage")]
[JsonDerivedType(typeof(RunUserPrefetchMessage), "runUserPrefetch")]
[JsonDerivedType(typeof(DiscardUserPrefetchMessage), "discardUserPrefetch")]
public abstract class IpcMessage
{
    public string MessageId { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset SentUtc { get; set; } = DateTimeOffset.UtcNow;
}

// ------------------------------------------------------------------ client -> server

public enum IpcClientKind
{
    /// <summary>The per-session tray agent: receives notifications, prompts and user-context work.</summary>
    Tray = 0,
    /// <summary>An administrative or diagnostic client: may read state and request scans, never receives user-context work.</summary>
    Admin = 1,
    /// <summary>
    /// Assigned by the service, never sent by a client: one that claims to be more than a tray agent without running elevated
    /// (<see cref="PipeServer.AcceptKind"/>). It may read state like a tray, but gets no user-context work and no admin rights.
    /// </summary>
    Observer = 2,
}

public sealed class HelloMessage : IpcMessage
{
    public int SessionId { get; set; }
    public string? UserSid { get; set; }
    public string? UserName { get; set; }
    public string? AgentVersion { get; set; }
    public IpcClientKind ClientKind { get; set; } = IpcClientKind.Tray;
}

public sealed class GetStateMessage : IpcMessage { }

public sealed class RequestScanMessage : IpcMessage { }

/// <summary>User asked to install one pending update now.</summary>
public sealed class InstallNowMessage : IpcMessage
{
    public required string UpdateKey { get; set; }

    /// <summary>
    /// Optional (added after 1.1.1): the user pressed "Close apps and update", so the service may terminate the
    /// blocking processes the tray agent could not reach - elevated ones, and ones in other sessions. An older
    /// tray never sets it, so an older tray against a newer service keeps the pre-1.2 prompt-and-wait behaviour.
    /// </summary>
    public bool CloseBlockingProcesses { get; set; }

    /// <summary>
    /// Optional (added after 1.1.60), with <see cref="CloseBlockingProcesses"/>: when the user pressed the button. The tray
    /// spends up to half a minute closing before it sends this message, and the user's agreement covers only what ran at
    /// the click (<see cref="Native.CloseRequestScope"/>). An older tray leaves it null and the service takes the time the
    /// message arrived; an older service ignores it.
    /// </summary>
    public DateTimeOffset? CloseRequestedUtc { get; set; }

    /// <summary>
    /// Optional (added in 1.1.53): the user picked this update on its own, so it goes before every other queued install
    /// (<see cref="Models.PendingUpdate.PrioritizedUtc"/>). "Update all" leaves it false; an older service ignores it.
    /// </summary>
    public bool Prioritize { get; set; }
}

public sealed class DeferMessage : IpcMessage
{
    public required string UpdateKey { get; set; }
    public int Minutes { get; set; }
}

/// <summary>User dismissed a non-mandatory notification; it will be shown again after the notification interval.</summary>
public sealed class DismissMessage : IpcMessage
{
    public required string UpdateKey { get; set; }
}

public sealed class UserInstallProgressMessage : IpcMessage
{
    public required string UpdateKey { get; set; }
    public string? Status { get; set; }

    /// <summary>
    /// Optional (added after 1.1.41): the step of the user-context install and how far its download is, which the
    /// service copies onto the pending update (<see cref="PendingUpdate.InstallPhase"/> and the byte counts) and
    /// broadcasts. An older tray sends only <see cref="Status"/>; an older service ignores these.
    /// </summary>
    public InstallPhase? Phase { get; set; }
    public long? DownloadedBytes { get; set; }
    public long? DownloadTotalBytes { get; set; }

    /// <summary>
    /// Optional (added after 1.1.60), from a take-over in the user's session: true right before it removes the installed
    /// copy, false when that copy turned out to be still there. The service keeps <see cref="ReinstallOwed"/> from the first
    /// on, so an install that is cut off in between (sign-out, crash) is not forgotten. Null in every other message.
    /// </summary>
    public bool? RemovingInstall { get; set; }

    /// <summary>What has to be installed again should the install be cut off (with <see cref="RemovingInstall"/> true).</summary>
    public OwedReinstall? ReinstallOwed { get; set; }

    /// <summary>
    /// Optional (added after 1.1.60): the <see cref="RunUserInstallMessage.RequestId"/> of the install, sent once after the
    /// connection was lost and is back while that install still runs. The service then waits for its result instead of
    /// letting a check read the device in the middle of it. Null in every other message; an older service ignores it.
    /// </summary>
    public string? StillRunningRequestId { get; set; }
}

/// <summary>Tray agent reports the outcome of a user-context install requested by the service.</summary>
public sealed class UserInstallResultMessage : IpcMessage
{
    public required string UpdateKey { get; set; }
    public required InstallResult Result { get; set; }

    /// <summary>
    /// The <see cref="RunUserInstallMessage.RequestId"/> this answers (added after 1.1.60), so a late result never settles a
    /// newer attempt. Null from an older agent, or when the service gave none: then only the install that is waiting on this
    /// very connection is meant. An older service ignores it and goes by the key alone.
    /// </summary>
    public string? RequestId { get; set; }
}

/// <summary>Tray agent reports user-context scan results requested by the service.</summary>
public sealed class UserScanResultMessage : IpcMessage
{
    public string? ScanId { get; set; }
    public List<UpdateCheckResult> Results { get; set; } = [];
}

/// <summary>
/// One row of the tray agent's <c>winget list --scope user</c> table. It mirrors <c>WingetRow</c> instead of reusing
/// it, because the wire contract must stay stable even if the parser's record gains members, and because a JSON
/// payload needs settable properties rather than a positional record.
/// </summary>
public sealed class UserPackageRow
{
    public string Name { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Available { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    /// <summary>True when winget printed a shortened (…) cell; such rows cannot be used as package ids.</summary>
    public bool IsTruncated { get; set; }
}

/// <summary>
/// Tray agent reports the packages <c>winget list --scope user</c> knows about in its own session (added after 1.1.8).
/// <see cref="Rows"/> is empty and <see cref="Error"/> set when winget is missing or failed.
/// </summary>
public sealed class UserPackageListResultMessage : IpcMessage
{
    public string ListId { get; set; } = string.Empty;
    public List<UserPackageRow> Rows { get; set; } = [];
    public string? Error { get; set; }
}

/// <summary>Tray agent reports the outcome of a <see cref="CloseProcessesMessage"/>.</summary>
public sealed class ProcessesClosedMessage : IpcMessage
{
    public required string UpdateKey { get; set; }
    /// <summary>Process names still running after the attempt (empty = all closed).</summary>
    public List<string> StillRunning { get; set; } = [];
    /// <summary>True when the user declined (only possible when <see cref="CloseProcessesMessage.Force"/> was false).</summary>
    public bool Declined { get; set; }
}

/// <summary>Admin console asks the service to check and repair prerequisites (winget) now. Ignored from tray clients.</summary>
public sealed class RepairPrerequisitesMessage : IpcMessage { }

/// <summary>
/// A user asked the agent to update itself now instead of waiting for the scheduled check (added after 1.1.1).
/// Tray and admin clients may both send it; the service still owns the update itself (it downloads, verifies and
/// starts the installer as SYSTEM). An older service does not know the type and simply logs it as ignored.
/// </summary>
public sealed class UpdateAgentMessage : IpcMessage
{
    /// <summary>True: only read the feed and report what it says. False: install the release when it is newer.</summary>
    public bool CheckOnly { get; set; }
}

/// <summary>
/// During a user-context install the service asked for (<see cref="RunUserInstallMessage"/>), the tray agent asks the
/// service to install the package for all users instead (added after 1.1.37): winget offers the user's session no
/// installer it may run, and the installed copy is an MSIX package (see
/// <see cref="Providers.SystemInstallHandOverRequest"/>). The service checks that the install is pending for this very
/// connection and that the id is one of the update's own, acknowledges with an <see cref="AckMessage"/>, runs the
/// install as SYSTEM, and answers with a <see cref="SystemInstallResultMessage"/> (or answers only with that when it
/// refuses). An older service does not know the discriminator and never answers, so the tray gives up after its
/// acknowledgement timeout.
/// </summary>
public sealed class RequestSystemInstallMessage : IpcMessage
{
    public required string UpdateKey { get; set; }
    public required string WingetId { get; set; }
    public required string PackageFamilyName { get; set; }
    /// <summary>The highest MSIX package version registered for the user before the hand-over, when known.</summary>
    public string? UserPackageVersion { get; set; }
    /// <summary>
    /// Optional (added in 1.1.50): the user's own MSIX installer was refused because it needs administrator rights, so the
    /// service provisions winget's MSIX installer for all users instead of an unscoped install (see
    /// <see cref="Providers.SystemInstallHandOverRequest.MsixInstaller"/>).
    /// </summary>
    public bool MsixInstaller { get; set; }
}

/// <summary>
/// The tray agent's answer to a <see cref="RunUserPrefetchMessage"/> (added after 1.1.58): where the installer lies now, or
/// why it could not be downloaded ahead. The agent first acknowledges the request with an <see cref="AckMessage"/>
/// (<see cref="AckMessage.InReplyTo"/> = the request's id), so the service can tell an agent that downloads from an older
/// one that ignores the message.
/// </summary>
public sealed class UserPrefetchResultMessage : IpcMessage
{
    /// <summary>The <see cref="IpcMessage.MessageId"/> of the request.</summary>
    public string? InReplyTo { get; set; }
    public string UpdateKey { get; set; } = string.Empty;
    public InstallerPrefetchResult Result { get; set; } = new();
}

// ------------------------------------------------------------------ server -> client

/// <summary>Full snapshot of updates relevant to the receiving session (system updates + that user's updates).</summary>
public sealed class StateMessage : IpcMessage
{
    public List<PendingUpdate> Updates { get; set; } = [];
    public DateTimeOffset? LastScanUtc { get; set; }
    public DateTimeOffset? NextScanUtc { get; set; }
    public bool ScanInProgress { get; set; }
    public string? ServiceVersion { get; set; }
    public SettingsSummary Settings { get; set; } = new();

    /// <summary>
    /// Optional (added after 1.1.1): what the agent's self-updater last concluded, so the tray and the console can
    /// show the agent's own update state and offer to update now. Null from an older service - the client then
    /// shows the plain version without the status line or the buttons.
    /// </summary>
    public AgentUpdateStatus? AgentUpdate { get; set; }

    /// <summary>
    /// Optional (added after 1.1.20): the most recent finished installs this client may see, newest first - machine-wide
    /// ones for everyone, per-user ones only for their own user - at most 10. Null from an older service; the tray then
    /// shows its "Recent updates" list as empty.
    /// </summary>
    public List<InstallHistoryEntry>? RecentInstalls { get; set; }
}

/// <summary>The self-updater's last outcome, as the service reports it to its clients.</summary>
public sealed class AgentUpdateStatus
{
    /// <summary>The version of the service that is running right now.</summary>
    public string RunningVersion { get; set; } = string.Empty;

    /// <summary>The version the feed offers, when a check has resolved a manifest; null when no check has succeeded.</summary>
    public string? LatestVersion { get; set; }

    /// <summary>True when <see cref="LatestVersion"/> is newer than <see cref="RunningVersion"/>.</summary>
    public bool UpdateAvailable { get; set; }

    /// <summary>True while a check or an install of the agent itself is running (the agent restarts by itself).</summary>
    public bool InProgress { get; set; }

    /// <summary>When the last check ran; null until one has.</summary>
    public DateTimeOffset? LastCheckUtc { get; set; }

    /// <summary>Why the last check or update failed, when it did.</summary>
    public string? LastError { get; set; }

    /// <summary>The effective <c>AgentAutoUpdate</c>: false means the administrator owns the binaries and requests are refused.</summary>
    public bool Enabled { get; set; }
}

public sealed class SettingsSummary
{
    public int ScanIntervalMinutes { get; set; }
    public int NotificationIntervalMinutes { get; set; }
    /// <summary>Optional (added after 1.1.1): lets the tray collapse a burst of "update available" toasts in Quiet mode. An older service omits it and the tray assumes the default.</summary>
    public NotificationMode NotificationMode { get; set; } = NotificationMode.Quiet;
    public bool WingetEnabled { get; set; }
    public bool WebSourcesEnabled { get; set; }
    public bool NotificationsEnabled { get; set; }
    public string LogDirectory { get; set; } = string.Empty;
    public string LogLevel { get; set; } = string.Empty;
    /// <summary>
    /// How many of the configured applications apply to the receiving session: machine-wide installs for everyone,
    /// per-user installs only for that connection's user. Always the length of <see cref="MonitoredApps"/>.
    /// </summary>
    public int MonitoredAppCount { get; set; }

    /// <summary>
    /// The applications found installed for the receiving session, by display name. Before the first scan has
    /// produced any result the service falls back to every enabled application, so the panel is never empty.
    /// </summary>
    public List<string> MonitoredApps { get; set; } = [];

    /// <summary>
    /// Optional (added after 1.1.4): every enabled application in the configuration, whether or not it is installed
    /// here, so a client can say "3 of 12 monitored applications apply to this device". 0 from an older service -
    /// the client then treats <see cref="MonitoredAppCount"/> as the whole story, which is what it used to be.
    /// </summary>
    public int ConfiguredAppCount { get; set; }
    public DateTimeOffset LoadedAtUtc { get; set; }
    /// <summary>Last prerequisite (winget) check result; null until the first check ran.</summary>
    public Prerequisites.PrerequisiteStatus? Prerequisites { get; set; }

    // ---- organization (cloud) connection, so the tray can tell the user who manages the device ----
    /// <summary>True when CloudServerUrl is configured, whether or not the device has enrolled yet.</summary>
    public bool CloudConfigured { get; set; }
    /// <summary>True once the device holds a device credential for the organization.</summary>
    public bool CloudEnrolled { get; set; }
    /// <summary>Display name of the organization, as the server reported it at enrollment or with the last configuration.</summary>
    public string? OrganizationName { get; set; }
}

/// <summary>Ask the tray agent to show a notification (toast).</summary>
public sealed class NotifyMessage : IpcMessage
{
    public NotificationKind Kind { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    /// <summary>Update this notification refers to (null for informational messages).</summary>
    public PendingUpdate? Update { get; set; }
}

/// <summary>Blocking processes are running; ask the user to close them (or defer). Includes forced-close countdown when applicable.</summary>
public sealed class PromptCloseMessage : IpcMessage
{
    public required PendingUpdate Update { get; set; }
}

/// <summary>Instruct the tray agent to install a user-context update in its own session.</summary>
public sealed class RunUserInstallMessage : IpcMessage
{
    public required PendingUpdate Update { get; set; }
    public int TimeoutMinutes { get; set; } = 30;

    /// <summary>The configured proxy and extra winget arguments, as the scan message carries them (added in 1.1.59; an older service leaves both null).</summary>
    public string? ProxyUrl { get; set; }
    public string? WingetGlobalArgs { get; set; }

    /// <summary>
    /// The application's registry detection rule (<see cref="AppPolicy.DetectDisplayNameRegex"/>,
    /// <see cref="AppPolicy.DetectPublisherRegex"/>). The tray rebuilds the installer plan from <see cref="Update"/>,
    /// which does not carry it; an install winget cannot verify (<see cref="PendingUpdate.WingetUncorrelated"/>) is
    /// verified against the registry with it. Added after 1.1.37; an older service leaves both null.
    /// </summary>
    public string? DetectDisplayNameRegex { get; set; }
    public string? DetectPublisherRegex { get; set; }

    /// <summary>
    /// The configured <c>WingetIncludeUnknown</c>, as the scan message carries it: winget upgrades a package of unknown version
    /// only when asked to. Added after 1.1.60; false from an older service, and winget then refuses such an upgrade as before.
    /// </summary>
    public bool WingetIncludeUnknown { get; set; }

    /// <summary>
    /// Identifies this attempt; the agent puts it into its <see cref="UserInstallResultMessage"/>, and keeps a result it could
    /// not send until the service is back (added after 1.1.60). An older service leaves it null, and the agent then keeps
    /// nothing: that service would take a late result for the attempt it is waiting for.
    /// </summary>
    public string? RequestId { get; set; }
}

/// <summary>
/// Ask the tray agent to download a user-context update's installer ahead of its install, in its own session (added after
/// 1.1.58): the user's application is running at the update's install turn, and the user is asked to close it only once
/// the installer is on disk (<c>WingetProvider.PrefetchInstallerAsync</c>, with the user's winget and its download folder).
/// The agent acknowledges at once with an <see cref="AckMessage"/>, reports the download's progress as
/// <see cref="UserInstallProgressMessage"/>s and answers with a <see cref="UserPrefetchResultMessage"/>. An older tray does
/// not know the discriminator and never acknowledges; the service then asks first, as before.
/// </summary>
public sealed class RunUserPrefetchMessage : IpcMessage
{
    public required PendingUpdate Update { get; set; }
    public int TimeoutMinutes { get; set; } = 30;

    /// <summary>The configured proxy and extra winget arguments, as the scan message carries them (added in 1.1.59; an older service leaves both null).</summary>
    public string? ProxyUrl { get; set; }
    public string? WingetGlobalArgs { get; set; }
}

/// <summary>
/// Ask the tray agent to delete an installer it downloaded ahead (<see cref="RunUserPrefetchMessage"/>) that is no longer
/// wanted: its update was installed with another installer, superseded, dropped, or the download grew too old (added after
/// 1.1.58). The service never deletes in a user's profile itself; the agent deletes only a SHA-256-named file in a package
/// folder under its own winget temp folder (<c>WingetPrefetch.IsOwnInstallerPath</c>). No answer. An older tray ignores it.
/// </summary>
public sealed class DiscardUserPrefetchMessage : IpcMessage
{
    public string UpdateKey { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
}

/// <summary>Instruct the tray agent to check the given apps in user context (winget --scope user, HKCU inventory).</summary>
public sealed class RunUserScanMessage : IpcMessage
{
    public string ScanId { get; set; } = Guid.NewGuid().ToString("N");
    public List<AppPolicy> Apps { get; set; } = [];
    public bool WingetEnabled { get; set; } = true;
    public bool WebSourcesEnabled { get; set; } = true;
    public string? ProxyUrl { get; set; }
    public string? WingetGlobalArgs { get; set; }
    public bool WingetIncludeUnknown { get; set; }
}

/// <summary>
/// Ask the tray agent to list the packages winget knows about in its own session (added after 1.1.8). The service runs
/// as LocalSystem, so its own <c>winget list --scope user</c> only ever sees SYSTEM's packages; the per-user installs
/// of real users are visible only to the agent running in that user's session. An older tray does not know the
/// discriminator, logs the line as a bad message and never answers, so the caller must rely on its timeout.
/// </summary>
public sealed class RunUserPackageListMessage : IpcMessage
{
    public string ListId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Explicit winget.exe path from the configuration, when one is set; null lets the agent locate winget itself.</summary>
    public string? WingetPath { get; set; }
}

/// <summary>
/// Ask the tray agent to close the given processes in its own session (window handles are session-bound, so only the
/// agent can close them gracefully). When <see cref="Force"/> is true the agent kills what does not exit within
/// <see cref="GracefulWaitSeconds"/>; the service kills any survivors itself afterwards.
/// </summary>
public sealed class CloseProcessesMessage : IpcMessage
{
    public required string UpdateKey { get; set; }
    public List<string> ProcessNames { get; set; } = [];
    public bool Force { get; set; }
    public int GracefulWaitSeconds { get; set; } = 30;
}

public sealed class AckMessage : IpcMessage
{
    public string? InReplyTo { get; set; }
    public bool Ok { get; set; } = true;
    public string? Message { get; set; }
}

/// <summary>The service's answer to a <see cref="RequestSystemInstallMessage"/> (added after 1.1.37).</summary>
public sealed class SystemInstallResultMessage : IpcMessage
{
    /// <summary>The <see cref="IpcMessage.MessageId"/> of the request.</summary>
    public string? InReplyTo { get; set; }
    public string UpdateKey { get; set; } = string.Empty;
    /// <summary>True when the machine-wide install succeeded (or winget found nothing newer to install); false when it failed or was refused.</summary>
    public bool Ok { get; set; }
    /// <summary>The service's summary: winget's exit code and the package registrations before and after the install, or why it refused.</summary>
    public string? Message { get; set; }
    public int ExitCode { get; set; }
    /// <summary>The highest package version of the family on the machine after the install (any user, or provisioned); null when unknown.</summary>
    public string? MachinePackageVersion { get; set; }
}

/// <summary>
/// Ask the tray agent to register an MSIX package family for its own user right away (added after 1.1.55). Sent after the
/// service's take-over (<c>WingetReplaceOnMismatch</c>, as LocalSystem) replaced a classic install with an MSIX package it
/// staged and provisioned for all users (PowerShell 7.7: MSI to MSIX): Windows registers a provisioned package for existing
/// users only at their next sign-in, so the application would be missing for a signed-in user until then. Only ever for
/// the family that take-over just provisioned, so a package a user removed is never registered again behind their back.
/// The agent registers it unelevated (<c>PackageManager.RegisterPackageByFamilyNameAsync</c>, as <c>Add-AppxPackage
/// -RegisterByFamilyName</c>) unless it is registered already; a failure is only logged. An older tray does not know the
/// discriminator and ignores the line; the user then gets the package at the next sign-in.
/// </summary>
public sealed class RegisterPackageMessage : IpcMessage
{
    /// <summary>The package family, e.g. <c>Microsoft.PowerShell_8wekyb3d8bbwe</c>; the agent refuses anything that is not a well-formed family name.</summary>
    public string PackageFamilyName { get; set; } = string.Empty;
    public string? AppId { get; set; }
    public string? DisplayName { get; set; }
    /// <summary>The package version the take-over verified on the device, for the log.</summary>
    public string? Version { get; set; }
}

public static class IpcJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(IpcMessage message) => JsonSerializer.Serialize(message, Options);

    public static IpcMessage? Deserialize(string line) =>
        string.IsNullOrWhiteSpace(line) ? null : JsonSerializer.Deserialize<IpcMessage>(line, Options);
}
