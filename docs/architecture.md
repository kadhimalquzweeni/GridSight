# GridSight architecture

## Current implementation
- `cli.py` parses arguments, configures logging and reports success or failure.
- `pipeline.py` validates vector inputs, projects them to a local metric CRS, buffers corridor geometries, performs a spatial join and exports results.

The CLI is separate from processing logic so the pipeline can be tested and reused.

## Data flow
```text
Corridor GeoJSON ─┐
                  ├─> Validate ─> Project ─> Buffer / spatial join
Vegetation GeoJSON┘                         │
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
