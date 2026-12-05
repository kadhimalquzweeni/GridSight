using System.Diagnostics;
using System.IO;
using System.Windows;

namespace GridSight.Desktop;

public partial class MainWindow
{
    private async void ConfigurePostgresImproved_Click(object sender, RoutedEventArgs e)
    {
        if (ConfigurePostgresButton.IsEnabled == false)
            return;

        ConfigurePostgresButton.IsEnabled = false;
        ConfigurePostgresButton.Content = "Connecting…";

        try
        {
            SetPostgresSetupStatus("Checking configuration…");

            var envFilePath = Path.Combine(_repositoryRoot!, ".env");
            if (!File.Exists(envFilePath))
            {
                var exampleEnvPath = Path.Combine(_repositoryRoot!, ".env.example");
                if (!File.Exists(exampleEnvPath))
                    throw new InvalidOperationException("GridSight could not find .env.example. Restore the example environment file and try again.");

                File.Copy(exampleEnvPath, envFilePath);
            }

            const string variableName = "GRIDSIGHT_POSTGRES_CONNECTION_STRING";
            var connectionString = File.ReadLines(envFilePath)
                .Select(line => line.Trim())
                .Where(line => line.StartsWith(variableName + "=", StringComparison.Ordinal))
                .Select(line => line[(variableName.Length + 1)..].Trim())
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

            if (string.IsNullOrWhiteSpace(connectionString))
                throw new InvalidOperationException($"The .env file is missing {variableName}. Add the connection string shown in .env.example and try again.");

            connectionString = connectionString.Trim().Trim('"');
            Environment.SetEnvironmentVariable(variableName, connectionString, EnvironmentVariableTarget.User);
            Environment.SetEnvironmentVariable(variableName, connectionString, EnvironmentVariableTarget.Process);

            SetPostgresSetupStatus("Checking Docker Desktop…");
            var dockerInfo = await RunDockerCommandAsync("info", TimeSpan.FromSeconds(12));
            if (dockerInfo.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    "Docker Desktop is installed but its Linux engine is not available.\n\n" +
                    "Open Docker Desktop, wait until it says the engine is running, then try again.\n\n" +
                    "If Docker Desktop is already open, restart it and check that it is using the Linux/WSL 2 engine.\n\n" +
                    GetCommandDetail(dockerInfo));
            }

            SetPostgresSetupStatus("Starting PostGIS container…");
            var compose = await RunDockerCommandAsync("compose up -d --wait --wait-timeout 90", TimeSpan.FromSeconds(105));
            if (compose.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    "Docker is running, but PostGIS could not be started or did not become healthy.\n\n" +
                    "Check the Docker Desktop Containers page for the gridsight-postgis container. " +
                    "You can also inspect it with: docker compose logs postgis\n\n" +
                    GetCommandDetail(compose));
            }

            SetPostgresSetupStatus("PostGIS is healthy. Connecting GridSight…");

            if (_repository is IAsyncDisposable disposable)
                await disposable.DisposeAsync();
            _repository = null;

            await RefreshDashboardAsync();

            if (DatabaseStatusText.Text.Contains("connected", StringComparison.OrdinalIgnoreCase))
                SetPostgresSetupStatus("PostGIS is running and GridSight is connected.");
            else
                SetPostgresSetupStatus("PostGIS started, but GridSight could not connect. Check the database error shown below.");
        }
        catch (Exception exception)
        {
            var message = exception.GetBaseException().Message;
            SetPostgresSetupStatus(message);
            ShowError("PostgreSQL setup", new InvalidOperationException(message));
        }
        finally
        {
            ConfigurePostgresButton.IsEnabled = true;
            ConfigurePostgresButton.Content = "Start / connect PostgreSQL";
        }
    }

    private void SetPostgresSetupStatus(string message)
    {
        PythonStatusText.Text = message;
        PythonStatusText.ToolTip = message;
    }

    private async Task<(int ExitCode, string StandardOutput, string StandardError)> RunDockerCommandAsync(
        string arguments, TimeSpan timeout)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "docker",
            Arguments = arguments,
            WorkingDirectory = _repositoryRoot!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        Process process;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Windows could not start the Docker CLI.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException(
                "The Docker CLI could not be found. Install Docker Desktop and ensure its CLI is available on PATH.",
                exception);
        }

        using (process)
        {
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            try
            {
                await process.WaitForExitAsync().WaitAsync(timeout);
            }
            catch (TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw new InvalidOperationException(
                    $"Docker {arguments} timed out after {timeout.TotalSeconds:0} seconds. Check Docker Desktop and try again.");
            }

            return (process.ExitCode, await outputTask, await errorTask);
        }
    }

    private static string GetCommandDetail((int ExitCode, string StandardOutput, string StandardError) result)
    {
        var detail = string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardOutput
            : result.StandardError;

        return string.IsNullOrWhiteSpace(detail)
            ? $"Docker exited with code {result.ExitCode}."
            : detail.Trim();
    }
}
