using GridSight.Core;
using GridSight.Api.Storage;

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


public sealed record DatasetResponse(
    Guid Id,
    string Name,
    string DatasetType,
    string FileName,
    long SizeBytes,
    string Sha256,
    DateTimeOffset UploadedAtUtc,
    DateOnly? SurveyDate,
    int Version,
    long? FeatureCount,
    ulong? PointCount,
    DatasetSpatialMetadata? SpatialMetadata)
{
    public static DatasetResponse From(GridSightDataset dataset) => new(
        dataset.Id, dataset.Name, dataset.DatasetType, dataset.FileName,
        dataset.SizeBytes, dataset.Sha256, dataset.UploadedAtUtc,
        dataset.SurveyDate, dataset.Version, dataset.FeatureCount, dataset.PointCount, dataset.SpatialMetadata);
}
