using GridSight.Core;
using Xunit;

namespace GridSight.Tests;

public sealed class GridSightJobQueueTests
{
    private static GridSightJobOptions Options(string output) => new()
    {
        CorridorPath = "corridor.geojson",
        VegetationPath = "vegetation.geojson",
        OutputDirectory = output
    };

    private static async Task WaitForStateAsync(GridSightJobQueue queue, Guid id, GridSightJobState state)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (queue.GetJobs().Single(job => job.Id == id).State != state && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Equal(state, queue.GetJobs().Single(job => job.Id == id).State);
    }

    [Fact]
    public async Task SubmittedJobRunsAndPublishesCompletion()
    {
        await using var queue = new GridSightJobQueue(
            (_, progress, _) =>
            {
                progress.Report((45, "Analysing features"));
                return Task.FromResult(new GridSightJobResult(true));
            });
        var changed = new TaskCompletionSource<GridSightJobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.JobChanged += (_, snapshot) =>
        {
            if (snapshot.State == GridSightJobState.Succeeded) changed.TrySetResult(snapshot);
        };

        var id = await queue.SubmitAsync(Options(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        var completed = await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(id, completed.Id);
        Assert.Equal(100, completed.ProgressPercent);
        Assert.Equal("Completed", completed.Stage);
        Assert.NotNull(completed.CompletedAtUtc);
    }

    [Fact]
    public async Task QueuePreventsTwoJobsSharingAnOutputDirectory()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queue = new GridSightJobQueue(
            async (_, _, token) =>
            {
                await gate.Task.WaitAsync(token);
                return new GridSightJobResult(true);
            });
        var output = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await queue.SubmitAsync(Options(output));

        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.SubmitAsync(Options(output)));
        gate.SetResult();
    }

    [Fact]
    public async Task QueuedJobCanBeCancelledBeforeExecution()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queue = new GridSightJobQueue(
            async (_, _, token) =>
            {
                started.TrySetResult();
                await gate.Task.WaitAsync(token);
                return new GridSightJobResult(true);
            }, maxConcurrentJobs: 1);

        var first = await queue.SubmitAsync(Options(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await queue.SubmitAsync(Options(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));

        Assert.True(queue.Cancel(second));
        Assert.Contains(queue.GetJobs(), job => job.Id == second && job.State == GridSightJobState.Cancelled);
        gate.SetResult();
        Assert.Contains(queue.GetJobs(), job => job.Id == first);
    }

    [Fact]
    public async Task FailedJobCanBeRetriedAsANewJob()
    {
        var attempts = 0;
        await using var queue = new GridSightJobQueue(
            (_, _, _) => Task.FromResult(new GridSightJobResult(Interlocked.Increment(ref attempts) > 1, "Synthetic failure")));
        var original = await queue.SubmitAsync(Options(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (queue.GetJobs().Single(job => job.Id == original).State == GridSightJobState.Queued && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        while (queue.GetJobs().Single(job => job.Id == original).State == GridSightJobState.Running && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        var retry = await queue.RetryAsync(original);
        Assert.NotEqual(original, retry);
        var originalJob = queue.GetJobs().Single(job => job.Id == original);
        var retryJob = queue.GetJobs().Single(job => job.Id == retry);
        Assert.NotEqual(originalJob.OutputDirectory, retryJob.OutputDirectory);
        Assert.Contains("-retry-", retryJob.OutputDirectory);
    }

    [Fact]
    public async Task LosingExternalWorkerLeaseStopsActiveJobAndLeavesWaitingJobsQueued()
    {
        using var externalStop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queue = new GridSightJobQueue(async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new GridSightJobResult(true);
        }, maxQueuedJobs: 5, externalStopToken: externalStop.Token);
        var activeId = await queue.SubmitAsync(Options(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var waitingId = await queue.SubmitAsync(Options(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        externalStop.Cancel();
        await WaitForStateAsync(queue, activeId, GridSightJobState.Cancelled);
        Assert.Equal(GridSightJobState.Queued, queue.GetJobs().Single(job => job.Id == waitingId).State);
    }

}
