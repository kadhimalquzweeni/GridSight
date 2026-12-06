using GridSight.Core;
using System.IO;
using System.Windows;

namespace GridSight.Desktop;

public partial class MainWindow
{
    private async Task InitializeJobQueueAsync()
    {
        var repository = await GetRepositoryAsync();
        if (repository is not IGridSightJobRepository jobRepository)
            throw new InvalidOperationException("The configured database does not support persistent job storage.");
        _workerLease = await GridSightWorkerLease.AcquireAsync(jobRepository);
        await repository.MarkInterruptedRunsAsync(DateTimeOffset.UtcNow);
        _jobQueue = new GridSightJobQueue(ExecuteQueuedJobAsync, maxConcurrentJobs: 1,
            maxQueuedJobs: 50, persistence: jobRepository, externalStopToken: _workerLease.LostToken);
        await _jobQueue.InitializeAsync();
        _jobQueue.JobChanged += JobQueue_JobChanged;
        JobsGridRefresh();
    }

    private async Task QueueAnalysisAsync()
    {
        try
        {
            if (_workerLease?.IsHeld != true)
                throw new InvalidOperationException("GridSight no longer owns the shared analysis worker lease. Restart the desktop application after checking that no other GridSight API or desktop worker is running.");
            var options = BuildJobOptions();
            var errors = options.Validate();
            if (errors.Count > 0)
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));

            var workingDirectory = _configuration!.ResolveWorkingDirectory(_configurationPath!);
            var runner = new PythonPipelineRunner(workingDirectory);
            await runner.EnsurePipelineAvailableAsync(options.PythonExecutable);
            var jobId = await _jobQueue!.SubmitAsync(options);
            AppendConsole($"Queued analysis job {jobId}");
            AnalysisView.RunStatusText.Text = $"Queued job {jobId}";
            JobsGridRefresh();
        }
        catch (Exception exception)
        {
            ShowError("Unable to queue analysis", exception);
            AnalysisView.RunStatusText.Text = "Unable to queue analysis";
        }
    }

    private async Task<GridSightJobResult> ExecuteQueuedJobAsync(
        GridSightJobOptions options,
        IProgress<(int Percent, string Stage)> queueProgress,
        CancellationToken cancellationToken)
    {
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _workerLease?.LostToken ?? CancellationToken.None);
        var executionToken = linkedCancellation.Token;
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
            null, string.Empty, string.Empty), executionToken);

        var standardOutput = string.Empty;
        var standardError = string.Empty;
        var exitCode = -1;
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                AnalysisView.ConsoleOutputBox.Clear();
                AppendConsole($"GridSight run {runId}");
                AppendConsole($"Input type: {inputType}");
                AppendConsole($"Database: {_configuration.DatabaseProvider}");
                AppendConsole($"Python: {options.PythonExecutable}");
            });

            var runner = new PythonPipelineRunner(workingDirectory);
            var pipelineProgress = new Progress<PipelineProgress>(update =>
            {
                queueProgress.Report((update.Percent, update.Stage));
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (!string.IsNullOrWhiteSpace(update.Message))
                        AppendConsole(update.IsError ? $"[Python] {update.Message}" : update.Message);
                    AnalysisView.RunProgressBar.Value = update.Percent;
                    AnalysisView.RunStatusText.Text = update.Stage;
                });
            });

            var result = await runner.RunAsync(options, pipelineProgress, executionToken);
            standardOutput = result.StandardOutput;
            standardError = result.StandardError;
            exitCode = result.ExitCode;
            var artifacts = DiscoverArtifacts(options, inputType, runId, outputDirectory);

            if (exitCode == 0 && repository is ISpatialAnalysisRepository spatialRepository)
            {
                foreach (var artifact in artifacts.Where(item =>
                    item.FileName.EndsWith(".geojson", StringComparison.OrdinalIgnoreCase)))
                {
                    executionToken.ThrowIfCancellationRequested();
                    await spatialRepository.StoreGeoJsonFeaturesAsync(runId,
                        Path.Combine(outputDirectory, artifact.RelativePath), executionToken);
                }
            }

            var status = exitCode == 0 ? "Succeeded" : "Failed";
            await repository.CompleteRunAsync(runId, DateTimeOffset.UtcNow, status, exitCode,
                standardOutput, standardError, artifacts, executionToken);

            await Dispatcher.InvokeAsync(() =>
            {
                AppendConsole(exitCode == 0
                    ? $"Run completed successfully. Run ID: {runId}"
                    : $"Run failed with exit code {exitCode}.");
                AnalysisView.RunStatusText.Text = exitCode == 0
                    ? "Analysis completed successfully"
                    : $"Analysis failed (exit {exitCode})";
                if (exitCode == 0)
                {
                    LoadMapPreview(outputDirectory);
                    AppendConsole($"Outputs saved to {outputDirectory}");
                    _latestOutputDirectory = outputDirectory;
                }
            });
            _ = Dispatcher.InvokeAsync(() =>
            {
                _ = RefreshDashboardAsync();
                _ = RefreshHistoryAsync();
            });
            return new GridSightJobResult(exitCode == 0,
                exitCode == 0 ? null : $"Python pipeline exited with code {exitCode}.");
        }
        catch (OperationCanceledException)
        {
            standardError = "Analysis cancelled.";
            await repository.CompleteRunAsync(runId, DateTimeOffset.UtcNow, "Cancelled", null,
                standardOutput, standardError, []);
            await Dispatcher.InvokeAsync(() =>
            {
                AppendConsole(standardError);
                AnalysisView.RunStatusText.Text = "Analysis cancelled";
            });
            throw;
        }
        catch (Exception exception)
        {
            standardError = string.IsNullOrWhiteSpace(standardError)
                ? exception.ToString()
                : $"{standardError}{Environment.NewLine}{exception}";
            try
            {
                await repository.CompleteRunAsync(runId, DateTimeOffset.UtcNow, "Failed",
                    exitCode < 0 ? null : exitCode, standardOutput, standardError, []);
            }
            catch (Exception persistenceException)
            {
                await Dispatcher.InvokeAsync(() =>
                    AppendConsole($"Could not persist failure: {persistenceException.Message}"));
            }
            await Dispatcher.InvokeAsync(() =>
            {
                AppendConsole($"ERROR: {exception.Message}");
                AnalysisView.RunStatusText.Text = "Analysis failed";
            });
            return new GridSightJobResult(false, exception.Message);
        }
    }

    private void JobQueue_JobChanged(object? sender, GridSightJobSnapshot snapshot)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            JobsGridRefresh();
            var hasActive = _jobQueue?.GetJobs().Any(job =>
                job.State is GridSightJobState.Queued or GridSightJobState.Running) == true;
            AnalysisView.RunProgressBar.Visibility = hasActive ? Visibility.Visible : Visibility.Collapsed;
            AnalysisView.CancelButton.IsEnabled = hasActive;
            if (snapshot.State == GridSightJobState.Running)
            {
                AnalysisView.RunProgressBar.IsIndeterminate = false;
                AnalysisView.RunProgressBar.Value = snapshot.ProgressPercent;
                AnalysisView.RunStatusText.Text = snapshot.Stage;
            }
        });
    }

    private void JobsGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        var selected = AnalysisView.JobsGrid.SelectedItem as GridSightJobSnapshot;
        AnalysisView.RetryJobButton.IsEnabled = selected?.State is GridSightJobState.Failed or GridSightJobState.Cancelled;
    }

    private async void RetryJob_Click(object sender, RoutedEventArgs e)
    {
        if (_jobQueue is null || AnalysisView.JobsGrid.SelectedItem is not GridSightJobSnapshot selected)
            return;
        try
        {
            var retryId = await _jobQueue.RetryAsync(selected.Id);
            AppendConsole($"Queued retry {retryId} for failed job {selected.Id}");
            AnalysisView.RunStatusText.Text = $"Retry queued: {retryId}";
            JobsGridRefresh();
        }
        catch (Exception exception)
        {
            ShowError("Unable to retry analysis", exception);
        }
    }

    private void JobsGridRefresh()
    {
        if (_jobQueue is null) return;
        var selectedId = (AnalysisView.JobsGrid.SelectedItem as GridSightJobSnapshot)?.Id;
        var jobs = _jobQueue.GetJobs();
        AnalysisView.JobsGrid.ItemsSource = jobs;
        if (selectedId is not null)
            AnalysisView.JobsGrid.SelectedItem = jobs.FirstOrDefault(job => job.Id == selectedId.Value);
        var hasActive = jobs.Any(job => job.State is GridSightJobState.Queued or GridSightJobState.Running);
        AnalysisView.CancelButton.IsEnabled = hasActive;
        AnalysisView.RunProgressBar.Visibility = hasActive ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task CancelQueuedJobAsync()
    {
        if (_jobQueue is null) return;
        var selected = AnalysisView.JobsGrid.SelectedItem as GridSightJobSnapshot
            ?? _jobQueue.GetJobs().FirstOrDefault(job =>
                job.State is GridSightJobState.Running or GridSightJobState.Queued);
        if (selected is not null) await _jobQueue.CancelAsync(selected.Id);
    }
}
