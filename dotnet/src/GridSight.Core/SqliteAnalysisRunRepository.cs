using Microsoft.Data.Sqlite;
using System.Globalization;
namespace GridSight.Core;
public sealed class SqliteAnalysisRunRepository(string databasePath) : IAnalysisRunRepository
{
    private readonly string _databasePath = Path.GetFullPath(databasePath);
    private SqliteConnection CreateConnection() => new(new SqliteConnectionStringBuilder
    { DataSource = _databasePath, ForeignKeys = true, Pooling = true }.ToString());

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS analysis_runs (
                id TEXT NOT NULL PRIMARY KEY, started_at_utc TEXT NOT NULL, completed_at_utc TEXT NULL,
                status TEXT NOT NULL, input_type TEXT NOT NULL, corridor_path TEXT NOT NULL,
                input_path TEXT NOT NULL, output_directory TEXT NOT NULL, buffer_meters REAL NOT NULL,
                exit_code INTEGER NULL, standard_output TEXT NOT NULL DEFAULT '', standard_error TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS analysis_artifacts (
                id TEXT NOT NULL PRIMARY KEY, analysis_run_id TEXT NOT NULL, file_name TEXT NOT NULL,
                relative_path TEXT NOT NULL, size_bytes INTEGER NOT NULL, last_modified_utc TEXT NOT NULL,
                FOREIGN KEY (analysis_run_id) REFERENCES analysis_runs(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS ix_analysis_runs_started_at ON analysis_runs(started_at_utc DESC);
            CREATE INDEX IF NOT EXISTS ix_analysis_artifacts_run ON analysis_artifacts(analysis_run_id);
            PRAGMA user_version = 1;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CreateRunAsync(AnalysisRun run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO analysis_runs (id, started_at_utc, completed_at_utc, status, input_type,
                corridor_path, input_path, output_directory, buffer_meters, exit_code, standard_output, standard_error)
            VALUES ($id, $started, $completed, $status, $inputType, $corridor, $input, $output,
                $buffer, $exitCode, $stdout, $stderr);
            """;
        command.Parameters.AddWithValue("$id", run.Id.ToString("D"));
        command.Parameters.AddWithValue("$started", run.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$completed", (object?)run.CompletedAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", run.Status);
        command.Parameters.AddWithValue("$inputType", run.InputType);
        command.Parameters.AddWithValue("$corridor", run.CorridorPath);
        command.Parameters.AddWithValue("$input", run.InputPath);
        command.Parameters.AddWithValue("$output", run.OutputDirectory);
        command.Parameters.AddWithValue("$buffer", run.BufferMeters);
        command.Parameters.AddWithValue("$exitCode", (object?)run.ExitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$stdout", run.StandardOutput);
        command.Parameters.AddWithValue("$stderr", run.StandardError);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CompleteRunAsync(Guid runId, DateTimeOffset completedAtUtc, string status, int? exitCode,
        string standardOutput, string standardError, IReadOnlyCollection<AnalysisArtifact> artifacts,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = """
                UPDATE analysis_runs SET completed_at_utc = $completed, status = $status,
                    exit_code = $exitCode, standard_output = $stdout, standard_error = $stderr WHERE id = $id;
                """;
            update.Parameters.AddWithValue("$completed", completedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            update.Parameters.AddWithValue("$status", status);
            update.Parameters.AddWithValue("$exitCode", (object?)exitCode ?? DBNull.Value);
            update.Parameters.AddWithValue("$stdout", standardOutput);
            update.Parameters.AddWithValue("$stderr", standardError);
            update.Parameters.AddWithValue("$id", runId.ToString("D"));
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException($"Analysis run '{runId}' was not found.");
        }
        foreach (var artifact in artifacts)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText = """
                INSERT INTO analysis_artifacts (id, analysis_run_id, file_name, relative_path, size_bytes, last_modified_utc)
                VALUES ($id, $runId, $name, $path, $size, $modified);
                """;
            insert.Parameters.AddWithValue("$id", artifact.Id.ToString("D"));
            insert.Parameters.AddWithValue("$runId", runId.ToString("D"));
            insert.Parameters.AddWithValue("$name", artifact.FileName);
            insert.Parameters.AddWithValue("$path", artifact.RelativePath);
            insert.Parameters.AddWithValue("$size", artifact.SizeBytes);
            insert.Parameters.AddWithValue("$modified", artifact.LastModifiedUtc.ToString("O", CultureInfo.InvariantCulture));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AnalysisRun>> GetRecentRunsAsync(int limit = 10, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be between 1 and 100.");
        var runs = new List<AnalysisRun>();
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, started_at_utc, completed_at_utc, status, input_type, corridor_path, input_path,
                output_directory, buffer_meters, exit_code, standard_output, standard_error
            FROM analysis_runs ORDER BY started_at_utc DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(new AnalysisRun(Guid.Parse(reader.GetString(0)),
                DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
                reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                reader.GetString(7), reader.GetDouble(8), reader.IsDBNull(9) ? null : reader.GetInt32(9),
                reader.GetString(10), reader.GetString(11)));
        }
        return runs;
    }
}
