using GridSight.Core;
using Microsoft.Win32;
using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace GridSight.Desktop;

public partial class MainWindow : Window
{
    private string? _repositoryRoot;
    private string? _configurationPath;
    private GridSightConfiguration? _configuration;
    private IAnalysisRunRepository? _repository;
    private GridSightJobQueue? _jobQueue;
    private GridSightWorkerLease? _workerLease;
    private CancellationTokenSource? _runCancellation;
    private bool _isRunning;
    private Process? _terminalProcess;
    private bool _terminalCommandRunning;
    private string? _terminalCompletionSignalPath;
    private string? _latestOutputDirectory;
    private string? _datasetPreviewOverridePath;
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;
    private bool _isClosing;
    private bool _apiWorkerOwnsQueue;

    public MainWindow()
    {
        InitializeComponent();
        WireViewEvents();
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void WireViewEvents()
    {
        DashboardView.RefreshDashboardButton.Click += RefreshDashboard_Click;
        DashboardView.OpenInteractiveMapButton.Click += MapNavButton_Click;
        DashboardView.ViewHistoryButton.Click += HistoryNavButton_Click;
        AnalysisView.BrowseCorridorButton.Click += BrowseCorridor_Click;
        AnalysisView.BrowseInputButton.Click += BrowseInput_Click;
        AnalysisView.BrowseBaselineButton.Click += BrowseBaseline_Click;
        AnalysisView.InputTypeCombo.SelectionChanged += InputTypeCombo_SelectionChanged;
        AnalysisView.RunButton.Click += RunAnalysis_Click;
        AnalysisView.CancelButton.Click += CancelRun_Click;
        AnalysisView.RetryJobButton.Click += RetryJob_Click;
        AnalysisView.JobsGrid.SelectionChanged += JobsGrid_SelectionChanged;
        TerminalView.StartTerminalButton.Click += StartTerminal_Click;
        TerminalView.CopyTerminalOutputButton.Click += CopyTerminalOutput_Click;
        TerminalView.ClearTerminalOutputButton.Click += ClearTerminalOutput_Click;
        TerminalView.StopTerminalButton.Click += StopTerminal_Click;
        TerminalView.TerminalRunButton.Click += RunTerminalCommand_Click;
        TerminalView.TerminalCommandBox.KeyDown += TerminalCommandBox_KeyDown;
        HistoryView.RefreshHistoryButton.Click += RefreshHistory_Click;
        DatasetBrowserView.StatusChanged += (_, message) => DatabaseStatusText.Text = message;
        DatasetBrowserView.PointCloudPreviewReady += OpenDatasetPointCloudPreview;
        NetworkExplorerView.StatusChanged += message => DatabaseStatusText.Text = message;
        NetworkExplorerView.NetworkMapReady += OpenNetworkMap;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _instanceMutex = new Mutex(initiallyOwned: true, name: @"Local\GridSight.Desktop.SingleInstance", createdNew: out _ownsInstanceMutex);
            if (!_ownsInstanceMutex)
                throw new InvalidOperationException("Another GridSight Desktop instance is already open. Close it before starting another instance so the persistent job queue has a single active worker.");
            _repositoryRoot = FindRepositoryRoot();
            _configurationPath = Path.Combine(_repositoryRoot, "config", "gridsight.json");
            _configuration = GridSightConfiguration.Load(_configurationPath);
            try { await InitializeJobQueueAsync(); }
            catch (InvalidOperationException exception) when (exception.Message.Contains("Another GridSight desktop or API worker", StringComparison.OrdinalIgnoreCase))
            {
                _apiWorkerOwnsQueue = true;
            }
            AnalysisView.CorridorPathBox.Text = _configuration.Job.CorridorPath;
            AnalysisView.InputPathBox.Text = _configuration.Job.VegetationPath ?? _configuration.Job.PointCloudPath ?? string.Empty;
            AnalysisView.InputTypeCombo.SelectedIndex = string.IsNullOrWhiteSpace(_configuration.Job.VegetationPath) ? 1 : 0;
            AnalysisView.BufferMetersBox.Text = _configuration.Job.BufferMeters.ToString(System.Globalization.CultureInfo.InvariantCulture);
            AnalysisView.OutputDirectoryBox.Text = _configuration.Job.OutputDirectory;
            DashboardView.ProviderText.Text = _configuration.DatabaseProvider;
            DatabaseStatusText.Text = _apiWorkerOwnsQueue
                ? $"{_configuration.DatabaseProvider} connected • API owns analysis worker"
                : $"{_configuration.DatabaseProvider} configured";
            PythonStatusText.Text = $"Python: {ResolvePythonExecutable()}";
            await RefreshDashboardAsync();
        }
        catch (Exception exception)
        {
            DatabaseStatusText.Text = "Configuration unavailable";
            AnalysisView.ConsoleOutputBox.Text = exception.ToString();
            ShowError("GridSight startup", exception);
        }
    }

    private async void ConfigurePostgres_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var envFilePath = Path.Combine(_repositoryRoot!, ".env");
            if (!File.Exists(envFilePath))
            {
                var exampleEnvPath = Path.Combine(_repositoryRoot!, ".env.example");
                if (!File.Exists(exampleEnvPath))
                    throw new FileNotFoundException("Neither .env nor .env.example could be found in the GridSight repository.", exampleEnvPath);

                File.Copy(exampleEnvPath, envFilePath);
            }

            const string variableName = "GRIDSIGHT_POSTGRES_CONNECTION_STRING";
            var connectionString = File.ReadLines(envFilePath)
                .Select(line => line.Trim())
                .Where(line => line.StartsWith(variableName + "=", StringComparison.Ordinal))
                .Select(line => line[(variableName.Length + 1)..].Trim())
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

            if (string.IsNullOrWhiteSpace(connectionString))
                throw new InvalidOperationException($"Add {variableName}=... to your .env file, then try again.");

            connectionString = connectionString.Trim().Trim('"');

            Environment.SetEnvironmentVariable(variableName, connectionString, EnvironmentVariableTarget.User);
            Environment.SetEnvironmentVariable(variableName, connectionString, EnvironmentVariableTarget.Process);

            DatabaseStatusText.Text = "Starting PostGIS…";
            await StartPostgresContainerAsync();

            if (_jobQueue is not null)
            {
                await _jobQueue.DisposeAsync();
                _jobQueue = null;
            }
            if (_workerLease is not null)
            {
                await _workerLease.DisposeAsync();
                _workerLease = null;
            }
            if (_repository is IAsyncDisposable disposable)
                await disposable.DisposeAsync();
            _repository = null;

            DatabaseStatusText.Text = "PostgreSQL connection set — checking…";
            await RefreshDashboardAsync();
            await InitializeJobQueueAsync();
        }
        catch (Exception exception)
        {
            ShowError("Unable to configure PostgreSQL", exception);
        }
    }

    private async Task StartPostgresContainerAsync()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "docker",
            Arguments = "compose up -d",
            WorkingDirectory = _repositoryRoot!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start Docker. Make sure Docker Desktop is installed and running.");
        var standardOutputTask = process.StandardOutput.ReadToEndAsync();
        var standardErrorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var standardOutput = await standardOutputTask;
        var standardError = await standardErrorTask;

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(standardError) ? standardOutput : standardError;
            throw new InvalidOperationException($"Docker Compose could not start PostGIS (exit code {process.ExitCode}). {detail.Trim()}");
        }
    }

    private string FindRepositoryRoot()
    {
        var candidates = new[] { Environment.CurrentDirectory, AppContext.BaseDirectory };
        foreach (var candidate in candidates)
        {
            var directory = new DirectoryInfo(candidate);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "pyproject.toml")) &&
                    File.Exists(Path.Combine(directory.FullName, "config", "gridsight.json")))
                    return directory.FullName;
                directory = directory.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate the GridSight repository. Launch the desktop application from the repository or its Visual Studio project.");
    }

    private string ResolvePythonExecutable()
    {
        var virtualEnvironmentPython = Path.Combine(_repositoryRoot!, ".venv", "Scripts", "python.exe");
        return File.Exists(virtualEnvironmentPython) ? virtualEnvironmentPython : _configuration!.Job.PythonExecutable;
    }

    private IAnalysisRunRepository CreateRepository()
    {
        var provider = _configuration!.DatabaseProvider.Trim();
        if (provider.Equals("SQLite", StringComparison.OrdinalIgnoreCase))
            return new SqliteAnalysisRunRepository(_configuration.ResolveDatabasePath(_configurationPath!));
        if (provider.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase) || provider.Equals("Postgres", StringComparison.OrdinalIgnoreCase))
            return new PostgresAnalysisRunRepository(_configuration.GetPostgreSqlConnectionString());
        throw new InvalidOperationException($"Unsupported database provider '{provider}'.");
    }

    private async Task<IAnalysisRunRepository> GetRepositoryAsync()
    {
        if (_repository is not null) return _repository;
        _repository = CreateRepository();
        try
        {
            await _repository.InitializeAsync();
            return _repository;
        }
        catch
        {
            if (_repository is IAsyncDisposable disposable) await disposable.DisposeAsync();
            _repository = null;
            throw;
        }
    }

    private GridSightJobOptions BuildJobOptions()
    {
        var corridor = AnalysisView.CorridorPathBox.Text.Trim();
        var input = AnalysisView.InputPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(corridor) || string.IsNullOrWhiteSpace(input))
            throw new InvalidOperationException("Select a corridor file and an analysis input file.");
        if (!double.TryParse(AnalysisView.BufferMetersBox.Text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var buffer) || !double.IsFinite(buffer) || buffer <= 0)
            throw new InvalidOperationException("Buffer distance must be a number greater than zero.");

        var isLidar = AnalysisView.InputTypeCombo.SelectedIndex == 1;
        var baselinePath = AnalysisView.BaselinePointCloudPathBox.Text.Trim();
        if (!double.TryParse(AnalysisView.ChangeCellSizeBox.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var changeCellSize) || !double.IsFinite(changeCellSize) || changeCellSize <= 0)
            throw new InvalidOperationException("Change grid cell size must be a number greater than zero.");
        if (!double.TryParse(AnalysisView.ChangeHeightThresholdBox.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var changeThreshold) || !double.IsFinite(changeThreshold) || changeThreshold < 0)
            throw new InvalidOperationException("Height change threshold must be a non-negative number.");
        return new GridSightJobOptions
        {
            CorridorPath = corridor,
            VegetationPath = isLidar ? null : input,
            PointCloudPath = isLidar ? input : null,
            OutputDirectory = Path.IsPathRooted(AnalysisView.OutputDirectoryBox.Text.Trim())
                ? AnalysisView.OutputDirectoryBox.Text.Trim()
                : Path.GetFullPath(Path.Combine(_configuration.ResolveWorkingDirectory(_configurationPath!), AnalysisView.OutputDirectoryBox.Text.Trim())),
            BufferMeters = buffer,
            VegetationClasses = _configuration!.Job.VegetationClasses,
            ChunkSize = _configuration.Job.ChunkSize,
            GroundClass = _configuration.Job.GroundClass,
            GroundSearchDistance = _configuration.Job.GroundSearchDistance,
            BaselinePointCloudPath = isLidar && !string.IsNullOrWhiteSpace(baselinePath) ? baselinePath : null,
            BaselineSurveyDate = AnalysisView.BaselineSurveyDateBox.Text.Trim(),
            SurveyDate = AnalysisView.SurveyDateBox.Text.Trim(),
            ChangeCellSizeMetres = changeCellSize,
            ChangeHeightThresholdSourceUnits = changeThreshold,
            ConfirmVerticalReference = AnalysisView.ConfirmVerticalReferenceCheckBox.IsChecked == true,
            LogLevel = _configuration.Job.LogLevel,
            PythonExecutable = ResolvePythonExecutable()
        };
    }

    private async void RunAnalysis_Click(object sender, RoutedEventArgs e) => await QueueAnalysisAsync();

    private static IReadOnlyCollection<AnalysisArtifact> DiscoverArtifacts(GridSightJobOptions options, string inputType, Guid runId, string outputDirectory)
    {
        var names = inputType == "LiDAR"
            ? new[] { "corridor_preview.geojson", "nearby_lidar_vegetation.geojson", "network_assets.geojson", "network_clearance_observations.geojson", "point_cloud_summary.csv", "corridor_lidar_summary.csv", "network_clearance_summary.csv", "span_clearance_observations.csv", "span_risk_summary.csv", "vegetation_work_plan.csv", "vegetation_work_plan.geojson", "vegetation_work_plan.json", "network_vegetation_intelligence.csv", "network_vegetation_intelligence.geojson", "network_vegetation_intelligence.json", "network_model.json", "terrain_dtm.tif", "elevation_profile.csv", "terrain_summary.csv", "terrain_summary.json", "terrain_model.json", "survey_quality_summary.json", "survey_quality_overview.csv", "survey_quality_components.csv", "survey_quality_by_corridor.csv", "vegetation_changes.geojson", "vegetation_growth.csv", "vegetation_change_summary.json", "vegetation_change_model.json", "conductor_scenarios.json", "scenario_clearance_observations.csv", "scenario_clearance_observations.geojson", "scenario_comparison.csv", "scenario_work_plan.csv", "network_model_reference.json", "network_model_high_temperature.json", "network_model_high_wind.json", "network_model_combined_stress.json", "corridor_map.png", "report.html", "pdal_summary.json", "point_cloud_preview.ply" }
            : new[] { "corridor_preview.geojson", "nearby_vegetation.geojson", "summary.csv", "corridor_summary.csv", "corridor_map.png", "report.html" };
        return names.Select(name => Path.Combine(outputDirectory, name)).Where(File.Exists).Select(path =>
        {
            var info = new FileInfo(path);
            return new AnalysisArtifact(Guid.NewGuid(), runId, info.Name, Path.GetRelativePath(outputDirectory, info.FullName),
                info.Length, info.LastWriteTimeUtc);
        }).ToArray();
    }

    private void SetRunningState(bool running)
    {
        AnalysisView.RunButton.IsEnabled = !running;
        AnalysisView.CancelButton.IsEnabled = running;
        AnalysisView.RunProgressBar.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        AnalysisView.RunProgressBar.IsIndeterminate = false;
        AnalysisView.RunProgressBar.Value = running ? 5 : 0;
        AnalysisView.RunStatusText.Text = running ? "Processing corridor data…" : AnalysisView.RunStatusText.Text;
    }

    private void AppendConsole(string text)
    {
        AnalysisView.ConsoleOutputBox.AppendText(text.TrimEnd() + Environment.NewLine);
        AnalysisView.ConsoleOutputBox.ScrollToEnd();
    }

    private async Task RefreshDashboardAsync()
    {
        try
        {
            var repository = await GetRepositoryAsync();
            var runs = await repository.GetRecentRunsAsync(100);
            DashboardView.TotalRunsText.Text = runs.Count.ToString();
            DashboardView.LatestStatusText.Text = runs.FirstOrDefault()?.Status ?? "No runs yet";
            DashboardView.ProviderText.Text = _configuration!.DatabaseProvider;
            DashboardView.RecentRunsList.ItemsSource = runs.Take(6).ToArray();
            DatabaseStatusText.Text = _apiWorkerOwnsQueue
                ? $"{_configuration.DatabaseProvider} connected • API owns analysis worker"
                : $"{_configuration.DatabaseProvider} connected";
            var configuredOutputDirectory = Path.IsPathRooted(_configuration.Job.OutputDirectory)
                ? _configuration.Job.OutputDirectory
                : Path.GetFullPath(Path.Combine(_configuration.ResolveWorkingDirectory(_configurationPath!), _configuration.Job.OutputDirectory));
            LoadMapPreview(_latestOutputDirectory ?? configuredOutputDirectory);
        }
        catch (Exception exception)
        {
            DatabaseStatusText.Text = "Database connection failed";
            PythonStatusText.Text = exception.GetBaseException().Message;
            PythonStatusText.ToolTip = exception.ToString();
        }
    }

    private void LoadMapPreview(string outputDirectory)
    {
        _latestOutputDirectory = outputDirectory;
        PointCloudView.LoadPreview(Path.Combine(outputDirectory, "point_cloud_preview.ply"));
        var mapPath = Path.Combine(outputDirectory, "corridor_map.png");
        if (!File.Exists(mapPath))
        {
            DashboardView.MapPreviewImage.Visibility = Visibility.Collapsed;
            DashboardView.MapPlaceholder.Visibility = Visibility.Visible;
            DashboardView.MapPathText.Text = "No generated map found";
            LoadInteractiveMap(outputDirectory);
            return;
        }

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri(mapPath, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();
        DashboardView.MapPreviewImage.Source = bitmap;
        DashboardView.MapPreviewImage.Visibility = Visibility.Visible;
        DashboardView.MapPlaceholder.Visibility = Visibility.Collapsed;
        DashboardView.MapPathText.Text = mapPath;
        LoadInteractiveMap(outputDirectory);
    }

    private void LoadInteractiveMap(string outputDirectory)
    {
        var corridorPreviewPath = Path.Combine(outputDirectory, "corridor_preview.geojson");
        if (!File.Exists(corridorPreviewPath))
        {
            var configuredCorridor = _configuration!.Job.CorridorPath;
            corridorPreviewPath = Path.IsPathRooted(configuredCorridor)
                ? configuredCorridor
                : Path.GetFullPath(Path.Combine(
                    _configuration.ResolveWorkingDirectory(_configurationPath!), configuredCorridor));
        }

        var lidarObservations = Path.Combine(outputDirectory, "nearby_lidar_vegetation.geojson");
        var vectorObservations = Path.Combine(outputDirectory, "nearby_vegetation.geojson");
        var observationsPath = File.Exists(lidarObservations)
            ? lidarObservations
            : File.Exists(vectorObservations) ? vectorObservations : null;

        var workPlanPath = Path.Combine(outputDirectory, "vegetation_work_plan.geojson");
        var intelligencePath = Path.Combine(outputDirectory, "network_vegetation_intelligence.geojson");
        MapView.LoadMap(corridorPreviewPath, observationsPath,
            File.Exists(workPlanPath) ? workPlanPath : null,
            File.Exists(intelligencePath) ? intelligencePath : null);
    }

    private async Task RefreshHistoryAsync()
    {
        var repository = await GetRepositoryAsync();
        HistoryView.HistoryGrid.ItemsSource = await repository.GetRecentRunsAsync(100);
    }

    private async void RefreshHistory_Click(object sender, RoutedEventArgs e)
    {
        try { await RefreshHistoryAsync(); }
        catch (Exception exception) { ShowError("History unavailable", exception); }
    }

    private async void RefreshDashboard_Click(object sender, RoutedEventArgs e) => await RefreshDashboardAsync();

    private void DashboardNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardView.Visibility = Visibility.Visible;
        MapView.Visibility = Visibility.Collapsed;
        AnalysisView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        TerminalView.Visibility = Visibility.Collapsed;
        PointCloudView.Visibility = Visibility.Collapsed;
        DatasetBrowserView.Visibility = Visibility.Collapsed;
        SetPageHeader("WORKSPACE / OVERVIEW", "Corridor overview", "Monitor analysis activity and inspect generated geospatial outputs.");
        _ = RefreshDashboardAsync();
    }

    private void MapNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardView.Visibility = Visibility.Collapsed;
        MapView.Visibility = Visibility.Visible;
        AnalysisView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        TerminalView.Visibility = Visibility.Collapsed;
        PointCloudView.Visibility = Visibility.Collapsed;
        DatasetBrowserView.Visibility = Visibility.Collapsed;
        SetPageHeader("WORKSPACE / MAP", "Interactive spatial viewer", "Explore corridor geometry and vegetation observations, then inspect individual feature attributes.");
        var configuredOutputDirectory = Path.IsPathRooted(_configuration!.Job.OutputDirectory)
            ? _configuration.Job.OutputDirectory
            : Path.GetFullPath(Path.Combine(_configuration.ResolveWorkingDirectory(_configurationPath!), _configuration.Job.OutputDirectory));
        LoadInteractiveMap(_latestOutputDirectory ?? configuredOutputDirectory);
    }

    private void OpenDatasetPointCloudPreview(string path)
    {
        _datasetPreviewOverridePath = path;
        PointCloudNavButton_Click(this, new RoutedEventArgs());
    }

    private void PointCloudNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardView.Visibility = Visibility.Collapsed;
        MapView.Visibility = Visibility.Collapsed;
        AnalysisView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        TerminalView.Visibility = Visibility.Collapsed;
        PointCloudView.Visibility = Visibility.Visible;
        DatasetBrowserView.Visibility = Visibility.Collapsed;
        SetPageHeader("WORKSPACE / LIDAR", "3D point-cloud viewer", "Inspect the sampled LAS/LAZ point cloud with classification colours and interactive 3D navigation.");
        if (!string.IsNullOrWhiteSpace(_datasetPreviewOverridePath))
        {
            var previewPath = _datasetPreviewOverridePath;
            _datasetPreviewOverridePath = null;
            PointCloudView.LoadPreview(previewPath);
            SetPageHeader("WORKSPACE / DATASET LIDAR", "Registered survey preview", "Inspect a sampled raw LAS/LAZ dataset and any loaded repeat-survey change overlay.");
            return;
        }
        var outputDirectory = _latestOutputDirectory;
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            var configuredOutput = _configuration!.Job.OutputDirectory;
            outputDirectory = Path.IsPathRooted(configuredOutput)
                ? configuredOutput
                : Path.GetFullPath(Path.Combine(_configuration.ResolveWorkingDirectory(_configurationPath!), configuredOutput));
        }
        PointCloudView.LoadPreview(Path.Combine(outputDirectory, "point_cloud_preview.ply"));
    }

    private void AnalysisNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardView.Visibility = Visibility.Collapsed;
        MapView.Visibility = Visibility.Collapsed;
        AnalysisView.Visibility = Visibility.Visible;
        HistoryView.Visibility = Visibility.Collapsed;
        TerminalView.Visibility = Visibility.Collapsed;
        PointCloudView.Visibility = Visibility.Collapsed;
        DatasetBrowserView.Visibility = Visibility.Collapsed;
        SetPageHeader("WORKSPACE / ANALYSIS", "New corridor analysis", "Configure a vector or LiDAR workflow using the existing Python engine.");
    }

    private void HistoryNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardView.Visibility = Visibility.Collapsed;
        MapView.Visibility = Visibility.Collapsed;
        AnalysisView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Visible;
        TerminalView.Visibility = Visibility.Collapsed;
        PointCloudView.Visibility = Visibility.Collapsed;
        DatasetBrowserView.Visibility = Visibility.Collapsed;
        SetPageHeader("WORKSPACE / RECORDS", "Analysis history", "Review previous processing runs and their execution status.");
        _ = RefreshHistoryAsync();
    }

    private async void TerminalNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardView.Visibility = Visibility.Collapsed;
        MapView.Visibility = Visibility.Collapsed;
        AnalysisView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        TerminalView.Visibility = Visibility.Visible;
        PointCloudView.Visibility = Visibility.Collapsed;
        DatasetBrowserView.Visibility = Visibility.Collapsed;
        DatasetBrowserView.Visibility = Visibility.Collapsed;
        SetPageHeader("WORKSPACE / TOOLS", "PowerShell terminal", "Run local development, Docker, Python and .NET commands without leaving GridSight.");
        await StartTerminalAsync();
        TerminalView.TerminalCommandBox.Focus();
    }

    private async void StartTerminal_Click(object sender, RoutedEventArgs e)
    {
        await StartTerminalAsync();
        TerminalView.TerminalCommandBox.Focus();
    }

    private async Task StartTerminalAsync()
    {
        if (_terminalProcess is { HasExited: false }) return;

        // PowerShell calls its prompt function after each completed command. Use that
        // lifecycle hook for completion signalling instead of injecting a visible
        // marker command into the user's input stream.
        _terminalCompletionSignalPath = Path.Combine(
            Path.GetTempPath(), $"gridsight-terminal-{Guid.NewGuid():N}.signal");
        var escapedSignalPath = _terminalCompletionSignalPath.Replace("'", "''");
        var startupScript =
            "$global:GridSightCompletionSignalPath = '" + escapedSignalPath + "'" + Environment.NewLine +
            "function global:prompt {" + Environment.NewLine +
            "    if ([System.IO.File]::Exists($global:GridSightCompletionSignalPath)) {" + Environment.NewLine +
            "        [System.IO.File]::WriteAllText($global:GridSightCompletionSignalPath, 'complete')" + Environment.NewLine +
            "    }" + Environment.NewLine +
            "    \"PS $($executionContext.SessionState.Path.CurrentLocation)> \"" + Environment.NewLine +
            "}";
        var encodedStartupScript = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(startupScript));

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoLogo -NoProfile -NoExit -EncodedCommand {encodedStartupScript}",
            WorkingDirectory = _repositoryRoot ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is null) return;
            var line = args.Data;
            Dispatcher.InvokeAsync(() => AppendTerminalOutput(line));
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null)
                Dispatcher.InvokeAsync(() => AppendTerminalOutput(args.Data));
        };

        try
        {
            if (!process.Start()) throw new InvalidOperationException("PowerShell could not be started.");
            _terminalProcess = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            TerminalView.TerminalWorkingDirectoryText.Text = $"PowerShell  •  {startInfo.WorkingDirectory}";
            AppendTerminalOutput("GridSight integrated PowerShell");
            AppendTerminalOutput("Commands run in the repository directory. Environment changes apply to this terminal session.");
            AppendTerminalOutput(string.Empty);
            await SendTerminalCommandAsync("$PSVersionTable.PSVersion.ToString()", false);
        }
        catch (Exception exception)
        {
            process.Dispose();
            _terminalProcess = null;
            _terminalCompletionSignalPath = null;
            TerminalView.TerminalWorkingDirectoryText.Text = "PowerShell unavailable";
            AppendTerminalOutput($"Unable to start PowerShell: {exception.Message}");
        }
    }

    private async Task SendTerminalCommandAsync(string command, bool echoCommand = true)
    {
        if (_terminalCommandRunning) return;
        if (_terminalProcess is null || _terminalProcess.HasExited)
        {
            AppendTerminalOutput("PowerShell is not running. Select PowerShell in the sidebar to start a new session.");
            return;
        }
        if (string.IsNullOrWhiteSpace(_terminalCompletionSignalPath))
        {
            AppendTerminalOutput("PowerShell completion signalling is unavailable. Restart the shell.");
            return;
        }

        _terminalCommandRunning = true;
        TerminalView.TerminalRunButton.IsEnabled = false;
        try
        {
            if (echoCommand)
                AppendTerminalOutput($"PS> {command}");

            // The custom PowerShell prompt marks this file complete after the command
            // finishes. No internal command is written to or echoed by the shell.
            var completionFile = _terminalCompletionSignalPath;
            File.WriteAllText(completionFile, "pending");
            await _terminalProcess.StandardInput.WriteLineAsync(command);

            var deadline = DateTime.UtcNow.AddMinutes(30);
            while (true)
            {
                if (_terminalProcess.HasExited)
                    throw new InvalidOperationException("PowerShell exited before the command completed.");
                if (File.Exists(completionFile) &&
                    string.Equals(File.ReadAllText(completionFile), "complete", StringComparison.Ordinal))
                    break;
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException();
                await Task.Delay(100);
            }
        }
        catch (TimeoutException)
        {
            AppendTerminalOutput("Command is still running or waiting for interactive input. Stop the shell to terminate it.");
        }
        catch (Exception exception)
        {
            AppendTerminalOutput($"Terminal error: {exception.Message}");
        }
        finally
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(_terminalCompletionSignalPath) &&
                    File.Exists(_terminalCompletionSignalPath))
                    File.Delete(_terminalCompletionSignalPath);
            }
            catch (IOException) { }

            _terminalCommandRunning = false;
            TerminalView.TerminalRunButton.IsEnabled = true;
            TerminalView.TerminalCommandBox.Focus();
        }
    }

    private async void RunTerminalCommand_Click(object sender, RoutedEventArgs e)
    {
        var command = TerminalView.TerminalCommandBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(command)) return;
        TerminalView.TerminalCommandBox.Clear();
        await SendTerminalCommandAsync(command);
    }

    private async void TerminalCommandBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // Enter inserts a new line in the script editor. Ctrl+Enter runs the full
        // multi-line script; the Run Script button provides the same action.
        if (e.Key != System.Windows.Input.Key.Enter ||
            (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != System.Windows.Input.ModifierKeys.Control)
            return;

        e.Handled = true;
        await RunTerminalCommand_ClickAsync();
    }

    private async Task RunTerminalCommand_ClickAsync()
    {
        var command = TerminalView.TerminalCommandBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(command)) return;
        TerminalView.TerminalCommandBox.Clear();
        await SendTerminalCommandAsync(command);
    }

    private void AppendTerminalOutput(string text)
    {
        TerminalView.TerminalOutputBox.AppendText(text + Environment.NewLine);
        TerminalView.TerminalOutputBox.ScrollToEnd();
    }

    private void CopyTerminalOutput_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(TerminalView.TerminalOutputBox.Text); }
        catch (Exception exception) { AppendTerminalOutput($"Unable to copy output: {exception.Message}"); }
    }

    private void ClearTerminalOutput_Click(object sender, RoutedEventArgs e) => TerminalView.TerminalOutputBox.Clear();

    private void StopTerminal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_terminalProcess is { HasExited: false })
                _terminalProcess.Kill(entireProcessTree: true);
            _terminalProcess?.Dispose();
            _terminalProcess = null;
            if (!string.IsNullOrWhiteSpace(_terminalCompletionSignalPath) && File.Exists(_terminalCompletionSignalPath))
                File.Delete(_terminalCompletionSignalPath);
            _terminalCompletionSignalPath = null;
            TerminalView.TerminalWorkingDirectoryText.Text = "PowerShell stopped";
            AppendTerminalOutput("PowerShell session stopped.");
        }
        catch (Exception exception) { AppendTerminalOutput($"Unable to stop PowerShell: {exception.Message}"); }
    }

    private void SetPageHeader(string eyebrow, string title, string subtitle)
    {
        PageEyebrowText.Text = eyebrow;
        PageTitleText.Text = title;
        PageSubtitleText.Text = subtitle;
    }

    private void InputTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AnalysisView.VegetationLabel is null || AnalysisView.InputPathBox is null) return;
        var lidar = AnalysisView.InputTypeCombo.SelectedIndex == 1;
        AnalysisView.RepeatSurveyPanel.Visibility = lidar ? Visibility.Visible : Visibility.Collapsed;
        AnalysisView.ConfirmVerticalReferenceCheckBox.Visibility = lidar ? Visibility.Visible : Visibility.Collapsed;
        AnalysisView.VerticalReferenceHintText.Visibility = lidar ? Visibility.Visible : Visibility.Collapsed;
        AnalysisView.VegetationLabel.Text = lidar ? "LiDAR point cloud (LAS / LAZ)" : "Vegetation dataset (GeoJSON)";
        if (lidar && AnalysisView.InputPathBox.Text.EndsWith(".geojson", StringComparison.OrdinalIgnoreCase)) AnalysisView.InputPathBox.Text = string.Empty;
        if (!lidar && (AnalysisView.InputPathBox.Text.EndsWith(".las", StringComparison.OrdinalIgnoreCase) || AnalysisView.InputPathBox.Text.EndsWith(".laz", StringComparison.OrdinalIgnoreCase))) AnalysisView.InputPathBox.Text = string.Empty;
    }

    private void BrowseCorridor_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Select corridor GeoJSON", Filter = "GeoJSON files (*.geojson;*.json)|*.geojson;*.json|All files (*.*)|*.*" };
        if (dialog.ShowDialog(this) == true) AnalysisView.CorridorPathBox.Text = MakeRepositoryRelative(dialog.FileName);
    }

    private void BrowseBaseline_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Select baseline LAS / LAZ survey", Filter = "LiDAR files (*.las;*.laz)|*.las;*.laz|All files (*.*)|*.*" };
        if (dialog.ShowDialog(this) == true) AnalysisView.BaselinePointCloudPathBox.Text = MakeRepositoryRelative(dialog.FileName);
    }

    private void BrowseInput_Click(object sender, RoutedEventArgs e)
    {
        var lidar = AnalysisView.InputTypeCombo.SelectedIndex == 1;
        var dialog = new OpenFileDialog
        {
            Title = lidar ? "Select LAS / LAZ point cloud" : "Select vegetation GeoJSON",
            Filter = lidar ? "LiDAR files (*.las;*.laz)|*.las;*.laz|All files (*.*)|*.*" : "GeoJSON files (*.geojson;*.json)|*.geojson;*.json|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) == true) AnalysisView.InputPathBox.Text = MakeRepositoryRelative(dialog.FileName);
    }

    private string MakeRepositoryRelative(string path)
    {
        var relative = Path.GetRelativePath(_repositoryRoot!, path);
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }

    private async void CancelRun_Click(object sender, RoutedEventArgs e) => await CancelQueuedJobAsync();

    private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var output = AnalysisView.OutputDirectoryBox.Text;
            var workingDirectory = _configuration!.ResolveWorkingDirectory(_configurationPath!);
            var path = Path.IsPathRooted(output) ? output : Path.GetFullPath(Path.Combine(workingDirectory, output));
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception exception) { ShowError("Unable to open output folder", exception); }
    }

    private void OpenLatestReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var output = AnalysisView.OutputDirectoryBox.Text;
            var workingDirectory = _configuration!.ResolveWorkingDirectory(_configurationPath!);
            var path = Path.Combine(Path.IsPathRooted(output) ? output : Path.GetFullPath(Path.Combine(workingDirectory, output)), "report.html");
            if (!File.Exists(path)) throw new FileNotFoundException("No HTML report has been generated yet.", path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception exception) { ShowError("Report unavailable", exception); }
    }

    private void ShowError(string title, Exception exception)
    {
        var dialog = new ErrorDialog(title, exception.Message) { Owner = this };
        dialog.ShowDialog();
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        // Keep the window alive while asynchronous resources are being released.
        // Any additional close request during cleanup must also be cancelled.
        e.Cancel = true;
        if (_isClosing) return;

        _isClosing = true;
        IsEnabled = false;
        try
        {
            _runCancellation?.Cancel();
            if (_jobQueue is not null) await _jobQueue.DisposeAsync();
            if (_workerLease is not null) await _workerLease.DisposeAsync();
            if (_terminalProcess is { HasExited: false }) _terminalProcess.Kill(entireProcessTree: true);
            _terminalProcess?.Dispose();
            _terminalProcess = null;
            if (!string.IsNullOrWhiteSpace(_terminalCompletionSignalPath) && File.Exists(_terminalCompletionSignalPath))
            {
                try { File.Delete(_terminalCompletionSignalPath); }
                catch (IOException) { }
            }
            if (_repository is IAsyncDisposable disposable) await disposable.DisposeAsync();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"GridSight shutdown cleanup: {exception}");
        }
        finally
        {
            if (_ownsInstanceMutex) _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
            _instanceMutex = null;
            _ownsInstanceMutex = false;

            // Do not call Close from inside the Closing event's async continuation.
            // Dispatch the final close after WPF has completed the cancelled close.
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                new Action(() =>
                {
                    Closing -= MainWindow_Closing;
                    Close();
                }));
        }
    }
}
