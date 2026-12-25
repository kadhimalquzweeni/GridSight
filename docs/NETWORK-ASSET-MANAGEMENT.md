# Utility network asset management

The API maintains a persistent network asset register in a separate JSON catalogue under the managed dataset root. It works with both SQLite and PostgreSQL deployments.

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
| GET | /api/v1/network/tree | Hierarchical network tree |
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

The Network assets workspace provides a searchable register, create/update/delete forms, parent IDs, optional geometry and properties, support endpoints for spans, and survey association management.

This is a lightweight operational asset register, not a utility network GIS topology engine. It does not calculate electrical connectivity, network impedance, conductor loading or statutory clearances.
