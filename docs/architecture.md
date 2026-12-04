# GridSight architecture

## Python vector workflow

- cli.py parses command-line arguments, configures logging and dispatches the requested workflow.
- pipeline.py loads and validates vector inputs, filters unusable geometries, selects a local metric CRS, creates corridor buffers, performs a spatial join and exports results.
- Data-quality counts are included in the vector summary.
- GeoJSON output is written in EPSG:4326; metric operations use a projected CRS.

## Python LiDAR workflow

- point_cloud.py reads LAS/LAZ through laspy's chunk iterator.
- The LAS/LAZ header must include a CRS.
- ASPRS vegetation classes 3, 4 and 5 are selected by default.
- PyProj transforms selected point coordinates into the corridor's local UTM CRS.
- GeoPandas spatial joins identify points intersecting illustrative corridor buffers.
- Only matching points are retained for the output GeoJSON.
- A CSV report records total points, class counts, invalid coordinates, selected classes, buffer distance and coordinate systems.

## .NET orchestration layer

The .NET solution lives under dotnet/ and targets .NET 8.

- **GridSight.Core** contains the job options model, validation rules, JSON configuration model and Python process runner.
- **GridSight.Cli** loads configuration, validates it, invokes the Python module and returns the pipeline exit code.
- **GridSight.Tests** verifies configuration validation rules with xUnit.
- Python remains responsible for geospatial operations; .NET owns job configuration and process lifecycle.

The process runner uses ProcessStartInfo.ArgumentList so paths and values are passed as separate arguments. Standard output and standard error are captured independently. A cancellation request kills the child process tree.

## Input expectations

| Dataset | Accepted content | Required metadata |
| --- | --- | --- |
| Corridor | LineString, MultiLineString | Defined CRS |
| Vegetation vector | Point, MultiPoint | Defined CRS |
| LiDAR point cloud | LAS or LAZ points | CRS in LAS header |

## Data flow

```text
                         +-> Vegetation GeoJSON -> Validate --+
Corridor GeoJSON -> Buffer                                 +-> Spatial join -> Reports
                         +-> LAS/LAZ -> Classify -> Reproject+
                                                               ^
                                                               |
                                                   .NET CLI -> Python pipeline
```

## Synthetic sample

scripts/create_sample_point_cloud.py generates a small LAS 1.2 file containing synthetic points in EPSG:32630. It includes low, medium and high vegetation classes, a distant vegetation point and a ground-class point.

## Constraints

- Sample data is synthetic.
- Buffer distances are illustrative, not electrical clearance rules.
- A point-cloud CRS is required; coordinates are transformed rather than assumed.
- The analysis uses a local projected CRS with metre units.
- GeoJSON reports are exported in WGS 84 (EPSG:4326).
- Chunking reduces source point-cloud memory use, but matching points are retained until the output is written.
