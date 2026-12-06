using GridSight.Core;

namespace GridSight.Api.Contracts;

public sealed record JobResponse(
    Guid Id,
    DateTimeOffset SubmittedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string State,
    int ProgressPercent,
    string Stage,
    string? Error,
    Guid? RunId)
{
    public static JobResponse From(GridSightJobSnapshot job, Guid? runId = null) => new(
        job.Id, job.SubmittedAtUtc, job.StartedAtUtc, job.CompletedAtUtc,
        job.State.ToString(), job.ProgressPercent, job.Stage, job.Error, runId);
}

public sealed record AnalysisRunResponse(
    Guid Id,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string Status,
    string InputType,
    string CorridorFile,
    string InputFile,
    double BufferMeters,
    int? ExitCode)
{
    public static AnalysisRunResponse From(AnalysisRun run) => new(
        run.Id, run.StartedAtUtc, run.CompletedAtUtc, run.Status, run.InputType,
        Path.GetFileName(run.CorridorPath), Path.GetFileName(run.InputPath),
        run.BufferMeters, run.ExitCode);
}

public sealed record ArtifactResponse(
    string FileName,
    string RelativePath,
    long SizeBytes,
    DateTimeOffset LastModifiedUtc);
