using System.Globalization;
using GridSight.Api.Contracts;
using GridSight.Api.Storage;
using Microsoft.AspNetCore.Http.Features;

namespace GridSight.Api;

public static class DatasetApiEndpoints
{
    public static RouteGroupBuilder MapGridSightDatasetEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/datasets/{datasetType}", async (
            string datasetType,
            GridSightApiRuntime runtime,
            HttpContext context) =>
        {
            var bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false }) bodyLimit.MaxRequestBodySize = null;

            var fileName = context.Request.Headers["X-GridSight-File-Name"].ToString();
            if (string.IsNullOrWhiteSpace(fileName))
                return Results.BadRequest(new { error = "Supply the original file name in X-GridSight-File-Name." });

            var surveyDateText = context.Request.Headers["X-GridSight-Survey-Date"].ToString();
            DateOnly? surveyDate = null;
            if (!string.IsNullOrWhiteSpace(surveyDateText))
            {
                if (!DateOnly.TryParseExact(surveyDateText, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsedDate))
                    return Results.BadRequest(new { error = "X-GridSight-Survey-Date must use YYYY-MM-DD." });
                surveyDate = parsedDate;
            }

            var name = context.Request.Headers["X-GridSight-Dataset-Name"].ToString();
            try
            {
                var dataset = await runtime.Datasets.UploadAsync(
                    context.Request.Body, datasetType, fileName, name, surveyDate,
                    context.Request.ContentLength, context.RequestAborted);
                return Results.Created($"/api/v1/datasets/{dataset.Id}", DatasetResponse.From(dataset));
            }
            catch (DatasetUploadTooLargeException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status413PayloadTooLarge);
            }
            catch (FileNotFoundException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status500InternalServerError);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
            catch (InvalidDataException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
            catch (System.Text.Json.JsonException exception)
            {
                return Results.BadRequest(new { error = "Invalid GeoJSON: " + exception.Message });
            }
        });

        api.MapGet("/datasets", async (int? limit, GridSightApiRuntime runtime, HttpContext context) =>
        {
            var take = limit ?? 100;
            if (take is < 1 or > 500)
                return Results.BadRequest(new { error = "Limit must be between 1 and 500." });
            var datasets = await runtime.Datasets.GetAllAsync(context.RequestAborted);
            return Results.Ok(datasets.Take(take).Select(DatasetResponse.From));
        });

        api.MapGet("/datasets/{datasetId:guid}", async (
            Guid datasetId, GridSightApiRuntime runtime, HttpContext context) =>
        {
            var dataset = await runtime.Datasets.GetAsync(datasetId, context.RequestAborted);
            return dataset is null ? Results.NotFound() : Results.Ok(DatasetResponse.From(dataset));
        });

        api.MapGet("/datasets/{datasetId:guid}/content", async (
            Guid datasetId, GridSightApiRuntime runtime, HttpContext context) =>
        {
            var dataset = await runtime.Datasets.GetAsync(datasetId, context.RequestAborted);
            if (dataset is null) return Results.NotFound();
            try
            {
                var path = runtime.Datasets.GetFilePath(dataset);
                return Results.File(path, "application/octet-stream", dataset.FileName, enableRangeProcessing: true);
            }
            catch (FileNotFoundException) { return Results.NotFound(); }
        });

        return api;
    }
}
