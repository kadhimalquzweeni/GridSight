# GridSight

GridSight is a Windows desktop GIS application for exploring geospatial data processing for electricity-network corridors, backed by Python pipelines, C#/.NET services, spatial databases, automated testing and DevOps. **GridSight.Desktop is the primary application**; the CLI remains available for automation and command-line workflows.

> **Safety:** This is an educational prototype using synthetic data. Its results are not engineering assessments and must never be used for real-world electrical safety or vegetation-clearance decisions.

## Milestones 1–2: Python geospatial pipeline

The vector pipeline reads corridor and vegetation GeoJSON, validates features and coordinate reference systems, projects the data into a local metric CRS, creates an illustrative buffer, identifies nearby observations, measures distance to the corridor centre-line, assigns descriptive 0–5 m, 5–10 m, 10–25 m and 25+ m distance bands, and exports GeoJSON and CSV reports.

GridSight also reads LAS and LAZ point clouds using laspy. It requires a CRS in the LAS/LAZ header, reads points in configurable chunks, selects ASPRS vegetation classes 3, 4 and 5 by default, transforms selected points into the corridor's projected CRS, and exports nearby points as EPSG:4326 GeoJSON. The reports include overall classification and source Z-coordinate statistics plus a per-corridor CSV with matched point counts, class counts, point density per hectare and height-above-ground summaries, centre-line proximity statistics and distance-band counts. Class 2 points are used as ground references by default. Each matched vegetation point is associated with the nearest classified ground return within a configurable search distance (10 metres by default); its height estimate is the vegetation Z minus the ground Z, expressed in the source Z-coordinate units. Points without a nearby ground reference remain unmeasured. This nearest-return estimate is not a terrain model and is not suitable for engineering clearance decisions.

## Spatial reporting

The vector workflow also exports `corridor_summary.csv` with per-corridor observation counts and distance statistics. The command-line workflow generates `corridor_map.png` and a self-contained `report.html` with an embedded map and CSV tables. The static map uses a local projected CRS and does not depend on online map tiles. Proximity bands are descriptive only and are not safety thresholds.

## Milestone 11: Prefect workflow orchestration

Prefect is an optional orchestration layer around the existing Python pipeline; it does not replace or duplicate the geospatial analysis functions. The flow runs the selected vector or LiDAR analysis as a task, then generates the map and HTML report as dependent tasks. LiDAR flows also run the survey data-quality assessment before report generation. Optional PDAL and Open3D operations can also be represented as tasks when requested. The flow returns the paths to generated artefacts and the number of matched observations.

Install Prefect:

```powershell
python -m pip install -e ".[orchestration]"
```

Run a vector workflow through Prefect:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --vegetation sample-data/vegetation.geojson --output output --buffer-meters 25 --orchestrated
```

Run a LiDAR workflow through Prefect:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/vegetation_sample.las --output output --buffer-meters 25 --orchestrated
```

The flow runs locally when invoked from the CLI. A Prefect server, worker, Docker service or hosted account is not required for these direct runs. The original CLI behaviour remains the default when `--orchestrated` is omitted. Prefect is kept out of the core dependency list.

## Milestone 12: PDAL processing and Open3D preview

PDAL provides an independent point-cloud processing path. The optional `--pdal-summary` operation runs a PDAL LAS reader followed by `filters.stats` and writes the resulting dimension statistics and PDAL metadata to `pdal_summary.json`. This is an additional inspection report; it does not change the existing laspy-based corridor analysis results.

Open3D creates a classification-coloured PLY preview from the source LAS/LAZ. It reads the input in chunks, samples a bounded number of points to control memory use, and can optionally apply voxel downsampling before export. The preview uses source coordinate units. It is for visual inspection only and is not a georeferenced analytical output or an engineering assessment.

### Open3D setup

In the existing Python virtual environment:

```powershell
python -m pip install -e ".[open3d]"
```

### PDAL setup on Windows

PDAL's Python bindings require the native PDAL library. The recommended Windows setup is a separate Conda environment with both the PDAL application and Python bindings installed from conda-forge:

```powershell
conda create -n gridsight-pdal python=3.11
conda activate gridsight-pdal
conda install -c conda-forge pdal python-pdal
python -m pip install -e ".[dev,open3d]"
```

Use that environment's Python executable when running PDAL-enabled GridSight commands. If the native PDAL library is already installed and discoverable in another environment, the Python binding can also be installed with `python -m pip install -e ".[pdal]"`.

### Run PDAL statistics

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/vegetation_sample.las --output output --pdal-summary
```

This writes `output/pdal_summary.json`.

### Export an Open3D preview

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/vegetation_sample.las --output output --open3d-preview
```

This writes `output/point_cloud_preview.ply`. To open the interactive Open3D viewer as well:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/vegetation_sample.las --output output --visualize-point-cloud
```

The preview is capped at 250,000 sampled points by default. Adjust it and optionally downsample by voxel size (in source coordinate units):

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/vegetation_sample.las --output output --open3d-preview --preview-max-points 100000 --preview-voxel-size 0.5
```

The PDAL and Open3D options require `--point-cloud`. They can also be combined with `--orchestrated` after installing Prefect.

### Native desktop 3D point-cloud viewer

The desktop LiDAR workflow also writes `point_cloud_preview.ply` automatically using laspy and NumPy; Open3D is not required for this native preview. It samples up to 100,000 points and stores double-precision source coordinates, classification colours and the original LAS classification code. In GridSight.Desktop, open **3D point cloud** to orbit the cloud with left-drag, pan with right-drag, zoom with the mouse wheel, reset the camera, or load another compatible PLY file. Ground, low vegetation, medium vegetation and high vegetation use distinct colours. The preview is a sampled visualisation in source coordinate units, not a georeferenced engineering model.

## Milestone 3: .NET CLI and reusable library

The repository root contains the .NET 8 solution. GridSight.Core validates job configuration and provides a reusable process runner; GridSight.Cli loads JSON configuration and runs the Python pipeline; GridSight.Tests contains xUnit tests. Python remains responsible for geospatial operations while .NET owns job configuration and process lifecycle.

## Milestone 4: SQLite persistence

The .NET library includes a SQLite-backed analysis-run repository using Microsoft.Data.Sqlite. Each execution is recorded with input metadata, timestamps, status, exit code, output streams and generated artifact details. Run completion and artifact registration are transactional. The CLI can display recent runs. The local database is created at data/gridsight.db and is excluded from Git.

## Milestone 5: PostgreSQL/PostGIS and DevOps

GridSight supports both SQLite and PostgreSQL/PostGIS through the same analysis-run repository interface.

PostgreSQL/PostGIS adds:
- Persistent run and artifact tables equivalent to the SQLite implementation.
- An `analysis_features` table storing GeoJSON geometries as SRID 4326 PostGIS geometry and feature properties as JSONB.
- A GiST spatial index for geometry queries.
- Transactional feature import for each generated GeoJSON report.

### Start PostGIS with Docker Compose

Copy `.env.example` to `.env` and adjust the local credentials if desired. In PowerShell, use `Copy-Item .env.example .env`. Then run:

```powershell
docker compose up -d
```

Check the database container:

```powershell
docker compose ps
```

The compose file starts a persistent PostGIS 16 service with a named volume. It exposes port 5432 by default. The included credentials are for local development only; do not expose this database publicly.

### Use PostgreSQL from GridSight

Set `databaseProvider` to `PostgreSQL` in `config/gridsight.json`. The connection string is read from the environment variable named by `postgresSqlConnectionStringEnvironmentVariable`, which defaults to `GRIDSIGHT_POSTGRES_CONNECTION_STRING`.

PowerShell example:

```powershell
$env:GRIDSIGHT_POSTGRES_CONNECTION_STRING = "Host=localhost;Port=5432;Database=gridsight;Username=gridsight;Password=gridsight-local"
```

Then run the CLI as usual:

```powershell
dotnet run --project GridSight.Cli -- --config config/gridsight.json
```

To display recent runs:

```powershell
dotnet run --project GridSight.Cli -- --config config/gridsight.json --history --limit 25
```

The CLI imports each generated GeoJSON report into PostGIS after a successful Python analysis. Spatial features can be queried through `PostgresAnalysisRunRepository.CountFeaturesIntersectingAsync`; SQLite remains the default provider and does not store spatial feature geometries.

### GitHub Actions

`.github/workflows/ci.yml` runs on pushes and pull requests to master, and supports manual dispatch. It:
- Installs the Python package and runs pytest on Python 3.11 and 3.12.
- Restores and builds the .NET 8 solution.
- Starts a PostGIS service container and runs the .NET tests, including a spatial integration test.

### Local setup (Windows PowerShell)

GridSight's CI currently targets Python 3.11 and 3.12. Python 3.12 is the recommended Windows setup; newer Python releases may not yet have compatible binary wheels for all geospatial dependencies.

If Python 3.12 is not installed, install it with WinGet:

```powershell
winget install --id Python.Python.3.12 -e
```

Close and reopen PowerShell, then create the repository-local environment and install the package:

```powershell
git pull
py -3.12 -m venv .venv
.\.venv\Scripts\Activate.ps1
python -m pip install --upgrade pip
python -m pip install -e ".[dev,orchestration]"
python -c "import gridsight_pipeline; print('GridSight pipeline ready')"
```

Keep `.venv` in the repository root. GridSight.Desktop automatically prefers `.venv\\Scripts\\python.exe` when it exists.

Open **`GridSight.slnx`** in Visual Studio and restore NuGet packages. GridSight.Desktop is configured as the default startup project, so pressing F5 launches the desktop application. 

### Run Python workflows directly

GeoJSON:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --vegetation sample-data/vegetation.geojson --output output --buffer-meters 25
```

Generate the small five-return LAS smoke-test sample:

```powershell
python scripts/create_sample_point_cloud.py
```

Generate the dense synthetic corridor scene for the desktop 3D viewer and pipeline:

```powershell
python scripts/create_corridor_point_cloud.py
```

This creates `sample-data/corridor_lidar_sample.las` with 100,000 deterministic synthetic returns: 80,000 class-2 ground points, 18,000 class-3/4/5 vegetation points clustered along four corridor sections, and 2,000 vegetation points outside the default 25 m buffer. The terrain has gentle elevation variation, and vegetation returns are generated above nearby ground elevations so the ground-reference and height-summary workflow can be explored. The generated LAS is local test data and is not committed to the repository.

The point counts and random seed can be changed:

```powershell
python scripts/create_corridor_point_cloud.py --ground-points 80000 --vegetation-points 18000 --outside-points 2000 --seed 42
```

Run the dense dataset through GridSight:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/corridor_lidar_sample.las --output output --buffer-meters 25
```

LiDAR:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/vegetation_sample.las --output output --buffer-meters 25
```

### Tests

```powershell
python -m pytest
dotnet test GridSight.slnx
```

Prefect-specific tests are skipped when Prefect is not installed. PDAL/Open3D integration tests are skipped when their respective optional libraries are unavailable. To install the Python test and Prefect dependencies:

```powershell
python -m pip install -e ".[dev,orchestration,open3d]"
```

PDAL integration tests run in an environment where the PDAL native library and Python bindings are installed.

To run the PostGIS integration test locally, start Docker Compose and set `GRIDSIGHT_POSTGRES_CONNECTION_STRING` before running `dotnet test`. Without that variable the integration test exits without attempting a database connection; CI always supplies it.


## Milestone 22: Durable job persistence and crash recovery

Analysis jobs are now stored in the configured database rather than only in memory. SQLite and PostgreSQL both persist the complete job configuration, identifiers, timestamps, lifecycle state, progress checkpoints and errors. On startup, queued jobs are restored automatically; jobs that were running when the application stopped are marked failed/interrupted in both the job queue and analysis history. Interrupted work is not silently re-executed: the user chooses Retry, which creates a new job and a dedicated retry output directory to protect partial outputs from the earlier attempt. The desktop app enforces one active instance per Windows session. This is durable local job management, not a distributed worker system or a resumable Python process.

## Milestone 23: REST API and external integrations

GridSight.Api is a separate .NET 8 ASP.NET Core host that exposes the existing job scheduler, Python pipeline, analysis history and PostgreSQL/PostGIS features over an authenticated HTTP API. It supports analysis submission, job listing/status/cancellation/retry, run history, registered artifact downloads, GeoJSON feature retrieval and geometry-intersection queries. The API does not duplicate geospatial algorithms or accept caller-controlled output directories or Python executable paths.

Every `/api/v1` endpoint requires an `X-GridSight-Api-Key` header. The API refuses to start unless `GRIDSIGHT_API_KEY` is configured with at least 32 characters. It binds to loopback port 5080 by default. Input files must already exist beneath `GRIDSIGHT_API_INPUT_ROOT` (the repository root by default); outputs are written beneath `data/api-output` unless `GRIDSIGHT_API_OUTPUT_ROOT` is configured. Large LAS/LAZ uploads are not part of this milestone.

The desktop app and API acquire a renewable database-backed worker lease. Only one process can recover or execute the persisted job queue at a time, preventing duplicate execution when both interfaces share a database. Close GridSight Desktop before starting the API, or stop the API before reopening the desktop application. See [REST API setup, authentication and endpoint examples](docs/REST-API.md).

Start the API from PowerShell after setting a secret:

```powershell
$bytes = New-Object byte[] 32
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$rng.GetBytes($bytes)
$env:GRIDSIGHT_API_KEY = [Convert]::ToBase64String($bytes)
$rng.Dispose()
dotnet run --project GridSight.Api
```

Spatial feature endpoints require PostgreSQL/PostGIS; job, history and artifact endpoints also work with SQLite. The API is a single-worker integration host, not a distributed task broker. All network/vegetation proximity outputs retain their educational-prototype limitations and must not be used for real electrical safety or vegetation-management decisions.

## Milestone 24: Automated geospatial data ingestion

GridSight.Api can now ingest corridor GeoJSON, vegetation GeoJSON and LAS/LAZ point-cloud surveys directly over HTTP. Uploads use raw request bodies streamed to disk in bounded chunks rather than multipart form buffering, allowing large point-cloud files without loading them into application memory.

Each uploaded source is stored beneath data/datasets by default and recorded in a persistent JSON catalogue. Metadata includes a stable dataset ID, dataset type, display name, original filename, version, upload timestamp, optional survey date, byte size and SHA-256 digest. GeoJSON feature counts and LAS/LAZ point counts are extracted during ingestion. Re-uploading a dataset with the same type and display name creates a new version instead of overwriting the earlier survey.

Ingestion validates GeoJSON FeatureCollection structure and LAS/LAZ signatures, supported versions, point formats, header/record lengths, point counts and compression/extension consistency. Upload limits are 128 MiB for GeoJSON and 20 GiB for LAS/LAZ. The existing Python pipeline remains responsible for full CRS, geometry and geospatial analysis validation.

New endpoints:
- POST /api/v1/datasets/{datasetType} – streamed upload. Required header: X-GridSight-File-Name; optional headers: X-GridSight-Dataset-Name and X-GridSight-Survey-Date (YYYY-MM-DD).
- GET /api/v1/datasets and GET /api/v1/datasets/{datasetId} – list and inspect registered datasets.
- GET /api/v1/datasets/{datasetId}/content – download the original source with HTTP range support.

Analysis submissions can use corridorDatasetId, vegetationDatasetId, pointCloudDatasetId and baselinePointCloudDatasetId instead of filesystem paths. Survey dates are inherited from registered point-cloud metadata when repeat-survey dates are not supplied explicitly. Existing input-path submissions remain supported. See docs/REST-API.md for PowerShell upload and analysis examples.

The dataset catalogue and uploaded source files are stored separately from the SQLite/PostgreSQL job and run database. Back up both storage locations. Dataset uploads are raw request-body uploads; any reverse proxy in front of the API must allow the intended request size and duration.

## Milestone 25: Geospatial dataset intelligence

The dataset catalogue now extracts spatial coverage metadata during ingestion.

For GeoJSON, GridSight walks coordinate arrays across all feature geometries and calculates the collection's X/Y bounds and optional Z range. GeoJSON without a legacy CRS declaration is identified as OGC:CRS84 longitude/latitude (RFC 7946); a legacy CRS declaration is preserved rather than silently transformed.

For LAS/LAZ, GridSight reads the header's coordinate bounds and inspects projection VLRs. It recognises WKT CRS records and GeoTIFF key directories, resolving EPSG geographic/projected codes when present. Missing CRS declarations remain explicitly unknown. Horizontal coordinates retain their source units, and vertical units are not guessed from Z values.

Existing catalogue entries created before this milestone are backfilled from their stored source files when the API starts. Missing or invalid source files do not prevent the rest of the catalogue from loading; those entries remain without a spatial extent until the source is restored.

Dataset API responses expose this spatial metadata. New endpoints provide:
- Filtered dataset browsing by type and name.
- A bounding-polygon preview with its CRS and units.
- Version history for datasets sharing a type and display name.
- Bounding-extent overlap screening against other registered datasets.

Overlap screening compares extents only when CRS and horizontal units are known and match. It reports intersection area and percentage of the smaller extent. It does not reproject datasets or establish that their actual features intersect. The preview is a footprint, not a complete visualisation of a point cloud or every GeoJSON feature. These metadata checks do not replace the Python pipeline's full geospatial validation.

See [REST API documentation](docs/REST-API.md) for endpoint examples and limitations.

## Milestone 26: Desktop dataset browser

The WPF workspace now includes a dataset browser connected to the authenticated REST API. It lists and filters registered Corridor, Vegetation and PointCloud datasets; displays file integrity, survey version, point/feature counts and spatial metadata; and shows native-coordinate coverage extents. Extents from other registered datasets are overlaid only when their CRS and horizontal units match. Projected LAS extents are not treated as longitude/latitude or silently reprojected.

The browser provides survey version history and coverage overlap results. Users can assign a corridor and either a vegetation or point-cloud dataset, configure the buffer distance and submit an analysis using dataset IDs. The API resolves the stored source files and queues the existing Python pipeline; no extra desktop-side processing implementation is introduced.

The API must own the shared worker lease for API-backed submission. Start GridSight.Api first, then open GridSight.Desktop. The desktop detects the API-owned worker and remains available for browsing and submission without starting a competing worker. The API address and key are configurable in the browser; the key may be prefilled from GRIDSIGHT_API_KEY and is not written to repository configuration. See [Desktop dataset browser setup](docs/DESKTOP-DATASET-BROWSER.md).

## Milestone 27: Desktop geospatial map layers

The dataset browser now has a GeoJSON feature-map tab alongside native-coordinate coverage extents. Corridor and vegetation GeoJSON datasets in OGC:CRS84 can be downloaded through the authenticated API and overlaid as separate, toggleable map layers. Users can pan/zoom, fit layers, clear the map and click individual point, line or polygon features to inspect their attributes. Each layer is capped at 20,000 displayable features to bound desktop rendering cost; source files remain unchanged. After a successful API LiDAR analysis, refreshing the job retrieves nearby_lidar_vegetation.geojson and adds the matched vegetation observations as a classified point layer (ASPRS class 3 green, 4 amber, 5 red).

CRS handling is explicit: projected LAS/LAZ and legacy/unknown CRS GeoJSON are not fed into the WGS84 renderer. Point-cloud datasets retain their native-coordinate coverage extents and header elevation metadata. The classified 2D LiDAR layer represents vegetation observations matched by the analysis, not every raw point in the uploaded cloud. Direct sampling of registered LAS/LAZ datasets into the native 3D viewer and repeat-survey comparison are added in Milestone 28. See [Desktop geospatial map layers](docs/DESKTOP-GEOSPATIAL-MAP-LAYERS.md).

## Milestone 28: Raw point-cloud preview and repeat-survey comparison

The authenticated dataset API can generate a compact binary PLY preview directly from a registered LAS/LAZ dataset. It reads the source in chunks, uses deterministic stride sampling, preserves projected X/Y/Z coordinates and LAS classifications, and assigns the same ground/vegetation class colours as the native 3D viewer. The preview endpoint accepts a bounded sample size (1,000–250,000 points), caches generated previews by dataset and sample limit, and never modifies the uploaded survey. The WPF dataset browser can request a 100,000-point preview and open it in the existing native 3D viewer.

The browser can also compare the selected current survey with the immediately preceding dated version sharing the same dataset name. A corridor dataset must be assigned. Both surveys must have matching declared horizontal CRS and units, and their survey dates must be valid and ordered. LAS headers do not reliably provide vertical units or vertical datum, so the browser requires an explicit user confirmation when these are not declared; the API enforces that acknowledgement too. If vertical units are declared and differ, comparison is rejected.

The comparison reuses the existing Python ground-normalised grid-cell change-detection workflow. It creates a vegetation change GeoJSON, growth CSV/summary and a source-coordinate 3D change model. The dataset browser adds the change GeoJSON as a classified interactive map layer (new cyan, removed grey, growth red, reduction green, stable amber), and the current survey preview displays the same change cells as an inspectable 3D overlay. Cells represent spatial aggregates, not individually tracked trees; observed new/removed labels do not prove planting or physical removal. Ground coverage, classification quality, registration, horizontal/vertical datum consistency and survey acquisition conditions still need independent validation. This is an educational workflow, not an engineering or vegetation-management decision tool.

See [Point-cloud preview and repeat-survey comparison](docs/POINT-CLOUD-PREVIEW-AND-SURVEY-COMPARISON.md) and [REST API documentation](docs/REST-API.md).

## Project layout

```text
GridSight/
├── GridSight.Desktop/       # WPF desktop GIS application, Views/ and Controls/
├── GridSight.Api/           # ASP.NET Core REST API
├── GridSight.Cli/           # .NET command-line entry point
├── GridSight.Core/          # Reusable .NET services and persistence
├── GridSight.Tests/         # xUnit and PostGIS integration tests
├── GridSight.slnx           # Primary Visual Studio solution (Desktop starts by default)
├── src/gridsight_pipeline/  # Python geospatial engine
├── tests/                   # Python tests
├── config/                  # Shared application configuration
├── sample-data/             # Synthetic GeoJSON and LAS examples
├── scripts/                 # Sample-data generation tools
├── docs/                    # Architecture and technical notes
├── .github/workflows/       # CI automation
├── docker-compose.yml       # Local PostGIS service
└── pyproject.toml           # Python package and dependencies
```

- `data/` and `output/` are created locally and ignored by Git; `output/` keeps a `.gitkeep` placeholder.
- Generated `output-lidar/` and `output-prefect/` reports are not source files and are no longer committed.

## Milestone 17: Synthetic electrical network assets and 3D proximity

The optional `--network-model` workflow generates an illustrative overhead network along the corridor using synthetic support structures and three conductor phases per span. Support elevations are sampled from nearby LAS class-2 ground returns; conductor spans use configurable support height, lateral phase offsets and a parabolic sag profile. The generated `network_model.json` stores 3D coordinates in the source point-cloud CRS for alignment with the native desktop viewer, while `network_assets.geojson` provides GIS features in EPSG:4326 for PostGIS and map inspection.

The workflow compares each matched vegetation return with sampled 3D conductor coordinates and writes `network_clearance_observations.geojson` and `network_clearance_summary.csv`. This is a nearest-sampled-point proximity estimate, not an exact engineering clearance calculation. Pole dimensions, conductor geometry, sag, phase layout and all distance bands are synthetic; outputs must never be used for real electrical safety or vegetation-management decisions.

Run it after a LiDAR analysis:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/corridor_lidar_sample.las --output output --buffer-meters 25 --desktop-preview --network-model
```

Adjust the illustrative network geometry when exploring the model:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/corridor_lidar_sample.las --output output --network-model --pole-spacing-metres 150 --conductor-height-metres 18 --conductor-sag-metres 3 --conductor-lateral-offset-metres 3
```

The option requires `--point-cloud` and a successful LiDAR analysis output containing `z_coordinate` vegetation attributes. The source LAS must include ground returns using the configured ground class (class 2 by default); its Z values are assumed to be metres. Conductor proximity is calculated in the corridor's projected metric CRS using a sampled 3D KD-tree; the summary records the method and descriptive bands. The desktop LiDAR workflow enables this model automatically and loads its structures and three coloured conductor phases over the point cloud.

## Milestone 20: Repeat-survey vegetation growth and change detection

The repeat-survey workflow compares baseline and current LAS/LAZ surveys of the same corridor. Both surveys are transformed to the corridor's local projected CRS, vegetation heights are estimated against each survey's own nearby class-2 ground returns, and median height and return counts are aggregated into fixed metric grid cells. A cell is compared only when both surveys contain ground returns in that cell. This is a basic coverage guard, not full survey-quality validation.

Comparable cells are classified as new, removed, growth, reduction or stable. Annualised height change is calculated from the supplied ISO survey dates. Height values and rates retain source LAS Z units. Outputs are vegetation_changes.geojson, vegetation_growth.csv, vegetation_change_summary.json and vegetation_change_model.json. Grid cells are spatial aggregates, not tracked individual trees.

Generate a controlled repeat survey from the synthetic baseline:

```powershell
python scripts/create_repeat_survey.py --baseline sample-data/corridor_lidar_sample.las --output sample-data/corridor_lidar_repeat.las
```

Run the comparison:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/corridor_lidar_repeat.las --baseline-point-cloud sample-data/corridor_lidar_sample.las --baseline-survey-date 2025-01-01 --survey-date 2026-01-01 --output output --buffer-meters 25 --change-cell-size-metres 2 --change-height-threshold-source-units 0.5
```

Survey dates must be valid ISO dates and the current survey must be later than the baseline. Both point clouds need CRS metadata and compatible horizontal coordinates and vertical datum/units. Horizontal coordinates are transformed; vertical datums and units are not inferred or converted. New/removed labels describe observed cell occupancy where both surveys have ground coverage, not confirmed biological planting or removal. Educational output only; never use it for engineering, vegetation-management or electrical-safety decisions.

## Roadmap

1. Python GeoJSON pipeline, validation, logging and tests.
2. LAS/LAZ point-cloud ingestion and classification.
3. .NET 8 CLI, reusable class library and configuration.
4. SQLite persistence and analysis history.
5. PostgreSQL/PostGIS, spatial feature storage, GitHub Actions and Docker development database.
6. Per-corridor LiDAR metrics, classification breakdowns, Z-coordinate statistics and density reporting.
7. Ground-reference height estimates with missing-reference reporting.
8. Centre-line proximity analysis and distance bands.
9. Static corridor maps and self-contained HTML reports.
10. Expanded validation, reliability and performance improvements.
11. Optional Prefect task and flow orchestration for repeatable local analysis workflows.
12. Optional PDAL point-cloud statistics and Open3D visual inspection/export.
13. WPF desktop GIS workspace with dashboard, analysis controls, run history and interactive vector map viewer.
14. Native WPF 3D point-cloud viewer with classification-coloured PLY previews.
15. Synthetic electrical network assets and illustrative 3D vegetation-to-conductor proximity analysis.
16. Repeat-survey vegetation change detection and growth summaries.
17. Persistent job management with startup recovery, interrupted-run reconciliation and isolated retries.
18. ASP.NET Core REST API for authenticated job submission, status, cancellation, retry, run history, artifact downloads and PostGIS feature queries.
19. Streamed GeoJSON/LAS/LAZ ingestion, file integrity checks, persistent dataset catalogue, survey versioning and reusable dataset IDs.
20. Dataset spatial intelligence: coverage extents, CRS metadata, extent previews, version history and overlap screening.
21. WPF dataset browser with API-backed survey inspection, coverage overlays and dataset-ID analysis submission.
22. Interactive GeoJSON feature layers with feature inspection, layer toggles and explicit CRS handling.\n23. Registered LAS/LAZ point-cloud preview and repeat-survey change comparison.

## Milestone 13: Windows desktop GIS workspace

GridSight.Desktop is a native WPF desktop application targeting .NET 8 for Windows. It provides a GIS-style workspace with an overview dashboard, vector/LiDAR analysis configuration, processing console, analysis history and access to generated outputs.

The desktop app is a presentation and orchestration layer. It reuses GridSight.Core for configuration, Python process execution and persistence, and invokes the existing Python package for all geospatial processing. It does not duplicate the analysis algorithms. The configured SQLite or PostgreSQL provider is used for run history; when PostgreSQL is selected, generated GeoJSON features are imported into PostGIS through the existing spatial repository interface.

### Launch the desktop application

Open `GridSight.slnx` in Visual Studio and restore NuGet packages. **GridSight.Desktop is the default startup project**, so press F5 to launch the main application.  Alternatively, from the repository root:

```powershell
dotnet run --project GridSight.Desktop
```

The application locates `config/gridsight.json` from the repository root. If a repository-local `.venv` exists, its `Scripts/python.exe` is preferred automatically; otherwise the configured Python executable is used. The app reads the same database provider and PostgreSQL connection-string environment variable as the CLI.

The desktop workspace includes:
- Overview cards for run count, latest status and active database provider.
- A preview of the generated `corridor_map.png`, with quick access to the HTML report and output directory.
- A new-analysis screen for corridor GeoJSON plus either vegetation GeoJSON or a LAS/LAZ point cloud.
- Configurable buffer distance and output directory.
- A processing console, run cancellation and persisted run status/output.
- Analysis history backed by the configured SQLite or PostgreSQL repository.
- A native interactive map workspace with independently toggleable corridor and observation layers, mouse-wheel zoom, drag-to-pan, fit-to-data, and click-to-inspect GeoJSON attributes.\n- A native 3D LiDAR workspace that loads the sampled PLY preview, colours LAS classifications, and supports orbit, pan and zoom without requiring Open3D or an external map service.

The Python reporting step also exports `corridor_preview.geojson` in EPSG:4326. This gives the desktop viewer a consistent WGS84 corridor layer even when the original corridor dataset uses a different CRS. The native viewer renders local vector data without requiring a third-party map service or internet connection. The safety disclaimer remains visible in the application: all results are illustrative and must not be used for real-world electrical safety or vegetation-clearance decisions.


## Milestone 18: Interactive 3D asset inspection

The native WPF 3D viewer loads support structures, conductor phases and individual vegetation observations alongside the sampled LAS/LAZ point cloud. Click a support, conductor span or vegetation observation to highlight it and inspect its attributes. The asset register can be searched by asset identifier, asset type, corridor and attribute values; selecting a register entry also highlights the corresponding 3D feature. Selected asset details can be exported as JSON.

Independent layer controls show or hide ground returns, vegetation, support structures and conductor phases. Vegetation observations are coloured by illustrative nearest sampled-conductor distance bands (under 5 m, 5–10 m and 10 m or more). These bands are visual aids only and are not regulatory thresholds or electrical safety limits. All network geometry, elevations and proximity values remain synthetic educational data.


## Milestone 19: Ground terrain modelling and corridor elevation profiles

The LiDAR workflow can build an illustrative digital terrain model (DTM) from LAS/LAZ ground-class returns. Ground points are transformed into the corridor's local projected CRS, duplicate samples are removed, and a regular grid is interpolated with inverse-distance weighting. The GeoTIFF records its CRS, grid transform, NoData value and interpolation settings. Cells without a ground return inside the configured maximum interpolation distance remain NoData rather than being extrapolated across unsupported areas.

The workflow also samples terrain elevation along each corridor centreline at a configurable chainage interval. elevation_profile.csv records chainage, projected coordinates, estimated terrain elevation, nearest ground-sample distance and (when a synthetic network asset export is present) nearby support and conductor elevations. terrain_summary.json and terrain_summary.csv record grid dimensions, valid/NoData cell counts and elevation statistics; the CSV is embedded in the HTML report. terrain_model.json contains a compact source-CRS grid for the native 3D viewer.

The desktop LiDAR workflow enables terrain modelling automatically. The 3D point-cloud workspace displays a toggleable terrain wireframe and a 2D elevation profile for the first corridor route. The full-resolution, georeferenced terrain product is terrain_dtm.tif; the compact JSON mesh is only a visualisation aid.

Run terrain modelling directly from PowerShell:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/corridor_lidar_sample.las --output output --buffer-meters 25 --terrain-model
```

Adjust grid resolution, interpolation distance and profile sampling interval:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/corridor_lidar_sample.las --output output --terrain-model --terrain-resolution-metres 2 --terrain-max-distance-metres 15 --profile-interval-metres 10
```

Raster resolution and horizontal interpolation distances are expressed in metres in the projected analysis CRS. Elevation values preserve the LAS/LAZ source Z units; the pipeline does not infer or convert vertical datums or units. IDW is a practical interpolation for this educational sample, not a substitute for a classified and quality-controlled survey DTM. Terrain, support and conductor profile values are illustrative and must not be used for real-world engineering, asset clearance or electrical safety decisions.


## Milestone 21: Background job scheduling foundation

GridSight.Core includes a bounded in-process job scheduler with configurable concurrency, a bounded waiting queue, queued/running/succeeded/failed/cancelled states, progress-stage notifications, cancellation, retry-as-new-job, and output-directory reservations. The desktop analysis workspace uses the scheduler, displays the job queue, supports cancellation, and streams Python output with estimated processing stages. See [Background job scheduling](docs/BACKGROUND-JOBS.md) for the scheduler execution contract and current durability boundary.

The queue persists job options, timestamps, status, progress checkpoints and errors in the configured SQLite or PostgreSQL database. At startup, queued jobs are restored automatically; jobs left running are marked interrupted in both job and analysis history and can be retried manually. Retries use a new output directory so partial results from the interrupted attempt are preserved. The desktop application enforces a single active instance on the local Windows session. See [Background job scheduling](docs/BACKGROUND-JOBS.md) for recovery behaviour and its single-worker boundary.


## Milestone 29: Span-level vegetation assessment and work planning

The synthetic network workflow now evaluates matched vegetation observations against candidate 3D conductor segments. It uses a midpoint spatial index to select nearby segments, then projects each observation onto those segments to calculate 3D point-to-segment distance, horizontal separation and vertical separation. Each observation is associated with a conductor asset, phase and span.

The workflow generates `span_clearance_observations.csv`, `span_risk_summary.csv`, `vegetation_work_plan.csv`, `vegetation_work_plan.geojson` and `vegetation_work_plan.json`. The span register retains spans with no matched observations and records priority categories with explicit reasons. The native 3D model is enriched with span/phase assignment and work-plan information, and the desktop run history registers the new files. The span summary, detailed observation CSV and work-plan CSV are included in the HTML report. The native desktop map loads the work-plan GeoJSON as a separate toggleable layer, and the desktop run history registers the new files.

Priority bands default to `Priority review` under 5 m, `Planned review` from 5 m to under 10 m, and `Monitor` at 10 m or more; both thresholds can be changed with `--priority-review-distance-metres` and `--planned-review-distance-metres`. These are configurable prototype screening bands, not statutory limits, operational instructions or electrical safety thresholds. Candidate-segment pruning also means the result is not a certified global minimum-distance calculation. Repeat-survey growth evidence remains a separate layer and is not yet fused into this work register.

See [Vegetation work planning](docs/VEGETATION-WORK-PLANNING.md) for output definitions, assumptions and limitations. GridSight remains an educational prototype and must not be used for real electrical safety, statutory clearance or field-work decisions.


## Milestone 30: Survey data quality and confidence assessment

LiDAR analysis now generates a transparent survey completeness score and supporting evidence. The weighted 0–100 index evaluates parseable horizontal CRS metadata (15 points), valid and transformable coordinates (20), non-zero LAS classification completeness (15), matched vegetation observations with ground references (25), ground-return distribution across a regular corridor-buffer grid (15), and explicit vertical-reference confirmation (10). The bands are Higher data completeness (80–100), Moderate data completeness (60–79.9) and Lower data completeness (below 60). These describe data completeness only; they are not statistical confidence intervals and do not predict engineering clearance accuracy.

Outputs include `survey_quality_summary.json`, `survey_quality_overview.csv`, `survey_quality_components.csv` and `survey_quality_by_corridor.csv`. Quality scores, bands and warnings are attached to the span work-plan CSVs, work-plan GeoJSON and network model, and the quality tables are included in the HTML report. The desktop analysis screen includes an explicit vertical-reference confirmation checkbox; the CLI option is `--confirm-vertical-reference`. For repeat-survey comparisons this confirmation is required before processing, and the quality report compares ground-return elevations in shared fixed grid cells only when compatibility is confirmed.

See [Survey data quality](docs/SURVEY-DATA-QUALITY.md) for the scoring model, repeat-survey checks and limitations. The score is a heuristic completeness index, not a calibrated statistical model. User confirmation is an assertion, not automatic validation of source units or datum. GridSight remains an educational prototype and must not be used for real-world electrical safety, statutory clearance or field-work decisions.


## Milestone 31: Environmental conductor scenarios and scenario comparison

The synthetic network workflow generates four environmental sensitivity scenarios: reference conditions, high temperature, high wind and combined hot/windy conditions. Temperature changes illustrative conductor sag, wind speed/direction applies configurable lateral displacement, and the combined scenario applies an explicit tension multiplier. Each scenario has its own 3D network model, and the native desktop viewer provides an Environment Scenario selector to switch between conductor geometries while retaining the same point cloud and terrain context.

Scenario proximity is recalculated using point-to-segment distances against sampled conductor polylines. Outputs include conductor_scenarios.json, scenario_clearance_observations.csv, scenario_clearance_observations.geojson, scenario_comparison.csv, scenario_work_plan.csv and per-scenario viewer models under scenario_models/. Top-level scenario model copies are also registered for REST API artifact downloads. The comparison reports per-corridor counts within configurable review/monitor bands and change relative to reference conditions. See docs/ENVIRONMENTAL-SCENARIOS.md for parameters and limitations.

The scenario coefficients are illustrative sensitivity settings, not physical conductor constants. This is not a catenary, thermal-rating, wind-loading or certified clearance solver. Vertical units and datum are not inferred. All outputs remain educational prototype data and must not be used for real-world electrical safety, statutory clearance or operational work decisions.


## Milestone 33: PostGIS-backed network-wide spatial intelligence

For PostgreSQL deployments, the network asset register now persists directly in PostGIS rather than the JSON catalogue. Network assets and survey associations have relational constraints, parent and support references, JSONB properties, SRID 4326 geometry columns and GiST spatial indexes. Existing JSON catalogues are imported on startup without deleting the original backup. SQLite remains available with the JSON catalogue for local/offline development. The authenticated `GET /api/v1/network/map` endpoint returns network-wide asset geometries as GeoJSON and supports network/type filtering and WGS84 bounding-box queries. `POST /api/v1/network/spatial/nearest` uses PostGIS geography distance to locate nearby mapped assets from a WGS84 point. The desktop Network assets workspace can open the map layer in the interactive GIS viewer for map-based asset inspection. See [Network asset management](docs/NETWORK-ASSET-MANAGEMENT.md). This is a spatial asset register and map-query foundation, not a complete electrical topology or certified engineering system.

## Milestone 32: Utility network asset management

GridSight now has a persistent utility network asset register with a Network → Route → Circuit hierarchy and Span / Support assets beneath circuits. The API validates parent relationships, optional GeoJSON geometry, span support endpoints and deletion constraints. Registered survey datasets can be associated with network assets while preserving dataset identity, survey date, version and provenance. The new desktop Network assets workspace provides searchable asset management, create/update/delete operations and linked-survey management. See [Network asset management](docs/NETWORK-ASSET-MANAGEMENT.md). This is a lightweight register, not a full electrical topology or engineering solver.
