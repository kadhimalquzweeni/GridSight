"""Ground-return terrain modelling and corridor elevation profiling.

Outputs are illustrative terrain products, not surveyed engineering surfaces.
"""
from __future__ import annotations

import json
import logging
import math
from pathlib import Path
from typing import Any

import geopandas as gpd
import laspy
import numpy as np
import pandas as pd
import rasterio
from pyproj import Transformer
from rasterio.transform import from_origin
from scipy.spatial import cKDTree
from shapely.geometry import LineString, MultiLineString
from shapely.ops import linemerge

from gridsight_pipeline.pipeline import CORRIDOR_GEOMETRY_TYPES, _load_vector_dataset

LOGGER = logging.getLogger(__name__)
NODATA = -9999.0
MAX_RASTER_CELLS = 2_000_000
VIEWER_GRID_LIMIT = 48


def _line_parts(geometry: Any) -> list[LineString]:
    merged = linemerge(geometry) if isinstance(geometry, MultiLineString) else geometry
    if isinstance(merged, LineString):
        return [merged] if merged.length > 0 else []
    if isinstance(merged, MultiLineString):
        return [line for line in merged.geoms if line.length > 0]
    return []


def _read_ground_returns(
    point_cloud_path: str | Path, target_crs: Any, chunk_size: int, ground_class: int
) -> tuple[np.ndarray, Any, str]:
    path = Path(point_cloud_path)
    if not path.is_file():
        raise FileNotFoundError(f"Point-cloud file does not exist: {path}")
    chunks: list[np.ndarray] = []
    with laspy.open(path) as reader:
        source_crs = reader.header.parse_crs()
        if source_crs is None:
            raise ValueError("Point-cloud file must contain a coordinate reference system")
        transformer = Transformer.from_crs(source_crs, target_crs, always_xy=True)
        for chunk in reader.chunk_iterator(chunk_size):
            mask = np.asarray(chunk.classification) == ground_class
            if not mask.any():
                continue
            x = np.asarray(chunk.x)[mask]
            y = np.asarray(chunk.y)[mask]
            z = np.asarray(chunk.z)[mask]
            finite = np.isfinite(x) & np.isfinite(y) & np.isfinite(z)
            if not finite.any():
                continue
            px, py = transformer.transform(x[finite], y[finite])
            values = np.column_stack((px, py, z[finite]))
            values = values[np.isfinite(values).all(axis=1)]
            if len(values):
                chunks.append(values)
    if not chunks:
        raise ValueError(f"No usable LAS ground returns with classification {ground_class} were found")
    points = np.unique(np.vstack(chunks), axis=0)
    if len(points) < 3:
        raise ValueError("At least three unique ground returns are required to build a terrain model")
    return points, source_crs, str(source_crs)


def _idw(tree: cKDTree, ground: np.ndarray, xy: np.ndarray, neighbours: int, max_distance: float):
    distances, indices = tree.query(xy, k=min(neighbours, len(ground)), distance_upper_bound=max_distance)
    if distances.ndim == 1:
        distances = distances[:, None]
        indices = indices[:, None]
    valid = np.isfinite(distances) & (indices < len(ground))
    safe_indices = np.clip(indices, 0, len(ground) - 1)
    z_values = ground[safe_indices, 2]
    weights = np.where(valid, 1.0 / np.maximum(distances, 1e-6) ** 2, 0.0)
    weight_totals = weights.sum(axis=1)
    elevations = np.full(len(xy), np.nan, dtype=float)
    has_samples = weight_totals > 0
    weighted_totals = (weights * np.where(valid, z_values, 0.0)).sum(axis=1)
    elevations[has_samples] = weighted_totals[has_samples] / weight_totals[has_samples]

    exact = valid & (distances <= 1e-9)
    exact_rows = exact.any(axis=1)
    if exact_rows.any():
        first_exact = exact.argmax(axis=1)
        elevations[exact_rows] = z_values[np.arange(len(xy))[exact_rows], first_exact[exact_rows]]

    nearest = np.where(valid, distances, np.inf).min(axis=1)
    sample_distance = np.where(np.isfinite(nearest), nearest, np.nan)
    return elevations, sample_distance


def _network_profile_attributes(
    network_assets_path: Path, metric_crs: Any, sample_xy: np.ndarray, max_distance: float
) -> tuple[list[str | None], np.ndarray, np.ndarray]:
    support_ids: list[str | None] = [None] * len(sample_xy)
    support_tops = np.full(len(sample_xy), np.nan)
    conductor_z = np.full(len(sample_xy), np.nan)
    if not network_assets_path.is_file():
        return support_ids, support_tops, conductor_z
    assets = gpd.read_file(network_assets_path)
    if assets.empty or assets.crs is None:
        return support_ids, support_tops, conductor_z
    assets = assets.to_crs(metric_crs)
    support_xy, support_z, support_names = [], [], []
    wire_xy, wire_z = [], []
    for _, feature in assets.iterrows():
        geometry = feature.geometry
        if geometry is None or geometry.is_empty or geometry.geom_type not in ("LineString", "MultiLineString"):
            continue
        lines = [geometry] if geometry.geom_type == "LineString" else list(geometry.geoms)
        for line in lines:
            coordinates = list(line.coords)
            if len(coordinates) < 2:
                continue
            asset_id = str(feature.get("asset_id", ""))
            asset_type = str(feature.get("asset_type", ""))
            if asset_type == "support_structure":
                support_xy.append([coordinates[-1][0], coordinates[-1][1]])
                support_z.append(float(coordinates[-1][2]) if len(coordinates[-1]) > 2 else np.nan)
                support_names.append(asset_id)
            elif asset_type == "overhead_conductor":
                for coordinate in coordinates:
                    if len(coordinate) > 2:
                        wire_xy.append([coordinate[0], coordinate[1]])
                        wire_z.append(float(coordinate[2]))
    if support_xy:
        distances, indices = cKDTree(np.asarray(support_xy)).query(sample_xy)
        for index, (distance, nearest) in enumerate(zip(distances, indices)):
            if distance <= max_distance:
                support_ids[index] = support_names[int(nearest)]
                support_tops[index] = support_z[int(nearest)]
    if wire_xy:
        distances, indices = cKDTree(np.asarray(wire_xy)).query(sample_xy)
        for index, (distance, nearest) in enumerate(zip(distances, indices)):
            if distance <= max_distance:
                conductor_z[index] = wire_z[int(nearest)]
    return support_ids, support_tops, conductor_z


def build_terrain_model(
    corridor_path: str | Path,
    point_cloud_path: str | Path,
    output_dir: str | Path,
    resolution_metres: float = 2.0,
    max_interpolation_distance_metres: float = 15.0,
    profile_interval_metres: float = 10.0,
    buffer_metres: float = 25.0,
    ground_class: int = 2,
    chunk_size: int = 100_000,
    idw_neighbours: int = 8,
) -> dict[str, Path | int | float | str]:
    """Interpolate a ground-return DTM and sample elevations along each corridor."""
    numeric = {
        "resolution_metres": resolution_metres,
        "max_interpolation_distance_metres": max_interpolation_distance_metres,
        "profile_interval_metres": profile_interval_metres,
        "buffer_metres": buffer_metres,
    }
    for name, value in numeric.items():
        if not math.isfinite(value) or value <= 0:
            raise ValueError(f"{name} must be a finite number greater than zero")
    if chunk_size <= 0:
        raise ValueError("chunk_size must be greater than zero")
    if idw_neighbours < 1 or idw_neighbours > 32:
        raise ValueError("idw_neighbours must be between 1 and 32")
    if not 0 <= ground_class <= 255:
        raise ValueError("ground_class must be a LAS classification value from 0 to 255")

    corridors, _ = _load_vector_dataset(corridor_path, "Corridor", CORRIDOR_GEOMETRY_TYPES)
    metric_crs = corridors.estimate_utm_crs()
    if metric_crs is None:
        raise ValueError("Could not determine a suitable projected CRS for corridor data")
    corridors = corridors.to_crs(metric_crs)
    bounds_geometry = corridors.geometry.unary_union.buffer(buffer_metres)
    min_x, min_y, max_x, max_y = bounds_geometry.bounds
    ground, source_crs, source_crs_text = _read_ground_returns(
        point_cloud_path, metric_crs, chunk_size, ground_class
    )
    # Limit the interpolation input to the corridor's buffered bounding rectangle.
    inside = (
        (ground[:, 0] >= min_x - max_interpolation_distance_metres)
        & (ground[:, 0] <= max_x + max_interpolation_distance_metres)
        & (ground[:, 1] >= min_y - max_interpolation_distance_metres)
        & (ground[:, 1] <= max_y + max_interpolation_distance_metres)
    )
    ground = ground[inside]
    if len(ground) < 3:
        raise ValueError("Fewer than three ground returns were found near the corridor")
    tree = cKDTree(ground[:, :2])

    columns = max(2, int(math.ceil((max_x - min_x) / resolution_metres)))
    rows = max(2, int(math.ceil((max_y - min_y) / resolution_metres)))
    if rows * columns > MAX_RASTER_CELLS:
        raise ValueError(
            f"Requested terrain grid contains {rows * columns:,} cells; "
            f"increase resolution_metres to keep it below {MAX_RASTER_CELLS:,} cells"
        )
    transform = from_origin(min_x, max_y, resolution_metres, resolution_metres)
    grid_x = min_x + (np.arange(columns) + 0.5) * resolution_metres
    grid_y = max_y - (np.arange(rows) + 0.5) * resolution_metres
    xx, yy = np.meshgrid(grid_x, grid_y)
    grid_xy = np.column_stack((xx.ravel(), yy.ravel()))
    grid_z, grid_distance = _idw(
        tree, ground, grid_xy, idw_neighbours, max_interpolation_distance_metres
    )
    raster = grid_z.reshape(rows, columns)
    raster = np.where(np.isfinite(raster), raster, NODATA).astype("float32")

    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)
    raster_path = output / "terrain_dtm.tif"
    with rasterio.open(
        raster_path, "w", driver="GTiff", height=rows, width=columns, count=1,
        dtype="float32", crs=metric_crs.to_wkt(), transform=transform, nodata=NODATA,
        compress="deflate", predictor=3,
    ) as dataset:
        dataset.write(raster, 1)
        dataset.update_tags(
            title="GridSight illustrative ground-return digital terrain model",
            source_point_cloud=Path(point_cloud_path).name,
            ground_class=str(ground_class),
            interpolation="inverse distance weighted (IDW)",
            interpolation_neighbours=str(idw_neighbours),
            maximum_interpolation_distance_metres=str(max_interpolation_distance_metres),
            educational_notice="Not a surveyed terrain model or engineering surface",
        )

    profile_rows: list[dict[str, Any]] = []
    for corridor_index, corridor in enumerate(corridors.itertuples(index=False), start=1):
        geometry = corridor.geometry
        corridor_id = str(getattr(corridor, "corridor_id", "") or f"CORRIDOR-{corridor_index:04d}")
        parts = _line_parts(geometry)
        for part_index, line in enumerate(parts, start=1):
            stations = list(np.arange(0.0, line.length, profile_interval_metres))
            if not stations or not math.isclose(stations[-1], line.length, abs_tol=1e-6):
                stations.append(float(line.length))
            if len(stations) == 1:
                stations.append(float(line.length))
            points = [line.interpolate(float(station)) for station in stations]
            xy = np.asarray([[point.x, point.y] for point in points], dtype=float)
            elevations, sample_distances = _idw(
                tree, ground, xy, idw_neighbours, max_interpolation_distance_metres
            )
            network_path = output / "network_assets.geojson"
            support_ids, support_tops, conductor_elevations = _network_profile_attributes(
                network_path, metric_crs, xy, max(profile_interval_metres, 5.0)
            )
            for index, (station, point) in enumerate(zip(stations, points)):
                profile_rows.append({
                    "corridor_id": corridor_id,
                    "route_part": part_index,
                    "chainage_metres": float(station),
                    "easting_metres": float(point.x),
                    "northing_metres": float(point.y),
                    "terrain_elevation_source_units": float(elevations[index]) if np.isfinite(elevations[index]) else None,
                    "nearest_ground_sample_distance_metres": float(sample_distances[index]) if np.isfinite(sample_distances[index]) else None,
                    "nearest_support_id": support_ids[index],
                    "support_top_elevation_source_units": float(support_tops[index]) if np.isfinite(support_tops[index]) else None,
                    "nearest_conductor_elevation_source_units": float(conductor_elevations[index]) if np.isfinite(conductor_elevations[index]) else None,
                })

    profile_path = output / "elevation_profile.csv"
    profile = pd.DataFrame(profile_rows)
    profile.to_csv(profile_path, index=False)
    valid_profile = profile["terrain_elevation_source_units"].dropna()
    valid_cells = raster[raster != NODATA]
    summary = {
        "source_point_cloud": Path(point_cloud_path).name,
        "source_point_cloud_crs": source_crs_text,
        "analysis_crs": str(metric_crs),
        "ground_class": ground_class,
        "ground_returns_used": int(len(ground)),
        "resolution_metres": resolution_metres,
        "maximum_interpolation_distance_metres": max_interpolation_distance_metres,
        "idw_neighbours": idw_neighbours,
        "raster_rows": rows,
        "raster_columns": columns,
        "raster_cells": int(rows * columns),
        "valid_raster_cells": int(np.count_nonzero(raster != NODATA)),
        "nodata_raster_cells": int(np.count_nonzero(raster == NODATA)),
        "terrain_min_source_units": float(valid_cells.min()) if len(valid_cells) else None,
        "terrain_max_source_units": float(valid_cells.max()) if len(valid_cells) else None,
        "terrain_mean_source_units": float(valid_cells.mean()) if len(valid_cells) else None,
        "profile_samples": int(len(profile)),
        "profile_samples_without_ground_reference": int(profile["terrain_elevation_source_units"].isna().sum()) if not profile.empty else 0,
        "profile_min_source_units": float(valid_profile.min()) if not valid_profile.empty else None,
        "profile_max_source_units": float(valid_profile.max()) if not valid_profile.empty else None,
        "profile_mean_source_units": float(valid_profile.mean()) if not valid_profile.empty else None,
        "vertical_units_notice": "LAS/LAZ source Z units are preserved; metres are not assumed.",
        "safety_notice": "Illustrative educational terrain model only. Not a surveyed or engineering surface.",
    }
    summary_path = output / "terrain_summary.json"
    summary_path.write_text(json.dumps(summary, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    summary_csv_path = output / "terrain_summary.csv"
    pd.DataFrame([summary]).to_csv(summary_csv_path, index=False)

    # A compact grid in source LAS horizontal coordinates is consumed by the native 3D viewer.
    viewer_rows = np.unique(np.linspace(0, rows - 1, min(rows, VIEWER_GRID_LIMIT)).astype(int))
    viewer_columns = np.unique(np.linspace(0, columns - 1, min(columns, VIEWER_GRID_LIMIT)).astype(int))
    viewer_x, viewer_y = np.meshgrid(grid_x[viewer_columns], grid_y[viewer_rows])
    to_source = Transformer.from_crs(metric_crs, source_crs, always_xy=True)
    source_x, source_y = to_source.transform(viewer_x, viewer_y)
    viewer_elevations = raster[np.ix_(viewer_rows, viewer_columns)]
    terrain_rows = []
    for row_index in range(len(viewer_rows)):
        row = []
        for column_index in range(len(viewer_columns)):
            elevation = viewer_elevations[row_index, column_index]
            row.append(
                [
                    float(source_x[row_index, column_index]),
                    float(source_y[row_index, column_index]),
                    float(elevation),
                ] if elevation != NODATA else None
            )
        terrain_rows.append(row)
    terrain_model = {
        "model_type": "gridsight_terrain_surface",
        "coordinate_reference_system": source_crs_text,
        "analysis_coordinate_reference_system": str(metric_crs),
        "source_point_cloud_crs": source_crs_text,
        "grid_columns": int(len(viewer_columns)),
        "grid_rows": int(len(viewer_rows)),
        "terrain_rows": terrain_rows,
        "vertical_units_notice": "Elevations retain the LAS/LAZ source Z units.",
        "safety_notice": summary["safety_notice"],
    }
    viewer_path = output / "terrain_model.json"
    viewer_path.write_text(json.dumps(terrain_model, allow_nan=False) + "\n", encoding="utf-8")

    LOGGER.info(
        "Terrain DTM: %s (%d x %d cells, %d valid)",
        raster_path, columns, rows, summary["valid_raster_cells"],
    )
    LOGGER.info("Elevation profile: %s (%d samples)", profile_path, len(profile))
    return {
        "raster_path": raster_path,
        "profile_path": profile_path,
        "summary_path": summary_path,
        "summary_csv_path": summary_csv_path,
        "viewer_path": viewer_path,
        "profile_samples": len(profile),
        "valid_cells": summary["valid_raster_cells"],
        "rows": rows,
        "columns": columns,
    }
