using GridSight.Core;
using Xunit;
namespace GridSight.Tests;
public sealed class PostgresAnalysisRunRepositoryTests
{
    [Fact]
    public async Task PostgisStoresGeoJsonAndExecutesSpatialIntersectionQuery()
    {
        var connectionString = Environment.GetEnvironmentVariable("GRIDSIGHT_POSTGRES_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        await using var repository = new PostgresAnalysisRunRepository(connectionString);
        await repository.InitializeAsync();
        var runId = Guid.NewGuid();
        await repository.CreateRunAsync(new AnalysisRun(runId, DateTimeOffset.UtcNow, null, "Running",
            "Vector", "corridor.geojson", "vegetation.geojson", "output", 25, null, "", ""));
        var geoJsonPath = Path.Combine(Path.GetTempPath(), $"gridsight-{runId:N}.geojson");
        await File.WriteAllTextAsync(geoJsonPath, """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"kind":"synthetic-tree"}}
            ]}
            """);
        try
        {
            await repository.StoreGeoJsonFeaturesAsync(runId, geoJsonPath);
            var polygon = """{"type":"Polygon","coordinates":[[[-1,-1],[1,-1],[1,1],[-1,1],[-1,-1]]]}""";
            Assert.Equal(1, await repository.CountFeaturesIntersectingAsync(runId, polygon));
            Assert.Equal(1, await repository.CountFeaturesIntersectingAsync(runId, polygon, Path.GetFileName(geoJsonPath)));
            using var featureDocument = System.Text.Json.JsonDocument.Parse(
                await repository.GetFeaturesGeoJsonAsync(runId, Path.GetFileName(geoJsonPath), polygon));
            Assert.Equal("FeatureCollection", featureDocument.RootElement.GetProperty("type").GetString());
            Assert.Single(featureDocument.RootElement.GetProperty("features").EnumerateArray());
        }
        finally
        {
            File.Delete(geoJsonPath);
        }
    }
    [Fact]
    public async Task PostgresPersistsJobsAndMarksInterruptedJobsForRetry()
    {
        var connectionString = Environment.GetEnvironmentVariable("GRIDSIGHT_POSTGRES_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        await using var repository = new PostgresAnalysisRunRepository(connectionString);
        await repository.InitializeAsync();
        var options = new GridSightJobOptions
        {
            CorridorPath = "corridor.geojson",
            PointCloudPath = "survey.las",
            OutputDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        };
        var job = new GridSightPersistedJob(Guid.NewGuid(), DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, null, "Running", 35, "Building terrain", null,
            System.Text.Json.JsonSerializer.Serialize(options));

        await repository.SaveJobAsync(job);
        Assert.Equal(1, await repository.MarkInterruptedJobsAsync(DateTimeOffset.UtcNow));
        var recovered = Assert.Single(await repository.GetJobsAsync(), item => item.Id == job.Id);
        Assert.Equal("Failed", recovered.State);
        Assert.Equal(35, recovered.ProgressPercent);
        Assert.Equal(options.PointCloudPath, recovered.DeserializeOptions().PointCloudPath);
    }

}
