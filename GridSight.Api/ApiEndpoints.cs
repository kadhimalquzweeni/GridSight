using System.Text.Json;
using GridSight.Api.Contracts;
using GridSight.Core;
using Microsoft.AspNetCore.Mvc;

namespace GridSight.Api;

public static class ApiEndpoints
{
    public static IEndpointRouteBuilder MapGridSightApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/health", (GridSightApiRuntime runtime) =>
            Results.Ok(new { status = "ok", workerLeaseHeld = runtime.IsWorkerLeaseHeld }));

        var api = endpoints.MapGroup("/api/v1");
        api.MapGridSightDatasetEndpoints();
        api.MapGridSightNetworkAssetEndpoints();

        api.MapPost("/jobs", async (
            SubmitAnalysisRequest request,
            GridSightApiRuntime runtime,
            HttpContext context) =>
        {
            try
            {
                var id = await runtime.SubmitAsync(request, context.RequestAborted);
                return Results.Accepted($"/api/v1/jobs/{id}", new { jobId = id, state = "Queued" });
            }
            catch (FileNotFoundException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
            catch (InvalidOperationException exception)
            {
                return Results.Conflict(new { error = exception.Message });
            }
        });

        api.MapGet("/jobs", (int? limit, GridSightApiRuntime runtime) =>
        {
            var take = limit ?? 100;
            if (take is < 1 or > 500) return Results.BadRequest(new { error = "Limit must be between 1 and 500." });
            var jobs = runtime.Queue.GetJobs().Take(take).Select(job => JobResponse.From(job)).ToArray();
            return Results.Ok(jobs);
        });

        api.MapGet("/jobs/{jobId:guid}", async (Guid jobId, GridSightApiRuntime runtime, HttpContext context) =>
        {
            var job = runtime.Queue.GetJobs().FirstOrDefault(item => item.Id == jobId);
            if (job is null) return Results.NotFound();
            Guid? runId = null;
            if (runtime.Repository is IAnalysisRunQueryRepository queryRepository)
                runId = (await queryRepository.GetRunByOutputDirectoryAsync(job.OutputDirectory, context.RequestAborted))?.Id;
            return Results.Ok(JobResponse.From(job, runId));
        });

        api.MapPost("/jobs/{jobId:guid}/cancel", async (Guid jobId, GridSightApiRuntime runtime, HttpContext context) =>
        {
            if (!runtime.IsWorkerLeaseHeld) return Results.Conflict(new { error = "The API no longer owns the analysis worker lease." });
            var exists = runtime.Queue.GetJobs().Any(item => item.Id == jobId);
            if (!exists) return Results.NotFound();
            var cancelled = await runtime.Queue.CancelAsync(jobId, context.RequestAborted);
            return cancelled
                ? Results.Ok(new { jobId, state = "CancellationRequested" })
                : Results.Conflict(new { error = "The job is already terminal and cannot be cancelled." });
        });

        api.MapPost("/jobs/{jobId:guid}/retry", async (Guid jobId, GridSightApiRuntime runtime, HttpContext context) =>
        {
            if (!runtime.IsWorkerLeaseHeld) return Results.Conflict(new { error = "The API no longer owns the analysis worker lease." });
            var originalJob = runtime.Queue.GetJobs().FirstOrDefault(item => item.Id == jobId);
            if (originalJob is null) return Results.NotFound();
            if (!IsWithinDirectory(runtime.OutputRoot, originalJob.OutputDirectory))
                return Results.Forbid();
            try
            {
                var retryId = await runtime.Queue.RetryAsync(jobId, context.RequestAborted);
                return Results.Accepted($"/api/v1/jobs/{retryId}", new { jobId = retryId, retryOf = jobId, state = "Queued" });
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound();
            }
            catch (InvalidOperationException exception)
            {
                return Results.Conflict(new { error = exception.Message });
            }
        });

        api.MapGet("/runs", async (int? limit, GridSightApiRuntime runtime, HttpContext context) =>
        {
            var take = limit ?? 50;
            if (take is < 1 or > 100) return Results.BadRequest(new { error = "Limit must be between 1 and 100." });
            var runs = await runtime.Repository.GetRecentRunsAsync(take, context.RequestAborted);
            return Results.Ok(runs.Select(AnalysisRunResponse.From));
        });

        api.MapGet("/runs/{runId:guid}", async (Guid runId, GridSightApiRuntime runtime, HttpContext context) =>
        {
            if (runtime.Repository is not IAnalysisRunQueryRepository queryRepository)
                return Results.Problem("The configured repository does not support run detail queries.", statusCode: 501);
            var run = await queryRepository.GetRunAsync(runId, context.RequestAborted);
            return run is null ? Results.NotFound() : Results.Ok(AnalysisRunResponse.From(run));
        });

        api.MapGet("/runs/{runId:guid}/artifacts", async (Guid runId, GridSightApiRuntime runtime, HttpContext context) =>
        {
            if (runtime.Repository is not IAnalysisRunQueryRepository queryRepository)
                return Results.Problem("The configured repository does not support artifact queries.", statusCode: 501);
            var run = await queryRepository.GetRunAsync(runId, context.RequestAborted);
            if (run is null) return Results.NotFound();
            var artifacts = await queryRepository.GetArtifactsAsync(runId, context.RequestAborted);
            return Results.Ok(artifacts.Select(item => new ArtifactResponse(
                item.FileName, item.RelativePath, item.SizeBytes, item.LastModifiedUtc)));
        });

        api.MapGet("/runs/{runId:guid}/artifacts/{fileName}", async (
            Guid runId, string fileName, GridSightApiRuntime runtime, HttpContext context) =>
        {
            if (runtime.Repository is not IAnalysisRunQueryRepository queryRepository)
                return Results.Problem("The configured repository does not support artifact queries.", statusCode: 501);
            var run = await queryRepository.GetRunAsync(runId, context.RequestAborted);
            if (run is null) return Results.NotFound();
            var artifacts = await queryRepository.GetArtifactsAsync(runId, context.RequestAborted);
            var artifact = artifacts.FirstOrDefault(item =>
                string.Equals(item.FileName, fileName, StringComparison.OrdinalIgnoreCase));
            if (artifact is null) return Results.NotFound();
            var runDirectory = Path.GetFullPath(run.OutputDirectory);
            if (!IsWithinDirectory(runtime.OutputRoot, runDirectory)) return Results.NotFound();
            var path = Path.GetFullPath(Path.Combine(runDirectory, artifact.RelativePath));
            if (!IsWithinDirectory(runDirectory, path) || !File.Exists(path)) return Results.NotFound();
            return Results.File(path, "application/octet-stream", artifact.FileName);
        });

        api.MapGet("/runs/{runId:guid}/features", async (
            Guid runId, string? artifactFileName, int? limit,
            GridSightApiRuntime runtime, HttpContext context) =>
        {
            if (runtime.Repository is not ISpatialAnalysisRepository spatialRepository)
                return Results.Problem("Spatial feature queries require PostgreSQL/PostGIS.", statusCode: 501);
            if (runtime.Repository is IAnalysisRunQueryRepository queryRepository
                && await queryRepository.GetRunAsync(runId, context.RequestAborted) is null)
                return Results.NotFound();
            try
            {
                var geoJson = await spatialRepository.GetFeaturesGeoJsonAsync(
                    runId, artifactFileName, limit: limit ?? 5000, cancellationToken: context.RequestAborted);
                return Results.Content(geoJson, "application/geo+json");
            }
            catch (ArgumentOutOfRangeException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        });

        api.MapPost("/runs/{runId:guid}/features/query", async (
            Guid runId, GeoJsonQueryRequest request,
            GridSightApiRuntime runtime, HttpContext context) =>
        {
            if (runtime.Repository is not ISpatialAnalysisRepository spatialRepository)
                return Results.Problem("Spatial feature queries require PostgreSQL/PostGIS.", statusCode: 501);
            if (runtime.Repository is IAnalysisRunQueryRepository queryRepository
                && await queryRepository.GetRunAsync(runId, context.RequestAborted) is null)
                return Results.NotFound();
            if (request.Geometry.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new { error = "Geometry must be a GeoJSON geometry object." });
            try
            {
                var geometry = request.Geometry.GetRawText();
                var count = await spatialRepository.CountFeaturesIntersectingAsync(runId, geometry, request.ArtifactFileName, context.RequestAborted);
                var features = await spatialRepository.GetFeaturesGeoJsonAsync(
                    runId, request.ArtifactFileName, geometry, request.Limit, context.RequestAborted);
                using var featureDocument = JsonDocument.Parse(features);
                return Results.Ok(new
                {
                    count,
                    featureCollection = featureDocument.RootElement.Clone()
                });
            }
            catch (JsonException exception)
            {
                return Results.BadRequest(new { error = $"Invalid GeoJSON geometry: {exception.Message}" });
            }
            catch (InvalidDataException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
            catch (ArgumentOutOfRangeException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        });

        return endpoints;
    }

    private static bool IsWithinDirectory(string root, string candidate)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullCandidate = Path.GetFullPath(candidate);
        var relative = Path.GetRelativePath(fullRoot, fullCandidate);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }
}
