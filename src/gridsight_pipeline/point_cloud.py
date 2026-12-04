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
from pyproj import Transformer
from scipy.spatial import cKDTree

from gridsight_pipeline.pipeline import CORRIDOR_GEOMETRY_TYPES, _load_vector_dataset
from gridsight_pipeline.spatial_analysis import add_corridor_proximity_metrics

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
            "z_min": None,
            "z_max": None,
            "z_mean": None,
            "z_median": None,
            "points_with_ground_reference": 0,
            "ground_reference_missing_points": count,
            "negative_height_estimates": 0,
            "distance_to_corridor_min_metres": None,
            "distance_to_corridor_mean_metres": None,
            "points_0_to_5m": 0,
            "points_5_to_10m": 0,
            "points_10_to_25m": 0,
            "points_25_plus_m": 0,
            "height_above_ground_min_source_units": None,
            "height_above_ground_mean_source_units": None,
            "height_above_ground_median_source_units": None,
            "height_above_ground_max_source_units": None,
        }
        for vegetation_class in vegetation_classes:
            row[f"class_{vegetation_class}_points"] = 0

        if corridor_matches is not None:
            elevations = corridor_matches["z_coordinate"]
            row["z_min"] = float(elevations.min())
            row["z_max"] = float(elevations.max())
            row["z_mean"] = float(elevations.mean())
            row["z_median"] = float(elevations.median())
            row["distance_to_corridor_min_metres"] = float(corridor_matches["distance_to_corridor_metres"].min())
            row["distance_to_corridor_mean_metres"] = float(corridor_matches["distance_to_corridor_metres"].mean())
            row["points_0_to_5m"] = int((corridor_matches["distance_band"] == "0-5 m").sum())
            row["points_5_to_10m"] = int((corridor_matches["distance_band"] == "5-10 m").sum())
            row["points_10_to_25m"] = int((corridor_matches["distance_band"] == "10-25 m").sum())
            row["points_25_plus_m"] = int((corridor_matches["distance_band"] == "25+ m").sum())
            referenced = corridor_matches.dropna(subset=["height_above_ground_source_units"])
            row["points_with_ground_reference"] = len(referenced)
            row["ground_reference_missing_points"] = count - len(referenced)
            row["negative_height_estimates"] = int((referenced["height_above_ground_source_units"] < 0).sum())
            if not referenced.empty:
                heights = referenced["height_above_ground_source_units"]
                row["height_above_ground_min_source_units"] = float(heights.min())
                row["height_above_ground_mean_source_units"] = float(heights.mean())
                row["height_above_ground_median_source_units"] = float(heights.median())
                row["height_above_ground_max_source_units"] = float(heights.max())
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
    ground_class: int = 2,
    ground_search_distance: float = 10.0,
) -> tuple[Path, Path, int]:
    """Find classified vegetation LiDAR points inside an illustrative buffer."""
    if not math.isfinite(buffer_meters) or buffer_meters <= 0:
        raise ValueError("buffer_meters must be a finite number greater than zero")
    if chunk_size <= 0:
        raise ValueError("chunk_size must be greater than zero")
    if ground_class < 0 or ground_class > 255:
        raise ValueError("ground_class must be a LAS classification value from 0 to 255")
    if not math.isfinite(ground_search_distance) or ground_search_distance <= 0:
        raise ValueError("ground_search_distance must be a finite number greater than zero")

    raw_classes = tuple(int(value) for value in vegetation_classes)
    if not raw_classes or len(set(raw_classes)) != len(raw_classes) or any(value < 0 or value > 255 for value in raw_classes):
        raise ValueError("vegetation_classes must contain unique LAS classification values from 0 to 255")
    classes = tuple(sorted(raw_classes))
    if ground_class in classes:
        raise ValueError("ground_class cannot also be included in vegetation_classes")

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

    expanded_ground_buffers = buffers[["geometry"]].copy()
    expanded_ground_buffers.geometry = expanded_ground_buffers.geometry.buffer(ground_search_distance)
    matched_chunks: list[gpd.GeoDataFrame] = []
    ground_chunks: list[np.ndarray] = []
    class_counts: Counter[int] = Counter()
    points_read = 0
    vegetation_points_read = 0
    invalid_coordinate_points = 0

    try:
        reader_context = laspy.open(cloud_path)
    except Exception as exc:
        raise ValueError(f"Could not open LAS/LAZ point cloud '{cloud_path}': {exc}") from exc

    with reader_context as reader:
        if reader.header.point_count == 0:
            raise ValueError("Point-cloud file contains no points")
        try:
            point_cloud_crs = reader.header.parse_crs()
        except Exception as exc:
            raise ValueError(f"Could not read point-cloud CRS metadata: {exc}") from exc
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
            ground_mask = classifications == ground_class
            candidate_mask = vegetation_mask | ground_mask
            if not candidate_mask.any():
                continue

            vegetation_points_read += int(vegetation_mask.sum())
            x = np.asarray(chunk.x)[candidate_mask]
            y = np.asarray(chunk.y)[candidate_mask]
            z = np.asarray(chunk.z)[candidate_mask]
            selected_classes = classifications[candidate_mask]
            point_ids = np.arange(chunk_start, chunk_start + chunk_length)[candidate_mask]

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
                    "z_coordinate": z[valid_projected],
                },
                geometry=gpd.points_from_xy(
                    projected_x[valid_projected], projected_y[valid_projected]
                ),
                crs=metric_crs,
            )
            vegetation_frame = points_frame.loc[points_frame["classification"].isin(classes)]
            ground_frame = points_frame.loc[points_frame["classification"] == ground_class]
            matches = gpd.sjoin(
                vegetation_frame, buffers, how="inner", predicate="intersects"
            ).drop(columns=["index_right"], errors="ignore")
            if not matches.empty:
                matched_chunks.append(matches)

            if not ground_frame.empty:
                nearby_ground = gpd.sjoin(
                    ground_frame, expanded_ground_buffers,
                    how="inner", predicate="intersects"
                ).drop(columns=["index_right"], errors="ignore")
                if not nearby_ground.empty:
                    ground_chunks.append(np.column_stack((
                        nearby_ground.geometry.x.to_numpy(),
                        nearby_ground.geometry.y.to_numpy(),
                        nearby_ground["z_coordinate"].to_numpy(),
                    )))

    if matched_chunks:
        matches = gpd.GeoDataFrame(
            pd.concat(matched_chunks, ignore_index=True), geometry="geometry", crs=metric_crs
        )
    else:
        matches = gpd.GeoDataFrame(
            {
                "point_cloud_point_id": pd.Series(dtype="int64"),
                "classification": pd.Series(dtype="int64"),
                "z_coordinate": pd.Series(dtype="float64"),
                "matched_corridor_feature_id": pd.Series(dtype="int64"),
                "matched_corridor_id": pd.Series(dtype="object"),
            },
            geometry=gpd.GeoSeries([], crs=metric_crs),
            crs=metric_crs,
        )

    ground_points = np.unique(np.vstack(ground_chunks), axis=0) if ground_chunks else np.empty((0, 3))
    if not matches.empty:
        matches["ground_z_coordinate"] = np.nan
        matches["ground_distance_metres"] = np.nan
        matches["height_above_ground_source_units"] = np.nan
        matches["ground_reference_status"] = "missing"
        if len(ground_points):
            ground_tree = cKDTree(ground_points[:, :2])
            distances, nearest_indices = ground_tree.query(
                np.column_stack((matches.geometry.x.to_numpy(), matches.geometry.y.to_numpy())),
                distance_upper_bound=ground_search_distance,
            )
            has_reference = np.isfinite(distances) & (nearest_indices < len(ground_points))
            if has_reference.any():
                ground_z = ground_points[nearest_indices[has_reference], 2]
                vegetation_z = matches.loc[has_reference, "z_coordinate"].to_numpy()
                matches.loc[has_reference, "ground_z_coordinate"] = ground_z
                matches.loc[has_reference, "ground_distance_metres"] = distances[has_reference]
                matches.loc[has_reference, "height_above_ground_source_units"] = vegetation_z - ground_z
                matches.loc[has_reference, "ground_reference_status"] = "estimated"

    matches = add_corridor_proximity_metrics(matches, corridor_metric, "matched_corridor_feature_id")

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
        "ground_class": ground_class,
        "ground_points_in_search_area": len(ground_points),
        "ground_search_distance_metres": ground_search_distance,
        "points_with_ground_reference": int(matches["height_above_ground_source_units"].notna().sum()) if not matches.empty else 0,
        "ground_reference_missing_points": int(matches["height_above_ground_source_units"].isna().sum()) if not matches.empty else 0,
        "negative_height_estimates": int((matches["height_above_ground_source_units"] < 0).sum()) if not matches.empty else 0,
        "height_above_ground_min_source_units": float(matches["height_above_ground_source_units"].min()) if not matches.empty and matches["height_above_ground_source_units"].notna().any() else None,
        "height_above_ground_mean_source_units": float(matches["height_above_ground_source_units"].mean()) if not matches.empty and matches["height_above_ground_source_units"].notna().any() else None,
        "height_above_ground_median_source_units": float(matches["height_above_ground_source_units"].median()) if not matches.empty and matches["height_above_ground_source_units"].notna().any() else None,
        "height_above_ground_max_source_units": float(matches["height_above_ground_source_units"].max()) if not matches.empty and matches["height_above_ground_source_units"].notna().any() else None,
        "z_min": float(matches["z_coordinate"].min()) if not matches.empty else None,
        "z_max": float(matches["z_coordinate"].max()) if not matches.empty else None,
        "z_mean": float(matches["z_coordinate"].mean()) if not matches.empty else None,
        "z_median": float(matches["z_coordinate"].median()) if not matches.empty else None,
        "nearest_corridor_distance_metres": float(matches["distance_to_corridor_metres"].min()) if not matches.empty else None,
        "mean_corridor_distance_metres": float(matches["distance_to_corridor_metres"].mean()) if not matches.empty else None,
        "points_0_to_5m": int((matches["distance_band"] == "0-5 m").sum()),
        "points_5_to_10m": int((matches["distance_band"] == "5-10 m").sum()),
        "points_10_to_25m": int((matches["distance_band"] == "10-25 m").sum()),
        "points_25_plus_m": int((matches["distance_band"] == "25+ m").sum()),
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
