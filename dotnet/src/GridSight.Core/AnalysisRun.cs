namespace GridSight.Core;
public sealed record AnalysisRun(
    Guid Id, DateTimeOffset StartedAtUtc, DateTimeOffset? CompletedAtUtc, string Status,
    string InputType, string CorridorPath, string InputPath, string OutputDirectory,
    double BufferMeters, int? ExitCode, string StandardOutput, string StandardError);
public sealed record AnalysisArtifact(
    Guid Id, Guid AnalysisRunId, string FileName, string RelativePath,
    long SizeBytes, DateTimeOffset LastModifiedUtc);
