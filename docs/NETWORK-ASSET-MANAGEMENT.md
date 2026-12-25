# Utility network asset management

The API maintains a persistent network asset register. PostgreSQL deployments store assets and dataset associations in PostGIS; SQLite deployments retain the local JSON catalogue for lightweight/offline development. Existing JSON catalogues are imported into PostGIS on first startup and retained as a backup. Migration is idempotent and imports missing IDs without replacing database records. Network asset geometry is stored as SRID 4326 and indexed with GiST; submitted GeoJSON coordinates must therefore already be WGS84 longitude/latitude.

## Hierarchy

- Network: top-level utility network.
- Route: belongs to a Network.
- Circuit: belongs to a Route.
- Span: belongs to a Circuit and may reference two distinct support structures.
- Support: belongs to a Circuit.

Assets have stable GUIDs, external references, status, optional GeoJSON geometry and up to 60 key/value properties. The API validates parent types and span endpoints. Geometry is retained as supplied and is not automatically reprojected or validated against survey CRS. Parent relationships cannot be changed in ways that orphan children or referenced supports.

## Survey associations

Registered Corridor, Vegetation and PointCloud datasets can be linked to any network asset with a relationship label such as Survey, LiDAR, Inspection or Design. Links preserve dataset ID, survey date, version, checksum and spatial metadata provenance. Deleting an asset with child assets, span references or dataset links is blocked until those relationships are resolved.

## API

All endpoints require X-GridSight-Api-Key.

| Method | Endpoint | Purpose |
|---|---|---|
| GET | /api/v1/network/tree | Hierarchical network tree |\n| GET | /api/v1/network/map?networkId={id} | PostGIS-backed GeoJSON map layer, optionally filtered by network, type and WGS84 bounding box |
| POST | /api/v1/network/spatial/nearest | Find nearest mapped assets to a WGS84 point using metre-based geography distance |
| GET | /api/v1/network/assets?type=Circuit&search=North | Filter asset register |
| GET | /api/v1/network/assets/{id} | Asset details |
| POST | /api/v1/network/assets | Create an asset |
| PUT | /api/v1/network/assets/{id} | Update an asset |
| DELETE | /api/v1/network/assets/{id} | Delete when no dependent relationships exist |
| GET | /api/v1/network/assets/{id}/datasets | List linked survey datasets |
| POST | /api/v1/network/assets/{id}/datasets | Link a registered dataset |
| DELETE | /api/v1/network/dataset-links/{linkId} | Remove a dataset link |

Create a network and route:

~~~powershell
$network = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:5080/api/v1/network/assets" -Headers $headers -ContentType "application/json" -Body (@{assetType="Network";name="North distribution network";status="In service"} | ConvertTo-Json)
$route = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:5080/api/v1/network/assets" -Headers $headers -ContentType "application/json" -Body (@{assetType="Route";name="North route";parentId=$network.id;externalReference="R-001"} | ConvertTo-Json)
~~~

## Desktop

The Network assets workspace provides a searchable register, create/update/delete forms, parent IDs, optional geometry and properties, support endpoints for spans, and survey association management. On PostgreSQL deployments, its Open network map action downloads the PostGIS network GeoJSON layer into the existing interactive map workspace, where supports, spans and other mapped assets can be selected to inspect their attributes.

This is a lightweight operational asset register, not a utility network GIS topology engine. It does not calculate electrical connectivity, network impedance, conductor loading or statutory clearances.


## PostGIS spatial map query

When the configured database provider is PostgreSQL/PostGIS, the network map endpoint returns a GeoJSON FeatureCollection for assets with geometry. It accepts optional `type`, `networkId`, `minX`, `minY`, `maxX`, `maxY` and `limit` query parameters. Bounding-box coordinates are WGS84 longitude/latitude; all four bounds must be supplied together. The default limit is 5,000 and the maximum is 20,000. Geometry filtering uses the GiST index and PostGIS bounding-box operator.

Example:

~~~powershell
$map = Invoke-RestMethod -Uri "http://127.0.0.1:5080/api/v1/network/map?networkId=$($network.id)&minX=-2&minY=53&maxX=0&maxY=55" -Headers $headers
~~~

SQLite deployments return HTTP 501 for this spatial map endpoint; CRUD and asset-register operations remain available through the JSON catalogue.


## Nearest asset search

The PostGIS endpoint accepts a GeoJSON Point and returns the nearest matching mapped assets with their measured geodesic distance in metres. It uses PostGIS geography calculations, so the distance is not a raw degree measurement.

~~~powershell
$request = @{
    geometry = @{ type = "Point"; coordinates = @(-1.5, 54.2) }
    assetType = "Support"
    maximumDistanceMetres = 500
    limit = 10
} | ConvertTo-Json -Depth 5

$matches = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:5080/api/v1/network/spatial/nearest" -Headers $headers -ContentType "application/json" -Body $request
~~~

The search requires a WGS84 point, a maximum distance greater than zero and no more than 100 km, and a result limit from 1 to 100. Only assets with registered geometry can be returned.
