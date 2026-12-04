# GridSight

GridSight is a learning project exploring geospatial data processing for electricity-network corridors, with Python pipelines, C#/.NET tooling, spatial databases, testing and DevOps.

> **Safety:** This is an educational prototype using synthetic data. Its results are not engineering assessments and must never be used for real-world electrical safety or vegetation-clearance decisions.

## Milestone 1: Python GeoJSON pipeline

The vector pipeline reads corridor and vegetation GeoJSON, validates features and coordinate reference systems, projects the data into a local metric CRS, creates an illustrative buffer, identifies nearby observations, and exports GeoJSON and CSV reports.

## Milestone 2: LiDAR point-cloud processing

GridSight can also read LAS and LAZ point clouds using laspy. The point-cloud workflow:

- Requires a coordinate reference system in the LAS/LAZ header.
- Reads points in configurable chunks instead of loading the entire file into memory.
- Uses ASPRS classes 3, 4 and 5 (low, medium and high vegetation) by default.
- Transforms classified vegetation points into the corridor's local projected CRS.
- Identifies points intersecting the illustrative corridor buffer.
- Exports matching points to GeoJSON in EPSG:4326.
- Reports point totals, classification counts, invalid coordinates, CRS and matching counts in CSV.

LAZ compression support is provided by the lazrs backend included in the project dependencies.

## Setup (Windows PowerShell)

Pull the latest project changes, activate the virtual environment and install updated dependencies:

```powershell
git pull
.venv\Scripts\Activate.ps1
python -m pip install -e ".[dev]"
```

## Run the GeoJSON workflow

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --vegetation sample-data/vegetation.geojson --output output --buffer-meters 25
```

## Create a synthetic LAS point cloud

```powershell
python scripts/create_sample_point_cloud.py
```

This creates sample-data/vegetation_sample.las from synthetic points near the sample corridor. It contains no real survey data.

## Run the LiDAR workflow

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

All GeoJSON reports use EPSG:4326. All sample features are synthetic and do not represent real infrastructure.

## Tests

```powershell
python -m pytest
```

## Project layout

- src/gridsight_pipeline/: Python package, vector pipeline, LiDAR processing and CLI
- tests/: automated tests
- sample-data/: synthetic GeoJSON inputs and generated LAS sample
- scripts/: synthetic sample-data generator
- docs/: architecture notes

## Roadmap

1. Python GeoJSON pipeline, validation, logging and tests.
2. LAS/LAZ point-cloud ingestion and classification.
3. .NET 8+ CLI and reusable class library.
4. SQLite, then PostgreSQL/PostGIS.
5. GitHub Actions, Docker and workflow orchestration.
