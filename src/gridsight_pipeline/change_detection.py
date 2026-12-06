"""Compare repeat LiDAR surveys on a fixed grid using ground-normalised vegetation heights."""
from __future__ import annotations

import json
import logging
import math
from datetime import date
from pathlib import Path
from typing import Iterable

import geopandas as gpd
import laspy
import numpy as np
import pandas as pd
from pyproj import CRS, Transformer
from scipy.spatial import cKDTree
from shapely.geometry import Point

from gridsight_pipeline.pipeline import CORRIDOR_GEOMETRY_TYPES, _load_vector_dataset

LOGGER = logging.getLogger(__name__)


def _read_survey(path, buffers, metric_crs, vegetation_classes, ground_class, chunk_size, ground_search_distance):
    source = Path(path)
    if not source.is_file():
        raise FileNotFoundError(f"Survey point cloud does not exist: {source}")
    vegetation_chunks, ground_chunks = [], []
    points_read = 0
    with laspy.open(source) as reader:
        if reader.header.point_count == 0:
            raise ValueError(f"Survey point cloud contains no points: {source}")
        source_crs = reader.header.parse_crs()
        if source_crs is None:
            raise ValueError(f"Survey point cloud must contain CRS metadata: {source}")
        transformer = Transformer.from_crs(source_crs, metric_crs, always_xy=True)
        search_geometry = buffers.unary_union
        for chunk in reader.chunk_iterator(chunk_size):
            points_read += len(chunk)
            classification = np.asarray(chunk.classification)
            selected = np.isin(classification, vegetation_classes) | (classification == ground_class)
            if not selected.any():
                continue
            x, y, z = np.asarray(chunk.x)[selected], np.asarray(chunk.y)[selected], np.asarray(chunk.z)[selected]
            classes = classification[selected]
            finite = np.isfinite(x) & np.isfinite(y) & np.isfinite(z)
            if not finite.any():
                continue
            x, y, z, classes = x[finite], y[finite], z[finite], classes[finite]
            px, py = transformer.transform(x, y)
            px, py = np.asarray(px), np.asarray(py)
            valid = np.isfinite(px) & np.isfinite(py)
            if not valid.any():
                continue
            px, py, z, classes = px[valid], py[valid], z[valid], classes[valid]
            inside = gpd.GeoSeries(gpd.points_from_xy(px, py), crs=metric_crs).intersects(search_geometry).to_numpy()
            if not inside.any():
                continue
            values = np.column_stack((px[inside], py[inside], z[inside], classes[inside].astype(float)))
            veg = values[np.isin(values[:, 3].astype(np.uint8), vegetation_classes)]
            ground = values[values[:, 3] == ground_class]
            if len(veg):
                vegetation_chunks.append(veg)
            if len(ground):
                ground_chunks.append(ground)
    vegetation = np.vstack(vegetation_chunks) if vegetation_chunks else np.empty((0, 4))
    ground = np.vstack(ground_chunks) if ground_chunks else np.empty((0, 4))
    if not len(ground):
        raise ValueError(f"Survey contains no ground-class points in the corridor buffer: {source}")
    if len(vegetation):
        distances, indices = cKDTree(ground[:, :2]).query(vegetation[:, :2], k=1)
        valid_ground = np.isfinite(distances) & (distances <= ground_search_distance)
        vegetation = vegetation[valid_ground]
        distances, indices = distances[valid_ground], indices[valid_ground]
        vegetation = np.column_stack((vegetation, vegetation[:, 2] - ground[indices, 2], distances))
    else:
        vegetation = np.empty((0, 6))
    return (
        pd.DataFrame(vegetation, columns=["x", "y", "z", "classification", "height", "ground_distance"]),
        pd.DataFrame(ground, columns=["x", "y", "z", "classification"]),
        CRS.from_user_input(source_crs), points_read,
    )


def _aggregate(vegetation, ground, cell_size):
    coverage = {}
    if not ground.empty:
        gx = np.floor(ground.x.to_numpy() / cell_size).astype(np.int64)
        gy = np.floor(ground.y.to_numpy() / cell_size).astype(np.int64)
        keys, counts = np.unique(np.column_stack((gx, gy)), axis=0, return_counts=True)
        coverage = {(int(key[0]), int(key[1])): int(count) for key, count in zip(keys, counts)}
    observations = {}
    if not vegetation.empty:
        frame = vegetation.copy()
        frame["cell_x"] = np.floor(frame.x / cell_size).astype(np.int64)
        frame["cell_y"] = np.floor(frame.y / cell_size).astype(np.int64)
        for (cx, cy), group in frame.groupby(["cell_x", "cell_y"]):
            observations[(int(cx), int(cy))] = {
                "height": float(group.height.median()), "z": float(group.z.median()),
                "point_count": int(len(group)),
            }
    return observations, coverage


def analyse_vegetation_change(
    corridor_path: str | Path, baseline_point_cloud: str | Path,
    current_point_cloud: str | Path, output_dir: str | Path,
    baseline_survey_date: str | date, survey_date: str | date, *,
    buffer_metres: float = 25.0, cell_size_metres: float = 2.0,
    height_threshold_source_units: float = 0.5,
    vegetation_classes: Iterable[int] = (3, 4, 5), ground_class: int = 2,
    chunk_size: int = 100_000, ground_search_distance_metres: float = 10.0,
) -> dict[str, Path | int]:
    """Compare grid-cell vegetation height distributions; this is not individual-tree tracking."""
    for name, value in (("buffer_metres", buffer_metres), ("cell_size_metres", cell_size_metres),
                        ("ground_search_distance_metres", ground_search_distance_metres)):
        if not math.isfinite(value) or value <= 0:
            raise ValueError(f"{name} must be finite and greater than zero")
    if not math.isfinite(height_threshold_source_units) or height_threshold_source_units < 0:
        raise ValueError("height_threshold_source_units must be finite and non-negative")
    if chunk_size <= 0:
        raise ValueError("chunk_size must be greater than zero")
    classes = tuple(sorted(set(int(v) for v in vegetation_classes)))
    if not classes or any(v < 0 or v > 255 for v in classes) or ground_class in classes:
        raise ValueError("Vegetation classes must be valid unique LAS codes and exclude ground_class")
    baseline_date = date.fromisoformat(baseline_survey_date) if isinstance(baseline_survey_date, str) else baseline_survey_date
    current_date = date.fromisoformat(survey_date) if isinstance(survey_date, str) else survey_date
    elapsed_days = (current_date - baseline_date).days
    if elapsed_days <= 0:
        raise ValueError("survey_date must be later than baseline_survey_date")
    elapsed_years = elapsed_days / 365.2425

    corridor, _ = _load_vector_dataset(corridor_path, "Corridor", CORRIDOR_GEOMETRY_TYPES)
    metric_crs = corridor.estimate_utm_crs()
    if metric_crs is None:
        raise ValueError("Could not determine a projected metric CRS for corridor data")
    corridor_metric = corridor.to_crs(metric_crs)
    buffers = gpd.GeoDataFrame(geometry=corridor_metric.geometry.buffer(buffer_metres), crs=metric_crs)
    baseline_veg, baseline_ground, baseline_crs, baseline_count = _read_survey(
        baseline_point_cloud, buffers, metric_crs, classes, ground_class, chunk_size, ground_search_distance_metres)
    current_veg, current_ground, current_crs, current_count = _read_survey(
        current_point_cloud, buffers, metric_crs, classes, ground_class, chunk_size, ground_search_distance_metres)
    baseline, baseline_coverage = _aggregate(baseline_veg, baseline_ground, cell_size_metres)
    current, current_coverage = _aggregate(current_veg, current_ground, cell_size_metres)
    comparable = set(baseline_coverage) & set(current_coverage)
    keys = sorted((set(baseline) | set(current)) & comparable)
    rows, geometries = [], []
    for cx, cy in keys:
        before, after = baseline.get((cx, cy)), current.get((cx, cy))
        delta = None if before is None or after is None else after["height"] - before["height"]
        if before is None:
            kind = "new"
        elif after is None:
            kind = "removed"
        elif delta > height_threshold_source_units:
            kind = "growth"
        elif delta < -height_threshold_source_units:
            kind = "reduction"
        else:
            kind = "stable"
        rows.append({
            "cell_id": f"{cx}:{cy}", "change_type": kind,
            "baseline_height_source_units": None if before is None else before["height"],
            "current_height_source_units": None if after is None else after["height"],
            "height_delta_source_units": delta,
            "annualised_growth_source_units_per_year": None if delta is None else delta / elapsed_years,
            "baseline_vegetation_points": 0 if before is None else before["point_count"],
            "current_vegetation_points": 0 if after is None else after["point_count"],
            "baseline_ground_points": baseline_coverage[(cx, cy)],
            "current_ground_points": current_coverage[(cx, cy)],
            "baseline_survey_date": baseline_date.isoformat(), "survey_date": current_date.isoformat(),
            "elapsed_days": elapsed_days, "cell_size_metres": cell_size_metres,
            "x_metric": (cx + 0.5) * cell_size_metres, "y_metric": (cy + 0.5) * cell_size_metres,
        })
        geometries.append(Point((cx + 0.5) * cell_size_metres, (cy + 0.5) * cell_size_metres))

    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)
    csv_path, geojson_path = output / "vegetation_growth.csv", output / "vegetation_changes.geojson"
    summary_path, model_path = output / "vegetation_change_summary.json", output / "vegetation_change_model.json"
    frame = pd.DataFrame(rows)
    frame.to_csv(csv_path, index=False)
    if rows:
        gpd.GeoDataFrame(frame, geometry=geometries, crs=metric_crs).to_crs("EPSG:4326").to_file(geojson_path, driver="GeoJSON")
    else:
        geojson_path.write_text('{"type":"FeatureCollection","features":[]}\n', encoding="utf-8")

    names = ("new", "removed", "growth", "reduction", "stable")
    counts = {name: int((frame.change_type == name).sum()) for name in names} if rows else {name: 0 for name in names}
    deltas = frame.height_delta_source_units.dropna() if rows else pd.Series(dtype=float)
    summary = {
        "model_type": "gridsight_repeat_survey_change",
        "baseline_file": Path(baseline_point_cloud).name, "current_file": Path(current_point_cloud).name,
        "baseline_survey_date": baseline_date.isoformat(), "survey_date": current_date.isoformat(),
        "elapsed_days": elapsed_days, "elapsed_years": elapsed_years,
        "cell_size_metres": cell_size_metres, "height_threshold_source_units": height_threshold_source_units,
        "baseline_points_read": baseline_count, "current_points_read": current_count,
        "baseline_vegetation_cells": len(baseline), "current_vegetation_cells": len(current),
        "comparable_ground_cells": len(comparable), "change_cells": len(rows),
        "cells_without_coverage_in_both_surveys": len(set(baseline_coverage) | set(current_coverage)) - len(comparable),
        "median_height_delta_source_units": None if deltas.empty else float(deltas.median()),
        "mean_annualised_growth_source_units_per_year": None if deltas.empty else float((deltas / elapsed_years).mean()),
        "change_counts": counts, "horizontal_analysis_crs": str(metric_crs),
        "baseline_point_cloud_crs": str(baseline_crs), "current_point_cloud_crs": str(current_crs),
        "vertical_units": "source LAS Z units; not inferred or converted",
        "method": "Median ground-normalised height per fixed metric grid cell; cells require ground returns in both surveys.",
        "limitations": [
            "Grid cells are spatial aggregates, not tracked individual trees or plants.",
            "Ground returns in both surveys are a basic coverage check, not full survey-quality validation.",
            "Vertical datum and Z-unit compatibility must be confirmed by the data provider.",
            "New and removed describe observed cell occupancy, not confirmed biological planting or removal.",
            "Educational output only; not for engineering, vegetation-management or electrical-safety decisions."
        ],
    }
    summary_path.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    to_source = Transformer.from_crs(metric_crs, current_crs, always_xy=True)
    features = []
    for row in rows:
        cx, cy = (int(v) for v in row["cell_id"].split(":"))
        sx, sy = to_source.transform(row["x_metric"], row["y_metric"])
        sample = current.get((cx, cy)) or baseline.get((cx, cy))
        features.append({
            "asset_id": f"CHANGE-{row['cell_id']}", "change_type": row["change_type"],
            "coordinates": [float(sx), float(sy), float(sample["z"])],
            "height_delta_source_units": row["height_delta_source_units"],
            "annualised_growth_source_units_per_year": row["annualised_growth_source_units_per_year"],
            "baseline_height_source_units": row["baseline_height_source_units"],
            "current_height_source_units": row["current_height_source_units"],
            "baseline_vegetation_points": row["baseline_vegetation_points"],
            "current_vegetation_points": row["current_vegetation_points"],
        })
    model_path.write_text(json.dumps({
        "model_type": "gridsight_vegetation_change", "coordinate_crs": str(current_crs),
        "vertical_units": "source LAS Z units", "features": features,
    }, indent=2) + "\n", encoding="utf-8")
    LOGGER.info("Repeat-survey comparison: %d comparable ground cells; %d vegetation change cells", len(comparable), len(rows))
    return {"csv_path": csv_path, "geojson_path": geojson_path, "summary_path": summary_path, "model_path": model_path, "change_cells": len(rows), "comparable_cells": len(comparable)}
