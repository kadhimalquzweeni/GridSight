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
}
