using GridSight.Core;
using Microsoft.Win32;
using System.Diagnostics;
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
    private CancellationTokenSource? _runCancellation;
    private bool _isRunning;
    private Process? _terminalProcess;
    private TaskCompletionSource<bool>? _terminalCommandCompletion;
    private const string TerminalCommandMarker = "__GRIDSIGHT_COMMAND_COMPLETE_7F3A__";
    private bool _terminalCommandRunning;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _repositoryRoot = FindRepositoryRoot();
            _configurationPath = Path.Combine(_repositoryRoot, "dotnet", "config", "gridsight.json");
            _configuration = GridSightConfiguration.Load(_configurationPath);
            CorridorPathBox.Text = _configuration.Job.CorridorPath;
            InputPathBox.Text = _configuration.Job.VegetationPath ?? _configuration.Job.PointCloudPath ?? string.Empty;
            InputTypeCombo.SelectedIndex = string.IsNullOrWhiteSpace(_configuration.Job.VegetationPath) ? 1 : 0;
            BufferMetersBox.Text = _configuration.Job.BufferMeters.ToString(System.Globalization.CultureInfo.InvariantCulture);
            OutputDirectoryBox.Text = _configuration.Job.OutputDirectory;
            ProviderText.Text = _configuration.DatabaseProvider;
            DatabaseStatusText.Text = $"{_configuration.DatabaseProvider} configured";
            PythonStatusText.Text = $"Python: {ResolvePythonExecutable()}";
            await RefreshDashboardAsync();
        }
        catch (Exception exception)
        {
            DatabaseStatusText.Text = "Configuration unavailable";
            ConsoleOutputBox.Text = exception.ToString();
            ShowError("GridSight startup", exception);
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
                    File.Exists(Path.Combine(directory.FullName, "dotnet", "config", "gridsight.json")))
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
        var corridor = CorridorPathBox.Text.Trim();
        var input = InputPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(corridor) || string.IsNullOrWhiteSpace(input))
            throw new InvalidOperationException("Select a corridor file and an analysis input file.");
        if (!double.TryParse(BufferMetersBox.Text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var buffer) || !double.IsFinite(buffer) || buffer <= 0)
            throw new InvalidOperationException("Buffer distance must be a number greater than zero.");

        var isLidar = InputTypeCombo.SelectedIndex == 1;
        return new GridSightJobOptions
        {
            CorridorPath = corridor,
            VegetationPath = isLidar ? null : input,
            PointCloudPath = isLidar ? input : null,
            OutputDirectory = OutputDirectoryBox.Text.Trim(),
            BufferMeters = buffer,
            VegetationClasses = _configuration!.Job.VegetationClasses,
            ChunkSize = _configuration.Job.ChunkSize,
            GroundClass = _configuration.Job.GroundClass,
            GroundSearchDistance = _configuration.Job.GroundSearchDistance,
            LogLevel = _configuration.Job.LogLevel,
            PythonExecutable = ResolvePythonExecutable()
        };
    }

    private async void RunAnalysis_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        try
        {
            var options = BuildJobOptions();
            var errors = options.Validate();
            if (errors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            var root = _repositoryRoot!;
            var workingDirectory = _configuration!.ResolveWorkingDirectory(_configurationPath!);
            var inputType = options.PointCloudPath is null ? "Vector" : "LiDAR";
            var inputPath = options.VegetationPath ?? options.PointCloudPath!;
            var outputDirectory = Path.IsPathRooted(options.OutputDirectory)
                ? options.OutputDirectory
                : Path.GetFullPath(Path.Combine(workingDirectory, options.OutputDirectory));
            var runId = Guid.NewGuid();
            var repository = await GetRepositoryAsync();
            await repository.CreateRunAsync(new AnalysisRun(runId, DateTimeOffset.UtcNow, null, "Running",
                inputType, options.CorridorPath, inputPath, options.OutputDirectory, options.BufferMeters,
                null, string.Empty, string.Empty));

            _isRunning = true;
            _runCancellation = new CancellationTokenSource();
            SetRunningState(true);
            ConsoleOutputBox.Clear();
            AppendConsole($"GridSight run {runId}");
            AppendConsole($"Input type: {inputType}");
            AppendConsole($"Database: {_configuration.DatabaseProvider}");
            AppendConsole($"Python: {options.PythonExecutable}");
            AppendConsole("Starting Python geospatial pipeline…");

            string standardOutput = string.Empty;
            string standardError = string.Empty;
            var exitCode = -1;
            try
            {
                var runner = new PythonPipelineRunner(workingDirectory);
                var result = await runner.RunAsync(options, _runCancellation.Token);
                standardOutput = result.StandardOutput;
                standardError = result.StandardError;
                exitCode = result.ExitCode;
                if (!string.IsNullOrWhiteSpace(standardOutput)) AppendConsole(standardOutput);
                if (!string.IsNullOrWhiteSpace(standardError)) AppendConsole(standardError);
                var artifacts = DiscoverArtifacts(options, inputType, runId, outputDirectory);
                if (exitCode == 0 && repository is ISpatialAnalysisRepository spatialRepository)
                {
                    foreach (var artifact in artifacts.Where(item => item.FileName.EndsWith(".geojson", StringComparison.OrdinalIgnoreCase)))
                    {
                        var path = Path.Combine(outputDirectory, artifact.RelativePath);
                        await spatialRepository.StoreGeoJsonFeaturesAsync(runId, path, _runCancellation.Token);
                    }
                }
                var status = exitCode == 0 ? "Succeeded" : "Failed";
                await repository.CompleteRunAsync(runId, DateTimeOffset.UtcNow, status, exitCode,
                    standardOutput, standardError, artifacts);
                AppendConsole(exitCode == 0 ? $"Run completed successfully. Run ID: {runId}" : $"Run failed with exit code {exitCode}.");
                RunStatusText.Text = exitCode == 0 ? "Analysis completed successfully" : $"Analysis failed (exit {exitCode})";
                if (exitCode == 0)
                {
                    LoadMapPreview(outputDirectory);
                    AppendConsole($"Outputs saved to {outputDirectory}");
                }
            }
            catch (OperationCanceledException)
            {
                standardError = "Analysis cancelled by user.";
                await repository.CompleteRunAsync(runId, DateTimeOffset.UtcNow, "Cancelled", null,
                    standardOutput, standardError, []);
                AppendConsole(standardError);
                RunStatusText.Text = "Analysis cancelled";
            }
            catch (Exception exception)
            {
                standardError = string.IsNullOrWhiteSpace(standardError) ? exception.ToString() : $"{standardError}{Environment.NewLine}{exception}";
                try
                {
                    await repository.CompleteRunAsync(runId, DateTimeOffset.UtcNow, "Failed", exitCode < 0 ? null : exitCode,
                        standardOutput, standardError, []);
                }
                catch (Exception persistenceException) { AppendConsole($"Could not persist failure: {persistenceException.Message}"); }
                AppendConsole($"ERROR: {exception.Message}");
                RunStatusText.Text = "Analysis failed";
            }
            await RefreshDashboardAsync();
            await RefreshHistoryAsync();
        }
        catch (Exception exception)
        {
            ShowError("Unable to start analysis", exception);
            RunStatusText.Text = "Ready to analyse";
        }
        finally
        {
            _runCancellation?.Dispose();
            _runCancellation = null;
            _isRunning = false;
            SetRunningState(false);
        }
    }

    private static IReadOnlyCollection<AnalysisArtifact> DiscoverArtifacts(GridSightJobOptions options, string inputType, Guid runId, string outputDirectory)
    {
        var names = inputType == "LiDAR"
            ? new[] { "nearby_lidar_vegetation.geojson", "point_cloud_summary.csv", "corridor_lidar_summary.csv", "corridor_map.png", "report.html", "pdal_summary.json", "point_cloud_preview.ply" }
            : new[] { "nearby_vegetation.geojson", "summary.csv", "corridor_summary.csv", "corridor_map.png", "report.html" };
        return names.Select(name => Path.Combine(outputDirectory, name)).Where(File.Exists).Select(path =>
        {
            var info = new FileInfo(path);
            return new AnalysisArtifact(Guid.NewGuid(), runId, info.Name, Path.GetRelativePath(outputDirectory, info.FullName),
                info.Length, info.LastWriteTimeUtc);
        }).ToArray();
    }

    private void SetRunningState(bool running)
    {
        RunButton.IsEnabled = !running;
        CancelButton.IsEnabled = running;
        RunProgressBar.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        RunProgressBar.IsIndeterminate = running;
        RunStatusText.Text = running ? "Processing corridor data…" : RunStatusText.Text;
    }

    private void AppendConsole(string text)
    {
        ConsoleOutputBox.AppendText(text.TrimEnd() + Environment.NewLine);
        ConsoleOutputBox.ScrollToEnd();
    }

    private async Task RefreshDashboardAsync()
    {
        try
        {
            var repository = await GetRepositoryAsync();
            var runs = await repository.GetRecentRunsAsync(100);
            TotalRunsText.Text = runs.Count.ToString();
            LatestStatusText.Text = runs.FirstOrDefault()?.Status ?? "No runs yet";
            ProviderText.Text = _configuration!.DatabaseProvider;
            RecentRunsList.ItemsSource = runs.Take(6).ToArray();
            DatabaseStatusText.Text = $"{_configuration.DatabaseProvider} connected";
            var outputDirectory = Path.IsPathRooted(_configuration.Job.OutputDirectory)
                ? _configuration.Job.OutputDirectory
                : Path.GetFullPath(Path.Combine(_configuration.ResolveWorkingDirectory(_configurationPath!), _configuration.Job.OutputDirectory));
            LoadMapPreview(outputDirectory);
        }
        catch (Exception exception)
        {
            DatabaseStatusText.Text = "Database unavailable";
            PythonStatusText.Text = exception.Message;
        }
    }

    private void LoadMapPreview(string outputDirectory)
    {
        var mapPath = Path.Combine(outputDirectory, "corridor_map.png");
        if (!File.Exists(mapPath))
        {
            MapPreviewImage.Visibility = Visibility.Collapsed;
            MapPlaceholder.Visibility = Visibility.Visible;
            MapPathText.Text = "No generated map found";
            return;
        }
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri(mapPath, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();
        MapPreviewImage.Source = bitmap;
        MapPreviewImage.Visibility = Visibility.Visible;
        MapPlaceholder.Visibility = Visibility.Collapsed;
        MapPathText.Text = mapPath;
    }

    private async Task RefreshHistoryAsync()
    {
        var repository = await GetRepositoryAsync();
        HistoryGrid.ItemsSource = await repository.GetRecentRunsAsync(100);
    }

    private async void RefreshHistory_Click(object sender, RoutedEventArgs e)
    {
        try { await RefreshHistoryAsync(); }
        catch (Exception exception) { ShowError("History unavailable", exception); }
    }

    private async void RefreshDashboard_Click(object sender, RoutedEventArgs e) => await RefreshDashboardAsync();

    private void DashboardNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardPage.Visibility = Visibility.Visible;
        AnalysisPage.Visibility = Visibility.Collapsed;
        HistoryPage.Visibility = Visibility.Collapsed;
        TerminalPage.Visibility = Visibility.Collapsed;
        SetPageHeader("WORKSPACE / OVERVIEW", "Corridor overview", "Monitor analysis activity and inspect generated geospatial outputs.");
        _ = RefreshDashboardAsync();
    }

    private void AnalysisNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardPage.Visibility = Visibility.Collapsed;
        AnalysisPage.Visibility = Visibility.Visible;
        HistoryPage.Visibility = Visibility.Collapsed;
        TerminalPage.Visibility = Visibility.Collapsed;
        SetPageHeader("WORKSPACE / ANALYSIS", "New corridor analysis", "Configure a vector or LiDAR workflow using the existing Python engine.");
    }

    private void HistoryNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardPage.Visibility = Visibility.Collapsed;
        AnalysisPage.Visibility = Visibility.Collapsed;
        HistoryPage.Visibility = Visibility.Visible;
        TerminalPage.Visibility = Visibility.Collapsed;
        SetPageHeader("WORKSPACE / RECORDS", "Analysis history", "Review previous processing runs and their execution status.");
        _ = RefreshHistoryAsync();
    }

    private async void TerminalNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardPage.Visibility = Visibility.Collapsed;
        AnalysisPage.Visibility = Visibility.Collapsed;
        HistoryPage.Visibility = Visibility.Collapsed;
        TerminalPage.Visibility = Visibility.Visible;
        SetPageHeader("WORKSPACE / TOOLS", "PowerShell terminal", "Run local development, Docker, Python and .NET commands without leaving GridSight.");
        await StartTerminalAsync();
        TerminalCommandBox.Focus();
    }

    private async void StartTerminal_Click(object sender, RoutedEventArgs e)
    {
        await StartTerminalAsync();
        TerminalCommandBox.Focus();
    }

    private async Task StartTerminalAsync()
    {
        if (_terminalProcess is { HasExited: false }) return;

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoLogo -NoProfile",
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
            if (args.Data == TerminalCommandMarker)
            {
                _terminalCommandCompletion?.TrySetResult(true);
                return;
            }
            var line = args.Data;
            Dispatcher.InvokeAsync(() => AppendTerminalOutput(line));
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null)
                Dispatcher.InvokeAsync(() => AppendTerminalOutput(args.Data));
        };
        process.Exited += (_, _) => _terminalCommandCompletion?.TrySetResult(true);

        try
        {
            if (!process.Start()) throw new InvalidOperationException("PowerShell could not be started.");
            _terminalProcess = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            TerminalWorkingDirectoryText.Text = $"PowerShell  •  {startInfo.WorkingDirectory}";
            AppendTerminalOutput("GridSight integrated PowerShell");
            AppendTerminalOutput("Commands run in the repository directory. Environment changes apply to this terminal session.");
            AppendTerminalOutput(string.Empty);
            await SendTerminalCommandAsync("$PSVersionTable.PSVersion.ToString()", false);
        }
        catch (Exception exception)
        {
            process.Dispose();
            _terminalProcess = null;
            TerminalWorkingDirectoryText.Text = "PowerShell unavailable";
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

        _terminalCommandRunning = true;
        TerminalRunButton.IsEnabled = false;
        try
        {
            if (echoCommand)
                AppendTerminalOutput($"PS> {command}");

            _terminalCommandCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await _terminalProcess.StandardInput.WriteLineAsync(command);
            await _terminalProcess.StandardInput.WriteLineAsync($"Write-Output '{TerminalCommandMarker}'");
            await _terminalCommandCompletion.Task.WaitAsync(TimeSpan.FromMinutes(30));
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
            _terminalCommandRunning = false;
            TerminalRunButton.IsEnabled = true;
            TerminalCommandBox.Focus();
        }
    }

    private async void RunTerminalCommand_Click(object sender, RoutedEventArgs e)
    {
        var command = TerminalCommandBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(command)) return;
        TerminalCommandBox.Clear();
        await SendTerminalCommandAsync(command);
    }

    private async void TerminalCommandBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        await RunTerminalCommand_ClickAsync();
    }

    private async Task RunTerminalCommand_ClickAsync()
    {
        var command = TerminalCommandBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(command)) return;
        TerminalCommandBox.Clear();
        await SendTerminalCommandAsync(command);
    }

    private void AppendTerminalOutput(string text)
    {
        TerminalOutputBox.AppendText(text + Environment.NewLine);
        TerminalOutputBox.ScrollToEnd();
    }

    private void CopyTerminalOutput_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(TerminalOutputBox.Text); }
        catch (Exception exception) { AppendTerminalOutput($"Unable to copy output: {exception.Message}"); }
    }

    private void ClearTerminalOutput_Click(object sender, RoutedEventArgs e) => TerminalOutputBox.Clear();

    private void StopTerminal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_terminalProcess is { HasExited: false })
                _terminalProcess.Kill(entireProcessTree: true);
            _terminalProcess?.Dispose();
            _terminalProcess = null;
            TerminalWorkingDirectoryText.Text = "PowerShell stopped";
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
        if (VegetationLabel is null || InputPathBox is null) return;
        var lidar = InputTypeCombo.SelectedIndex == 1;
        VegetationLabel.Text = lidar ? "LiDAR point cloud (LAS / LAZ)" : "Vegetation dataset (GeoJSON)";
        if (lidar && InputPathBox.Text.EndsWith(".geojson", StringComparison.OrdinalIgnoreCase)) InputPathBox.Text = string.Empty;
        if (!lidar && (InputPathBox.Text.EndsWith(".las", StringComparison.OrdinalIgnoreCase) || InputPathBox.Text.EndsWith(".laz", StringComparison.OrdinalIgnoreCase))) InputPathBox.Text = string.Empty;
    }

    private void BrowseCorridor_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Select corridor GeoJSON", Filter = "GeoJSON files (*.geojson;*.json)|*.geojson;*.json|All files (*.*)|*.*" };
        if (dialog.ShowDialog(this) == true) CorridorPathBox.Text = MakeRepositoryRelative(dialog.FileName);
    }

    private void BrowseInput_Click(object sender, RoutedEventArgs e)
    {
        var lidar = InputTypeCombo.SelectedIndex == 1;
        var dialog = new OpenFileDialog
        {
            Title = lidar ? "Select LAS / LAZ point cloud" : "Select vegetation GeoJSON",
            Filter = lidar ? "LiDAR files (*.las;*.laz)|*.las;*.laz|All files (*.*)|*.*" : "GeoJSON files (*.geojson;*.json)|*.geojson;*.json|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) == true) InputPathBox.Text = MakeRepositoryRelative(dialog.FileName);
    }

    private string MakeRepositoryRelative(string path)
    {
        var relative = Path.GetRelativePath(_repositoryRoot!, path);
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }

    private void CancelRun_Click(object sender, RoutedEventArgs e) => _runCancellation?.Cancel();

    private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var output = OutputDirectoryBox.Text;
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
            var output = OutputDirectoryBox.Text;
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

    private async void MainWindow_Closed(object? sender, EventArgs e)
    {
        _runCancellation?.Cancel();
        if (_terminalProcess is { HasExited: false }) _terminalProcess.Kill(entireProcessTree: true);
        _terminalProcess?.Dispose();
        if (_repository is IAsyncDisposable disposable) await disposable.DisposeAsync();
    }
}
