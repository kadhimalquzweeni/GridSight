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

        api.MapGet("/datasets", async (
            int? limit, string? datasetType, string? name,
            GridSightApiRuntime runtime, HttpContext context) =>
        {
            var take = limit ?? 100;
            if (take is < 1 or > 500)
                return Results.BadRequest(new { error = "Limit must be between 1 and 500." });
            var datasets = await runtime.Datasets.GetAllAsync(context.RequestAborted);
            if (!string.IsNullOrWhiteSpace(datasetType))
                datasets = datasets.Where(item => item.DatasetType.Equals(datasetType, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (!string.IsNullOrWhiteSpace(name))
                datasets = datasets.Where(item => item.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToArray();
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

        api.MapGet("/datasets/{datasetId:guid}/preview", async (
            Guid datasetId, GridSightApiRuntime runtime, HttpContext context) =>
        {
            var dataset = await runtime.Datasets.GetAsync(datasetId, context.RequestAborted);
            if (dataset is null) return Results.NotFound();
            var spatial = dataset.SpatialMetadata;
            if (spatial is null) return Results.Problem("No spatial extent is available for this dataset.", statusCode: 422);
            var bounds = new[] { spatial.MinX, spatial.MinY, spatial.MaxX, spatial.MaxY };
            var ring = new[]
            {
                new[] { spatial.MinX, spatial.MinY }, new[] { spatial.MaxX, spatial.MinY },
                new[] { spatial.MaxX, spatial.MaxY }, new[] { spatial.MinX, spatial.MaxY },
                new[] { spatial.MinX, spatial.MinY }
            };
            return Results.Ok(new
            {
                datasetId = dataset.Id,
                dataset.Name,
                dataset.DatasetType,
                dataset.Version,
                coordinateReferenceSystem = spatial.CoordinateReferenceSystem,
                horizontalUnits = spatial.HorizontalUnits,
                verticalUnits = spatial.VerticalUnits,
                minimumZ = spatial.MinZ,
                maximumZ = spatial.MaxZ,
                bounds,
                geometry = new { type = "Polygon", coordinates = new[] { ring } },
                previewKind = dataset.DatasetType == "PointCloud" ? "Point-cloud coverage footprint" : "Feature collection extent",
                note = "This is an extent preview, not a display of every source feature or point."
            });
        });

        api.MapGet("/datasets/{datasetId:guid}/point-cloud-preview", async (
            Guid datasetId, int? maxPoints, GridSightApiRuntime runtime, HttpContext context) =>
        {
            try
            {
                var previewPath = await runtime.CreatePointCloudPreviewAsync(
                    datasetId, maxPoints ?? 100_000, context.RequestAborted);
                return Results.File(previewPath, "application/octet-stream",
                    $"gridsight-{datasetId:N}-preview.ply", enableRangeProcessing: true);
            }
            catch (FileNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (InvalidOperationException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
            catch (ArgumentOutOfRangeException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        });

        api.MapGet("/datasets/{datasetId:guid}/versions", async (
            Guid datasetId, GridSightApiRuntime runtime, HttpContext context) =>
        {
            var dataset = await runtime.Datasets.GetAsync(datasetId, context.RequestAborted);
            if (dataset is null) return Results.NotFound();
            var versions = (await runtime.Datasets.GetAllAsync(context.RequestAborted))
                .Where(item => item.DatasetType == dataset.DatasetType
                    && string.Equals(item.Name, dataset.Name, StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Version)
                .Select(DatasetResponse.From);
            return Results.Ok(versions);
        });

        api.MapGet("/datasets/{datasetId:guid}/overlaps", async (
            Guid datasetId, GridSightApiRuntime runtime, HttpContext context) =>
        {
            var dataset = await runtime.Datasets.GetAsync(datasetId, context.RequestAborted);
            if (dataset is null) return Results.NotFound();
            if (dataset.SpatialMetadata is not { } source)
                return Results.Problem("The selected dataset has no spatial extent.", statusCode: 422);
            var comparisons = (await runtime.Datasets.GetAllAsync(context.RequestAborted))
                .Where(item => item.Id != datasetId && item.SpatialMetadata is not null)
                .Select(item =>
                {
                    var candidate = item.SpatialMetadata!;
                    var sourceCrsKnown = source.CoordinateReferenceSystem.StartsWith("OGC:CRS84", StringComparison.Ordinal)
                        || source.CoordinateReferenceSystem.StartsWith("EPSG:", StringComparison.Ordinal)
                        || source.CoordinateReferenceSystem.StartsWith("LAS WKT CRS VLR:", StringComparison.Ordinal);
                    var candidateCrsKnown = candidate.CoordinateReferenceSystem.StartsWith("OGC:CRS84", StringComparison.Ordinal)
                        || candidate.CoordinateReferenceSystem.StartsWith("EPSG:", StringComparison.Ordinal)
                        || candidate.CoordinateReferenceSystem.StartsWith("LAS WKT CRS VLR:", StringComparison.Ordinal);
                    var sourceUnitsKnown = source.HorizontalUnits is "degrees" or "Defined by CRS declaration";
                    var candidateUnitsKnown = candidate.HorizontalUnits is "degrees" or "Defined by CRS declaration";
                    var comparable = sourceCrsKnown && candidateCrsKnown && sourceUnitsKnown && candidateUnitsKnown
                        && string.Equals(source.CoordinateReferenceSystem, candidate.CoordinateReferenceSystem, StringComparison.Ordinal)
                        && string.Equals(source.HorizontalUnits, candidate.HorizontalUnits, StringComparison.Ordinal);
                    if (!comparable)
                        return new
                        {
                            datasetId = item.Id, item.Name, item.DatasetType, item.Version,
                            comparable = false, overlapArea = (double?)null,
                            overlapPercentOfSmallerExtent = (double?)null,
                            reason = "Coordinate reference systems or horizontal units differ."
                        };
                    var width = Math.Max(0, Math.Min(source.MaxX, candidate.MaxX) - Math.Max(source.MinX, candidate.MinX));
                    var height = Math.Max(0, Math.Min(source.MaxY, candidate.MaxY) - Math.Max(source.MinY, candidate.MinY));
                    var intersection = width * height;
                    var sourceArea = Math.Max(0, source.MaxX - source.MinX) * Math.Max(0, source.MaxY - source.MinY);
                    var candidateArea = Math.Max(0, candidate.MaxX - candidate.MinX) * Math.Max(0, candidate.MaxY - candidate.MinY);
                    var smallerArea = Math.Min(sourceArea, candidateArea);
                    return new
                    {
                        datasetId = item.Id, item.Name, item.DatasetType, item.Version,
                        comparable = true, overlapArea = (double?)intersection,
                        overlapPercentOfSmallerExtent = smallerArea > 0 ? (double?)(intersection / smallerArea * 100) : 0,
                        reason = intersection > 0 ? "Bounding extents intersect." : "Bounding extents do not intersect."
                    };
                })
                .OrderByDescending(item => item.comparable && item.overlapArea.HasValue ? item.overlapArea.Value : -1)
                .ToArray();
            return Results.Ok(new
            {
                sourceDatasetId = dataset.Id,
                sourceCoordinateReferenceSystem = source.CoordinateReferenceSystem,
                comparisons
            });
        });

        return api;
    }
}
