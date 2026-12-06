namespace GridSight.Core;
public interface IAnalysisRunRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<int> MarkInterruptedRunsAsync(DateTimeOffset recoveredAtUtc, CancellationToken cancellationToken = default);
    Task CreateRunAsync(AnalysisRun run, CancellationToken cancellationToken = default);
    Task CompleteRunAsync(Guid runId, DateTimeOffset completedAtUtc, string status, int? exitCode,
        string standardOutput, string standardError, IReadOnlyCollection<AnalysisArtifact> artifacts,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AnalysisRun>> GetRecentRunsAsync(int limit = 10, CancellationToken cancellationToken = default);
}
