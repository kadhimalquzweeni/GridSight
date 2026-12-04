# GridSight architecture

## Vector workflow

- cli.py parses command-line arguments, configures logging and dispatches the requested workflow.
- pipeline.py loads and validates vector inputs, filters unusable geometries, selects a local metric CRS, creates corridor buffers, performs a spatial join and exports results.
- Data-quality counts are included in the vector summary.
- GeoJSON output is written in EPSG:4326; metric operations use a projected CRS.

## LiDAR workflow

- point_cloud.py reads LAS/LAZ through laspy's chunk iterator.
- The LAS/LAZ header must include a CRS.
- ASPRS vegetation classes 3, 4 and 5 are selected by default.
- PyProj transforms selected point coordinates into the corridor's local UTM CRS.
- GeoPandas spatial joins identify points intersecting illustrative corridor buffers.
- Only matching points are retained for the output GeoJSON.
- A CSV report records total points, class counts, invalid coordinates, selected classes, buffer distance and coordinate systems.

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
```

## Synthetic sample

scripts/create_sample_point_cloud.py generates a small LAS 1.2 file containing synthetic points in EPSG:32630. It includes low, medium and high vegetation classes, a distant vegetation point and a ground-class point.

## Planned .NET integration

A .NET 8+ CLI will manage jobs and invoke Python as a separate process. .NET will own configuration, process lifecycle, exit-code handling and job reporting; Python will own geospatial processing.

## Constraints

- Sample data is synthetic.
- Buffer distances are illustrative, not electrical clearance rules.
- A point-cloud CRS is required; coordinates are transformed rather than assumed.
- The analysis uses a local projected CRS with metre units.
- GeoJSON reports are exported in WGS 84 (EPSG:4326).
- Chunking reduces source point-cloud memory use, but matching points are retained until the output is written.
