using System.Text.Json;
using Npgsql;
namespace GridSight.Core;

/// <summary>PostgreSQL/PostGIS implementation for run history and spatial output features.</summary>
public sealed class PostgresAnalysisRunRepository : IAnalysisRunRepository, IAnalysisRunQueryRepository, ISpatialAnalysisRepository, IGridSightJobRepository, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    public PostgresAnalysisRunRepository(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A PostgreSQL connection string is required.", nameof(connectionString));
        _dataSource = NpgsqlDataSource.Create(connectionString);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE EXTENSION IF NOT EXISTS postgis;
            CREATE TABLE IF NOT EXISTS analysis_runs (
                id UUID PRIMARY KEY,
                started_at_utc TIMESTAMPTZ NOT NULL,
                completed_at_utc TIMESTAMPTZ NULL,
                status TEXT NOT NULL,
                input_type TEXT NOT NULL,
                corridor_path TEXT NOT NULL,
                input_path TEXT NOT NULL,
                output_directory TEXT NOT NULL,
                buffer_meters DOUBLE PRECISION NOT NULL,
                exit_code INTEGER NULL,
                standard_output TEXT NOT NULL DEFAULT '',
                standard_error TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS analysis_artifacts (
                id UUID PRIMARY KEY,
                analysis_run_id UUID NOT NULL REFERENCES analysis_runs(id) ON DELETE CASCADE,
                file_name TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                size_bytes BIGINT NOT NULL,
                last_modified_utc TIMESTAMPTZ NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_analysis_runs_started_at ON analysis_runs(started_at_utc DESC);
            CREATE INDEX IF NOT EXISTS ix_analysis_runs_output_directory ON analysis_runs(output_directory);
            CREATE INDEX IF NOT EXISTS ix_analysis_artifacts_run ON analysis_artifacts(analysis_run_id);
            CREATE TABLE IF NOT EXISTS analysis_features (
                id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                analysis_run_id UUID NOT NULL REFERENCES analysis_runs(id) ON DELETE CASCADE,
                artifact_file_name TEXT NOT NULL,
                geometry geometry(Geometry, 4326) NOT NULL,
                properties JSONB NOT NULL DEFAULT '{}'::jsonb
            );
            CREATE INDEX IF NOT EXISTS ix_analysis_features_geometry ON analysis_features USING GIST (geometry);
            CREATE INDEX IF NOT EXISTS ix_analysis_features_run ON analysis_features(analysis_run_id);
            CREATE TABLE IF NOT EXISTS analysis_jobs (
                id UUID PRIMARY KEY,
                submitted_at_utc TIMESTAMPTZ NOT NULL,
                started_at_utc TIMESTAMPTZ NULL,
                completed_at_utc TIMESTAMPTZ NULL,
                state TEXT NOT NULL,
                progress_percent INTEGER NOT NULL DEFAULT 0,
                stage TEXT NOT NULL,
                error TEXT NULL,
                options_json JSONB NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_analysis_jobs_submitted ON analysis_jobs(submitted_at_utc DESC);
            CREATE TABLE IF NOT EXISTS application_worker_lease (
                singleton_id INTEGER PRIMARY KEY CHECK (singleton_id = 1),
                owner_id TEXT NOT NULL,
                lease_expires_at_utc TIMESTAMPTZ NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> MarkInterruptedRunsAsync(DateTimeOffset recoveredAtUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE analysis_runs
            SET status='Failed', completed_at_utc=@recovered,
                standard_error=CASE WHEN standard_error='' THEN
                    'The application stopped before this analysis completed.'
                    ELSE standard_error || chr(10) || 'The application stopped before this analysis completed.' END
            WHERE status='Running';
            """;
        command.Parameters.AddWithValue("recovered", recoveredAtUtc);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CreateRunAsync(AnalysisRun run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO analysis_runs (id, started_at_utc, completed_at_utc, status, input_type,
                corridor_path, input_path, output_directory, buffer_meters, exit_code, standard_output, standard_error)
            VALUES (@id, @started, @completed, @status, @inputType, @corridor, @input, @output,
                @buffer, @exitCode, @stdout, @stderr);
            """;
        command.Parameters.AddWithValue("id", run.Id);
        command.Parameters.AddWithValue("started", run.StartedAtUtc);
        command.Parameters.AddWithValue("completed", (object?)run.CompletedAtUtc ?? DBNull.Value);
        command.Parameters.AddWithValue("status", run.Status);
        command.Parameters.AddWithValue("inputType", run.InputType);
        command.Parameters.AddWithValue("corridor", run.CorridorPath);
        command.Parameters.AddWithValue("input", run.InputPath);
        command.Parameters.AddWithValue("output", run.OutputDirectory);
        command.Parameters.AddWithValue("buffer", run.BufferMeters);
        command.Parameters.AddWithValue("exitCode", (object?)run.ExitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("stdout", run.StandardOutput);
        command.Parameters.AddWithValue("stderr", run.StandardError);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CompleteRunAsync(Guid runId, DateTimeOffset completedAtUtc, string status, int? exitCode,
        string standardOutput, string standardError, IReadOnlyCollection<AnalysisArtifact> artifacts,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = (NpgsqlTransaction)transaction;
            update.CommandText = """
                UPDATE analysis_runs SET completed_at_utc=@completed, status=@status, exit_code=@exitCode,
                    standard_output=@stdout, standard_error=@stderr WHERE id=@id;
                """;
            update.Parameters.AddWithValue("completed", completedAtUtc);
            update.Parameters.AddWithValue("status", status);
            update.Parameters.AddWithValue("exitCode", (object?)exitCode ?? DBNull.Value);
            update.Parameters.AddWithValue("stdout", standardOutput);
            update.Parameters.AddWithValue("stderr", standardError);
            update.Parameters.AddWithValue("id", runId);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException($"Analysis run '{runId}' was not found.");
        }
        foreach (var artifact in artifacts)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = (NpgsqlTransaction)transaction;
            insert.CommandText = """
                INSERT INTO analysis_artifacts (id, analysis_run_id, file_name, relative_path, size_bytes, last_modified_utc)
                VALUES (@id, @runId, @name, @path, @size, @modified);
                """;
            insert.Parameters.AddWithValue("id", artifact.Id);
            insert.Parameters.AddWithValue("runId", runId);
            insert.Parameters.AddWithValue("name", artifact.FileName);
            insert.Parameters.AddWithValue("path", artifact.RelativePath);
            insert.Parameters.AddWithValue("size", artifact.SizeBytes);
            insert.Parameters.AddWithValue("modified", artifact.LastModifiedUtc);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AnalysisRun>> GetRecentRunsAsync(int limit = 10, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be between 1 and 100.");
        var runs = new List<AnalysisRun>();
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, started_at_utc, completed_at_utc, status, input_type, corridor_path, input_path,
                output_directory, buffer_meters, exit_code, standard_output, standard_error
            FROM analysis_runs ORDER BY started_at_utc DESC LIMIT @limit;
            """;
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(new AnalysisRun(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                reader.GetString(7), reader.GetDouble(8), reader.IsDBNull(9) ? null : reader.GetInt32(9),
                reader.GetString(10), reader.GetString(11)));
        }
        return runs;
    }

    public async Task StoreGeoJsonFeaturesAsync(Guid runId, string geoJsonPath, CancellationToken cancellationToken = default)
    {
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(geoJsonPath, cancellationToken));
        if (!document.RootElement.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"'{geoJsonPath}' is not a GeoJSON FeatureCollection.");

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var fileName = Path.GetFileName(geoJsonPath);
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = (NpgsqlTransaction)transaction;
            delete.CommandText = "DELETE FROM analysis_features WHERE analysis_run_id=@runId AND artifact_file_name=@fileName;";
            delete.Parameters.AddWithValue("runId", runId);
            delete.Parameters.AddWithValue("fileName", fileName);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var feature in features.EnumerateArray())
        {
            if (!feature.TryGetProperty("geometry", out var geometry) || geometry.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue;
            var properties = feature.TryGetProperty("properties", out var propertyElement) &&
                propertyElement.ValueKind == JsonValueKind.Object ? propertyElement.GetRawText() : "{}";
            await using var insert = connection.CreateCommand();
            insert.Transaction = (NpgsqlTransaction)transaction;
            insert.CommandText = """
                INSERT INTO analysis_features (analysis_run_id, artifact_file_name, geometry, properties)
                VALUES (@runId, @fileName, ST_SetSRID(ST_GeomFromGeoJSON(@geometry), 4326), CAST(@properties AS jsonb));
                """;
            insert.Parameters.AddWithValue("runId", runId);
            insert.Parameters.AddWithValue("fileName", fileName);
            insert.Parameters.AddWithValue("geometry", geometry.GetRawText());
            insert.Parameters.AddWithValue("properties", properties);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<long> CountFeaturesIntersectingAsync(Guid runId, string geometryGeoJson, CancellationToken cancellationToken = default)
        => CountFeaturesIntersectingAsync(runId, geometryGeoJson, null, cancellationToken);

    public async Task<long> CountFeaturesIntersectingAsync(Guid runId, string geometryGeoJson, string? artifactFileName, CancellationToken cancellationToken = default)
    {
        using var document = JsonDocument.Parse(geometryGeoJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("type", out var geometryType)
            || geometryType.ValueKind != JsonValueKind.String
            || !new[] { "Point", "MultiPoint", "LineString", "MultiLineString", "Polygon", "MultiPolygon", "GeometryCollection" }
                .Contains(geometryType.GetString(), StringComparer.Ordinal))
            throw new InvalidDataException("A valid GeoJSON geometry object is required.");
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var artifactFilter = artifactFileName is null ? string.Empty : " AND artifact_file_name=@artifact";
        command.CommandText = $"SELECT COUNT(*) FROM analysis_features WHERE analysis_run_id=@runId AND ST_Intersects(geometry, ST_SetSRID(ST_GeomFromGeoJSON(@geometry), 4326)){artifactFilter};";
        command.Parameters.AddWithValue("runId", runId);
        command.Parameters.AddWithValue("geometry", document.RootElement.GetRawText());
        if (artifactFileName is not null) command.Parameters.AddWithValue("artifact", artifactFileName);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<string> GetFeaturesGeoJsonAsync(Guid runId, string? artifactFileName = null, string? geometryGeoJson = null, int limit = 5000, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(limit), "Feature limit must be between 1 and 10000.");
        if (!string.IsNullOrWhiteSpace(geometryGeoJson))
        {
            using var geometryDocument = JsonDocument.Parse(geometryGeoJson);
            if (geometryDocument.RootElement.ValueKind != JsonValueKind.Object
                || !geometryDocument.RootElement.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String
                || !new[] { "Point", "MultiPoint", "LineString", "MultiLineString", "Polygon", "MultiPolygon", "GeometryCollection" }
                    .Contains(type.GetString(), StringComparer.Ordinal))
                throw new InvalidDataException("A valid GeoJSON geometry object is required.");
        }
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var spatialFilter = string.IsNullOrWhiteSpace(geometryGeoJson) ? string.Empty : " AND ST_Intersects(geometry, ST_SetSRID(ST_GeomFromGeoJSON(@geometry), 4326))";
        var artifactFilter = artifactFileName is null ? string.Empty : " AND artifact_file_name=@artifact";
        command.CommandText = $"""
            SELECT jsonb_build_object(
                'type', 'FeatureCollection',
                'features', COALESCE(jsonb_agg(jsonb_build_object(
                    'type', 'Feature', 'id', feature_id,
                    'geometry', ST_AsGeoJSON(geometry)::jsonb, 'properties', properties
                )), '[]'::jsonb))::text
            FROM (
                SELECT id AS feature_id, geometry, properties
                FROM analysis_features
                WHERE analysis_run_id=@runId
                    {artifactFilter}{spatialFilter}
                ORDER BY id LIMIT @limit
            ) AS selected_features;
            """;
        command.Parameters.AddWithValue("runId", runId);
        if (artifactFileName is not null) command.Parameters.AddWithValue("artifact", artifactFileName);
        command.Parameters.AddWithValue("limit", limit);
        if (!string.IsNullOrWhiteSpace(geometryGeoJson)) command.Parameters.AddWithValue("geometry", geometryGeoJson);
        return (string)(await command.ExecuteScalarAsync(cancellationToken) ?? """{"type":"FeatureCollection","features":[]}""");
    }
    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    public async Task SaveJobAsync(GridSightPersistedJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO analysis_jobs (id, submitted_at_utc, started_at_utc, completed_at_utc,
                state, progress_percent, stage, error, options_json)
            VALUES (@id, @submitted, @started, @completed, @state, @progress, @stage, @error, CAST(@options AS jsonb))
            ON CONFLICT (id) DO UPDATE SET started_at_utc=EXCLUDED.started_at_utc,
                completed_at_utc=EXCLUDED.completed_at_utc, state=EXCLUDED.state,
                progress_percent=EXCLUDED.progress_percent, stage=EXCLUDED.stage,
                error=EXCLUDED.error, options_json=EXCLUDED.options_json;
            """;
        command.Parameters.AddWithValue("id", job.Id);
        command.Parameters.AddWithValue("submitted", job.SubmittedAtUtc);
        command.Parameters.AddWithValue("started", (object?)job.StartedAtUtc ?? DBNull.Value);
        command.Parameters.AddWithValue("completed", (object?)job.CompletedAtUtc ?? DBNull.Value);
        command.Parameters.AddWithValue("state", job.State);
        command.Parameters.AddWithValue("progress", job.ProgressPercent);
        command.Parameters.AddWithValue("stage", job.Stage);
        command.Parameters.AddWithValue("error", (object?)job.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("options", job.OptionsJson);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<GridSightPersistedJob>> GetJobsAsync(int limit = 500, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 5000) throw new ArgumentOutOfRangeException(nameof(limit));
        var jobs = new List<GridSightPersistedJob>();
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, submitted_at_utc, started_at_utc, completed_at_utc, state,
                progress_percent, stage, error, options_json::text
            FROM analysis_jobs ORDER BY submitted_at_utc DESC LIMIT @limit;
            """;
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            jobs.Add(new GridSightPersistedJob(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
                reader.GetString(4), reader.GetInt32(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8)));
        return jobs;
    }

    public async Task<int> MarkInterruptedJobsAsync(DateTimeOffset recoveredAtUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE analysis_jobs
            SET state='Failed', completed_at_utc=@recovered,
                stage='Interrupted by application shutdown or crash',
                error=COALESCE(error, 'The application stopped before this job completed.')
            WHERE state='Running';
            """;
        command.Parameters.AddWithValue("recovered", recoveredAtUtc);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }


    public async Task<bool> TryAcquireWorkerLeaseAsync(string ownerId, DateTimeOffset nowUtc, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO application_worker_lease (singleton_id, owner_id, lease_expires_at_utc) VALUES (1, @owner, @expires) ON CONFLICT(singleton_id) DO UPDATE SET owner_id=EXCLUDED.owner_id, lease_expires_at_utc=EXCLUDED.lease_expires_at_utc WHERE application_worker_lease.lease_expires_at_utc <= @now OR application_worker_lease.owner_id=@owner;";
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("expires", expiresAtUtc);
        command.Parameters.AddWithValue("now", nowUtc);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> RenewWorkerLeaseAsync(string ownerId, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE application_worker_lease SET lease_expires_at_utc=@expires WHERE singleton_id=1 AND owner_id=@owner;";
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("expires", expiresAtUtc);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task ReleaseWorkerLeaseAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM application_worker_lease WHERE singleton_id=1 AND owner_id=@owner;";
        command.Parameters.AddWithValue("owner", ownerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<AnalysisRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, started_at_utc, completed_at_utc, status, input_type, corridor_path, input_path, output_directory, buffer_meters, exit_code, standard_output, standard_error FROM analysis_runs WHERE id=@id;";
        command.Parameters.AddWithValue("id", runId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new AnalysisRun(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1),
            reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2), reader.GetString(3), reader.GetString(4),
            reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetDouble(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9), reader.GetString(10), reader.GetString(11));
    }

    public async Task<AnalysisRun?> GetRunByOutputDirectoryAsync(string outputDirectory, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, started_at_utc, completed_at_utc, status, input_type, corridor_path, input_path, output_directory, buffer_meters, exit_code, standard_output, standard_error FROM analysis_runs WHERE output_directory=@output ORDER BY started_at_utc DESC LIMIT 1;";
        command.Parameters.AddWithValue("output", outputDirectory);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new AnalysisRun(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1),
            reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2), reader.GetString(3), reader.GetString(4),
            reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetDouble(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9), reader.GetString(10), reader.GetString(11));
    }
    public async Task<IReadOnlyList<AnalysisArtifact>> GetArtifactsAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var artifacts = new List<AnalysisArtifact>();
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, analysis_run_id, file_name, relative_path, size_bytes, last_modified_utc FROM analysis_artifacts WHERE analysis_run_id=@runId ORDER BY file_name;";
        command.Parameters.AddWithValue("runId", runId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            artifacts.Add(new AnalysisArtifact(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4), reader.GetFieldValue<DateTimeOffset>(5)));
        return artifacts;
    }
}
