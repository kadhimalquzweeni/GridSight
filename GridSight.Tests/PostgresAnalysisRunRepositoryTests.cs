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
        }
        finally
        {
            File.Delete(geoJsonPath);
        }
    }
}
