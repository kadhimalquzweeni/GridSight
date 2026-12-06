using System.Collections.Concurrent;
using System.Threading.Channels;

namespace GridSight.Core;

public enum GridSightJobState
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled
}

public sealed record GridSightJobSnapshot(
    Guid Id,
    DateTimeOffset SubmittedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    GridSightJobState State,
    int ProgressPercent,
    string Stage,
    string? Error);

public sealed record GridSightJobResult(bool Succeeded, string? Error = null);

/// <summary>
/// Bounded-concurrency in-process job scheduler. The executor owns persistence and
/// domain-specific execution; the queue owns lifecycle, cancellation and scheduling.
/// </summary>
public sealed class GridSightJobQueue : IAsyncDisposable
{
    private sealed class Entry(GridSightJobOptions options, string outputKey)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public GridSightJobOptions Options { get; } = options;
        public string OutputKey { get; } = outputKey;
        public DateTimeOffset SubmittedAtUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? StartedAtUtc { get; set; }
        public DateTimeOffset? CompletedAtUtc { get; set; }
        public GridSightJobState State { get; set; } = GridSightJobState.Queued;
        public int ProgressPercent { get; set; }
        public string Stage { get; set; } = "Waiting in queue";
        public string? Error { get; set; }
        public CancellationTokenSource Cancellation { get; } = new();
        public GridSightJobSnapshot Snapshot() => new(Id, SubmittedAtUtc, StartedAtUtc,
            CompletedAtUtc, State, ProgressPercent, Stage, Error);
    }

    private readonly Channel<Entry> _channel;
    private readonly Func<GridSightJobOptions, IProgress<(int Percent, string Stage)>, CancellationToken, Task<GridSightJobResult>> _executor;
    private readonly ConcurrentDictionary<Guid, Entry> _jobs = new();
    private readonly ConcurrentDictionary<string, Guid> _reservedOutputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Task[] _workers;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _sync = new();
    private bool _disposed;

    public event EventHandler<GridSightJobSnapshot>? JobChanged;

    public GridSightJobQueue(
        Func<GridSightJobOptions, IProgress<(int Percent, string Stage)>, CancellationToken, Task<GridSightJobResult>> executor,
        int maxConcurrentJobs = 1,
        int maxQueuedJobs = 50)
    {
        ArgumentNullException.ThrowIfNull(executor);
        if (maxConcurrentJobs is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(maxConcurrentJobs));
        if (maxQueuedJobs is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(maxQueuedJobs));
        _executor = executor;
        _channel = Channel.CreateBounded<Entry>(new BoundedChannelOptions(maxQueuedJobs)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = maxConcurrentJobs == 1
        });
        _workers = Enumerable.Range(0, maxConcurrentJobs).Select(_ => Task.Run(WorkerAsync)).ToArray();
    }

    public IReadOnlyList<GridSightJobSnapshot> GetJobs()
        => _jobs.Values.Select(entry => entry.Snapshot())
            .OrderByDescending(job => job.SubmittedAtUtc).ToArray();

    public async Task<Guid> SubmitAsync(GridSightJobOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfDisposed();
        var errors = options.Validate();
        if (errors.Count > 0) throw new ArgumentException(string.Join(Environment.NewLine, errors), nameof(options));

        var outputKey = Path.GetFullPath(options.OutputDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var entry = new Entry(options, outputKey);
        if (!_reservedOutputs.TryAdd(outputKey, entry.Id))
            throw new InvalidOperationException($"An active or queued job already uses output directory '{outputKey}'. Choose a separate output directory.");

        if (!_jobs.TryAdd(entry.Id, entry))
        {
            _reservedOutputs.TryRemove(outputKey, out _);
            throw new InvalidOperationException("Could not register the analysis job.");
        }

        try
        {
            await _channel.Writer.WriteAsync(entry, cancellationToken);
            Publish(entry);
            return entry.Id;
        }
        catch
        {
            _jobs.TryRemove(entry.Id, out _);
            _reservedOutputs.TryRemove(outputKey, out _);
            entry.Cancellation.Dispose();
            throw;
        }
    }

    public bool Cancel(Guid jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var entry)) return false;
        lock (_sync)
        {
            if (entry.State is GridSightJobState.Succeeded or GridSightJobState.Failed or GridSightJobState.Cancelled)
                return false;
            entry.Cancellation.Cancel();
            if (entry.State == GridSightJobState.Queued)
            {
                entry.State = GridSightJobState.Cancelled;
                entry.Stage = "Cancelled before execution";
                entry.CompletedAtUtc = DateTimeOffset.UtcNow;
                ReleaseOutput(entry);
            }
        }
        Publish(entry);
        return true;
    }

    public async Task<Guid> RetryAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        if (!_jobs.TryGetValue(jobId, out var entry)) throw new KeyNotFoundException($"Job '{jobId}' was not found.");
        if (entry.State is not (GridSightJobState.Failed or GridSightJobState.Cancelled))
            throw new InvalidOperationException("Only failed or cancelled jobs can be retried.");
        ReleaseOutput(entry);
        return await SubmitAsync(entry.Options, cancellationToken);
    }

    private async Task WorkerAsync()
    {
        try
        {
            await foreach (var entry in _channel.Reader.ReadAllAsync(_shutdown.Token))
            {
                lock (_sync)
                {
                    if (entry.State == GridSightJobState.Cancelled)
                    {
                        entry.Cancellation.Dispose();
                        continue;
                    }
                    entry.State = GridSightJobState.Running;
                    entry.StartedAtUtc = DateTimeOffset.UtcNow;
                    entry.Stage = "Starting";
                }
                Publish(entry);

                var progress = new Progress<(int Percent, string Stage)>(value =>
                {
                    lock (_sync)
                    {
                        if (entry.State != GridSightJobState.Running) return;
                        entry.ProgressPercent = Math.Clamp(value.Percent, 0, 99);
                        entry.Stage = string.IsNullOrWhiteSpace(value.Stage) ? "Processing" : value.Stage;
                    }
                    Publish(entry);
                });

                try
                {
                    var result = await _executor(entry.Options, progress, entry.Cancellation.Token);
                    lock (_sync)
                    {
                        entry.State = result.Succeeded ? GridSightJobState.Succeeded : GridSightJobState.Failed;
                        entry.ProgressPercent = result.Succeeded ? 100 : entry.ProgressPercent;
                        entry.Stage = result.Succeeded ? "Completed" : "Failed";
                        entry.Error = result.Error;
                        entry.CompletedAtUtc = DateTimeOffset.UtcNow;
                    }
                }
                catch (OperationCanceledException) when (entry.Cancellation.IsCancellationRequested || _shutdown.IsCancellationRequested)
                {
                    lock (_sync)
                    {
                        entry.State = GridSightJobState.Cancelled;
                        entry.Stage = "Cancelled";
                        entry.CompletedAtUtc = DateTimeOffset.UtcNow;
                    }
                }
                catch (Exception exception)
                {
                    lock (_sync)
                    {
                        entry.State = GridSightJobState.Failed;
                        entry.Stage = "Failed";
                        entry.Error = exception.Message;
                        entry.CompletedAtUtc = DateTimeOffset.UtcNow;
                    }
                }
                finally
                {
                    ReleaseOutput(entry);
                    Publish(entry);
                    entry.Cancellation.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    private void ReleaseOutput(Entry entry) => _reservedOutputs.TryRemove(entry.OutputKey, out _);

    private void Publish(Entry entry)
    {
        var snapshot = entry.Snapshot();
        try { JobChanged?.Invoke(this, snapshot); }
        catch { /* A presentation subscriber must not terminate a worker. */ }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(GridSightJobQueue));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _channel.Writer.TryComplete();
        foreach (var entry in _jobs.Values)
            if (entry.State is GridSightJobState.Queued or GridSightJobState.Running)
                entry.Cancellation.Cancel();
        _shutdown.Cancel();
        try { await Task.WhenAll(_workers); }
        catch (OperationCanceledException) { }
        foreach (var entry in _jobs.Values)
        {
            if (entry.State is GridSightJobState.Queued or GridSightJobState.Running)
            {
                entry.State = GridSightJobState.Cancelled;
                entry.Stage = "Cancelled during application shutdown";
                entry.CompletedAtUtc = DateTimeOffset.UtcNow;
                Publish(entry);
            }
            ReleaseOutput(entry);
            entry.Cancellation.Dispose();
        }
        _shutdown.Dispose();
    }
}
