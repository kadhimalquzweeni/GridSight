using GridSight.Api.Storage;
using GridSight.Api.Contracts;

namespace GridSight.Api;

public static class NetworkAssetApiEndpoints
{
    public static RouteGroupBuilder MapGridSightNetworkAssetEndpoints(this RouteGroupBuilder api)
    {
        var group=api.MapGroup("/network");
        group.MapPost("/assessments", async (NetworkAssessmentRequest request,
            GridSightApiRuntime runtime, HttpContext context) =>
        {
            if (!runtime.IsWorkerLeaseHeld)
                return Results.Conflict(new { error = "The API no longer owns the GridSight worker lease." });
            if (!double.IsFinite(request.BufferMeters) || request.BufferMeters <= 0 || request.BufferMeters > 500)
                return Results.BadRequest(new { error = "BufferMeters must be finite and between 0 and 500." });
            try
            {
                var assets = await runtime.NetworkAssets.GetAssetsAsync(token: context.RequestAborted);
                var links = new List<NetworkDatasetAssociation>();
                foreach (var asset in assets)
                    links.AddRange(await runtime.NetworkAssets.GetLinksAsync(asset.Id, context.RequestAborted));
                var datasets = await runtime.Datasets.GetAllAsync(context.RequestAborted);
                var plans = NetworkAssessmentPlanner.Build(request.AssetId, assets, links, datasets,
                    request.CompareLatestSurveys);
                var submitted = new List<object>();
                var skipped = new List<object>();
                foreach (var plan in plans)
                {
                    context.RequestAborted.ThrowIfCancellationRequested();
                    if (!plan.IsReady)
                    {
                        skipped.Add(new { plan.CircuitId, plan.CircuitName, reason = plan.SkipReason });
                        continue;
                    }
                    if (plan.BaselinePointCloudDatasetId.HasValue && !request.ConfirmVerticalReferenceCompatibility)
                    {
                        skipped.Add(new { plan.CircuitId, plan.CircuitName,
                            reason = "A baseline survey was resolved. Explicitly confirm compatible vertical units and reference before comparing surveys." });
                        continue;
                    }
                    try
                    {
                        var jobId = await runtime.SubmitAsync(new SubmitAnalysisRequest
                        {
                            CorridorDatasetId = plan.CorridorDatasetId,
                            PointCloudDatasetId = plan.InputDatasetType == "PointCloud" ? plan.InputDatasetId : null,
                            VegetationDatasetId = plan.InputDatasetType == "Vegetation" ? plan.InputDatasetId : null,
                            BaselinePointCloudDatasetId = plan.BaselinePointCloudDatasetId,
                            ConfirmVerticalReferenceCompatibility = request.ConfirmVerticalReferenceCompatibility,
                            BufferMeters = request.BufferMeters
                        }, context.RequestAborted);
                        submitted.Add(new { plan.CircuitId, plan.CircuitName, plan.RouteName,
                            plan.NetworkName, JobId = jobId, plan.InputDatasetType,
                            plan.InputDatasetId, plan.BaselinePointCloudDatasetId });
                    }
                    catch (Exception exception) when (exception is ArgumentException or FileNotFoundException
                        or InvalidOperationException)
                    {
                        skipped.Add(new { plan.CircuitId, plan.CircuitName, reason = exception.Message });
                    }
                }
                return Results.Accepted("/api/v1/jobs", new
                {
                    assessmentId = Guid.NewGuid(),
                    selectedAssetId = request.AssetId,
                    requestedCircuitCount = plans.Count,
                    queuedCircuitCount = submitted.Count,
                    skippedCircuitCount = skipped.Count,
                    jobs = submitted,
                    skipped
                });
            }
            catch (KeyNotFoundException exception) { return Results.NotFound(new { error = exception.Message }); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });
        group.MapPost("/spatial/nearest", async (NetworkNearestAssetsRequest request,
            GridSightApiRuntime runtime, HttpContext context) =>
        {
            if (runtime.NetworkAssets is not PostgresNetworkAssetCatalog spatial)
                return Results.Problem("Nearest network asset searches require PostgreSQL/PostGIS.", statusCode: 501);
            if (request.Geometry.ValueKind != System.Text.Json.JsonValueKind.Object)
                return Results.BadRequest(new { error = "Geometry must be a GeoJSON Point." });
            try
            {
                var matches = await spatial.FindNearestAssetsAsync(request.Geometry.GetRawText(),
                    request.AssetType, request.MaximumDistanceMetres, request.Limit ?? 25, context.RequestAborted);
                return Results.Ok(matches);
            }
            catch (ArgumentOutOfRangeException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (System.Text.Json.JsonException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });
        group.MapGet("/map", async (string? type, Guid? networkId, double? minX, double? minY,
            double? maxX, double? maxY, int? limit, GridSightApiRuntime runtime, HttpContext context) =>
        {
            if (runtime.NetworkAssets is not PostgresNetworkAssetCatalog spatial)
                return Results.Problem("Network map queries require PostgreSQL/PostGIS.", statusCode: 501);
            try
            {
                var geoJson = await spatial.GetAssetsGeoJsonAsync(type, networkId, minX, minY, maxX, maxY,
                    limit ?? 5000, context.RequestAborted);
                return Results.Content(geoJson, "application/geo+json");
            }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });
        group.MapGet("/assets",async(string? type,Guid? parentId,string? search,string? status,GridSightApiRuntime runtime,HttpContext context)=>
            Results.Ok(await runtime.NetworkAssets.GetAssetsAsync(type,parentId,search,status,context.RequestAborted)));
        group.MapGet("/assets/{id:guid}",async(Guid id,GridSightApiRuntime runtime,HttpContext context)=>{
            var a=await runtime.NetworkAssets.GetAssetAsync(id,context.RequestAborted);return a is null?Results.NotFound():Results.Ok(a);});
        group.MapPost("/assets",async(NetworkAssetUpsertRequest request,GridSightApiRuntime runtime,HttpContext context)=>{
            try{var a=await runtime.NetworkAssets.CreateAsync(request,context.RequestAborted);return Results.Created($"/api/v1/network/assets/{a.Id}",a);}
            catch(ArgumentException e){return Results.BadRequest(new{error=e.Message});}catch(System.Text.Json.JsonException e){return Results.BadRequest(new{error=e.Message});}});
        group.MapPut("/assets/{id:guid}",async(Guid id,NetworkAssetUpsertRequest request,GridSightApiRuntime runtime,HttpContext context)=>{
            try{var a=await runtime.NetworkAssets.UpdateAsync(id,request,context.RequestAborted);return a is null?Results.NotFound():Results.Ok(a);}
            catch(ArgumentException e){return Results.BadRequest(new{error=e.Message});}catch(InvalidOperationException e){return Results.Conflict(new{error=e.Message});}catch(System.Text.Json.JsonException e){return Results.BadRequest(new{error=e.Message});}});
        group.MapDelete("/assets/{id:guid}",async(Guid id,GridSightApiRuntime runtime,HttpContext context)=>{
            try{return await runtime.NetworkAssets.DeleteAsync(id,context.RequestAborted)?Results.NoContent():Results.NotFound();}
            catch(InvalidOperationException e){return Results.Conflict(new{error=e.Message});}});
        group.MapGet("/assets/{id:guid}/datasets",async(Guid id,GridSightApiRuntime runtime,HttpContext context)=>{
            if(await runtime.NetworkAssets.GetAssetAsync(id,context.RequestAborted) is null)return Results.NotFound();
            var links=await runtime.NetworkAssets.GetLinksAsync(id,context.RequestAborted);var result=new List<object>();
            foreach(var link in links){var d=await runtime.Datasets.GetAsync(link.DatasetId,context.RequestAborted);if(d is not null)result.Add(new{link.Id,link.NetworkAssetId,link.DatasetId,link.Relationship,link.CreatedAtUtc,d.Name,d.DatasetType,d.SurveyDate,d.Version});}
            return Results.Ok(result);});
        group.MapPost("/assets/{id:guid}/datasets",async(Guid id,NetworkDatasetLinkRequest request,GridSightApiRuntime runtime,HttpContext context)=>{
            if(await runtime.Datasets.GetAsync(request.DatasetId,context.RequestAborted) is null)return Results.BadRequest(new{error="The selected dataset is not registered."});
            try{return Results.Created($"/api/v1/network/assets/{id}/datasets",await runtime.NetworkAssets.AddLinkAsync(id,request.DatasetId,request.Relationship,context.RequestAborted));}
            catch(KeyNotFoundException){return Results.NotFound();}catch(ArgumentException e){return Results.BadRequest(new{error=e.Message});}catch(InvalidOperationException e){return Results.Conflict(new{error=e.Message});}});
        group.MapDelete("/dataset-links/{linkId:guid}",async(Guid linkId,GridSightApiRuntime runtime,HttpContext context)=>
            await runtime.NetworkAssets.RemoveLinkAsync(linkId,context.RequestAborted)?Results.NoContent():Results.NotFound());
        group.MapGet("/tree",async(GridSightApiRuntime runtime,HttpContext context)=>{
            var assets=await runtime.NetworkAssets.GetAssetsAsync(token:context.RequestAborted);
            var children=assets.Where(x=>x.ParentId.HasValue).GroupBy(x=>x.ParentId!.Value).ToDictionary(x=>x.Key,x=>x.OrderBy(a=>a.Name).ToArray());
            object Build(NetworkAsset a)=>new{a.Id,a.AssetType,a.Name,a.ExternalReference,a.Status,children=children.TryGetValue(a.Id,out var c)?c.Select(Build).ToArray():Array.Empty<object>()};
            return Results.Ok(assets.Where(x=>x.AssetType=="Network"&&!x.ParentId.HasValue).Select(Build));});
        return group;
    }
}
public sealed record NetworkDatasetLinkRequest(Guid DatasetId,string? Relationship);
public sealed record NetworkNearestAssetsRequest(System.Text.Json.JsonElement Geometry, string? AssetType = null, double MaximumDistanceMetres = 500, int? Limit = null);
\npublic sealed record NetworkAssessmentRequest(Guid AssetId, bool CompareLatestSurveys = false, bool ConfirmVerticalReferenceCompatibility = false, double BufferMeters = 25);\n