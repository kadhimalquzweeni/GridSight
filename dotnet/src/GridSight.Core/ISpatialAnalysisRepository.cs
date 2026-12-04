namespace GridSight.Core;
public interface ISpatialAnalysisRepository
{
    Task StoreGeoJsonFeaturesAsync(Guid runId, string geoJsonPath, CancellationToken cancellationToken = default);
    Task<long> CountFeaturesIntersectingAsync(string geometryGeoJson, CancellationToken cancellationToken = default);
}
