using System.Text.Json;
namespace GridSight.Core;
public sealed class GridSightConfiguration
{
    public string PythonWorkingDirectory { get; init; } = "../..";
    public string DatabaseProvider { get; init; } = "SQLite";
    public string DatabasePath { get; init; } = "data/gridsight.db";
    public string PostgreSqlConnectionStringEnvironmentVariable { get; init; } = "GRIDSIGHT_POSTGRES_CONNECTION_STRING";
    public GridSightJobOptions Job { get; init; } = new();
    public static GridSightConfiguration Load(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("Configuration file was not found.", fullPath);
        var configuration = JsonSerializer.Deserialize<GridSightConfiguration>(File.ReadAllText(fullPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        return configuration ?? throw new InvalidDataException("The configuration file is empty or invalid.");
    }
    public string ResolveWorkingDirectory(string configurationPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(configurationPath))!;
        return Path.GetFullPath(Path.Combine(directory, PythonWorkingDirectory));
    }
    public string ResolveDatabasePath(string configurationPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(configurationPath))!;
        return Path.GetFullPath(Path.IsPathRooted(DatabasePath) ? DatabasePath : Path.Combine(directory, DatabasePath));
    }
    public string GetPostgreSqlConnectionString()
    {
        var value = Environment.GetEnvironmentVariable(PostgreSqlConnectionStringEnvironmentVariable);
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"Set the {PostgreSqlConnectionStringEnvironmentVariable} environment variable to use PostgreSQL.")
            : value;
    }
}
