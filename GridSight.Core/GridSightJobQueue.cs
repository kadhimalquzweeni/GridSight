using System.Collections.Concurrent;
using System.Threading.Channels;
using System.Text.Json;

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
    string? Error,
    string OutputDirectory);

public sealed record GridSightJobResult(bool Succeeded, string? Error = null);

/// <summary>
/// Bounded-concurrency job scheduler with optional durable lifecycle persistence.
/// The executor owns domain-specific execution; the queue owns scheduling, recovery and cancellation.
/// </summary>
public sealed class GridSightJobQueue : IAsyncDisposable
{
    private sealed class Entry(GridSightJobOptions options, string outputKey, Guid? id = null, DateTimeOffset? submittedAtUtc = null)
    {
        public Guid Id { get; } = id ?? Guid.NewGuid();
        public GridSightJobOptions Options { get; } = options;
        public string OutputKey { get; } = outputKey;
        public DateTimeOffset SubmittedAtUtc { get; } = submittedAtUtc ?? DateTimeOffset.UtcNow;
        public DateTimeOffset? StartedAtUtc { get; set; }
        public DateTimeOffset? CompletedAtUtc { get; set; }
        public GridSightJobState State { get; set; } = GridSightJobState.Queued;
        public int ProgressPercent { get; set; }
        public string Stage { get; set; } = "Waiting in queue";
        public string? Error { get; set; }
        public CancellationTokenSource Cancellation { get; } = new();
        public Task PendingPersistence { get; set; } = Task.CompletedTask;
        public GridSightJobSnapshot Snapshot() => new(Id, SubmittedAtUtc, StartedAtUtc,
            CompletedAtUtc, State, ProgressPercent, Stage, Error, Options.OutputDirectory);
        public GridSightPersistedJob Persisted() => new(Id, SubmittedAtUtc, StartedAtUtc,
            CompletedAtUtc, State.ToString(), ProgressPercent, Stage, Error,
            JsonSerializer.Serialize(Options));
    }

    private readonly Channel<Entry> _channel;
    private readonly Func<GridSightJobOptions, IProgress<(int Percent, string Stage)>, CancellationToken, Task<GridSightJobResult>> _executor;
    private readonly IGridSightJobRepository? _persistence;
    private readonly ConcurrentDictionary<Guid, Entry> _jobs = new();
    private readonly ConcurrentDictionary<string, Guid> _reservedOutputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Task[] _workers;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _sync = new();
    private readonly SemaphoreSlim _persistenceGate = new(1, 1);
    private CancellationTokenRegistration _externalStopRegistration;
    private bool _disposed;
    private int _disposeStarted;

    public event EventHandler<GridSightJobSnapshot>? JobChanged;

    public GridSightJobQueue(
        Func<GridSightJobOptions, IProgress<(int Percent, string Stage)>, CancellationToken, Task<GridSightJobResult>> executor,
        int maxConcurrentJobs = 1,
        int maxQueuedJobs = 50,
        IGridSightJobRepository? persistence = null,
        CancellationToken externalStopToken = default)
    {
        ArgumentNullException.ThrowIfNull(executor);
        if (maxConcurrentJobs is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(maxConcurrentJobs));
        if (maxQueuedJobs is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(maxQueuedJobs));
        _executor = executor;
        _persistence = persistence;
        _channel = Channel.CreateBounded<Entry>(new BoundedChannelOptions(maxQueuedJobs)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = maxConcurrentJobs == 1
        });
        _workers = Enumerable.Range(0, maxConcurrentJobs).Select(_ => Task.Run(WorkerAsync)).ToArray();
        if (externalStopToken.CanBeCanceled)
            _externalStopRegistration = externalStopToken.Register(StopForExternalReason);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_persistence is null) return;
        await _persistence.MarkInterruptedJobsAsync(DateTimeOffset.UtcNow, cancellationToken);
        var persistedJobs = await _persistence.GetJobsAsync(limit: 5000, cancellationToken: cancellationToken);
        foreach (var persisted in persistedJobs.OrderBy(job => job.SubmittedAtUtc))
        {
            if (!Enum.TryParse<GridSightJobState>(persisted.State, true, out var state)) continue;
            GridSightJobOptions options;
            try { options = persisted.DeserializeOptions(); }
            catch (Exception) { continue; }

            var outputKey = Path.GetFullPath(options.OutputDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var entry = new Entry(options, outputKey, persisted.Id, persisted.SubmittedAtUtc)
            {
                StartedAtUtc = persisted.StartedAtUtc,
                CompletedAtUtc = persisted.CompletedAtUtc,
                State = state,
                ProgressPercent = persisted.ProgressPercent,
                Stage = persisted.Stage,
                Error = persisted.Error
            };
            _jobs.TryAdd(entry.Id, entry);
            if (state != GridSightJobState.Queued) continue;
            if (!_reservedOutputs.TryAdd(outputKey, entry.Id))
            {
                entry.State = GridSightJobState.Failed;
                entry.CompletedAtUtc = DateTimeOffset.UtcNow;
                entry.Stage = "Recovery conflict";
                entry.Error = "Another queued job already reserves this output directory.";
                await PersistAsync(entry, cancellationToken);
                continue;
            }
            try { await _channel.Writer.WriteAsync(entry, cancellationToken); }
            catch
            {
                _reservedOutputs.TryRemove(outputKey, out _);
                throw;
            }
        }
    }

    public IReadOnlyList<GridSightJobSnapshot> GetJobs()
    {
        lock (_sync)
            return _jobs.Values.Select(entry => entry.Snapshot())
                .OrderByDescending(job => job.SubmittedAtUtc).ToArray();
    }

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
            await PersistAsync(entry, cancellationToken);
            await _channel.Writer.WriteAsync(entry, cancellationToken);
            Publish(entry);
            return entry.Id;
        }
        catch
        {
            lock (_sync)
            {
                entry.State = GridSightJobState.Cancelled;
                entry.Stage = "Submission did not enter the queue";
                entry.Error = "The job could not be enqueued.";
                entry.CompletedAtUtc = DateTimeOffset.UtcNow;
            }
            try { await PersistAsync(entry, CancellationToken.None); } catch { }
            _jobs.TryRemove(entry.Id, out _);
            _reservedOutputs.TryRemove(outputKey, out _);
            entry.Cancellation.Dispose();
            throw;
        }
    }

    public async Task<bool> CancelAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var cancelled = Cancel(jobId);
        if (!cancelled || !_jobs.TryGetValue(jobId, out var entry)) return cancelled;
        await PersistAsync(entry, CancellationToken.None);
        return true;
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
        var parent = Path.GetDirectoryName(entry.OutputKey) ?? Environment.CurrentDirectory;
        var name = Path.GetFileName(entry.OutputKey);
        var retryDirectory = Path.Combine(parent, $"{name}-retry-{Guid.NewGuid():N}");
        return await SubmitAsync(entry.Options.WithOutputDirectory(retryDirectory), cancellationToken);
    }

    private void StopForExternalReason()
    {
        try { _shutdown.Cancel(); }
        catch (ObjectDisposedException) { return; }
        _channel.Writer.TryComplete();
        foreach (var entry in _jobs.Values)
        {
            lock (_sync)
            {
                if (entry.State != GridSightJobState.Running) continue;
                try { entry.Cancellation.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task WorkerAsync()
    {
        try
        {
            await foreach (var entry in _channel.Reader.ReadAllAsync(_shutdown.Token))
            {
                lock (_sync)
                {
                    if (_shutdown.IsCancellationRequested) break;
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
                    var checkpoint = false;
                    lock (_sync)
                    {
                        if (entry.State != GridSightJobState.Running) return;
                        var nextPercent = Math.Clamp(value.Percent, 0, 99);
                        var nextStage = string.IsNullOrWhiteSpace(value.Stage) ? "Processing" : value.Stage;
                        checkpoint = nextStage != entry.Stage || nextPercent >= entry.ProgressPercent + 5;
                        entry.ProgressPercent = nextPercent;
                        entry.Stage = nextStage;
                        if (checkpoint) QueueProgressPersistence(entry);
                    }
                    Publish(entry);
                });

                try
                {
                    await PersistAsync(entry, _shutdown.Token);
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
                    try { await entry.PendingPersistence; } catch { }
                    try { await PersistAsync(entry, CancellationToken.None); }
                    catch { /* Preserve worker availability; the next startup marks stale Running jobs interrupted. */ }
                    entry.Cancellation.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }


    private async Task PersistAsync(Entry entry, CancellationToken cancellationToken = default)
    {
        if (_persistence is null) return;
        await _persistenceGate.WaitAsync(cancellationToken);
        try
        {
            GridSightPersistedJob persisted;
            lock (_sync) persisted = entry.Persisted();
            await _persistence.SaveJobAsync(persisted, cancellationToken);
        }
        finally { _persistenceGate.Release(); }
    }

    private void QueueProgressPersistence(Entry entry)
    {
        entry.PendingPersistence = entry.PendingPersistence.ContinueWith(
            _ => PersistProgressAsync(entry), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private async Task PersistProgressAsync(Entry entry)
    {
        try { await PersistAsync(entry); }
        catch { /* A later checkpoint or terminal state will retry persistence. */ }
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
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        _disposed = true;
        _externalStopRegistration.Dispose();
        _shutdown.Cancel();
        _channel.Writer.TryComplete();
        foreach (var entry in _jobs.Values)
            if (entry.State == GridSightJobState.Running)
                entry.Cancellation.Cancel();
        try { await Task.WhenAll(_workers); }
        catch (OperationCanceledException) { }
        foreach (var entry in _jobs.Values)
        {
            if (entry.State == GridSightJobState.Running)
            {
                entry.State = GridSightJobState.Cancelled;
                entry.Stage = "Cancelled during application shutdown";
                entry.CompletedAtUtc = DateTimeOffset.UtcNow;
                await PersistAsync(entry);
                Publish(entry);
            }
            if (entry.State != GridSightJobState.Queued) ReleaseOutput(entry);
            entry.Cancellation.Dispose();
        }
        _shutdown.Dispose();

    }
}
