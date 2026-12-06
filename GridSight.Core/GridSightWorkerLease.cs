namespace GridSight.Core;

/// <summary>
/// Coordinates the single analysis worker across desktop and API processes using the configured database.
/// </summary>
public sealed class GridSightWorkerLease : IAsyncDisposable
{
    private readonly IGridSightJobRepository _repository;
    private readonly string _ownerId;
    private readonly TimeSpan _leaseDuration;
    private readonly TimeSpan _renewInterval;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _lost = new();
    private readonly Task _renewalTask;
    private int _isHeld = 1;

    private GridSightWorkerLease(IGridSightJobRepository repository, string ownerId,
        TimeSpan leaseDuration, TimeSpan renewInterval)
    {
        _repository = repository;
        _ownerId = ownerId;
        _leaseDuration = leaseDuration;
        _renewInterval = renewInterval;
        _renewalTask = RenewLoopAsync();
    }

    public bool IsHeld => Volatile.Read(ref _isHeld) == 1;
    public CancellationToken LostToken => _lost.Token;
    public string OwnerId => _ownerId;

    public static async Task<GridSightWorkerLease> AcquireAsync(
        IGridSightJobRepository repository, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var ownerId = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var duration = TimeSpan.FromSeconds(30);
        var acquired = await repository.TryAcquireWorkerLeaseAsync(ownerId, now, now.Add(duration), cancellationToken);
        if (!acquired)
            throw new InvalidOperationException("Another GridSight desktop or API worker currently owns the analysis queue. Stop that worker before starting another.");
        return new GridSightWorkerLease(repository, ownerId, duration, TimeSpan.FromSeconds(10));
    }

    private async Task RenewLoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(_renewInterval);
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                var renewed = await _repository.RenewWorkerLeaseAsync(
                    _ownerId, DateTimeOffset.UtcNow.Add(_leaseDuration), _stop.Token);
                if (renewed) continue;
                Interlocked.Exchange(ref _isHeld, 0);
                _lost.Cancel();
                return;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch
        {
            Interlocked.Exchange(ref _isHeld, 0);
            _lost.Cancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _renewalTask; }
        catch (OperationCanceledException) { }
        if (Interlocked.Exchange(ref _isHeld, 0) == 1)
        {
            try { await _repository.ReleaseWorkerLeaseAsync(_ownerId); }
            catch { /* Expiry permits recovery if the database is temporarily unavailable. */ }
        }
        _stop.Dispose();
        _lost.Dispose();
    }
}
