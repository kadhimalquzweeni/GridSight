using GridSight.Core;
if (args.Length == 0 || args.Contains("--help", StringComparer.OrdinalIgnoreCase))
{
    PrintUsage();
    return 0;
}
if (args.Length < 2 || args[0] != "--config")
{
    Console.Error.WriteLine("Invalid arguments.");
    PrintUsage();
    return 2;
}
var configurationPath = args[1];
var showHistory = args.Skip(2).Contains("--history", StringComparer.OrdinalIgnoreCase);
var limit = 10;
var limitIndex = Array.FindIndex(args, value => value == "--limit");
if (limitIndex >= 0 && (limitIndex + 1 >= args.Length ||
    !int.TryParse(args[limitIndex + 1], out limit) || limit is < 1 or > 100))
{
    Console.Error.WriteLine("--limit must be a number between 1 and 100.");
    return 2;
}
IAnalysisRunRepository? repository = null;
Guid? runId = null;
string standardOutput = string.Empty;
string standardError = string.Empty;
try
{
    var configuration = GridSightConfiguration.Load(configurationPath);
    var databaseProvider = configuration.DatabaseProvider.Trim();
    string databaseDescription;
    if (databaseProvider.Equals("SQLite", StringComparison.OrdinalIgnoreCase))
    {
        databaseDescription = configuration.ResolveDatabasePath(configurationPath);
        repository = new SqliteAnalysisRunRepository(databaseDescription);
    }
    else if (databaseProvider.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase) ||
             databaseProvider.Equals("Postgres", StringComparison.OrdinalIgnoreCase))
    {
        databaseDescription = $"PostgreSQL (environment variable: {configuration.PostgreSqlConnectionStringEnvironmentVariable})";
        repository = new PostgresAnalysisRunRepository(configuration.GetPostgreSqlConnectionString());
    }
    else
    {
        throw new InvalidOperationException($"Unsupported databaseProvider '{configuration.DatabaseProvider}'. Use SQLite or PostgreSQL.");
    }
    await repository.InitializeAsync();
    if (showHistory)
    {
        var history = await repository.GetRecentRunsAsync(limit);
        Console.WriteLine($"Recent GridSight runs ({history.Count})");
        foreach (var run in history)
        {
            Console.WriteLine($"{run.StartedAtUtc:u} | {run.Status,-9} | {run.InputType,-6} | exit: {run.ExitCode?.ToString() ?? "-"} | {run.Id}");
            Console.WriteLine($"  Input: {run.InputPath}");
        }
        return 0;
    }
    var errors = configuration.Job.Validate();
    if (errors.Count > 0)
    {
        foreach (var error in errors) Console.Error.WriteLine($"Configuration error: {error}");
        return 2;
    }
    var workingDirectory = configuration.ResolveWorkingDirectory(configurationPath);
    var inputType = string.IsNullOrWhiteSpace(configuration.Job.VegetationPath) ? "LiDAR" : "Vector";
    var inputPath = configuration.Job.VegetationPath ?? configuration.Job.PointCloudPath!;
    runId = Guid.NewGuid();
    await repository.CreateRunAsync(new AnalysisRun(runId.Value, DateTimeOffset.UtcNow, null, "Running",
        inputType, configuration.Job.CorridorPath, inputPath, configuration.Job.OutputDirectory,
        configuration.Job.BufferMeters, null, string.Empty, string.Empty));
    var runner = new PythonPipelineRunner(workingDirectory);
    Console.WriteLine("Starting GridSight Python pipeline...");
    Console.WriteLine($"Python working directory: {workingDirectory}");
    Console.WriteLine($"Database: {databaseDescription}");
    var result = await runner.RunAsync(configuration.Job);
    standardOutput = result.StandardOutput;
    standardError = result.StandardError;
    if (!string.IsNullOrWhiteSpace(standardOutput)) Console.Write(standardOutput);
    if (!string.IsNullOrWhiteSpace(standardError)) Console.Error.Write(standardError);
    var artifacts = DiscoverArtifacts(configuration.Job, inputType, runId.Value, workingDirectory);
    if (result.ExitCode == 0 && repository is ISpatialAnalysisRepository spatialRepository)
    {
        var outputDirectory = Path.IsPathRooted(configuration.Job.OutputDirectory)
            ? configuration.Job.OutputDirectory
            : Path.GetFullPath(Path.Combine(workingDirectory, configuration.Job.OutputDirectory));
        foreach (var artifact in artifacts.Where(item => item.FileName.EndsWith(".geojson", StringComparison.OrdinalIgnoreCase)))
            await spatialRepository.StoreGeoJsonFeaturesAsync(runId.Value, Path.Combine(outputDirectory, artifact.RelativePath));
    }
    var status = result.ExitCode == 0 ? "Succeeded" : "Failed";
    await repository.CompleteRunAsync(runId.Value, DateTimeOffset.UtcNow, status, result.ExitCode,
        standardOutput, standardError, artifacts);
    Console.WriteLine(result.ExitCode == 0
        ? $"GridSight job completed successfully. Run ID: {runId}"
        : $"GridSight job failed with exit code {result.ExitCode}. Run ID: {runId}");
    return result.ExitCode;
}
catch (Exception exception)
{
    standardError = string.IsNullOrWhiteSpace(standardError) ? exception.ToString() : $"{standardError}{Environment.NewLine}{exception}";
    if (repository is not null && runId.HasValue)
    {
        try { await repository.CompleteRunAsync(runId.Value, DateTimeOffset.UtcNow, "Failed", null, standardOutput, standardError, []); }
        catch (Exception persistenceException) { Console.Error.WriteLine($"Could not update the run history: {persistenceException.Message}"); }
    }
    Console.Error.WriteLine($"GridSight could not run the job: {exception.Message}");
    return 1;
}
static IReadOnlyCollection<AnalysisArtifact> DiscoverArtifacts(GridSightJobOptions job, string inputType, Guid runId, string workingDirectory)
{
    var names = inputType == "LiDAR"
        ? new[] { "nearby_lidar_vegetation.geojson", "point_cloud_summary.csv", "corridor_lidar_summary.csv", "corridor_map.png", "report.html" }
        : new[] { "nearby_vegetation.geojson", "summary.csv", "corridor_summary.csv", "corridor_map.png", "report.html" };
    var outputDirectory = Path.IsPathRooted(job.OutputDirectory) ? job.OutputDirectory : Path.GetFullPath(Path.Combine(workingDirectory, job.OutputDirectory));
    return names.Select(name => Path.Combine(outputDirectory, name)).Where(File.Exists).Select(path =>
    {
        var info = new FileInfo(path);
        return new AnalysisArtifact(Guid.NewGuid(), runId, info.Name, Path.GetRelativePath(outputDirectory, info.FullName),
            info.Length, info.LastWriteTimeUtc);
    }).ToArray();
}
static void PrintUsage()
{
    Console.WriteLine("GridSight command-line runner");
    Console.WriteLine("Usage: GridSight.Cli --config <path-to-json> [--history] [--limit <1-100>]");
    Console.WriteLine("Database provider is configured in gridsight.json (SQLite or PostgreSQL).");
}
