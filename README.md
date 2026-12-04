# GridSight

GridSight is a learning project exploring geospatial data processing for electricity-network corridors, with Python pipelines, C#/.NET tooling, spatial databases, automated testing and DevOps.

> **Safety:** This is an educational prototype using synthetic data. Its results are not engineering assessments and must never be used for real-world electrical safety or vegetation-clearance decisions.

## Milestones 1–2: Python geospatial pipeline

The vector pipeline reads corridor and vegetation GeoJSON, validates features and coordinate reference systems, projects the data into a local metric CRS, creates an illustrative buffer, identifies nearby observations, measures distance to the corridor centre-line, assigns descriptive 0–5 m, 5–10 m, 10–25 m and 25+ m descriptive distance bands, and exports GeoJSON and CSV reports.

GridSight also reads LAS and LAZ point clouds using laspy. It requires a CRS in the LAS/LAZ header, reads points in configurable chunks, selects ASPRS vegetation classes 3, 4 and 5 by default, transforms selected points into the corridor's projected CRS, and exports nearby points as EPSG:4326 GeoJSON. The reports include overall classification and source Z-coordinate statistics plus a per-corridor CSV with matched point counts, class counts, point density per hectare and height-above-ground summaries, centre-line proximity statistics and distance-band counts. Class 2 points are used as ground references by default. Each matched vegetation point is associated with the nearest classified ground return within a configurable search distance (10 metres by default); its height estimate is the vegetation Z minus the ground Z, expressed in the source Z-coordinate units. Points without a nearby ground reference remain unmeasured. This nearest-return estimate is not a terrain model and is not suitable for engineering clearance decisions.

## Spatial reporting

The vector workflow also exports `corridor_summary.csv` with per-corridor observation counts and distance statistics. The command-line workflow generates `corridor_map.png` and a self-contained `report.html` with an embedded map and CSV tables. The static map uses a local projected CRS and does not depend on online map tiles. Proximity bands are descriptive only and are not safety thresholds.

## Milestone 11: Prefect workflow orchestration

Prefect is an optional orchestration layer around the existing Python pipeline; it does not replace or duplicate the geospatial analysis functions. The flow runs the selected vector or LiDAR analysis as a task, then generates the map and HTML report as a dependent task. The flow returns the paths to the generated artefacts and the number of matched observations.

Install the optional dependency:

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

The flow runs locally when invoked from the CLI. A Prefect server, worker, Docker service or hosted account is not required for these direct runs. The original CLI behaviour remains the default when `--orchestrated` is omitted. Prefect is kept out of the core dependency list so users who do not need orchestration do not install its additional packages.

## Milestone 3: .NET CLI and reusable library

The dotnet directory contains a .NET 8 solution. GridSight.Core validates job configuration and provides a reusable process runner; GridSight.Cli loads JSON configuration and runs the Python pipeline; GridSight.Tests contains xUnit tests. Python remains responsible for geospatial operations while .NET owns job configuration and process lifecycle.

## Milestone 4: SQLite persistence

The .NET library includes a SQLite-backed analysis-run repository using Microsoft.Data.Sqlite. Each execution is recorded with input metadata, timestamps, status, exit code, output streams and generated artifact details. Run completion and artifact registration are transactional. The CLI can display recent runs. The local database is created at dotnet/data/gridsight.db and is excluded from Git.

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

Set `databaseProvider` to `PostgreSQL` in `dotnet/config/gridsight.json`. The connection string is read from the environment variable named by `postgresSqlConnectionStringEnvironmentVariable`, which defaults to `GRIDSIGHT_POSTGRES_CONNECTION_STRING`.

PowerShell example:

```powershell
$env:GRIDSIGHT_POSTGRES_CONNECTION_STRING = "Host=localhost;Port=5432;Database=gridsight;Username=gridsight;Password=gridsight-local"
```

Then run the CLI as usual:

```powershell
dotnet run --project dotnet/src/GridSight.Cli -- --config dotnet/config/gridsight.json
```

To display recent runs:

```powershell
dotnet run --project dotnet/src/GridSight.Cli -- --config dotnet/config/gridsight.json --history --limit 25
```

The CLI imports each generated GeoJSON report into PostGIS after a successful Python analysis. Spatial features can be queried through `PostgresAnalysisRunRepository.CountFeaturesIntersectingAsync`; SQLite remains the default provider and does not store spatial feature geometries.

### GitHub Actions

`.github/workflows/ci.yml` runs on pushes and pull requests to master, and supports manual dispatch. It:
- Installs the Python package and runs pytest on Python 3.11 and 3.12.
- Restores and builds the .NET 8 solution.
- Starts a PostGIS service container and runs the .NET tests, including a spatial integration test.

### Local setup (Windows PowerShell)

```powershell
git pull
.venv\Scripts\Activate.ps1
python -m pip install -e ".[dev]"
```

Open `dotnet/GridSight.sln` in Visual Studio and restore NuGet packages.

### Run Python workflows directly

GeoJSON:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --vegetation sample-data/vegetation.geojson --output output --buffer-meters 25
```

Generate the synthetic LAS sample:

```powershell
python scripts/create_sample_point_cloud.py
```

LiDAR:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/vegetation_sample.las --output output --buffer-meters 25
```

### Tests

```powershell
python -m pytest
dotnet test dotnet/GridSight.sln
```

The Prefect-specific tests are skipped when the optional Prefect package is not installed. To include them, install both extras:

```powershell
python -m pip install -e ".[dev,orchestration]"
```

To run the PostGIS integration test locally, start Docker Compose and set `GRIDSIGHT_POSTGRES_CONNECTION_STRING` before running `dotnet test`. Without that variable the integration test exits without attempting a database connection; CI always supplies it.

## Project layout

- `src/gridsight_pipeline/`: Python vector, LiDAR, reporting and orchestration modules
- `dotnet/src/GridSight.Core/`: reusable .NET library, process runner and database repositories
- `dotnet/src/GridSight.Cli/`: .NET command-line application
- `dotnet/tests/GridSight.Tests/`: xUnit and PostGIS integration tests
- `dotnet/config/`: sample job configuration
- `dotnet/data/`: local SQLite database generated at runtime
- `.github/workflows/`: GitHub Actions CI
- `docker-compose.yml`: local PostGIS service
- `sample-data/`: synthetic GeoJSON and generated LAS sample
- `scripts/`: synthetic sample-data generator
- `docs/`: architecture notes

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
12. PDAL-based point-cloud processing and Open3D point-cloud inspection/visualisation.
