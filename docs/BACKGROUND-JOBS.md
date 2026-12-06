# Background job scheduling

GridSight.Core now includes an in-process bounded-concurrency scheduler: `GridSightJobQueue`.

## Responsibilities

- Validates job options before accepting work.
- Accepts jobs into a bounded channel (default maximum: 50 waiting jobs).
- Executes jobs with configurable concurrency (default recommendation: one LiDAR job).
- Tracks queued, running, succeeded, failed and cancelled states.
- Publishes immutable job snapshots through `JobChanged`.
- Reports a bounded 0–99% progress value and a human-readable stage from the executor; successful completion sets 100%.
- Cancels queued work before it starts and signals cancellation to running executors.
- Supports retrying failed or cancelled jobs as a new job with a new identifier.
- Reserves output directories while jobs are queued or running, preventing two jobs from overwriting the same outputs.
- Cancels active work during orderly application shutdown.

## Execution contract

The scheduler is deliberately independent of the persistence provider and Python process runner. The host supplies an executor delegate:

```csharp
await using var queue = new GridSightJobQueue(
    async (options, progress, cancellationToken) =>
    {
        progress.Report((10, "Validating inputs"));
        // Execute the configured analysis and persist its run/artifacts here.
        progress.Report((90, "Registering outputs"));
        return new GridSightJobResult(true);
    },
    maxConcurrentJobs: 1,
    maxQueuedJobs: 50);
```

The WPF desktop application now uses this scheduler for new analysis submissions. The analysis workspace shows queued/running/completed/failed/cancelled jobs, live stage/progress updates and a selected-job cancellation action. The executor streams Python stdout/stderr into the processing console, terminates the Python process tree when cancelled, and persists terminal analysis status and generated artifacts. UI updates are marshalled through the WPF dispatcher. Failed and cancelled jobs can be selected and retried from the desktop interface; retries receive a new job identifier.

## Durable persistence and recovery

Both database providers implement `IGridSightJobRepository` alongside the analysis-run repository. The `analysis_jobs` table stores:

- Job identifier and submitted/started/completed timestamps.
- Queued/running/succeeded/failed/cancelled state.
- Latest progress percentage and processing stage (checkpointed when the stage changes or progress advances by at least five percentage points).
- Failure or interruption detail.
- The complete JSON-serialized `GridSightJobOptions` required to restore or retry the work.

SQLite creates the table as part of its schema initialization (schema user version 2). PostgreSQL creates the equivalent table with JSONB options. Existing analysis history is preserved.

At desktop startup, GridSight reconciles both job and analysis-run records. Jobs left in `Running` are marked `Failed` with an interruption reason; their associated analysis history is also marked failed. Jobs left in `Queued` are reloaded into the worker queue and continue automatically. Completed, failed and cancelled jobs remain visible in the job list. An interrupted job is never automatically re-executed.

Retries create a new job identifier and a separate output directory with a `-retry-` suffix. This prevents a retry from overwriting partial output left by a previous attempt. The desktop application uses a Windows single-instance mutex so two desktop windows do not both recover and execute the same database queue.

## Shutdown and recovery guarantees

- A normal shutdown cancels the currently running analysis and persists it as cancelled.
- Jobs that were still queued remain queued in the database and are restored at the next launch.
- If the process crashes while an analysis is running, the next launch marks it interrupted/failed and exposes the retry action.
- A running Python process cannot be resumed after a crash. Recovery starts a new attempt only when the user chooses Retry.
- Progress is checkpointed periodically; the last few console lines are still captured by the analysis-run record only when the executor completes. A sudden crash may therefore leave partial output files without a complete log record.
- The queue assumes one active GridSight desktop worker against a given database. The Windows mutex enforces this for desktop instances on the same Windows session; it is not a distributed worker lease for separate machines.

The queue is durable, but it is not a distributed task broker and does not promise exactly-once execution across multiple hosts. Output isolation, interruption reconciliation and explicit retry provide safe local recovery without claiming that a partially completed Python process can be resumed.
