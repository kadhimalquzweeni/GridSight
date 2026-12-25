using System.Diagnostics;
using GridSight.Api.Contracts;
using GridSight.Core;
using GridSight.Api.Storage;
using Microsoft.Extensions.Hosting;

namespace GridSight.Api;

public sealed class GridSightApiRuntime : IHostedService, IAsyncDisposable
{
    private GridSightConfiguration? _configuration;
    private IAnalysisRunRepository? _repository;
    private IGridSightJobRepository? _jobRepository;
    private GridSightWorkerLease? _workerLease;
    private GridSightJobQueue? _queue;
    private string? _repositoryRoot;
    private string? _configurationPath;
    private GridSightDatasetCatalog? _datasets;
    private INetworkAssetCatalog? _networkAssets;
    private readonly SemaphoreSlim _previewGate = new(1, 1);

    public GridSightJobQueue Queue => _queue ?? throw new InvalidOperationException("GridSight API runtime has not started.");
    public IAnalysisRunRepository Repository => _repository ?? throw new InvalidOperationException("GridSight API runtime has not started.");
    public IGridSightJobRepository JobRepository => _jobRepository ?? throw new InvalidOperationException("GridSight API runtime has not started.");
    public string OutputRoot { get; private set; } = string.Empty;
    public string DatasetRoot { get; private set; } = string.Empty;
    public GridSightDatasetCatalog Datasets => _datasets ?? throw new InvalidOperationException("GridSight dataset catalogue has not started.");
    public INetworkAssetCatalog NetworkAssets => _networkAssets ?? throw new InvalidOperationException("GridSight network asset catalogue has not started.");
    public string InputRoot { get; private set; } = string.Empty;
    public bool IsWorkerLeaseHeld => _workerLease?.IsHeld == true;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _repositoryRoot = ResolveRepositoryRoot();
        _configurationPath = Environment.GetEnvironmentVariable("GRIDSIGHT_CONFIG_PATH");
        if (string.IsNullOrWhiteSpace(_configurationPath))
            _configurationPath = Path.Combine(_repositoryRoot, "config", "gridsight.json");
        _configurationPath = Path.GetFullPath(_configurationPath);
        _configuration = GridSightConfiguration.Load(_configurationPath);

        InputRoot = Path.GetFullPath(Environment.GetEnvironmentVariable("GRIDSIGHT_API_INPUT_ROOT") ?? _repositoryRoot);
        OutputRoot = Path.GetFullPath(Environment.GetEnvironmentVariable("GRIDSIGHT_API_OUTPUT_ROOT")
            ?? Path.Combine(_repositoryRoot, "data", "api-output"));
        DatasetRoot = Path.GetFullPath(Environment.GetEnvironmentVariable("GRIDSIGHT_API_DATASET_ROOT")
            ?? Path.Combine(_repositoryRoot, "data", "datasets"));
        Directory.CreateDirectory(OutputRoot);
        _datasets = new GridSightDatasetCatalog(DatasetRoot);
        await _datasets.InitializeAsync(cancellationToken);
        _repository = CreateRepository();
        if (_configuration.DatabaseProvider.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase)
            || _configuration.DatabaseProvider.Equals("Postgres", StringComparison.OrdinalIgnoreCase))
            _networkAssets = new PostgresNetworkAssetCatalog(_configuration.GetPostgreSqlConnectionString(), Path.Combine(DatasetRoot, "network-assets"));
        else
            _networkAssets = new NetworkAssetCatalog(Path.Combine(DatasetRoot, "network-assets"));
        await _networkAssets.InitializeAsync(cancellationToken);
        await _repository.InitializeAsync(cancellationToken);
        _jobRepository = _repository as IGridSightJobRepository
            ?? throw new InvalidOperationException("The configured database does not support persistent GridSight jobs.");

        // Acquire the shared lease before reconciling stale work. The desktop and API must never
        // independently recover or execute the same persisted queue.
        _workerLease = await GridSightWorkerLease.AcquireAsync(_jobRepository, cancellationToken);
        await _repository.MarkInterruptedRunsAsync(DateTimeOffset.UtcNow, cancellationToken);
        _queue = new GridSightJobQueue(ExecuteAnalysisAsync, maxConcurrentJobs: 1,
            maxQueuedJobs: 100, persistence: _jobRepository, externalStopToken: _workerLease.LostToken);
        await _queue.InitializeAsync(cancellationToken);
    }

    public async Task<string> CreatePointCloudPreviewAsync(Guid datasetId, int maximumPoints, CancellationToken cancellationToken)
    {
        if (maximumPoints is < 1_000 or > 250_000)
            throw new ArgumentOutOfRangeException(nameof(maximumPoints), "Preview point limit must be between 1,000 and 250,000.");

        var dataset = await Datasets.GetAsync(datasetId, cancellationToken)
            ?? throw new FileNotFoundException("The registered point-cloud dataset was not found.");
        if (!dataset.DatasetType.Equals("PointCloud", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A 3D preview can only be generated for a registered PointCloud dataset.");

        var sourcePath = Datasets.GetFilePath(dataset);
        var previewDirectory = Path.Combine(OutputRoot, "dataset-previews");
        Directory.CreateDirectory(previewDirectory);
        var previewPath = Path.Combine(previewDirectory, dataset.Id.ToString("N") + "-" + maximumPoints.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".ply");
        var temporaryPreviewPath = previewPath + ".tmp";

        await _previewGate.WaitAsync(cancellationToken);
        Process? previewProcess = null;
        try
        {
            if (File.Exists(previewPath)) return previewPath;

            var python = OperatingSystem.IsWindows()
                ? Path.Combine(_repositoryRoot!, ".venv", "Scripts", "python.exe")
                : Path.Combine(_repositoryRoot!, ".venv", "bin", "python");
            if (!File.Exists(python)) python = _configuration!.Job.PythonExecutable;

            const string previewCommand =
                "from gridsight_pipeline.point_cloud_tools import create_desktop_preview; import sys; " +
                "create_desktop_preview(sys.argv[1], sys.argv[2], int(sys.argv[3]))";
            var start = new ProcessStartInfo(python)
            {
                WorkingDirectory = _configuration!.ResolveWorkingDirectory(_configurationPath!),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(previewCommand);
            start.ArgumentList.Add(sourcePath);
            start.ArgumentList.Add(temporaryPreviewPath);
            start.ArgumentList.Add(maximumPoints.ToString(System.Globalization.CultureInfo.InvariantCulture));

            previewProcess = new Process { StartInfo = start };
            if (!previewProcess.Start()) throw new InvalidOperationException("Could not start the Python point-cloud preview process.");
            var stdoutTask = previewProcess.StandardOutput.ReadToEndAsync();
            var stderrTask = previewProcess.StandardError.ReadToEndAsync();
            await previewProcess.WaitForExitAsync(cancellationToken);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (previewProcess.ExitCode != 0 || !File.Exists(temporaryPreviewPath))
            {
                try { if (File.Exists(temporaryPreviewPath)) File.Delete(temporaryPreviewPath); } catch (IOException) { }
                var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                throw new InvalidOperationException("Python could not create the point-cloud preview. " + detail.Trim());
            }
            File.Move(temporaryPreviewPath, previewPath, overwrite: true);
            return previewPath;
        }
        catch (OperationCanceledException)
        {
            if (previewProcess is { HasExited: false })
            {
                try
                {
                    previewProcess.Kill(entireProcessTree: true);
                    await previewProcess.WaitForExitAsync(CancellationToken.None);
                }
                catch (InvalidOperationException) { }
            }
            try { if (File.Exists(temporaryPreviewPath)) File.Delete(temporaryPreviewPath); } catch (IOException) { }
            throw;
        }
        finally
        {
            previewProcess?.Dispose();
            _previewGate.Release();
        }
    }

    public async Task<Guid> SubmitAsync(SubmitAnalysisRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsWorkerLeaseHeld) throw new InvalidOperationException("The API no longer owns the GridSight worker lease.");
        var corridor = await ResolveInputAsync(request.CorridorPath, request.CorridorDatasetId,
            "Corridor", [".geojson", ".json"], required: true, cancellationToken);
        var vegetation = await ResolveInputAsync(request.VegetationPath, request.VegetationDatasetId,
            "Vegetation", [".geojson", ".json"], required: false, cancellationToken);
        var pointCloud = await ResolveInputAsync(request.PointCloudPath, request.PointCloudDatasetId,
            "PointCloud", [".las", ".laz"], required: false, cancellationToken);
        var baseline = await ResolveInputAsync(request.BaselinePointCloudPath, request.BaselinePointCloudDatasetId,
            "PointCloud", [".las", ".laz"], required: false, cancellationToken);
        var baselineDataset = request.BaselinePointCloudDatasetId.HasValue
            ? await Datasets.GetAsync(request.BaselinePointCloudDatasetId.Value, cancellationToken) : null;
        var currentDataset = request.PointCloudDatasetId.HasValue
            ? await Datasets.GetAsync(request.PointCloudDatasetId.Value, cancellationToken) : null;
        var baselineSurveyDate = request.BaselineSurveyDate
            ?? baselineDataset?.SurveyDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var surveyDate = request.SurveyDate
            ?? currentDataset?.SurveyDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        if (request.BaselinePointCloudDatasetId.HasValue || request.BaselinePointCloudPath is not null)
        {
            if (!request.BaselinePointCloudDatasetId.HasValue || !request.PointCloudDatasetId.HasValue
                || baselineDataset is null || currentDataset is null)
                throw new ArgumentException("API repeat-survey comparison requires registered baseline and current PointCloud dataset IDs.");
            if (string.IsNullOrWhiteSpace(baselineSurveyDate) || string.IsNullOrWhiteSpace(surveyDate)
                || !DateOnly.TryParseExact(baselineSurveyDate, "yyyy-MM-dd", out var baselineDate)
                || !DateOnly.TryParseExact(surveyDate, "yyyy-MM-dd", out var currentDate)
                || currentDate <= baselineDate)
                throw new ArgumentException("Repeat-survey comparison requires valid survey dates, with the current survey later than the baseline.");
            var baselineSpatial = baselineDataset.SpatialMetadata;
            var currentSpatial = currentDataset.SpatialMetadata;
            if (baselineSpatial is null || currentSpatial is null
                || !(baselineSpatial.CoordinateReferenceSystem.StartsWith("EPSG:", StringComparison.Ordinal)
                    || baselineSpatial.CoordinateReferenceSystem.StartsWith("LAS WKT CRS VLR:", StringComparison.Ordinal))
                || !(currentSpatial.CoordinateReferenceSystem.StartsWith("EPSG:", StringComparison.Ordinal)
                    || currentSpatial.CoordinateReferenceSystem.StartsWith("LAS WKT CRS VLR:", StringComparison.Ordinal))
                || !string.Equals(baselineSpatial.CoordinateReferenceSystem, currentSpatial.CoordinateReferenceSystem, StringComparison.Ordinal)
                || !string.Equals(baselineSpatial.HorizontalUnits, currentSpatial.HorizontalUnits, StringComparison.Ordinal)
                || baselineSpatial.HorizontalUnits is "Unspecified LAS source units" or "Unknown")
                throw new ArgumentException("The selected surveys must have matching, declared horizontal CRS and units before comparison.");
            var verticalUnitsKnown = !baselineSpatial.VerticalUnits.Contains("Not determined", StringComparison.OrdinalIgnoreCase)
                && !currentSpatial.VerticalUnits.Contains("Not determined", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(baselineSpatial.VerticalUnits, "Unknown", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(currentSpatial.VerticalUnits, "Unknown", StringComparison.OrdinalIgnoreCase);
            if (verticalUnitsKnown
                && !string.Equals(baselineSpatial.VerticalUnits, currentSpatial.VerticalUnits, StringComparison.Ordinal))
                throw new ArgumentException("The selected surveys declare different vertical units.");
            if (!verticalUnitsKnown && !request.ConfirmVerticalReferenceCompatibility)
                throw new ArgumentException("Vertical units and datum are not available from these LAS headers. Explicitly confirm that both surveys use the same vertical units and vertical reference before comparing.");
        }

        var python = OperatingSystem.IsWindows()
            ? Path.Combine(_repositoryRoot!, ".venv", "Scripts", "python.exe")
            : Path.Combine(_repositoryRoot!, ".venv", "bin", "python");
        if (!File.Exists(python)) python = _configuration!.Job.PythonExecutable;
        var options = new GridSightJobOptions
        {
            CorridorPath = corridor,
            VegetationPath = vegetation,
            PointCloudPath = pointCloud,
            OutputDirectory = Path.Combine(OutputRoot, Guid.NewGuid().ToString("N")),
            BufferMeters = request.BufferMeters,
            VegetationClasses = request.VegetationClasses is null ? [] : [.. request.VegetationClasses],
            ChunkSize = request.ChunkSize,
            GroundClass = request.GroundClass,
            GroundSearchDistance = request.GroundSearchDistance,
            BaselinePointCloudPath = baseline,
            BaselineSurveyDate = baselineSurveyDate,
            SurveyDate = surveyDate,
            ChangeCellSizeMetres = request.ChangeCellSizeMetres,
            ChangeHeightThresholdSourceUnits = request.ChangeHeightThresholdSourceUnits,
            ConfirmVerticalReference = request.ConfirmVerticalReferenceCompatibility,
            LogLevel = _configuration!.Job.LogLevel,
            PythonExecutable = python
        };
        var errors = options.Validate();
        if (errors.Count > 0) throw new ArgumentException(string.Join(Environment.NewLine, errors));
        var runner = new PythonPipelineRunner(_configuration.ResolveWorkingDirectory(_configurationPath!));
        await runner.EnsurePipelineAvailableAsync(options.PythonExecutable, cancellationToken);
        return await Queue.SubmitAsync(options, cancellationToken);
    }

    private async Task<GridSightJobResult> ExecuteAnalysisAsync(
        GridSightJobOptions options,
        IProgress<(int Percent, string Stage)> queueProgress,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _workerLease?.LostToken ?? CancellationToken.None);
        var token = linked.Token;
        var workingDirectory = _configuration!.ResolveWorkingDirectory(_configurationPath!);
        var inputType = options.PointCloudPath is null ? "Vector" : "LiDAR";
        var inputPath = options.VegetationPath ?? options.PointCloudPath!;
        var outputDirectory = Path.GetFullPath(options.OutputDirectory);
        Directory.CreateDirectory(outputDirectory);
        var runId = Guid.NewGuid();
        await Repository.CreateRunAsync(new AnalysisRun(runId, DateTimeOffset.UtcNow, null, "Running",
            inputType, options.CorridorPath, inputPath, outputDirectory, options.BufferMeters,
            null, string.Empty, string.Empty), token);

        var standardOutput = string.Empty;
        var standardError = string.Empty;
        var exitCode = -1;
        try
        {
            var runner = new PythonPipelineRunner(workingDirectory);
            var progress = new Progress<PipelineProgress>(update =>
                queueProgress.Report((update.Percent, update.Stage)));
            var result = await runner.RunAsync(options, progress, token);
            standardOutput = result.StandardOutput;
            standardError = result.StandardError;
            exitCode = result.ExitCode;

            var artifacts = Directory.EnumerateFiles(outputDirectory, "*", SearchOption.TopDirectoryOnly)
                .Select(path =>
                {
                    var info = new FileInfo(path);
                    return new AnalysisArtifact(Guid.NewGuid(), runId, info.Name,
                        Path.GetRelativePath(outputDirectory, info.FullName), info.Length, info.LastWriteTimeUtc);
                }).ToArray();

            if (exitCode == 0 && Repository is ISpatialAnalysisRepository spatialRepository)
            {
                foreach (var artifact in artifacts.Where(item =>
                    item.FileName.EndsWith(".geojson", StringComparison.OrdinalIgnoreCase)))
                {
                    token.ThrowIfCancellationRequested();
                    await spatialRepository.StoreGeoJsonFeaturesAsync(runId,
                        Path.Combine(outputDirectory, artifact.RelativePath), token);
                }
            }

            await Repository.CompleteRunAsync(runId, DateTimeOffset.UtcNow,
                exitCode == 0 ? "Succeeded" : "Failed", exitCode,
                standardOutput, standardError, artifacts, token);
            return new GridSightJobResult(exitCode == 0,
                exitCode == 0 ? null : $"Python pipeline exited with code {exitCode}.");
        }
        catch (OperationCanceledException)
        {
            standardError = "Analysis cancelled because the request or shared worker lease was stopped.";
            await Repository.CompleteRunAsync(runId, DateTimeOffset.UtcNow, "Cancelled", null,
                standardOutput, standardError, [], CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            standardError = string.IsNullOrWhiteSpace(standardError)
                ? exception.ToString()
                : $"{standardError}{Environment.NewLine}{exception}";
            try
            {
                await Repository.CompleteRunAsync(runId, DateTimeOffset.UtcNow, "Failed",
                    exitCode < 0 ? null : exitCode, standardOutput, standardError, [], CancellationToken.None);
            }
            catch { /* The job queue records the execution failure if run-history persistence is unavailable. */ }
            return new GridSightJobResult(false, exception.Message);
        }
    }

    private async Task<string?> ResolveInputAsync(
        string? suppliedPath,
        Guid? datasetId,
        string expectedType,
        string[] allowedExtensions,
        bool required,
        CancellationToken cancellationToken)
    {
        var hasPath = !string.IsNullOrWhiteSpace(suppliedPath);
        if (hasPath && datasetId.HasValue)
            throw new ArgumentException("Supply either an input path or a registered dataset ID, not both.");
        if (datasetId.HasValue)
        {
            var dataset = await Datasets.GetAsync(datasetId.Value, cancellationToken)
                ?? throw new FileNotFoundException($"Registered dataset '{datasetId}' was not found.");
            if (!dataset.DatasetType.Equals(expectedType, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Dataset '{datasetId}' must have type {expectedType}.");
            return Datasets.GetFilePath(dataset);
        }
        if (!hasPath)
        {
            if (required) throw new ArgumentException($"A {expectedType} path or dataset ID is required.");
            return null;
        }
        return ResolveInputFile(suppliedPath!, allowedExtensions);
    }
    public string ResolveInputFile(string suppliedPath, params string[] allowedExtensions)
    {
        if (string.IsNullOrWhiteSpace(suppliedPath))
            throw new ArgumentException("An input file path is required.");
        var fullPath = Path.GetFullPath(Path.IsPathRooted(suppliedPath)
            ? suppliedPath : Path.Combine(InputRoot, suppliedPath));
        var relative = Path.GetRelativePath(InputRoot, fullPath);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
            throw new ArgumentException("Input files must be inside the configured GridSight API input directory.");
        if (!File.Exists(fullPath)) throw new FileNotFoundException("The requested input file does not exist.", fullPath);
        if (allowedExtensions.Length > 0 && !allowedExtensions.Contains(Path.GetExtension(fullPath), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Input file must use one of these extensions: {string.Join(", ", allowedExtensions)}.");
        return fullPath;
    }

    private IAnalysisRunRepository CreateRepository()
    {
        var provider = _configuration!.DatabaseProvider.Trim();
        if (provider.Equals("SQLite", StringComparison.OrdinalIgnoreCase))
            return new SqliteAnalysisRunRepository(_configuration.ResolveDatabasePath(_configurationPath!));
        if (provider.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("Postgres", StringComparison.OrdinalIgnoreCase))
            return new PostgresAnalysisRunRepository(_configuration.GetPostgreSqlConnectionString());
        throw new InvalidOperationException($"Unsupported database provider '{provider}'.");
    }

    private static string ResolveRepositoryRoot()
    {
        var configured = Environment.GetEnvironmentVariable("GRIDSIGHT_REPOSITORY_ROOT");
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);
        foreach (var candidate in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            var directory = new DirectoryInfo(candidate);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "pyproject.toml"))
                    && File.Exists(Path.Combine(directory.FullName, "config", "gridsight.json")))
                    return directory.FullName;
                directory = directory.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate the GridSight repository. Set GRIDSIGHT_REPOSITORY_ROOT.");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_queue is not null) await _queue.DisposeAsync();
        if (_workerLease is not null) await _workerLease.DisposeAsync();
        if (_networkAssets is not null) await _networkAssets.DisposeAsync();
        if (_repository is IAsyncDisposable disposable) await disposable.DisposeAsync();
        _queue = null;
        _workerLease = null;
        _repository = null;
    }

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));
}
