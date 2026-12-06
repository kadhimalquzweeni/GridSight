using GridSight.Core;
using Xunit;

namespace GridSight.Tests;

public sealed class PersistentJobRepositoryTests
{
    private static GridSightJobOptions Options(string output) => new()
    {
        CorridorPath = "corridor.geojson",
        VegetationPath = "vegetation.geojson",
        OutputDirectory = output
    };

    [Fact]
    public async Task SqliteRepositoryRoundTripsJobOptionsAndLifecycle()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"gridsight-jobs-{Guid.NewGuid():N}", "jobs.db");
        var repository = new SqliteAnalysisRunRepository(databasePath);
        await repository.InitializeAsync();
        var options = Options(Path.Combine(Path.GetTempPath(), "gridsight-output"));
        var job = new GridSightPersistedJob(Guid.NewGuid(), DateTimeOffset.UtcNow, null, null,
            "Queued", 0, "Waiting in queue", null, System.Text.Json.JsonSerializer.Serialize(options));

        await repository.SaveJobAsync(job);
        var loaded = Assert.Single(await repository.GetJobsAsync());
        Assert.Equal(job.Id, loaded.Id);
        Assert.Equal(options.OutputDirectory, loaded.DeserializeOptions().OutputDirectory);
        Assert.Equal("Queued", loaded.State);

        var running = loaded with { State = "Running", StartedAtUtc = DateTimeOffset.UtcNow, Stage = "Processing" };
        await repository.SaveJobAsync(running);
        Assert.Equal(1, await repository.MarkInterruptedJobsAsync(DateTimeOffset.UtcNow));
        var recovered = Assert.Single(await repository.GetJobsAsync());
        Assert.Equal("Failed", recovered.State);
        Assert.Equal("Interrupted by application shutdown or crash", recovered.Stage);
        Assert.Contains("stopped", recovered.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task QueueRestoresQueuedJobsAfterPreviousQueueShutsDown()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"gridsight-recovery-{Guid.NewGuid():N}", "jobs.db");
        var repository = new SqliteAnalysisRunRepository(databasePath);
        await repository.InitializeAsync();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstQueue = new GridSightJobQueue(
            async (_, _, token) =>
            {
                firstStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return new GridSightJobResult(true);
            }, persistence: repository);

        await firstQueue.SubmitAsync(Options(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queuedId = await firstQueue.SubmitAsync(Options(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        await firstQueue.DisposeAsync();

        var restored = new TaskCompletionSource<GridSightJobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var secondQueue = new GridSightJobQueue(
            (_, _, _) =>
            {
                return Task.FromResult(new GridSightJobResult(true));
            }, persistence: repository);
        secondQueue.JobChanged += (_, snapshot) =>
        {
            if (snapshot.Id == queuedId && snapshot.State == GridSightJobState.Succeeded)
                restored.TrySetResult(snapshot);
        };
        await secondQueue.InitializeAsync();

        var completed = await restored.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(queuedId, completed.Id);
        Assert.Equal(100, completed.ProgressPercent);
    }
}
