# GridSight architecture

## Python geospatial processing

The Python package handles vector and LiDAR analysis. GeoJSON inputs are validated, transformed into a local metric CRS and spatially joined against illustrative corridor buffers. LAS/LAZ points are read in chunks, classified using ASPRS vegetation classes and transformed to the same projected CRS. Result GeoJSON files are exported in EPSG:4326. A shared spatial helper adds centre-line distances and descriptive 0–5 m, 5–10 m, 10–25 m and 25+ m distance bands to observations and enables per-corridor aggregation. LiDAR processing also creates an overall point-cloud summary and a per-corridor CSV containing matched point counts, classification counts, point density per hectare and source Z-coordinate statistics. Class 2 returns are collected as ground references. A cKDTree nearest-neighbour lookup estimates ground Z for each matched vegetation point within a configurable maximum distance, then calculates height above ground as vegetation Z minus reference ground Z, retaining the source Z-coordinate units. Missing references remain null and are counted. This is a local nearest-return estimate, not a terrain model; it is sensitive to source classification quality and point density.

The vector pipeline writes a per-corridor CSV with observation counts, corridor lengths and distance-band summaries.

## Reporting

The reporting module creates a PNG corridor overview and a self-contained HTML report with an embedded map and CSV summary tables. It uses a local projected CRS and does not depend on external map tiles.

## Prefect orchestration

Prefect is an optional dependency and orchestration layer. The `run_corridor_analysis` flow runs the existing vector or LiDAR analysis in a task, then passes its output paths to a report-generation task. Optional PDAL statistics and Open3D preview/viewer operations can be invoked as additional tasks. The tasks call the same processing functions used by the standard CLI; analysis logic is not duplicated. The flow returns a structured result containing workflow type, matched observation count and generated artefact paths.

The direct CLI invocation runs the flow locally and does not require a Prefect server, worker, deployment or hosted account. The standard non-Prefect CLI remains the default. Keeping Prefect in an optional package extra avoids adding orchestration dependencies to users who only need the geospatial pipeline.

## PDAL point-cloud statistics

The optional PDAL integration builds a JSON pipeline containing a LAS reader and the `filters.stats` stage for X, Y, Z and Classification. It writes PDAL's metadata and point count to `pdal_summary.json`. This provides an independent point-cloud inspection path without changing the laspy-based corridor analysis.

The PDAL Python bindings depend on the native PDAL library. On Windows, the documented setup uses the conda-forge `pdal` and `python-pdal` packages in the same environment.

## Open3D visual inspection

The optional Open3D integration reads LAS/LAZ data through laspy in chunks, samples a deterministic maximum number of points, and constructs an Open3D point cloud coloured by ASPRS classification. It can apply voxel downsampling in source coordinate units and writes a PLY preview. Interactive display is opt-in so batch and headless workflows can still export the preview without opening a GUI. PLY is a visualisation artefact and does not replace the georeferenced GeoJSON analysis outputs.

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
- LAS/LAZ CRS metadata is required for the corridor analysis.
- Metric operations use a local projected CRS; output GeoJSON and stored geometries use EPSG:4326.
- Chunking reduces source point-cloud memory use, but matching points are retained until the output is written.
- LAS/LAZ Z values are summarized in the source coordinate units; without a ground model they must not be interpreted as vegetation height above ground.
- PDAL statistics are descriptive and do not certify source-data quality.
- Open3D PLY previews are sampled visualisation outputs and do not preserve the analytical CRS metadata.
- PostGIS stores the generated output features, not the original full-resolution LiDAR point cloud.


## Windows desktop GIS interface

GridSight.Desktop is a WPF .NET 8 Windows application and a presentation/orchestration client over GridSight.Core. The desktop layer loads the existing JSON configuration, resolves the repository's Python virtual environment when available, builds the same job options consumed by the CLI runner, and invokes the existing Python module. It does not implement geospatial algorithms itself.

The initial workspace contains an overview dashboard, analysis configuration for vector and LAS/LAZ inputs, a processing console, analysis history and generated-output shortcuts. Run records and artifacts are written through the configured SQLite or PostgreSQL repository. If PostgreSQL is selected, the same PostGIS feature-import path used by the CLI is invoked after a successful run. The overview displays the existing Python-generated static map preview; it does not yet provide interactive GIS layer editing or map feature selection.

The desktop application is added as a separate project in GridSight.sln. The existing CLI remains independently runnable. The WPF target is net8.0-windows and enables Windows targeting for solution restore/build from other environments where applicable.
