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

The WPF desktop application now uses this scheduler for new analysis submissions. The analysis workspace shows queued/running/completed/failed/cancelled jobs, live stage/progress updates and a selected-job cancellation action. The executor streams Python stdout/stderr into the processing console, terminates the Python process tree when cancelled, and persists terminal analysis status and generated artifacts. UI updates are marshalled through the WPF dispatcher. Retry is available through the Core scheduler API; a dedicated retry control in the desktop interface remains a small follow-up.

## Current boundary

This scheduler is an in-process component. Queued jobs are not yet durable across a forced process termination, and a process crash cannot resume a Python child process. Durable queue recovery requires a persisted job table, startup reconciliation of jobs left in the Running state, and idempotent output handling. Those are separate reliability tasks rather than something this in-memory scheduler claims to provide.

The existing analysis-history repository remains the system of record for completed analysis runs and artifacts. This queue is a scheduling/lifecycle primitive and does not silently replace that repository.
