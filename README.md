# GridSight

GridSight is a learning project exploring geospatial data processing for electricity-network corridors, with Python pipelines, C#/.NET tooling, spatial databases, testing and DevOps.

> **Safety:** This is an educational prototype using synthetic data. Its results are not engineering assessments and must never be used for real-world electrical safety or vegetation-clearance decisions.

## Milestone 1: Python geospatial pipeline

The Python pipeline reads a corridor dataset and vegetation observations, validates the input data, projects both datasets into a local metric CRS, creates a configurable illustrative buffer, identifies observations intersecting that buffer, and exports GeoJSON and CSV reports.

### Input expectations

- Corridor data: GeoJSON with `LineString` or `MultiLineString` features.
- Vegetation data: GeoJSON with `Point` or `MultiPoint` features.
- Both files must contain a defined coordinate reference system.
- Vegetation data may use a different CRS; it is reprojected before analysis.
- Missing, empty, invalid, and unsupported geometries are excluded and counted in the summary report.

### Requirements

- Python 3.11+
- Dependencies in `pyproject.toml`

### Setup (Windows PowerShell)

```powershell
python -m venv .venv
.venv\Scripts\Activate.ps1
python -m pip install -e ".[dev]"
```

### Run

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --vegetation sample-data/vegetation.geojson --output output --buffer-meters 25
```

Optional logging detail:

```powershell
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --vegetation sample-data/vegetation.geojson --output output --buffer-meters 25 --log-level DEBUG
```

### Outputs

- `output/nearby_vegetation.geojson` — matching observations, exported in EPSG:4326. An empty FeatureCollection is produced when there are no matches.
- `output/summary.csv` — feature counts, data-quality counts, buffer distance, and coordinate reference systems.

### Test

```powershell
python -m pytest
```

## Layout

- `src/gridsight_pipeline/`: Python package and CLI
- `tests/`: automated tests
- `sample-data/`: synthetic GeoJSON inputs
- `docs/`: design notes

## Roadmap

1. Python GeoJSON pipeline, validation, logging and tests.
2. LAS/LAZ point-cloud ingestion and classification.
3. .NET 8+ CLI and reusable class library.
4. SQLite, then PostgreSQL/PostGIS.
5. GitHub Actions, Docker and workflow orchestration.

All sample features are synthetic and do not represent real infrastructure.
