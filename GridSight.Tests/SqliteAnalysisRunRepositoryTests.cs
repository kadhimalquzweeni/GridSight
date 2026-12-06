using GridSight.Core;
using Xunit;
namespace GridSight.Tests;
public sealed class SqliteAnalysisRunRepositoryTests
{
    [Fact]
    public async Task RepositoryStoresCompletedRunAndItsArtifacts()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"gridsight-{Guid.NewGuid():N}", "runs.db");
        var repository = new SqliteAnalysisRunRepository(databasePath);
        var runId = Guid.NewGuid();
        await repository.InitializeAsync();
        await repository.CreateRunAsync(new AnalysisRun(runId, DateTimeOffset.UtcNow, null, "Running",
            "Vector", "corridor.geojson", "vegetation.geojson", "output", 25, null, "", ""));
        var artifact = new AnalysisArtifact(Guid.NewGuid(), runId, "summary.csv", "summary.csv", 128, DateTimeOffset.UtcNow);
        await repository.CompleteRunAsync(runId, DateTimeOffset.UtcNow, "Succeeded", 0, "pipeline complete", "", [artifact]);
        var stored = Assert.Single(await repository.GetRecentRunsAsync());
        Assert.Equal(runId, stored.Id);
        Assert.Equal("Succeeded", stored.Status);
        Assert.Equal(0, stored.ExitCode);
        Assert.Equal("vegetation.geojson", stored.InputPath);
        var detailed = await repository.GetRunAsync(runId);
        Assert.NotNull(detailed);
        Assert.Equal("Succeeded", detailed.Status);
        Assert.Equal(runId, (await repository.GetRunByOutputDirectoryAsync("output"))?.Id);
        var storedArtifacts = await repository.GetArtifactsAsync(runId);
        Assert.Equal("summary.csv", Assert.Single(storedArtifacts).FileName);
        try { Directory.Delete(Path.GetDirectoryName(databasePath)!, recursive: true); }
        catch (IOException) { /* SQLite may retain a pooled connection briefly. */ }
    }
    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task RepositoryRejectsInvalidHistoryLimit(int limit)
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"gridsight-{Guid.NewGuid():N}.db");
        var repository = new SqliteAnalysisRunRepository(databasePath);
        await repository.InitializeAsync();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.GetRecentRunsAsync(limit));
    }
    [Fact]
    public async Task RepositoryMarksRunningAnalysisAsInterruptedAfterRestart()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"gridsight-{Guid.NewGuid():N}", "runs.db");
        var repository = new SqliteAnalysisRunRepository(databasePath);
        await repository.InitializeAsync();
        var runId = Guid.NewGuid();
        await repository.CreateRunAsync(new AnalysisRun(runId, DateTimeOffset.UtcNow, null, "Running",
            "LiDAR", "corridor.geojson", "survey.las", "output", 25, null, "", ""));
        Assert.Equal(1, await repository.MarkInterruptedRunsAsync(DateTimeOffset.UtcNow));
        var recovered = Assert.Single(await repository.GetRecentRunsAsync());
        Assert.Equal("Failed", recovered.Status);
        Assert.NotNull(recovered.CompletedAtUtc);
        Assert.Contains("stopped", recovered.StandardError, StringComparison.OrdinalIgnoreCase);
    }


    [Fact]
    public async Task SharedWorkerLeaseAllowsOnlyOneDesktopOrApiWorker()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"gridsight-lease-{Guid.NewGuid():N}", "runs.db");
        var repository = new SqliteAnalysisRunRepository(databasePath);
        await repository.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        Assert.True(await repository.TryAcquireWorkerLeaseAsync("desktop-a", now, now.AddSeconds(30)));
        Assert.False(await repository.TryAcquireWorkerLeaseAsync("api-b", now, now.AddSeconds(30)));
        Assert.False(await repository.RenewWorkerLeaseAsync("api-b", now.AddSeconds(60)));
        Assert.True(await repository.RenewWorkerLeaseAsync("desktop-a", now.AddSeconds(60)));
        await repository.ReleaseWorkerLeaseAsync("desktop-a");
        Assert.True(await repository.TryAcquireWorkerLeaseAsync("api-b", now, now.AddSeconds(30)));
        try { Directory.Delete(Path.GetDirectoryName(databasePath)!, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task ExpiredWorkerLeaseCanBeRecoveredByAnotherProcess()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"gridsight-lease-{Guid.NewGuid():N}", "runs.db");
        var repository = new SqliteAnalysisRunRepository(databasePath);
        await repository.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        Assert.True(await repository.TryAcquireWorkerLeaseAsync("old-worker", now, now.AddSeconds(30)));
        Assert.True(await repository.TryAcquireWorkerLeaseAsync("new-worker", now.AddSeconds(31), now.AddSeconds(61)));
        await repository.ReleaseWorkerLeaseAsync("old-worker");
        Assert.False(await repository.TryAcquireWorkerLeaseAsync("third-worker", now.AddSeconds(32), now.AddSeconds(62)));
        try { Directory.Delete(Path.GetDirectoryName(databasePath)!, recursive: true); }
        catch (IOException) { }
    }


    [Fact]
    public async Task WorkerLeasePreventsDesktopAndApiFromRunningTheQueueTogether()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"gridsight-worker-{Guid.NewGuid():N}", "runs.db");
        var repository = new SqliteAnalysisRunRepository(databasePath);
        await repository.InitializeAsync();
        await using (var first = await GridSightWorkerLease.AcquireAsync(repository))
        {
            Assert.True(first.IsHeld);
            await Assert.ThrowsAsync<InvalidOperationException>(() => GridSightWorkerLease.AcquireAsync(repository));
        }
        await using var second = await GridSightWorkerLease.AcquireAsync(repository);
        Assert.True(second.IsHeld);
        try { Directory.Delete(Path.GetDirectoryName(databasePath)!, recursive: true); }
        catch (IOException) { }
    }

}
