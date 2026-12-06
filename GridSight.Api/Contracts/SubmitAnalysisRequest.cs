namespace GridSight.Api.Contracts;

public sealed record SubmitAnalysisRequest
{
    public string CorridorPath { get; init; } = string.Empty;
    public Guid? CorridorDatasetId { get; init; }
    public string? VegetationPath { get; init; }
    public Guid? VegetationDatasetId { get; init; }
    public string? PointCloudPath { get; init; }
    public Guid? PointCloudDatasetId { get; init; }
    public double BufferMeters { get; init; } = 25;
    public List<int>? VegetationClasses { get; init; } = [3, 4, 5];
    public int ChunkSize { get; init; } = 100_000;
    public int GroundClass { get; init; } = 2;
    public double GroundSearchDistance { get; init; } = 10;
    public string? BaselinePointCloudPath { get; init; }
    public Guid? BaselinePointCloudDatasetId { get; init; }
    public string? BaselineSurveyDate { get; init; }
    public string? SurveyDate { get; init; }
    public double ChangeCellSizeMetres { get; init; } = 2;
    public double ChangeHeightThresholdSourceUnits { get; init; } = 0.5;
    public bool ConfirmVerticalReferenceCompatibility { get; init; }
}

public sealed record GeoJsonQueryRequest
{
    public System.Text.Json.JsonElement Geometry { get; init; }
    public string? ArtifactFileName { get; init; }
    public int Limit { get; init; } = 5000;
}
