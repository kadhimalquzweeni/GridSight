using System.Diagnostics;
using System.Globalization;

namespace GridSight.Core;

public sealed record PipelineRunResult(int ExitCode, string StandardOutput, string StandardError);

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

    public async Task<PipelineRunResult> RunAsync(GridSightJobOptions options, CancellationToken cancellationToken = default)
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
            startInfo.ArgumentList.Add("--vegetation-classes");
            foreach (var classification in options.VegetationClasses)
                startInfo.ArgumentList.Add(classification.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--chunk-size");
            startInfo.ArgumentList.Add(options.ChunkSize.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--ground-class");
            startInfo.ArgumentList.Add(options.GroundClass.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--ground-search-distance");
            startInfo.ArgumentList.Add(options.GroundSearchDistance.ToString("R", CultureInfo.InvariantCulture));\n            if (!string.IsNullOrWhiteSpace(options.BaselinePointCloudPath))\n            {\n                startInfo.ArgumentList.Add("--baseline-point-cloud");\n                startInfo.ArgumentList.Add(options.BaselinePointCloudPath);\n                startInfo.ArgumentList.Add("--baseline-survey-date");\n                startInfo.ArgumentList.Add(options.BaselineSurveyDate!);\n                startInfo.ArgumentList.Add("--survey-date");\n                startInfo.ArgumentList.Add(options.SurveyDate!);\n                startInfo.ArgumentList.Add("--change-cell-size-metres");\n                startInfo.ArgumentList.Add(options.ChangeCellSizeMetres.ToString("R", CultureInfo.InvariantCulture));\n                startInfo.ArgumentList.Add("--change-height-threshold-source-units");\n                startInfo.ArgumentList.Add(options.ChangeHeightThresholdSourceUnits.ToString("R", CultureInfo.InvariantCulture));\n            }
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

        var standardOutputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardErrorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }

        return new PipelineRunResult(process.ExitCode, await standardOutputTask, await standardErrorTask);
    }
}
