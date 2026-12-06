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
| `GRIDSIGHT_API_OUTPUT_ROOT` | Output directory; defaults to `data/api-output` |

Input paths may be absolute or relative to `GRIDSIGHT_API_INPUT_ROOT`, but must remain inside that directory. The API accepts corridor and vegetation GeoJSON, or LAS/LAZ point clouds. Files must already be accessible to the API host; this first API milestone does not upload large survey files over HTTP. The API chooses output directories itself and does not accept caller-supplied output paths or Python executable names.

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

For vector analysis, supply `vegetationPath` instead of `pointCloudPath`. Do not supply both. Repeat-survey options are `baselinePointCloudPath`, `baselineSurveyDate`, `surveyDate`, `changeCellSizeMetres` and `changeHeightThresholdSourceUnits`.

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

- The API accepts file paths accessible to its host; it does not implement multipart upload in this milestone.
- The API key is a shared secret, not per-user identity, role-based access control or audit attribution.
- Keep the API on loopback unless protected by HTTPS, network restrictions and a managed secret.
- SQLite supports jobs, history and artifact retrieval. Spatial feature query endpoints require PostgreSQL/PostGIS.
- Generated utility-network geometry, vegetation proximity and clearance values remain synthetic educational results. They are not certified engineering measurements and must not be used for real electrical safety or vegetation-management decisions.
