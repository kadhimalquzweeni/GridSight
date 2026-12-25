# GridSight REST API

GridSight.Api is a .NET 8 ASP.NET Core host over the existing GridSight.Core job scheduler, Python pipeline and SQLite/PostgreSQL repositories. It does not implement a second geospatial engine.

## Start the API

Run these commands from the repository root in PowerShell:

```powershell
$bytes = New-Object byte[] 32
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$rng.GetBytes($bytes)
$env:GRIDSIGHT_API_KEY = [Convert]::ToBase64String($bytes)
$rng.Dispose()

dotnet run --project GridSight.Api
```

The key must contain at least 32 characters. Keep it in the process environment or a secrets manager; do not commit it to `.env.example`, source control or logs.

The API listens on `http://127.0.0.1:5080` by default. `GRIDSIGHT_API_URL` can change the listen URL. It is intentionally bound to loopback by default. For remote access, put it behind an HTTPS reverse proxy, restrict network access and manage the API key as a secret.

The API reads the same `config/gridsight.json` and database connection settings as the desktop app. Optional environment overrides:

| Variable | Purpose |
|---|---|
| `GRIDSIGHT_API_KEY` | Required API key (minimum 32 characters) |
| `GRIDSIGHT_API_URL` | Kestrel listen URL; defaults to loopback port 5080 |
| `GRIDSIGHT_REPOSITORY_ROOT` | Repository root if it cannot be discovered |
| `GRIDSIGHT_CONFIG_PATH` | Alternate configuration file |
| `GRIDSIGHT_API_INPUT_ROOT` | Directory from which request input paths may be selected; defaults to repository root |
| `GRIDSIGHT_API_OUTPUT_ROOT` | Analysis output directory; defaults to `data/api-output` |
| `GRIDSIGHT_API_DATASET_ROOT` | Uploaded dataset storage; defaults to `data/datasets` |

Input paths may be absolute or relative to `GRIDSIGHT_API_INPUT_ROOT`, but must remain inside that directory. Alternatively, upload a source dataset and submit its returned dataset ID. Uploaded files are stored beneath `GRIDSIGHT_API_DATASET_ROOT` and tracked in an atomic JSON catalogue. The API chooses output directories itself and does not accept caller-supplied output paths or Python executable names.

## Authentication

Every `/api/v1/*` endpoint requires the `X-GridSight-Api-Key` header. Comparisons use a constant-time byte comparison. `/health` is unauthenticated and returns only basic service/worker-lease status.

PowerShell helper:

```powershell
$headers = @{ "X-GridSight-Api-Key" = $env:GRIDSIGHT_API_KEY }
Invoke-RestMethod -Uri "http://127.0.0.1:5080/health"
```

## Endpoints

| Method | Endpoint | Purpose |
|---|---|---|
| GET | `/health` | Basic health and worker lease status |
| POST | `/api/v1/jobs` | Submit an analysis |
| POST | `/api/v1/datasets/{datasetType}` | Stream a Corridor, Vegetation or PointCloud file into managed storage |
| GET | `/api/v1/network/tree` | Browse Network → Route → Circuit → Span / Support hierarchy |
| GET | `/api/v1/network/map?networkId={id}&minX={x}&minY={y}&maxX={x}&maxY={y}` | Return PostGIS-backed network asset GeoJSON, filtered by network, type and WGS84 bounds (PostgreSQL only) |
| POST | `/api/v1/network/spatial/nearest` | Find nearest mapped assets to a WGS84 point using geography distance in metres (PostgreSQL only) |
| GET | `/api/v1/network/assets?type=Circuit&search=North` | Search network asset register |
| POST / PUT / DELETE | `/api/v1/network/assets` | Create, update or delete network assets |
| GET / POST | `/api/v1/network/assets/{id}/datasets` | List or link registered survey datasets |
| DELETE | `/api/v1/network/dataset-links/{linkId}` | Remove a survey association |
| GET | `/api/v1/datasets?limit=100&datasetType=PointCloud&name=North` | Filter datasets by type/name and list versions |
| GET | `/api/v1/datasets/{datasetId}/preview` | Retrieve spatial extent as a polygon and its CRS metadata |\n| GET | `/api/v1/datasets/{datasetId}/point-cloud-preview?maxPoints=100000` | Generate/download a bounded classification-coloured PLY preview from a registered LAS/LAZ dataset |
| GET | `/api/v1/datasets/{datasetId}/versions` | Compare registered versions of a dataset |
| GET | `/api/v1/datasets/{datasetId}/overlaps` | Compare coverage extents with other registered datasets |
| GET | `/api/v1/datasets/{datasetId}` | Get dataset metadata |
| GET | `/api/v1/datasets/{datasetId}/content` | Download the original source file (supports HTTP range requests) |
| GET | `/api/v1/jobs?limit=100` | List recent jobs |
| GET | `/api/v1/jobs/{jobId}` | Get job state and progress |
| POST | `/api/v1/jobs/{jobId}/cancel` | Request cancellation |
| POST | `/api/v1/jobs/{jobId}/retry` | Retry a failed/cancelled job in a new output directory |
| GET | `/api/v1/runs?limit=50` | List analysis history |
| GET | `/api/v1/runs/{runId}` | Get run details |
| GET | `/api/v1/runs/{runId}/artifacts` | List generated artifacts |
| GET | `/api/v1/runs/{runId}/artifacts/{fileName}` | Download an artifact |
| GET | `/api/v1/runs/{runId}/features?limit=5000` | Retrieve stored GeoJSON features |
| POST | `/api/v1/runs/{runId}/features/query` | Query features intersecting a GeoJSON geometry |

The API returns HTTP 202 Accepted for job submission and retry. Job states are `Queued`, `Running`, `Succeeded`, `Failed` and `Cancelled`. Feature endpoints require PostgreSQL/PostGIS; they return HTTP 501 when SQLite is configured. Feature query geometries must use WGS84 longitude/latitude (EPSG:4326).

## Upload and manage survey datasets

Uploads use a raw HTTP request body rather than multipart form binding. The API streams the request directly to a temporary file, computes a SHA-256 digest while copying, validates the file structure, then moves the source file into its managed dataset directory and updates the catalogue. Large LAS/LAZ files are not loaded into application memory.

| Dataset type | Extensions | Maximum upload | Ingestion checks |
|---|---|---:|---|
| Corridor / Vegetation | .geojson, .json | 128 MiB | JSON FeatureCollection, features array and Feature geometry fields |
| PointCloud | .las, .laz | 20 GiB | LASF signature, LAS version, header/record lengths, point format/count and compression-extension consistency |

The catalogue records the original filename, display name, upload timestamp, optional survey date, version, byte size and SHA-256 hash. GeoJSON feature counts and LAS/LAZ point counts are recorded. Re-uploading the same dataset type and display name creates a new version; it does not overwrite earlier source files.

These are file-structure checks, not a substitute for geospatial validation. The Python pipeline still performs its normal CRS, geometry and analysis validation when a job runs. LAS/LAZ coordinate reference systems and vertical units must be valid and understood before interpreting results.

Upload a corridor:

~~~powershell
$uploadHeaders = @{
    "X-GridSight-Api-Key" = $env:GRIDSIGHT_API_KEY
    "X-GridSight-File-Name" = "corridor.geojson"
    "X-GridSight-Dataset-Name" = "North corridor"
}
$corridorDataset = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:5080/api/v1/datasets/Corridor" -Headers $uploadHeaders -ContentType "application/octet-stream" -InFile ".\sample-data\corridor.geojson"
~~~

Upload a vegetation GeoJSON file:

~~~powershell
$vegetationHeaders = $uploadHeaders.Clone()
$vegetationHeaders["X-GridSight-File-Name"] = "vegetation.geojson"
$vegetationHeaders["X-GridSight-Dataset-Name"] = "North corridor vegetation"
$vegetationDataset = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:5080/api/v1/datasets/Vegetation" -Headers $vegetationHeaders -ContentType "application/octet-stream" -InFile ".\sample-data\vegetation.geojson"
~~~

Upload a LiDAR survey with its survey date:

~~~powershell
$pointCloudHeaders = @{
    "X-GridSight-Api-Key" = $env:GRIDSIGHT_API_KEY
    "X-GridSight-File-Name" = "corridor_lidar_sample.las"
    "X-GridSight-Dataset-Name" = "North corridor LiDAR"
    "X-GridSight-Survey-Date" = "2026-12-01"
}
$pointCloudDataset = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:5080/api/v1/datasets/PointCloud" -Headers $pointCloudHeaders -ContentType "application/octet-stream" -InFile ".\sample-data\corridor_lidar_sample.las"
~~~

List datasets:

~~~powershell
Invoke-RestMethod -Uri "http://127.0.0.1:5080/api/v1/datasets" -Headers $headers
~~~

Each response includes a dataset ID, type, version, size, SHA-256 digest, upload date and optional survey date. Download an original file using GET /api/v1/datasets/{datasetId}/content. The endpoint supports HTTP range requests for compatible resumable-download clients.

### Submit an analysis using dataset IDs

~~~powershell
$body = @{
    corridorDatasetId = $corridorDataset.id
    vegetationDatasetId = $vegetationDataset.id
    bufferMeters = 25
} | ConvertTo-Json -Depth 5
$job = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:5080/api/v1/jobs" -Headers $headers -Body $body
~~~

For LiDAR analysis, supply pointCloudDatasetId instead of vegetationDatasetId. For repeat-survey analysis, supply baselinePointCloudDatasetId and pointCloudDatasetId. Survey dates are taken from dataset metadata unless explicitly overridden in the job request. Dataset IDs must refer to the expected dataset type.

## Dataset spatial intelligence

Dataset list and detail responses now include `spatialMetadata` when a spatial extent can be extracted. Existing catalogue records are re-inspected at API startup and their spatial metadata is backfilled from source files where available; missing or invalid files do not block catalogue startup. Use optional `datasetType` and `name` query parameters to filter the dataset browser:

~~~powershell
Invoke-RestMethod -Uri "http://127.0.0.1:5080/api/v1/datasets?datasetType=PointCloud&name=North" -Headers $headers
~~~

GeoJSON extents are calculated from all coordinate positions in the FeatureCollection. Files without a legacy `crs` member are identified as OGC:CRS84 longitude/latitude in accordance with RFC 7946. A legacy CRS member is preserved as a declaration, not silently reprojected. Horizontal units are degrees; GeoJSON Z units are not assumed.

LAS/LAZ extents are read from the file header, including X/Y/Z bounds. The catalogue inspects LAS projection VLRs for WKT and GeoTIFF CRS keys, including EPSG projected/geographic codes where available. If the header does not declare a CRS, the API reports that it is unknown. LAS coordinate units are preserved as source units; vertical units are not guessed. A missing CRS or unknown units must be resolved before comparing or analysing datasets.

Get an extent preview:

~~~powershell
$preview = Invoke-RestMethod -Uri "http://127.0.0.1:5080/api/v1/datasets/$($corridorDataset.id)/preview" -Headers $headers
$preview
~~~

The preview returns a bounding polygon, coordinate reference system, horizontal units and bounds. For point clouds it is a coverage footprint, not a rendered sample of every LiDAR point. The response explicitly carries its CRS because projected LAS coordinates must not be treated as longitude/latitude GeoJSON.

Generate a sampled native 3D point-cloud preview:

~~~powershell
$previewPath = Join-Path $env:TEMP "gridsight-preview.ply"
Invoke-WebRequest -Uri "http://127.0.0.1:5080/api/v1/datasets/$($pointCloudDataset.id)/point-cloud-preview?maxPoints=100000" -Headers $headers -OutFile $previewPath
~~~

The preview endpoint accepts 1,000–250,000 points (default 100,000), reads LAS/LAZ in chunks and preserves source coordinates and classification in the PLY. The API caches the generated PLY by dataset ID and sample limit. LAZ support depends on the API's configured Python environment including the `lazrs` backend. The original uploaded dataset is not modified.

Repeat-survey jobs can be submitted using registered dataset IDs and survey dates:

~~~powershell
$comparison = @{
    corridorDatasetId = $corridorDataset.id
    baselinePointCloudDatasetId = $baselineDataset.id
    pointCloudDatasetId = $currentDataset.id
    baselineSurveyDate = "2025-01-01"
    surveyDate = "2026-01-01"
    confirmVerticalReferenceCompatibility = $true
    bufferMeters = 25
} | ConvertTo-Json -Depth 5
$job = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:5080/api/v1/jobs" -Headers $headers -Body $comparison
~~~

The API requires matching declared horizontal CRS and units, both registered PointCloud dataset IDs, and a later current survey date. LAS headers do not reliably declare vertical units or datum. When these are unknown, `confirmVerticalReferenceCompatibility` must be true; set it only after independently confirming both surveys use the same vertical units and vertical reference. If vertical units are declared and differ, the request is rejected. The comparison reuses the existing ground-normalised grid-cell workflow and emits `vegetation_change_model.json` for the native 3D viewer. This is a user assertion, not automated verification of vertical compatibility.

Compare survey versions:

~~~powershell
Invoke-RestMethod -Uri "http://127.0.0.1:5080/api/v1/datasets/$($pointCloudDataset.id)/versions" -Headers $headers
~~~

Compare coverage against other registered datasets:

~~~powershell
Invoke-RestMethod -Uri "http://127.0.0.1:5080/api/v1/datasets/$($pointCloudDataset.id)/overlaps" -Headers $headers
~~~

Overlap analysis compares axis-aligned bounding extents only. It reports the intersection area in the source coordinate units squared and the percentage of the smaller extent covered. Datasets with unknown or different CRS/unit metadata are marked non-comparable; the API does not silently reproject them. Bounding-box overlap is a screening aid, not proof that the underlying features overlap.

## Submit a LiDAR analysis

```powershell
$headers = @{
    "X-GridSight-Api-Key" = $env:GRIDSIGHT_API_KEY
    "Content-Type" = "application/json"
}

$body = @{
    corridorPath = "sample-data/corridor.geojson"
    pointCloudPath = "sample-data/corridor_lidar_sample.las"
    bufferMeters = 25
    vegetationClasses = @(3, 4, 5)
    chunkSize = 100000
    groundClass = 2
    groundSearchDistance = 10
} | ConvertTo-Json -Depth 5

$job = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:5080/api/v1/jobs" -Headers $headers -Body $body
$job
```

For vector analysis, supply `vegetationPath` instead of `pointCloudPath`. Do not supply both. Repeat-survey options are `baselinePointCloudPath`, `baselineSurveyDate`, `surveyDate`, `changeCellSizeMetres` and `changeHeightThresholdSourceUnits`. Repeat-survey submissions must set `confirmVerticalReferenceCompatibility = true` after verifying both surveys use compatible vertical units and datum. LiDAR runs now also return `survey_quality_summary.json`, `survey_quality_overview.csv`, `survey_quality_components.csv` and `survey_quality_by_corridor.csv`; quality fields and warnings are added to the vegetation work-plan outputs when network modelling is enabled.

Poll progress. Once execution has started, the job detail response also includes the associated `runId`, which can be used with the run and artifact endpoints:

```powershell
Invoke-RestMethod -Uri "http://127.0.0.1:5080/api/v1/jobs/$($job.jobId)" -Headers $headers
```

## Retrieve output

After a job succeeds, find its run ID from `GET /api/v1/runs`, list artifacts and download a report:

```powershell
$runs = Invoke-RestMethod -Uri "http://127.0.0.1:5080/api/v1/runs?limit=10" -Headers $headers
$runId = $runs[0].id
$artifacts = Invoke-RestMethod -Uri "http://127.0.0.1:5080/api/v1/runs/$runId/artifacts" -Headers $headers
Invoke-WebRequest -Uri "http://127.0.0.1:5080/api/v1/runs/$runId/artifacts/report.html" -Headers $headers -OutFile ".\report.html"
```

Downloads are restricted to artifacts registered for that run and files beneath the configured API output root. API responses intentionally omit server filesystem paths and raw process logs.

## Spatial feature query

The following example requests features intersecting a polygon. The geometry is GeoJSON in EPSG:4326:

```powershell
$query = @{
    geometry = @{
        type = "Polygon"
        coordinates = @(@(
            @(-1.0, 53.0), @(-0.9, 53.0), @(-0.9, 53.1), @(-1.0, 53.1), @(-1.0, 53.0)
        ))
    }
    limit = 1000
} | ConvertTo-Json -Depth 10

Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:5080/api/v1/runs/$runId/features/query" -Headers $headers -Body $query
```

The response contains the total intersecting feature count and a GeoJSON FeatureCollection limited by the requested page size. The optional `artifactFileName` restricts the query to one registered GeoJSON artifact.

## Shared worker coordination

The desktop application and API use a renewable database-backed worker lease. Only one can own the persisted analysis queue at a time. If the desktop currently owns the queue, API startup fails with a clear lease conflict; close the desktop before starting the API, and vice versa. A lease is renewed every 10 seconds and expires after 30 seconds if the owning process disappears. When a lease is lost, the active Python process is cancelled rather than allowing two workers to continue processing the same queue.

This is single-worker coordination for one configured database, not a distributed multi-worker broker. The API and desktop do not run concurrently against the same queue. Use a dedicated API host for external integrations.

## Operational and safety boundaries

- Dataset uploads are streamed as raw request bodies; reverse proxies and hosting infrastructure must also permit the intended upload size and duration.
- The API key is a shared secret, not per-user identity, role-based access control or audit attribution.
- Keep the API on loopback unless protected by HTTPS, network restrictions and a managed secret.
- The dataset catalogue is stored as an atomic JSON file alongside uploaded source files; the analysis job and run history remain in SQLite or PostgreSQL. Back up both the database and dataset storage directory.
- SQLite supports jobs, history and artifact retrieval. Spatial feature query endpoints require PostgreSQL/PostGIS.
- Generated utility-network geometry, vegetation proximity and clearance values remain synthetic educational results. They are not certified engineering measurements and must not be used for real electrical safety or vegetation-management decisions.


### Network map query

The `GET /api/v1/network/map` endpoint returns a GeoJSON FeatureCollection for registered network assets that have geometry. Optional query parameters are `type`, `networkId`, `minX`, `minY`, `maxX`, `maxY` and `limit`. Bounding-box values must be supplied together and use WGS84 longitude/latitude. The default result limit is 5,000 (maximum 20,000). PostgreSQL deployments use the PostGIS GiST geometry index; SQLite deployments return HTTP 501 for this endpoint.


The nearest-asset request body contains a GeoJSON `Point`, optional `assetType`, `maximumDistanceMetres` (default 500, maximum 100,000) and `limit` (default 25, maximum 100). The response contains the matching asset records and `distanceMetres` values calculated by PostGIS geography functions. Only assets with geometry are eligible.
