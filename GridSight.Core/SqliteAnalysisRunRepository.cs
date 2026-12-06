using Microsoft.Data.Sqlite;
using System.Globalization;
namespace GridSight.Core;
public sealed class SqliteAnalysisRunRepository(string databasePath) : IAnalysisRunRepository, IAnalysisRunQueryRepository, IGridSightJobRepository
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
            CREATE INDEX IF NOT EXISTS ix_analysis_runs_output_directory ON analysis_runs(output_directory);
            CREATE INDEX IF NOT EXISTS ix_analysis_artifacts_run ON analysis_artifacts(analysis_run_id);
            CREATE TABLE IF NOT EXISTS analysis_jobs (
                id TEXT NOT NULL PRIMARY KEY, submitted_at_utc TEXT NOT NULL,
                started_at_utc TEXT NULL, completed_at_utc TEXT NULL, state TEXT NOT NULL,
                progress_percent INTEGER NOT NULL DEFAULT 0, stage TEXT NOT NULL,
                error TEXT NULL, options_json TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_analysis_jobs_submitted ON analysis_jobs(submitted_at_utc DESC);
            CREATE TABLE IF NOT EXISTS application_worker_lease (
                singleton_id INTEGER NOT NULL PRIMARY KEY CHECK (singleton_id = 1),
                owner_id TEXT NOT NULL,
                lease_expires_at_utc TEXT NOT NULL
            );
            PRAGMA user_version = 3;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> MarkInterruptedRunsAsync(DateTimeOffset recoveredAtUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE analysis_runs
            SET status='Failed', completed_at_utc=$recovered,
                standard_error=CASE WHEN standard_error='' THEN
                    'The application stopped before this analysis completed.'
                    ELSE standard_error || char(10) || 'The application stopped before this analysis completed.' END
            WHERE status='Running';
            """;
        command.Parameters.AddWithValue("$recovered", recoveredAtUtc.ToString("O", CultureInfo.InvariantCulture));
        return await command.ExecuteNonQueryAsync(cancellationToken);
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

    public async Task SaveJobAsync(GridSightPersistedJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO analysis_jobs (id, submitted_at_utc, started_at_utc, completed_at_utc,
                state, progress_percent, stage, error, options_json)
            VALUES ($id, $submitted, $started, $completed, $state, $progress, $stage, $error, $options)
            ON CONFLICT(id) DO UPDATE SET started_at_utc=excluded.started_at_utc,
                completed_at_utc=excluded.completed_at_utc, state=excluded.state,
                progress_percent=excluded.progress_percent, stage=excluded.stage,
                error=excluded.error, options_json=excluded.options_json;
            """;
        command.Parameters.AddWithValue("$id", job.Id.ToString("D"));
        command.Parameters.AddWithValue("$submitted", job.SubmittedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$started", (object?)job.StartedAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$completed", (object?)job.CompletedAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$state", job.State);
        command.Parameters.AddWithValue("$progress", job.ProgressPercent);
        command.Parameters.AddWithValue("$stage", job.Stage);
        command.Parameters.AddWithValue("$error", (object?)job.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$options", job.OptionsJson);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<GridSightPersistedJob>> GetJobsAsync(int limit = 500, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 5000) throw new ArgumentOutOfRangeException(nameof(limit));
        var jobs = new List<GridSightPersistedJob>();
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, submitted_at_utc, started_at_utc, completed_at_utc, state,
                progress_percent, stage, error, options_json
            FROM analysis_jobs ORDER BY submitted_at_utc DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            jobs.Add(new GridSightPersistedJob(Guid.Parse(reader.GetString(0)),
                DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
                reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                reader.GetString(4), reader.GetInt32(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8)));
        return jobs;
    }

    public async Task<int> MarkInterruptedJobsAsync(DateTimeOffset recoveredAtUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE analysis_jobs SET state='Failed', completed_at_utc=$recovered, stage='Interrupted by application shutdown or crash', error=COALESCE(error, 'The application stopped before this job completed.') WHERE state='Running';";
        command.Parameters.AddWithValue("$recovered", recoveredAtUtc.ToString("O", CultureInfo.InvariantCulture));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }


    public async Task<bool> TryAcquireWorkerLeaseAsync(string ownerId, DateTimeOffset nowUtc, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO application_worker_lease (singleton_id, owner_id, lease_expires_at_utc) VALUES (1, $owner, $expires) ON CONFLICT(singleton_id) DO UPDATE SET owner_id=excluded.owner_id, lease_expires_at_utc=excluded.lease_expires_at_utc WHERE application_worker_lease.lease_expires_at_utc <= $now OR application_worker_lease.owner_id=$owner;";
        command.Parameters.AddWithValue("$owner", ownerId);
        command.Parameters.AddWithValue("$expires", expiresAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$now", nowUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> RenewWorkerLeaseAsync(string ownerId, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE application_worker_lease SET lease_expires_at_utc=$expires WHERE singleton_id=1 AND owner_id=$owner;";
        command.Parameters.AddWithValue("$owner", ownerId);
        command.Parameters.AddWithValue("$expires", expiresAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task ReleaseWorkerLeaseAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM application_worker_lease WHERE singleton_id=1 AND owner_id=$owner;";
        command.Parameters.AddWithValue("$owner", ownerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<AnalysisRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, started_at_utc, completed_at_utc, status, input_type, corridor_path, input_path, output_directory, buffer_meters, exit_code, standard_output, standard_error FROM analysis_runs WHERE id=$id;";
        command.Parameters.AddWithValue("$id", runId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new AnalysisRun(Guid.Parse(reader.GetString(0)), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
            reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
            reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
            reader.GetDouble(8), reader.IsDBNull(9) ? null : reader.GetInt32(9), reader.GetString(10), reader.GetString(11));
    }

    public async Task<AnalysisRun?> GetRunByOutputDirectoryAsync(string outputDirectory, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, started_at_utc, completed_at_utc, status, input_type, corridor_path, input_path, output_directory, buffer_meters, exit_code, standard_output, standard_error FROM analysis_runs WHERE output_directory=$output ORDER BY started_at_utc DESC LIMIT 1;";
        command.Parameters.AddWithValue("$output", outputDirectory);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new AnalysisRun(Guid.Parse(reader.GetString(0)), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
            reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
            reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
            reader.GetDouble(8), reader.IsDBNull(9) ? null : reader.GetInt32(9), reader.GetString(10), reader.GetString(11));
    }
    public async Task<IReadOnlyList<AnalysisArtifact>> GetArtifactsAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var artifacts = new List<AnalysisArtifact>();
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, analysis_run_id, file_name, relative_path, size_bytes, last_modified_utc FROM analysis_artifacts WHERE analysis_run_id=$runId ORDER BY file_name;";
        command.Parameters.AddWithValue("$runId", runId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            artifacts.Add(new AnalysisArtifact(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4), DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture)));
        return artifacts;
    }
}
