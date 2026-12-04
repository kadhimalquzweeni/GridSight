using GridSight.Core;

if (args.Length == 0 || args.Contains("--help", StringComparer.OrdinalIgnoreCase))
{
    PrintUsage();
    return 0;
}
if (args.Length != 2 || args[0] != "--config")
{
    Console.Error.WriteLine("Invalid arguments.");
    PrintUsage();
    return 2;
}

var configurationPath = args[1];
try
{
    var configuration = GridSightConfiguration.Load(configurationPath);
    var errors = configuration.Job.Validate();
    if (errors.Count > 0)
    {
        foreach (var error in errors) Console.Error.WriteLine($"Configuration error: {error}");
        return 2;
    }

    var workingDirectory = configuration.ResolveWorkingDirectory(configurationPath);
    var runner = new PythonPipelineRunner(workingDirectory);
    Console.WriteLine("Starting GridSight Python pipeline...");
    Console.WriteLine($"Python working directory: {workingDirectory}");

    var result = await runner.RunAsync(configuration.Job);
    if (!string.IsNullOrWhiteSpace(result.StandardOutput)) Console.Write(result.StandardOutput);
    if (!string.IsNullOrWhiteSpace(result.StandardError)) Console.Error.Write(result.StandardError);
    Console.WriteLine(result.ExitCode == 0 ? "GridSight job completed successfully." : $"GridSight job failed with exit code {result.ExitCode}.");
    return result.ExitCode;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"GridSight could not run the job: {exception.Message}");
    return 1;
}

static void PrintUsage()
{
    Console.WriteLine("GridSight command-line runner");
    Console.WriteLine("Usage: GridSight.Cli --config <path-to-json>");
    Console.WriteLine("Sample configuration: dotnet/config/gridsight.json");
}
