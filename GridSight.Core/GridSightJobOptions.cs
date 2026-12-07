using System.Globalization;

namespace GridSight.Core;

public sealed class GridSightJobOptions
{
    public string CorridorPath { get; init; } = string.Empty;
    public string? VegetationPath { get; init; }
    public string? PointCloudPath { get; init; }
    public string OutputDirectory { get; init; } = "output";
    public double BufferMeters { get; init; } = 25;
    public List<int> VegetationClasses { get; init; } = [3, 4, 5];
    public int ChunkSize { get; init; } = 100_000;
    public int GroundClass { get; init; } = 2;
    public double GroundSearchDistance { get; init; } = 10;
    public string? BaselinePointCloudPath { get; init; }
    public string? BaselineSurveyDate { get; init; }
    public string? SurveyDate { get; init; }
    public double ChangeCellSizeMetres { get; init; } = 2;
    public double ChangeHeightThresholdSourceUnits { get; init; } = 0.5;
    public bool ConfirmVerticalReference { get; init; }
    public string LogLevel { get; init; } = "INFO";
    public string PythonExecutable { get; init; } = "python";

    public GridSightJobOptions WithOutputDirectory(string outputDirectory) => new()
    {
        CorridorPath = CorridorPath,
        VegetationPath = VegetationPath,
        PointCloudPath = PointCloudPath,
        OutputDirectory = outputDirectory,
        BufferMeters = BufferMeters,
        VegetationClasses = [.. VegetationClasses],
        ChunkSize = ChunkSize,
        GroundClass = GroundClass,
        GroundSearchDistance = GroundSearchDistance,
        BaselinePointCloudPath = BaselinePointCloudPath,
        BaselineSurveyDate = BaselineSurveyDate,
        SurveyDate = SurveyDate,
        ChangeCellSizeMetres = ChangeCellSizeMetres,
        ChangeHeightThresholdSourceUnits = ChangeHeightThresholdSourceUnits,
        ConfirmVerticalReference = ConfirmVerticalReference,
        LogLevel = LogLevel,
        PythonExecutable = PythonExecutable
    };

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(CorridorPath)) errors.Add("A corridor GeoJSON path is required.");
        var hasVegetation = !string.IsNullOrWhiteSpace(VegetationPath);
        var hasPointCloud = !string.IsNullOrWhiteSpace(PointCloudPath);
        if (hasVegetation == hasPointCloud) errors.Add("Specify exactly one of VegetationPath or PointCloudPath.");
        if (string.IsNullOrWhiteSpace(OutputDirectory)) errors.Add("An output directory is required.");
        if (!string.IsNullOrWhiteSpace(BaselinePointCloudPath) && !hasPointCloud) errors.Add("A baseline point cloud can only be used with a current LAS/LAZ point cloud.");
        if (!string.IsNullOrWhiteSpace(BaselinePointCloudPath))
        {
            if (!ConfirmVerticalReference) errors.Add("Confirm that baseline and current LAS Z units and vertical datums are compatible before comparing repeat surveys.");
            if (!DateOnly.TryParseExact(BaselineSurveyDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var baselineDate)) errors.Add("Baseline survey date must use YYYY-MM-DD.");
            if (!DateOnly.TryParseExact(SurveyDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var currentDate)) errors.Add("Current survey date must use YYYY-MM-DD.");
            else if (DateOnly.TryParseExact(BaselineSurveyDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedBaseline) && currentDate <= parsedBaseline) errors.Add("Current survey date must be later than baseline survey date.");
        }
        if (!double.IsFinite(ChangeCellSizeMetres) || ChangeCellSizeMetres <= 0) errors.Add("ChangeCellSizeMetres must be greater than zero.");
        if (!double.IsFinite(ChangeHeightThresholdSourceUnits) || ChangeHeightThresholdSourceUnits < 0) errors.Add("ChangeHeightThresholdSourceUnits must be non-negative.");
        if (!double.IsFinite(BufferMeters) || BufferMeters <= 0) errors.Add("BufferMeters must be a finite number greater than zero.");
        if (ChunkSize <= 0) errors.Add("ChunkSize must be greater than zero.");
        if (GroundClass is < 0 or > 255) errors.Add("GroundClass must be a LAS classification value from 0 to 255.");
        if (!double.IsFinite(GroundSearchDistance) || GroundSearchDistance <= 0) errors.Add("GroundSearchDistance must be a finite number greater than zero.");
        if (VegetationClasses.Count == 0 || VegetationClasses.Any(value => value is < 0 or > 255) || VegetationClasses.Distinct().Count() != VegetationClasses.Count)
            errors.Add("VegetationClasses must contain unique classification codes from 0 to 255.");
        if (!new[] { "DEBUG", "INFO", "WARNING", "ERROR" }.Contains(LogLevel, StringComparer.OrdinalIgnoreCase))
            errors.Add("LogLevel must be DEBUG, INFO, WARNING or ERROR.");
        if (string.IsNullOrWhiteSpace(PythonExecutable)) errors.Add("PythonExecutable cannot be empty.");
        return errors;
    }
}
