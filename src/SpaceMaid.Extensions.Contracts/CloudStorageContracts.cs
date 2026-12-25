using SpaceMaid.Core.Scanning;

namespace SpaceMaid.Extensions.Contracts;

// Optional API v1 capability. The host owns live provider checks and the
// confirmation dialog; an extension cannot execute a prepared request itself.
public interface ICloudStorageHost
{
    ICloudStorageServices? CloudStorage { get; }
}

public sealed record CloudStorageReviewResult(string Message, bool RequestsAccepted)
{
    public OnlineOnlyResult? Receipt { get; init; }
    public bool RefreshIncomplete { get; init; }
    public string Details { get; init; } = "";
}

public interface ICloudStorageServices
{
    Task<CloudDirectoryListing> ReadDirectoryAsync(string path, CancellationToken token);
    Task<CloudStorageReviewResult> ReviewOnlineOnlyAsync(string path, CancellationToken token);
}

public interface ICloudFolderUsageServices
{
    Task<CloudFolderUsage> MeasureFolderUsageAsync(string path, CancellationToken token);
}

// Optional capability: older hosts and extensions retain their existing contract.
public interface ICloudStoragePagingServices
{
    Task<CloudDirectoryListing> ReadDirectoryPageAsync(string path, CloudDirectoryContinuation? continuation, CancellationToken token);
}
