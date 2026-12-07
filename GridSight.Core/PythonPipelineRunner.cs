using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace GridSight.Core;

public sealed record PipelineRunResult(int ExitCode, string StandardOutput, string StandardError);
public sealed record PipelineProgress(int Percent, string Stage, string Message, bool IsError = false);

public sealed class PythonPipelineRunner(string workingDirectory)
{
    private readonly string _workingDirectory = Path.GetFullPath(workingDirectory);

    public async Task EnsurePipelineAvailableAsync(string pythonExecutable, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pythonExecutable))
            throw new ArgumentException("A Python executable must be configured.", nameof(pythonExecutable));

        var startInfo = new ProcessStartInfo
        {
            FileName = pythonExecutable,
            WorkingDirectory = _workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("import gridsight_pipeline");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("The Python environment check could not be started.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException($"Could not start Python '{pythonExecutable}'. Install Python 3.12 or configure a valid Python executable.", exception);
        }

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(error) ? output : error;
            throw new InvalidOperationException(
                $"The selected Python environment cannot import the GridSight pipeline. Python: {pythonExecutable}{Environment.NewLine}" +
                $"{detail.Trim()}{Environment.NewLine}{Environment.NewLine}" +
                "Set up the recommended Python 3.12 environment from the repository root:" + Environment.NewLine +
                "  py -3.12 -m venv .venv" + Environment.NewLine +
                "  .\\.venv\\Scripts\\Activate.ps1" + Environment.NewLine +
                "  python -m pip install --upgrade pip" + Environment.NewLine +
                "  python -m pip install -e \".[dev,orchestration]\"" + Environment.NewLine +
                "Then restart GridSight. The desktop application will prefer .venv\\Scripts\\python.exe automatically.");
        }
    }

    public Task<PipelineRunResult> RunAsync(GridSightJobOptions options, CancellationToken cancellationToken = default)
        => RunAsync(options, null, cancellationToken);

    public async Task<PipelineRunResult> RunAsync(GridSightJobOptions options, IProgress<PipelineProgress>? progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = options.Validate();
        if (errors.Count > 0) throw new ArgumentException(string.Join(Environment.NewLine, errors), nameof(options));
        if (!Directory.Exists(_workingDirectory))
            throw new DirectoryNotFoundException($"Python working directory was not found: {_workingDirectory}");

        var startInfo = new ProcessStartInfo
        {
            FileName = options.PythonExecutable,
            WorkingDirectory = _workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("-m");
        startInfo.ArgumentList.Add("gridsight_pipeline");
        startInfo.ArgumentList.Add("--corridor");
        startInfo.ArgumentList.Add(options.CorridorPath);

        if (!string.IsNullOrWhiteSpace(options.VegetationPath))
        {
            startInfo.ArgumentList.Add("--vegetation");
            startInfo.ArgumentList.Add(options.VegetationPath);
        }
        else
        {
            startInfo.ArgumentList.Add("--point-cloud");
            startInfo.ArgumentList.Add(options.PointCloudPath!);
            startInfo.ArgumentList.Add("--desktop-preview");
            startInfo.ArgumentList.Add("--network-model");
            startInfo.ArgumentList.Add("--terrain-model");
            if (options.ConfirmVerticalReference)
                startInfo.ArgumentList.Add("--confirm-vertical-reference");
            startInfo.ArgumentList.Add("--vegetation-classes");
            foreach (var classification in options.VegetationClasses)
                startInfo.ArgumentList.Add(classification.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--chunk-size");
            startInfo.ArgumentList.Add(options.ChunkSize.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--ground-class");
            startInfo.ArgumentList.Add(options.GroundClass.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--ground-search-distance");
            startInfo.ArgumentList.Add(options.GroundSearchDistance.ToString("R", CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(options.BaselinePointCloudPath))
            {
                startInfo.ArgumentList.Add("--baseline-point-cloud");
                startInfo.ArgumentList.Add(options.BaselinePointCloudPath);
                startInfo.ArgumentList.Add("--baseline-survey-date");
                startInfo.ArgumentList.Add(options.BaselineSurveyDate!);
                startInfo.ArgumentList.Add("--survey-date");
                startInfo.ArgumentList.Add(options.SurveyDate!);
                startInfo.ArgumentList.Add("--change-cell-size-metres");
                startInfo.ArgumentList.Add(options.ChangeCellSizeMetres.ToString("R", CultureInfo.InvariantCulture));
                startInfo.ArgumentList.Add("--change-height-threshold-source-units");
                startInfo.ArgumentList.Add(options.ChangeHeightThresholdSourceUnits.ToString("R", CultureInfo.InvariantCulture));
            }
        }

        startInfo.ArgumentList.Add("--output");
        startInfo.ArgumentList.Add(options.OutputDirectory);
        startInfo.ArgumentList.Add("--buffer-meters");
        startInfo.ArgumentList.Add(options.BufferMeters.ToString("R", CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--log-level");
        startInfo.ArgumentList.Add(options.LogLevel.ToUpperInvariant());

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("The Python process could not be started.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException($"Could not start '{options.PythonExecutable}'. Check Python is installed and available, or set PythonExecutable in the configuration.", exception);
        }

        var standardOutput = new StringBuilder();
        var standardError = new StringBuilder();
        var outputTask = CaptureOutputAsync(process.StandardOutput, standardOutput, false, progress, cancellationToken);
        var errorTask = CaptureOutputAsync(process.StandardError, standardError, true, progress, cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(outputTask, errorTask);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            try { await Task.WhenAll(outputTask, errorTask); } catch (OperationCanceledException) { }
            throw;
        }

        return new PipelineRunResult(process.ExitCode, standardOutput.ToString(), standardError.ToString());
    }
    private static async Task CaptureOutputAsync(StreamReader reader, StringBuilder destination, bool isError,
        IProgress<PipelineProgress>? progress, CancellationToken cancellationToken)
    {
        var stagePercent = 5;
        var stage = "Starting pipeline";
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            destination.AppendLine(line);
            var normalized = line.ToLowerInvariant();
            var diagnostic = isError && (normalized.Contains("error") || normalized.Contains("traceback") || normalized.Contains("exception"));
            if (diagnostic)
            {
                progress?.Report(new PipelineProgress(stagePercent, "Python diagnostics", line, true));
                continue;
            }
            (int Percent, string Stage)? match = normalized switch
            {
                var value when value.Contains("validat") => (12, "Validating inputs"),
                var value when value.Contains("read") || value.Contains("load") => (22, "Reading geospatial data"),
                var value when value.Contains("project") || value.Contains("crs") => (32, "Projecting spatial data"),
                var value when value.Contains("buffer") || value.Contains("spatial join") => (45, "Running spatial analysis"),
                var value when value.Contains("ground") || value.Contains("height") => (58, "Estimating vegetation heights"),
                var value when value.Contains("network") || value.Contains("conductor") => (68, "Building network model"),
                var value when value.Contains("terrain") || value.Contains("raster") => (76, "Modelling terrain"),
                var value when value.Contains("quality") || value.Contains("confidence") => (88, "Assessing survey data quality"),
                var value when value.Contains("change") || value.Contains("survey") => (83, "Comparing repeat surveys"),
                var value when value.Contains("report") || value.Contains("export") || value.Contains("write") => (91, "Generating reports and outputs"),
                _ => null
            };
            if (match is { } next && next.Percent >= stagePercent)
            {
                stagePercent = next.Percent;
                stage = next.Stage;
            }
            progress?.Report(new PipelineProgress(stagePercent, stage, line));
        }
    }

}
