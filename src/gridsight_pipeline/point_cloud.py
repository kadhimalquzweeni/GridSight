"""LAS/LAZ point-cloud analysis for illustrative corridor screening."""

from __future__ import annotations

import json
import logging
import math
from collections import Counter
from pathlib import Path
from typing import Iterable

import geopandas as gpd
import laspy
import numpy as np
import pandas as pd
from pyproj import CRS, Transformer

from gridsight_pipeline.pipeline import CORRIDOR_GEOMETRY_TYPES, _load_vector_dataset

LOGGER = logging.getLogger(__name__)
DEFAULT_VEGETATION_CLASSES = (3, 4, 5)


def _build_corridor_summary(
    buffers: gpd.GeoDataFrame,
    matches: gpd.GeoDataFrame,
    vegetation_classes: tuple[int, ...],
) -> pd.DataFrame:
    """Build one row per corridor feature, including corridors with no matches."""
    rows: list[dict[str, object]] = []
    grouped = {
        int(feature_id): group
        for feature_id, group in matches.groupby("matched_corridor_feature_id")
    } if not matches.empty else {}

    for buffer in buffers.itertuples(index=False):
        feature_id = int(buffer.matched_corridor_feature_id)
        corridor_matches = grouped.get(feature_id)
        count = 0 if corridor_matches is None else len(corridor_matches)
        row: dict[str, object] = {
            "corridor_feature_id": feature_id,
            "corridor_id": buffer.matched_corridor_id,
            "vegetation_points_within_buffer": count,
            "buffer_area_hectares": float(buffer.geometry.area / 10_000),
            "vegetation_points_per_hectare": (
                count / (buffer.geometry.area / 10_000)
                if buffer.geometry.area > 0 else 0.0
            ),
            "z_min_metres": None,
            "z_max_metres": None,
            "z_mean_metres": None,
            "z_median_metres": None,
        }
        for vegetation_class in vegetation_classes:
            row[f"class_{vegetation_class}_points"] = 0

        if corridor_matches is not None:
            elevations = corridor_matches["elevation_metres"]
            row["z_min_metres"] = float(elevations.min())
            row["z_max_metres"] = float(elevations.max())
            row["z_mean_metres"] = float(elevations.mean())
            row["z_median_metres"] = float(elevations.median())
            counts = corridor_matches["classification"].value_counts()
            for vegetation_class in vegetation_classes:
                row[f"class_{vegetation_class}_points"] = int(
                    counts.get(vegetation_class, 0)
                )
        rows.append(row)

    return pd.DataFrame(rows)


def analyse_point_cloud(
    corridor_path: str | Path,
    point_cloud_path: str | Path,
    output_dir: str | Path,
    buffer_meters: float = 25.0,
    vegetation_classes: Iterable[int] = DEFAULT_VEGETATION_CLASSES,
    chunk_size: int = 100_000,
) -> tuple[Path, Path, int]:
    """Find classified vegetation LiDAR points inside an illustrative buffer."""
    if not math.isfinite(buffer_meters) or buffer_meters <= 0:
        raise ValueError("buffer_meters must be a finite number greater than zero")
    if chunk_size <= 0:
        raise ValueError("chunk_size must be greater than zero")

    classes = tuple(sorted(set(int(value) for value in vegetation_classes)))
    if not classes or any(value < 0 or value > 255 for value in classes):
        raise ValueError("vegetation_classes must contain LAS classification values from 0 to 255")

    cloud_path = Path(point_cloud_path)
    if not cloud_path.is_file():
        raise FileNotFoundError(f"Point-cloud file does not exist: {cloud_path}")

    corridor, corridor_quality = _load_vector_dataset(
        corridor_path, "Corridor", CORRIDOR_GEOMETRY_TYPES
    )
    metric_crs = corridor.estimate_utm_crs()
    if metric_crs is None:
        raise ValueError("Could not determine a suitable projected CRS for corridor data")

    corridor_metric = corridor.to_crs(metric_crs).reset_index(drop=True)
    corridor_ids = (
        corridor_metric["corridor_id"].fillna("").astype(str).tolist()
        if "corridor_id" in corridor_metric.columns
        else [f"CORRIDOR-{index + 1:04d}" for index in range(len(corridor_metric))]
    )
    corridor_ids = [
        value if value.strip() else f"CORRIDOR-{index + 1:04d}"
        for index, value in enumerate(corridor_ids)
    ]
    buffers = gpd.GeoDataFrame(
        {
            "matched_corridor_feature_id": range(len(corridor_metric)),
            "matched_corridor_id": corridor_ids,
        },
        geometry=corridor_metric.geometry.buffer(buffer_meters),
        crs=metric_crs,
    )

    matched_chunks: list[gpd.GeoDataFrame] = []
    class_counts: Counter[int] = Counter()
    points_read = 0
    vegetation_points_read = 0
    invalid_coordinate_points = 0

    try:
        reader_context = laspy.open(cloud_path)
    except Exception as exc:
        raise ValueError(f"Could not open LAS/LAZ point cloud '{cloud_path}': {exc}") from exc

    with reader_context as reader:
        point_cloud_crs = reader.header.parse_crs()
        if point_cloud_crs is None:
            raise ValueError("Point-cloud file must contain a coordinate reference system")

        transformer = Transformer.from_crs(point_cloud_crs, metric_crs, always_xy=True)

        for chunk in reader.chunk_iterator(chunk_size):
            chunk_length = len(chunk)
            chunk_start = points_read
            points_read += chunk_length
            classifications = np.asarray(chunk.classification)
            class_counts.update(int(value) for value in classifications)

            vegetation_mask = np.isin(classifications, classes)
            if not vegetation_mask.any():
                continue

            vegetation_points_read += int(vegetation_mask.sum())
            x = np.asarray(chunk.x)[vegetation_mask]
            y = np.asarray(chunk.y)[vegetation_mask]
            z = np.asarray(chunk.z)[vegetation_mask]
            selected_classes = classifications[vegetation_mask]
            point_ids = np.arange(chunk_start, chunk_start + chunk_length)[vegetation_mask]

            finite = np.isfinite(x) & np.isfinite(y) & np.isfinite(z)
            invalid_coordinate_points += int((~finite).sum())
            if not finite.any():
                continue

            x, y, z = x[finite], y[finite], z[finite]
            selected_classes, point_ids = selected_classes[finite], point_ids[finite]
            projected_x, projected_y = transformer.transform(x, y)
            projected_x, projected_y = np.asarray(projected_x), np.asarray(projected_y)

            valid_projected = np.isfinite(projected_x) & np.isfinite(projected_y)
            invalid_coordinate_points += int((~valid_projected).sum())
            if not valid_projected.any():
                continue

            points_frame = gpd.GeoDataFrame(
                {
                    "point_cloud_point_id": point_ids[valid_projected],
                    "classification": selected_classes[valid_projected].astype(int),
                    "elevation_metres": z[valid_projected],
                },
                geometry=gpd.points_from_xy(
                    projected_x[valid_projected], projected_y[valid_projected]
                ),
                crs=metric_crs,
            )
            matches = gpd.sjoin(
                points_frame, buffers, how="inner", predicate="intersects"
            ).drop(columns=["index_right"], errors="ignore")
            if not matches.empty:
                matched_chunks.append(matches)

    if matched_chunks:
        matches = gpd.GeoDataFrame(
            pd.concat(matched_chunks, ignore_index=True), geometry="geometry", crs=metric_crs
        )
    else:
        matches = gpd.GeoDataFrame(
            {
                "point_cloud_point_id": pd.Series(dtype="int64"),
                "classification": pd.Series(dtype="int64"),
                "elevation_metres": pd.Series(dtype="float64"),
                "matched_corridor_feature_id": pd.Series(dtype="int64"),
                "matched_corridor_id": pd.Series(dtype="object"),
            },
            geometry=gpd.GeoSeries([], crs=metric_crs),
            crs=metric_crs,
        )

    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)
    geojson_path = output / "nearby_lidar_vegetation.geojson"
    csv_path = output / "point_cloud_summary.csv"
    corridor_csv_path = output / "corridor_lidar_summary.csv"

    if matches.empty:
        geojson_path.write_text(
            '{"type": "FeatureCollection", "features": []}\n', encoding="utf-8"
        )
    else:
        matches.to_crs("EPSG:4326").to_file(geojson_path, driver="GeoJSON")

    corridor_summary = _build_corridor_summary(buffers, matches, classes)
    corridor_summary.to_csv(corridor_csv_path, index=False)

    summary: dict[str, object] = {
        "point_cloud_file": cloud_path.name,
        "points_read": points_read,
        "vegetation_class_points_read": vegetation_points_read,
        "invalid_coordinate_points": invalid_coordinate_points,
        "vegetation_points_within_buffer": len(matches),
        "corridor_features_analysed": len(buffers),
        "corridor_features_with_matches": int(
            (corridor_summary["vegetation_points_within_buffer"] > 0).sum()
        ),
        "vegetation_classes": json.dumps(list(classes)),
        "class_counts": json.dumps(dict(sorted(class_counts.items()))),
        "buffer_distance_metres": buffer_meters,
        "corridor_features_used": corridor_quality["features_used"],
        "point_cloud_crs": str(point_cloud_crs),
        "analysis_crs": str(metric_crs),
        "output_crs": "EPSG:4326",
        "chunk_size": chunk_size,
        "z_min_metres": float(matches["elevation_metres"].min()) if not matches.empty else None,
        "z_max_metres": float(matches["elevation_metres"].max()) if not matches.empty else None,
        "z_mean_metres": float(matches["elevation_metres"].mean()) if not matches.empty else None,
        "z_median_metres": float(matches["elevation_metres"].median()) if not matches.empty else None,
    }
    for vegetation_class in classes:
        summary[f"class_{vegetation_class}_points"] = class_counts[vegetation_class]

    pd.DataFrame([summary]).to_csv(csv_path, index=False)
    LOGGER.info(
        "Read %d LiDAR points; %d had vegetation classifications and %d matched the buffer across %d corridor features.",
        points_read, vegetation_points_read, len(matches), len(buffers)
    )
    LOGGER.info("Per-corridor report: %s", corridor_csv_path)
    return geojson_path, csv_path, len(matches)
