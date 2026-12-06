namespace GridSight.Core;

public interface IAnalysisRunQueryRepository
{
    Task<AnalysisRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AnalysisArtifact>> GetArtifactsAsync(Guid runId, CancellationToken cancellationToken = default);
}
