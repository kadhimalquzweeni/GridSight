# GridSight architecture

## Python geospatial processing

The Python package handles vector and LiDAR analysis. GeoJSON inputs are validated, transformed into a local metric CRS and spatially joined against illustrative corridor buffers. LAS/LAZ points are read in chunks, classified using ASPRS vegetation classes and transformed to the same projected CRS. Result GeoJSON files are exported in EPSG:4326. A shared spatial helper adds centre-line distances and descriptive 0–5 m, 5–10 m, 10–25 m and 25+ m distance bands to observations and enables per-corridor aggregation. LiDAR processing also creates an overall point-cloud summary and a per-corridor CSV containing matched point counts, classification counts, point density per hectare and source Z-coordinate statistics. Class 2 returns are collected as ground references. A cKDTree nearest-neighbour lookup estimates ground Z for each matched vegetation point within a configurable maximum distance, then calculates height above ground as vegetation Z minus reference ground Z, retaining the source Z-coordinate units. Missing references remain null and are counted. This is a local nearest-return estimate, not a terrain model; it is sensitive to source classification quality and point density.

The vector pipeline writes a per-corridor CSV with observation counts, corridor lengths and distance-band summaries.

## Reporting

The reporting module creates a PNG corridor overview and a self-contained HTML report with an embedded map and CSV summary tables. It uses a local projected CRS and does not depend on external map tiles.

## Prefect orchestration

Prefect is an optional dependency and orchestration layer. The `run_corridor_analysis` flow validates the selected input mode, runs the existing vector or LiDAR analysis in a task, then passes that task's output paths to a report-generation task. The tasks call the same functions used by the standard CLI; analysis logic is not duplicated. The flow returns a structured result containing workflow type, matched observation count and generated artefact paths.

The direct CLI invocation runs the flow locally and does not require a Prefect server, worker, deployment or hosted account. The standard non-Prefect CLI remains the default. Keeping Prefect in an optional package extra avoids adding orchestration dependencies to users who only need the geospatial pipeline.

## .NET orchestration

The .NET 8 solution contains a reusable core library, CLI and xUnit test project. The CLI loads JSON configuration, validates job options, starts the Python module with separately supplied process arguments, captures output streams and records run history. Python remains the geospatial engine; .NET owns orchestration and persistence.

## Persistence abstraction

IAnalysisRunRepository defines initialization, run creation, run completion and recent-history retrieval.

- SqliteAnalysisRunRepository persists run metadata and artifact references in a local SQLite database.
- PostgresAnalysisRunRepository implements the same contract using Npgsql and PostgreSQL.

The CLI selects the implementation using the JSON configuration's databaseProvider property. SQLite is the default. PostgreSQL credentials are read from an environment variable rather than stored in source-controlled configuration.

## PostgreSQL/PostGIS schema

PostgreSQL initialization enables the PostGIS extension and creates:

- analysis_runs: run metadata, status, timing, process exit code and captured output.
- analysis_artifacts: generated report names, relative paths, sizes and modification times.
- analysis_features: imported GeoJSON feature geometries, their source report name and JSONB properties.

The feature geometry column uses SRID 4326 and a GiST index. Feature import uses ST_GeomFromGeoJSON and ST_SetSRID. CountFeaturesIntersectingAsync demonstrates a parameterized ST_Intersects query. Each feature import runs in a transaction.

SQLite remains useful for lightweight local runs but stores metadata and artifact references only; spatial feature storage and querying are available through PostGIS.

## Docker development database

docker-compose.yml provisions a PostGIS 16 database with a named persistent volume and health check. The .env.example file documents local settings. The .env file is ignored by Git. The application can run locally in Visual Studio or PowerShell while using the containerized database.

## Continuous integration

GitHub Actions runs two independent jobs:

- Python: Python 3.11 and 3.12 install the package and run pytest.
- .NET: .NET 8 restore/build/test runs against a PostGIS service container, exercising the spatial integration path.

## Data flow

```text
Corridor + vegetation GeoJSON / LAS-LAZ
                  |
                  v
         Python geospatial pipeline
                  |
                  v
       GeoJSON + CSV analysis reports
                  |
                  v
           .NET CLI orchestration
                  |
           +------+------+
           |             |
           v             v
        SQLite       PostgreSQL
     run history    run history
     + artifacts    + artifacts
                     + PostGIS features
                     + GiST spatial index
```

## Constraints

- Sample data is synthetic.
- Buffer distances are illustrative, not electrical clearance rules.
- LAS/LAZ CRS metadata is required.
- Metric operations use a local projected CRS; output GeoJSON and stored geometries use EPSG:4326.
- Chunking reduces source point-cloud memory use, but matching points are retained until the output is written.
- LAS/LAZ Z values are summarized in the source coordinate units; without a ground model they must not be interpreted as vegetation height above ground.
- PostGIS stores the generated output features, not the original full-resolution LiDAR point cloud.
