using GridSight.Api.Contracts;
using GridSight.Core;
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

    public GridSightJobQueue Queue => _queue ?? throw new InvalidOperationException("GridSight API runtime has not started.");
    public IAnalysisRunRepository Repository => _repository ?? throw new InvalidOperationException("GridSight API runtime has not started.");
    public IGridSightJobRepository JobRepository => _jobRepository ?? throw new InvalidOperationException("GridSight API runtime has not started.");
    public string OutputRoot { get; private set; } = string.Empty;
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
        Directory.CreateDirectory(OutputRoot);

        _repository = CreateRepository();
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

    public async Task<Guid> SubmitAsync(SubmitAnalysisRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsWorkerLeaseHeld) throw new InvalidOperationException("The API no longer owns the GridSight worker lease.");
        var corridor = ResolveInputFile(request.CorridorPath, ".geojson");
        var vegetation = string.IsNullOrWhiteSpace(request.VegetationPath)
            ? null : ResolveInputFile(request.VegetationPath, ".geojson");
        var pointCloud = string.IsNullOrWhiteSpace(request.PointCloudPath)
            ? null : ResolveInputFile(request.PointCloudPath, ".las", ".laz");
        var baseline = string.IsNullOrWhiteSpace(request.BaselinePointCloudPath)
            ? null : ResolveInputFile(request.BaselinePointCloudPath, ".las", ".laz");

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
            BaselineSurveyDate = request.BaselineSurveyDate,
            SurveyDate = request.SurveyDate,
            ChangeCellSizeMetres = request.ChangeCellSizeMetres,
            ChangeHeightThresholdSourceUnits = request.ChangeHeightThresholdSourceUnits,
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
        if (_repository is IAsyncDisposable disposable) await disposable.DisposeAsync();
        _queue = null;
        _workerLease = null;
        _repository = null;
    }

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));
}
