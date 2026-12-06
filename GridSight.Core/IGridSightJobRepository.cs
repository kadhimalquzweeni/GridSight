namespace GridSight.Core;

public interface IGridSightJobRepository
{
    Task SaveJobAsync(GridSightPersistedJob job, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GridSightPersistedJob>> GetJobsAsync(int limit = 500, CancellationToken cancellationToken = default);
    Task<int> MarkInterruptedJobsAsync(DateTimeOffset recoveredAtUtc, CancellationToken cancellationToken = default);
    Task<bool> TryAcquireWorkerLeaseAsync(string ownerId, DateTimeOffset nowUtc, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default);
    Task<bool> RenewWorkerLeaseAsync(string ownerId, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default);
    Task ReleaseWorkerLeaseAsync(string ownerId, CancellationToken cancellationToken = default);
}
