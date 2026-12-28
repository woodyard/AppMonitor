using System.Text;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Api.Services;

public interface IReportArchive
{
    /// <summary>Stores the raw report body at reports/{orgId}/{deviceId}/{yyyy}/{MM}/{timestamp}.json. Never throws.</summary>
    Task ArchiveAsync(Guid organizationId, Guid deviceId, DateTimeOffset reportedUtc, string rawJson, CancellationToken ct);

    /// <summary>Takes one report away again: its device was deleted while it was being stored. Never throws.</summary>
    Task RemoveAsync(Guid organizationId, Guid deviceId, DateTimeOffset reportedUtc, CancellationToken ct);

    /// <summary>
    /// Deletes every report of one device. Throws when that did not work completely; what is gone stays gone, so calling it
    /// again finishes the work.
    /// </summary>
    Task DeleteDeviceAsync(Guid organizationId, Guid deviceId, CancellationToken ct);
}

/// <summary>Used when BlobServiceUri is not configured (local development and tests).</summary>
public sealed class NullReportArchive : IReportArchive
{
    public Task ArchiveAsync(Guid organizationId, Guid deviceId, DateTimeOffset reportedUtc, string rawJson, CancellationToken ct) => Task.CompletedTask;
    public Task RemoveAsync(Guid organizationId, Guid deviceId, DateTimeOffset reportedUtc, CancellationToken ct) => Task.CompletedTask;
    public Task DeleteDeviceAsync(Guid organizationId, Guid deviceId, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Writes every accepted device report to Blob Storage with the Function App's managed identity (no connection string).
/// Archiving is best-effort: a storage outage must not make devices retry their reports forever.
/// </summary>
public sealed class BlobReportArchive : IReportArchive
{
    /// <summary>Deletes at once: a device can have a few thousand reports, and the administrator is waiting.</summary>
    private const int ParallelDeletes = 16;

    private readonly BlobContainerClient _container;
    private readonly ILogger<BlobReportArchive> _logger;
    private int _containerChecked;

    public BlobReportArchive(ServerOptions options, ILogger<BlobReportArchive> logger)
    {
        _logger = logger;
        var service = new BlobServiceClient(new Uri(options.BlobServiceUri!), new DefaultAzureCredential());
        _container = service.GetBlobContainerClient(options.ReportContainer);
    }

    /// <summary>For the tests: any container client.</summary>
    internal BlobReportArchive(BlobContainerClient container, ILogger<BlobReportArchive> logger)
    {
        _container = container;
        _logger = logger;
    }

    /// <summary>
    /// Everything of one device starts with this. Both ids are written out in full and the slash ends the second one, so no
    /// other device or organization can share it.
    /// </summary>
    internal static string DevicePrefix(Guid organizationId, Guid deviceId) => $"{organizationId:D}/{deviceId:D}/";

    internal static string BlobName(Guid organizationId, Guid deviceId, DateTimeOffset reportedUtc)
    {
        var utc = reportedUtc.ToUniversalTime();
        return $"{DevicePrefix(organizationId, deviceId)}{utc:yyyy}/{utc:MM}/{utc:yyyyMMddTHHmmssfffZ}.json";
    }

    public async Task ArchiveAsync(Guid organizationId, Guid deviceId, DateTimeOffset reportedUtc, string rawJson, CancellationToken ct)
    {
        try
        {
            if (Interlocked.Exchange(ref _containerChecked, 1) == 0)
                await _container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);

            var blob = _container.GetBlobClient(BlobName(organizationId, deviceId, reportedUtc));
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(rawJson));
            await blob.UploadAsync(stream, new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json; charset=utf-8" },
            }, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not archive the report for device {DeviceId}", deviceId);
        }
    }

    public async Task RemoveAsync(Guid organizationId, Guid deviceId, DateTimeOffset reportedUtc, CancellationToken ct)
    {
        try
        {
            await _container.GetBlobClient(BlobName(organizationId, deviceId, reportedUtc))
                .DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct);
        }
        catch (Exception ex)
        {
            // Deleting the device again removes it; otherwise the storage account's lifecycle rule does.
            _logger.LogError(ex, "Could not remove the archived report of the deleted device {DeviceId}", deviceId);
        }
    }

    public async Task DeleteDeviceAsync(Guid organizationId, Guid deviceId, CancellationToken ct)
    {
        try
        {
            var blobs = _container.GetBlobsAsync(BlobTraits.None, BlobStates.None, DevicePrefix(organizationId, deviceId), ct);
            await Parallel.ForEachAsync(blobs, new ParallelOptions { MaxDegreeOfParallelism = ParallelDeletes, CancellationToken = ct },
                async (blob, token) => await _container.GetBlobClient(blob.Name)
                    .DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: token));
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.ContainerNotFound)
        {
            // Nothing was ever archived.
        }
    }
}
