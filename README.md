# GridSight

GridSight is a learning project that explores geospatial data processing for electricity-network corridors. It is being built to practise Python data pipelines, C#/.NET tooling, spatial databases, automated testing and DevOps.

> **Important:** GridSight is an educational prototype. Its proximity results are illustrative only and must not be used for real-world electrical safety, vegetation clearance, engineering or operational decisions.

## Current milestone: Python geospatial pipeline

The first milestone reads:
- a GeoJSON file containing overhead-line corridor geometries;
- a GeoJSON file containing sample vegetation observation points.

It projects the data into a suitable metric coordinate system, creates a configurable buffer around the corridor, identifies vegetation observations intersecting that buffer, and exports GeoJSON and CSV results.

## Requirements

- Python 3.11 or newer
- Dependencies installed from `pyproject.toml`

## Setup

```bash
python -m venv .venv
# Windows PowerShell
.venv\Scripts\Activate.ps1
python -m pip install -e ".[dev]"
```

## Run the sample

From the repository root:

```bash
python -m gridsight_pipeline --corridor sample-data/corridor.geojson --vegetation sample-data/vegetation.geojson --output output --buffer-meters 25
```

The command writes:
- `output/nearby_vegetation.geojson`
- `output/summary.csv`

## Run tests

```bash
python -m pytest
```

## Repository layout

```text
src/gridsight_pipeline/   Python processing package
tests/                    Automated tests
sample-data/              Small synthetic GeoJSON inputs
docs/                     Design notes
output/                   Generated files (not committed)
```

## Planned milestones

1. Python GeoJSON pipeline, validation, logging and tests.
2. LAS/LAZ point-cloud ingestion and classification exploration.
3. C#/.NET 8+ CLI and reusable class library.
4. SQLite, then PostgreSQL/PostGIS persistence.
5. CI with GitHub Actions, Docker and workflow orchestration.

## Data

All included sample features are synthetic and do not represent real electricity infrastructure or vegetation locations.
