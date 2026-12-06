namespace GridSight.Core;
public interface ISpatialAnalysisRepository
{
    Task StoreGeoJsonFeaturesAsync(Guid runId, string geoJsonPath, CancellationToken cancellationToken = default);
    Task<long> CountFeaturesIntersectingAsync(Guid runId, string geometryGeoJson, CancellationToken cancellationToken = default);
    Task<long> CountFeaturesIntersectingAsync(Guid runId, string geometryGeoJson, string? artifactFileName, CancellationToken cancellationToken = default);
    Task<string> GetFeaturesGeoJsonAsync(Guid runId, string? artifactFileName = null, string? geometryGeoJson = null, int limit = 5000, CancellationToken cancellationToken = default);
}
