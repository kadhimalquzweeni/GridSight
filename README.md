# GridSight

GridSight is a learning project exploring geospatial data processing for electricity-network corridors, with Python pipelines, C#/.NET tooling, spatial databases, testing and DevOps.

> **Safety:** This is an educational prototype using synthetic data. Its results are not engineering assessments and must never be used for real-world electrical safety or vegetation-clearance decisions.

## Milestone 1: Python GeoJSON pipeline

The vector pipeline reads corridor and vegetation GeoJSON, validates features and coordinate reference systems, projects the data into a local metric CRS, creates an illustrative buffer, identifies nearby observations, and exports GeoJSON and CSV reports.

## Milestone 2: LiDAR point-cloud processing

GridSight reads LAS and LAZ point clouds using laspy. It requires a CRS in the LAS/LAZ header, reads points in configurable chunks, selects ASPRS vegetation classes 3, 4 and 5 by default, transforms selected points into the corridor's projected CRS, and exports nearby points as EPSG:4326 GeoJSON with a CSV summary. LAZ compression is provided by lazrs.

## Milestone 3: .NET CLI and reusable library

The dotnet directory contains a .NET 8 solution. GridSight.Core validates job configuration and provides a reusable process runner; GridSight.Cli loads JSON configuration and runs the Python pipeline; GridSight.Tests contains xUnit tests. Python remains responsible for geospatial operations while .NET owns job configuration and process lifecycle.

## Milestone 4: SQLite persistence

The .NET library now includes a SQLite-backed analysis-run repository using Microsoft.Data.Sqlite.

- Each CLI execution is recorded with input type, source paths, buffer distance, timestamps, status and exit code.
- Standard output and error streams are retained with each run.
- Generated GeoJSON and CSV reports are registered as output artifacts, including relative paths, file sizes and modification times.
- Run completion and artifact registration are committed in a transaction.
- The CLI can display recent runs from the database.

The database is created automatically at dotnet/data/gridsight.db on first execution. It is local runtime data and should not be committed.

### Run the .NET CLI

Open dotnet/GridSight.sln in Visual Studio and restore NuGet packages. Ensure the Python environment has the GridSight dependencies installed.

From the repository root:

```powershell
dotnet run --project dotnet/src/GridSight.Cli -- --config dotnet/config/gridsight.json
```

Display recent runs:

```powershell
dotnet run --project dotnet/src/GridSight.Cli -- --config dotnet/config/gridsight.json --history
```

Show up to 25 recent runs:

```powershell
dotnet run --project dotnet/src/GridSight.Cli -- --config dotnet/config/gridsight.json --history --limit 25
```

The sample configuration runs the GeoJSON workflow. To run LiDAR, set vegetationPath to null and pointCloudPath to sample-data/vegetation_sample.las. Change pythonExecutable to the full path of the virtual-environment interpreter if needed. The database location can be changed with databasePath in the JSON configuration.

## Python setup (Windows PowerShell)

```powershell
git pull
.venv\Scripts\Activate.ps1
python -m pip install -e ".[dev]"
```

## Run the GeoJSON workflow directly

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --vegetation sample-data/vegetation.geojson --output output --buffer-meters 25
```

## Create a synthetic LAS point cloud

```powershell
python scripts/create_sample_point_cloud.py
```

This creates sample-data/vegetation_sample.las from synthetic points near the sample corridor. It contains no real survey data.

## Run the LiDAR workflow directly

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/vegetation_sample.las --output output --buffer-meters 25
```

Optional settings:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --point-cloud sample-data/vegetation_sample.las --output output --buffer-meters 25 --vegetation-classes 3 4 5 --chunk-size 50000 --log-level DEBUG
```

## Outputs

- output/nearby_vegetation.geojson — matching vector observations.
- output/summary.csv — vector data-quality and CRS summary.
- output/nearby_lidar_vegetation.geojson — matching classified LiDAR points.
- output/point_cloud_summary.csv — point totals, class counts, CRS and buffer summary.

All GeoJSON reports use EPSG:4326. All sample features are synthetic.

## Tests

Run Python tests with python -m pytest and .NET tests with:

```powershell
dotnet test dotnet/GridSight.sln
```

Tests are included but have not been run as part of this milestone.

## Project layout

- src/gridsight_pipeline/: Python package, vector pipeline, LiDAR processing and CLI
- dotnet/src/GridSight.Core/: reusable .NET library, process runner and SQLite repository
- dotnet/src/GridSight.Cli/: .NET command-line application
- dotnet/tests/GridSight.Tests/: xUnit tests
- dotnet/config/: sample job configuration
- dotnet/data/: local SQLite database generated at runtime
- tests/: Python automated tests
- sample-data/: synthetic GeoJSON inputs and generated LAS sample
- scripts/: synthetic sample-data generator
- docs/: architecture notes

## Roadmap

1. Python GeoJSON pipeline, validation, logging and tests.
2. LAS/LAZ point-cloud ingestion and classification.
3. .NET 8 CLI, reusable class library and configuration.
4. SQLite persistence and analysis history.
5. PostgreSQL/PostGIS, GitHub Actions, Docker and workflow orchestration.
