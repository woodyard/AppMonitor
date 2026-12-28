using System.Net;
using System.Text.Json;
using Arkimentum.AppMonitor.Api.Contracts;
using Arkimentum.AppMonitor.Api.Data;
using Arkimentum.AppMonitor.Api.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Api.Services;

/// <summary>
/// The device half of the API: enrollment, configuration polling, reporting and the release mirror.
/// Handlers here never see HTTP; the Functions in Functions/DeviceFunctions.cs do the binding and status mapping.
/// </summary>
public sealed class DeviceService(
    AppMonitorDbContext db,
    ServerOptions options,
    IEnrollRateLimiter rateLimiter,
    IReportArchive archive,
    ILogger<DeviceService> logger,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    // Sanity caps so one misbehaving agent cannot write an unbounded report.
    private const int MaxApps = 5000;
    private const int MaxUpdates = 2000;
    private const int MaxEvents = 1000;
    private const int MaxAcknowledgements = 200;

    /// <summary>Commands handed to a device in one config response (the rest follow on the next poll).</summary>
    internal const int MaxCommandsPerResponse = 20;

    // ------------------------------------------------------------------------------------------------ enrollment

    /// <summary>
    /// Enrollment as an anonymous caller reaches it: the attempt is counted against the address first, and only then is the
    /// body read (<paramref name="readRequest"/>). So a caller over the limit costs nothing but the answer, and a body that is
    /// too large or no JSON uses up an attempt like a wrong key does.
    /// </summary>
    public async Task<ApiOutcome<EnrollResponse>> EnrollAsync(
        string clientIp, Func<CancellationToken, Task<ApiOutcome<EnrollRequest>>> readRequest, CancellationToken ct)
    {
        if (!rateLimiter.TryAcquireAddress(clientIp, out var retryAfter)) return RateLimited(clientIp, null, retryAfter);

        var request = await readRequest(ct);
        return request.Error is null
            ? await EnrollCountedAsync(request.Value, clientIp, ct)
            : new ApiOutcome<EnrollResponse>(request.Status, null, request.Error);
    }

    /// <summary>The same for a request that is already at hand.</summary>
    public Task<ApiOutcome<EnrollResponse>> EnrollAsync(EnrollRequest? request, string clientIp, CancellationToken ct) =>
        EnrollAsync(clientIp, _ => Task.FromResult(new ApiOutcome<EnrollRequest>((int)HttpStatusCode.OK, request)), ct);

    private async Task<ApiOutcome<EnrollResponse>> EnrollCountedAsync(EnrollRequest? request, string clientIp, CancellationToken ct)
    {
        if (request is null) return ApiOutcome<EnrollResponse>.BadRequest("A JSON body is required.");
        if (request.OrganizationId == Guid.Empty) return ApiOutcome<EnrollResponse>.BadRequest("organizationId is required.");
        if (string.IsNullOrWhiteSpace(request.EnrollmentKey)) return ApiOutcome<EnrollResponse>.BadRequest("enrollmentKey is required.");
        if (string.IsNullOrWhiteSpace(request.MachineGuid)) return ApiOutcome<EnrollResponse>.BadRequest("machineGuid is required.");
        if (string.IsNullOrWhiteSpace(request.DeviceName)) return ApiOutcome<EnrollResponse>.BadRequest("deviceName is required.");

        // The address was counted before the body was read; the organization is only counted for callers that hold its key
        // (below), so requests that merely name an organization cannot use up what its own devices need.
        var organization = await db.Organizations.FirstOrDefaultAsync(o => o.Id == request.OrganizationId, ct);

        // Always run the comparison, even for an unknown organization, so a caller cannot distinguish
        // "no such organization" from "wrong key" by timing.
        var keyValid = Secrets.Verify(request.EnrollmentKey, organization?.EnrollmentKeyHash ?? new byte[32]);
        if (organization is null || !keyValid)
        {
            logger.LogInformation("Rejected enrollment from {ClientIp} for organization {OrganizationId}", clientIp, request.OrganizationId);
            return ApiOutcome<EnrollResponse>.Failure(HttpStatusCode.Unauthorized, ErrorCodes.InvalidEnrollmentKey,
                "The organization id or the enrollment key is not valid.");
        }
        if (!organization.IsActive)
            return ApiOutcome<EnrollResponse>.Failure(HttpStatusCode.Forbidden, ErrorCodes.OrganizationInactive, "The organization is not active.");
        if (!rateLimiter.TryAcquireOrganization(organization.Id, out var retryAfter)) return RateLimited(clientIp, organization.Id, retryAfter);

        var machineGuid = Normalize(request.MachineGuid)!;
        var now = _time.GetUtcNow();
        var deviceKey = Secrets.NewKey();

        var device = await db.Devices.FirstOrDefaultAsync(d => d.OrganizationId == organization.Id && d.MachineGuid == machineGuid, ct);
        var reattached = device is not null;
        // A machine that asks again although its device is in use: a lost credential, a restored image, or another machine
        // with the same MachineGuid. The credential in use stops working, so the audit log says so.
        var active = device is { IsDeleted: false };
        var lastSeen = device?.LastSeenUtc;
        if (device is null)
        {
            device = new Device
            {
                Id = Guid.NewGuid(),
                OrganizationId = organization.Id,
                MachineGuid = machineGuid,
                EnrolledUtc = now,
            };
            db.Devices.Add(device);
        }

        device.DeviceName = Truncate(request.DeviceName, 256)!;
        device.EntraTenantId = Truncate(Normalize(request.EntraTenantId), 64);
        device.EntraDeviceId = Truncate(Normalize(request.EntraDeviceId), 64);
        device.OsVersion = Truncate(Normalize(request.OsVersion), 128);
        device.AgentVersion = Truncate(Normalize(request.AgentVersion), 64);
        device.DeviceKeyHash = Secrets.Hash(deviceKey);
        device.LastSeenUtc = now;
        device.IsDeleted = false;

        var config = await db.OrganizationConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.OrganizationId == organization.Id, ct);

        db.AuditLog.Add(new AuditLogEntry
        {
            OrganizationId = organization.Id,
            Actor = $"device:{machineGuid}",
            Action = reattached ? "device.reenrolled" : "device.enrolled",
            TargetType = "Device",
            TargetId = device.Id.ToString(),
            Utc = now,
            Details = Truncate($"{device.DeviceName} from {clientIp}" + (active
                ? $"; the device was already active (last seen {lastSeen?.ToString("u") ?? "never"}) and its previous device key was replaced"
                : reattached ? "; the device had been deleted" : string.Empty), 4000),
        });

        await db.SaveChangesAsync(ct);
        if (active)
            logger.LogWarning("Active device {DeviceId} was enrolled again from {ClientIp}; its previous device key was replaced", device.Id, clientIp);

        return ApiOutcome<EnrollResponse>.Ok(new EnrollResponse
        {
            DeviceId = device.Id,
            DeviceKey = deviceKey,
            OrganizationName = organization.Name,
            ConfigVersion = config?.ConfigVersion ?? ConfigVersioning.Initial,
        });
    }

    private ApiOutcome<EnrollResponse> RateLimited(string clientIp, Guid? organizationId, int retryAfterSeconds)
    {
        if (organizationId is null) logger.LogWarning("Enrollment rate limit hit from {ClientIp}", clientIp);
        else logger.LogWarning("Enrollment rate limit hit from {ClientIp} for organization {OrganizationId}", clientIp, organizationId);
        return ApiOutcome<EnrollResponse>.Failure(HttpStatusCode.TooManyRequests, ErrorCodes.RateLimited,
            "Too many enrollment attempts. Try again later.", retryAfterSeconds);
    }

    // ------------------------------------------------------------------------------------------------ configuration

    public async Task<ApiOutcome<DeviceConfigResponse>> GetConfigAsync(DeviceIdentity identity, string? ifNoneMatch, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var config = await db.OrganizationConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.OrganizationId == identity.OrganizationId, ct);
        var version = config?.ConfigVersion ?? ConfigVersioning.Initial;

        // Commands ride on this response, so every unacknowledged command is re-delivered on each 200 until the
        // device confirms it in DeviceReport.AcknowledgedCommands. Capped so one stuck device cannot grow the payload
        // without bound; commands the device has never been given go first, because a device whose reporting is switched
        // off never acknowledges anything and would otherwise get the same oldest ones forever. Executed oldest first.
        var commands = await db.DeviceCommands
            .AsNoTracking()
            .Where(c => c.DeviceId == identity.DeviceId && c.AcknowledgedUtc == null)
            .OrderBy(c => c.DeliveredUtc != null).ThenBy(c => c.IssuedUtc)
            .Take(MaxCommandsPerResponse)
            .ToListAsync(ct);
        commands = [.. commands.OrderBy(c => c.IssuedUtc)];

        await TouchLastSeenAsync(identity.DeviceId, now, ct);

        // A 304 would hide pending commands, so only short-circuit when there is nothing to deliver.
        if (commands.Count == 0 && ConfigVersioning.Unquote(ifNoneMatch) is { } tag && tag == version)
            return ApiOutcome<DeviceConfigResponse>.NotModified(version);

        if (commands.Count > 0)
        {
            var delivering = commands.Where(c => c.DeliveredUtc is null).Select(c => c.Id).ToList();
            if (delivering.Count > 0)
                await db.DeviceCommands
                    .Where(c => c.DeviceId == identity.DeviceId && c.DeliveredUtc == null && delivering.Contains(c.Id))
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.DeliveredUtc, now), ct);
        }

        var settings = ParseSettings(config?.SettingsJson);

        return ApiOutcome<DeviceConfigResponse>.Ok(new DeviceConfigResponse
        {
            OrganizationId = identity.OrganizationId,
            OrganizationName = identity.OrganizationName,
            ConfigVersion = version,
            UpdatedUtc = config?.UpdatedUtc ?? default,
            UpdatedBy = config?.UpdatedBy,
            Settings = settings,
            PollIntervalSeconds = options.PollIntervalSeconds,
            Commands = [.. commands.Select(c => new DeviceCommand
            {
                CommandId = c.Id,
                Kind = c.Kind,
                Argument = c.Argument,
                IssuedUtc = c.IssuedUtc,
                IssuedBy = c.IssuedBy,
            })],
        }, version);
    }

    // ------------------------------------------------------------------------------------------------ reporting

    public async Task<ApiOutcome<ReportResponse>> ReportAsync(DeviceIdentity identity, DeviceReport? report, string rawJson, CancellationToken ct)
    {
        if (report is null) return ApiOutcome<ReportResponse>.BadRequest("A JSON body is required.");
        if (string.IsNullOrWhiteSpace(report.AgentVersion)) return ApiOutcome<ReportResponse>.BadRequest("agentVersion is required.");
        if (report.InstalledApps.Count > MaxApps) return ApiOutcome<ReportResponse>.BadRequest($"installedApps may hold at most {MaxApps} entries.");
        if (report.Updates.Count > MaxUpdates) return ApiOutcome<ReportResponse>.BadRequest($"updates may hold at most {MaxUpdates} entries.");
        if (report.Events.Count > MaxEvents) return ApiOutcome<ReportResponse>.BadRequest($"events may hold at most {MaxEvents} entries.");
        if (report.AcknowledgedCommands.Count > MaxAcknowledgements) return ApiOutcome<ReportResponse>.BadRequest($"acknowledgedCommands may hold at most {MaxAcknowledgements} entries.");

        // One transaction: a report that fails half-way leaves the previous snapshot in place instead of an empty device. The
        // execution strategy (Azure SQL: retry on transient errors) has to wrap the whole transaction, and may run it again.
        var stored = await db.Database.CreateExecutionStrategy()
            .ExecuteAsync(token => StoreReportAsync(identity, report, token), ct);
        if (stored is null) return ApiOutcome<ReportResponse>.NotFound("The device no longer exists.");
        var version = stored.ConfigVersion;

        await PruneEventsAsync(identity.DeviceId, ct);
        await archive.ArchiveAsync(identity.OrganizationId, identity.DeviceId, report.ReportedUtc, rawJson, ct);

        // An administrator may delete the device while its report is being archived. Deleting revokes the credential before it
        // lists the archive, so either the list has this report or the credential is gone by now: then it is taken away here.
        // Not cancellable: the caller hanging up must not leave the report behind.
        if (!await db.Devices.AsNoTracking().AnyAsync(d => d.Id == identity.DeviceId && !d.IsDeleted && d.DeviceKeyHash == stored.DeviceKeyHash, CancellationToken.None))
        {
            await archive.RemoveAsync(identity.OrganizationId, identity.DeviceId, report.ReportedUtc, CancellationToken.None);
            return ApiOutcome<ReportResponse>.NotFound("The device no longer exists.");
        }

        return ApiOutcome<ReportResponse>.Ok(new ReportResponse
        {
            Accepted = true,
            ConfigChanged = !string.Equals(version, report.ConfigVersionApplied, StringComparison.Ordinal),
            ConfigVersion = version,
        });
    }

    /// <summary>
    /// Stores one report in one transaction and returns the organization's current configuration version and the credential
    /// the device had, or null when the device no longer exists or is being deleted (its credential is revoked first). Safe to run again from the start: the snapshot is replaced, stored events are recognised.
    /// </summary>
    private async Task<StoredReport?> StoreReportAsync(DeviceIdentity identity, DeviceReport report, CancellationToken ct)
    {
        // A retry starts from nothing: whatever the previous attempt added to the context must not be saved twice.
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // The device row comes first: updating it holds the row until the commit, so two reports of one device (the agent
        // sends a report again when it did not get the answer) are applied one after the other, and the second one sees
        // the events the first one stored. Everything below is read after that.
        var now = _time.GetUtcNow();
        var revoked = Secrets.RevokedHash;
        if (await db.Devices.Where(d => d.Id == identity.DeviceId && !d.IsDeleted && d.DeviceKeyHash != revoked).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenUtc, now), ct) == 0)
            return null;
        var device = await db.Devices.FirstAsync(d => d.Id == identity.DeviceId, ct);

        device.AgentVersion = Truncate(Normalize(report.AgentVersion), 64) ?? device.AgentVersion;
        device.OsVersion = Truncate(Normalize(report.OsVersion), 128) ?? device.OsVersion;
        if (Truncate(Normalize(report.DeviceName), 256) is { } name) device.DeviceName = name;
        device.LastLogonUser = Truncate(Normalize(report.LastLogonUser), 256) ?? device.LastLogonUser;
        if (report.LastScanUtc is { } scan) device.LastScanUtc = scan;
        device.ConfigVersionApplied = Truncate(Normalize(report.ConfigVersionApplied), 64) ?? device.ConfigVersionApplied;
        device.PrerequisitesJson = report.Prerequisites is null ? device.PrerequisitesJson : JsonSerializer.Serialize(report.Prerequisites, CloudJson.Options);

        device.PendingUpdateCount = report.Updates.Count(u => u.State is UpdateState.Available or UpdateState.Deferred
            or UpdateState.Scheduled or UpdateState.WaitingForClose or UpdateState.Installing);
        device.FailedUpdateCount = report.Updates.Count(u => u.State == UpdateState.Failed);

        // The latest snapshot replaces the previous one wholesale - the report is authoritative for what is installed.
        await db.DeviceApps.Where(a => a.DeviceId == device.Id).ExecuteDeleteAsync(ct);
        await db.DeviceUpdates.Where(u => u.DeviceId == device.Id).ExecuteDeleteAsync(ct);

        db.DeviceApps.AddRange(report.InstalledApps
            .Where(a => !string.IsNullOrWhiteSpace(a.DisplayName))
            .Select(a => new DeviceApp
            {
                DeviceId = device.Id,
                OrganizationId = device.OrganizationId,
                DisplayName = Truncate(a.DisplayName, 400)!,
                Version = Truncate(Normalize(a.Version), 128),
                Publisher = Truncate(Normalize(a.Publisher), 256),
                WingetId = Truncate(Normalize(a.WingetId), 256),
                AvailableVersion = Truncate(Normalize(a.AvailableVersion), 128),
                Context = a.Context,
                CatalogAppId = Truncate(Normalize(a.CatalogAppId), 128),
                MonitoredAppId = Truncate(Normalize(a.MonitoredAppId), 128),
            }));

        db.DeviceUpdates.AddRange(report.Updates
            .Where(u => !string.IsNullOrWhiteSpace(u.AppId))
            .Select(u => new DeviceUpdate
            {
                DeviceId = device.Id,
                OrganizationId = device.OrganizationId,
                AppId = Truncate(u.AppId, 128)!,
                DisplayName = Truncate(Normalize(u.DisplayName), 400),
                InstalledVersion = Truncate(Normalize(u.InstalledVersion), 128),
                AvailableVersion = Truncate(Normalize(u.AvailableVersion), 128),
                State = u.State,
                Context = u.Context,
                Mandatory = u.Mandatory,
                DeadlineUtc = u.DeadlineUtc,
                DeferredUntilUtc = u.DeferredUntilUtc,
                DeferralCount = u.DeferralCount,
                FirstDetectedUtc = u.FirstDetectedUtc,
                InstalledAtUtc = u.InstalledAtUtc,
                LastError = Truncate(Normalize(u.LastError), 2000),
            }));

        // An agent keeps the events of a report whose answer it did not get and sends them again with the next one, so an
        // event stored by a report whose response was lost on the way back arrives twice (H-PARALLELSVM, a VM that loses its
        // network: two identical "Google Chrome failed" events, same OccurredUtc to the tick). The agent stamps each event once,
        // so the same time, kind, application and text already stored for this device is that same event.
        var fresh = report.Events;
        if (report.Events.Count > 0)
        {
            var recent = await db.DeviceEvents.AsNoTracking()
                .Where(e => e.DeviceId == device.Id)
                .OrderByDescending(e => e.Id)
                .Take(Math.Max(MaxEvents, options.MaxEventsPerDevice))
                .Select(e => new { e.OccurredUtc, e.Kind, e.AppId, e.Message })
                .ToListAsync(ct);
            var known = new HashSet<string>(recent.Select(e => EventIdentity(e.OccurredUtc, e.Kind, e.AppId, e.Message)), StringComparer.Ordinal);
            fresh = [.. report.Events.Where(e => known.Add(EventIdentity(e.OccurredUtc, e.Kind, Truncate(Normalize(e.AppId), 128), Truncate(Normalize(e.Message), 2000))))];
        }

        db.DeviceEvents.AddRange(fresh.Select(e => new DeviceEvent
        {
            DeviceId = device.Id,
            OrganizationId = device.OrganizationId,
            OccurredUtc = e.OccurredUtc,
            Kind = e.Kind,
            AppId = Truncate(Normalize(e.AppId), 128),
            Message = Truncate(Normalize(e.Message), 2000),
            FromVersion = Truncate(Normalize(e.FromVersion), 128),
            ToVersion = Truncate(Normalize(e.ToVersion), 128),
        }));

        if (report.AcknowledgedCommands.Count > 0)
        {
            var ids = report.AcknowledgedCommands.Distinct().ToList();
            await db.DeviceCommands
                .Where(c => c.DeviceId == device.Id && c.AcknowledgedUtc == null && ids.Contains(c.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.AcknowledgedUtc, now), ct);
        }

        var config = await db.OrganizationConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.OrganizationId == device.OrganizationId, ct);
        var version = config?.ConfigVersion ?? ConfigVersioning.Initial;

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new StoredReport(version, device.DeviceKeyHash);
    }

    private sealed record StoredReport(string ConfigVersion, byte[] DeviceKeyHash);

    // ------------------------------------------------------------------------------------------------ release mirror

    public async Task<ApiOutcome<ReleaseManifest>> GetReleaseAsync(string? channel, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(channel) ? "stable" : channel.Trim().ToLowerInvariant();
        var row = await db.ReleaseManifests.AsNoTracking().FirstOrDefaultAsync(r => r.Channel == name, ct);
        if (row is null) return ApiOutcome<ReleaseManifest>.NotFound($"No release manifest is published for channel '{name}'.");

        var manifest = JsonSerializer.Deserialize<ReleaseManifest>(row.Json, CloudJson.Options);
        return manifest is null
            ? ApiOutcome<ReleaseManifest>.NotFound($"No release manifest is published for channel '{name}'.")
            : ApiOutcome<ReleaseManifest>.Ok(manifest);
    }

    // ------------------------------------------------------------------------------------------------ helpers

    internal static SettingsDocument ParseSettings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return ConfigVersioning.EmptyDocument();
        try
        {
            return SettingsDocument.FromJson(json);
        }
        catch (Exception)
        {
            return ConfigVersioning.EmptyDocument();
        }
    }

    private Task TouchLastSeenAsync(Guid deviceId, DateTimeOffset now, CancellationToken ct) =>
        db.Devices.Where(d => d.Id == deviceId && !d.IsDeleted)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenUtc, now), ct);

    private async Task PruneEventsAsync(Guid deviceId, CancellationToken ct)
    {
        var keep = Math.Max(50, options.MaxEventsPerDevice);
        var count = await db.DeviceEvents.CountAsync(e => e.DeviceId == deviceId, ct);
        if (count <= keep) return;

        var cutoffId = await db.DeviceEvents
            .Where(e => e.DeviceId == deviceId)
            .OrderByDescending(e => e.Id)
            .Skip(keep)
            .Select(e => e.Id)
            .FirstOrDefaultAsync(ct);
        if (cutoffId > 0)
            await db.DeviceEvents.Where(e => e.DeviceId == deviceId && e.Id <= cutoffId).ExecuteDeleteAsync(ct);
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// What makes a reported event the same one again: its time to the millisecond (UTC; the SQLite store used in tests and
    /// local development keeps less than the agent's ticks), kind, application and text (as stored: normalized, truncated).
    /// </summary>
    private static string EventIdentity(DateTimeOffset occurredUtc, ReportedEventKind kind, string? appId, string? message) =>
        $"{occurredUtc.UtcTicks / TimeSpan.TicksPerMillisecond}|{(int)kind}|{appId?.ToUpperInvariant()}|{message}";

    private static string? Truncate(string? value, int max) =>
        value is null ? null : value.Length <= max ? value : value[..max];
}
