# GridSight architecture

## Current implementation

- `cli.py` parses command-line arguments, configures logging, and reports success or failure.
- `pipeline.py` loads and validates vector inputs, filters unusable geometries, selects a local metric CRS, creates corridor buffers, performs a spatial join, and exports results.
- The pipeline records input-quality counts so discarded features are visible rather than silently ignored.
- GeoJSON output is written in EPSG:4326; the analysis itself uses a projected CRS with metre units.

## Input validation

| Dataset | Accepted geometry types | Required metadata |
| --- | --- | --- |
| Corridor | LineString, MultiLineString | Defined CRS |
| Vegetation | Point, MultiPoint | Defined CRS |

Missing or empty geometries, invalid geometries, and unsupported geometry types are excluded. Their counts are included in `summary.csv`. Processing stops with a clear error if a file is missing, cannot be read, has no features, has no CRS, or contains no usable geometries.

## Data flow

```text
Corridor GeoJSON ──┐
                   ├─> Load / validate ─> Project ─> Buffer / spatial join
Vegetation GeoJSON ┘                                │
                                                    v
                                      GeoJSON matches + CSV summary
```

## Planned .NET integration

A .NET 8+ CLI will manage jobs and invoke Python as a separate process. .NET will own configuration, process lifecycle, exit-code handling and job reporting; Python will own geospatial processing.

## Constraints

- Sample data is synthetic.
- Buffer distances are illustrative, not electrical clearance rules.
- Inputs must declare a coordinate reference system.
- Metric operations occur after projection to a suitable local CRS.
- GeoJSON reports are exported in WGS 84 (EPSG:4326).
