using System.Diagnostics;
using System.Globalization;

namespace GridSight.Core;

public sealed record PipelineRunResult(int ExitCode, string StandardOutput, string StandardError);

public sealed class PythonPipelineRunner(string workingDirectory)
{
    private readonly string _workingDirectory = Path.GetFullPath(workingDirectory);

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
            startInfo.ArgumentList.Add("--vegetation-classes");
            foreach (var classification in options.VegetationClasses)
                startInfo.ArgumentList.Add(classification.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--chunk-size");
            startInfo.ArgumentList.Add(options.ChunkSize.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--ground-class");
            startInfo.ArgumentList.Add(options.GroundClass.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--ground-search-distance");
            startInfo.ArgumentList.Add(options.GroundSearchDistance.ToString("R", CultureInfo.InvariantCulture));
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
