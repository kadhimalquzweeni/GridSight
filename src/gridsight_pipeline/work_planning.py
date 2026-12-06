"""Span-level vegetation screening and transparent work planning.

Distances are calculated to straight 3D segments between adjacent conductor
vertices. Candidate segments are selected with a midpoint KD-tree, then exact
point-to-segment projection is applied to those candidates. This is a screening
estimate for the synthetic network model, not an engineering clearance result.
"""
from __future__ import annotations

import json
import math
from pathlib import Path
from typing import Any

import geopandas as gpd
import numpy as np
import pandas as pd
from pyproj import CRS, Transformer
from scipy.spatial import cKDTree
from shapely.geometry import MultiLineString


def _finite_positive(name: str, value: float) -> None:
    if not math.isfinite(value) or value <= 0:
        raise ValueError(f"{name} must be a finite number greater than zero")


def _point_segment_distance(point: np.ndarray, start: np.ndarray, end: np.ndarray) -> tuple[float, float, np.ndarray]:
    vector = end - start
    length_squared = float(np.dot(vector, vector))
    if length_squared <= 1e-12:
        fraction = 0.0
    else:
        fraction = float(np.clip(np.dot(point - start, vector) / length_squared, 0.0, 1.0))
    closest = start + fraction * vector
    return float(np.linalg.norm(point - closest)), fraction, closest


def _read_model(path: Path) -> dict[str, Any]:
    if not path.is_file():
        raise FileNotFoundError(f"Network model was not found: {path}")
    try:
        model = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        raise ValueError(f"Could not read network model JSON: {exc}") from exc
    if model.get("model_type") != "synthetic_overhead_network":
        raise ValueError("The supplied JSON is not a supported GridSight network model")
    if not model.get("coordinate_reference_system") or not model.get("analysis_coordinate_reference_system"):
        raise ValueError("Network model must declare source and analysis coordinate reference systems")
    if not isinstance(model.get("conductors"), list) or not isinstance(model.get("vegetation_observations"), list):
        raise ValueError("Network model is missing conductor or vegetation observation arrays")
    return model


def assess_span_work_plan(
    network_model_path: str | Path,
    network_assets_path: str | Path,
    output_dir: str | Path,
    priority_review_distance_metres: float = 5.0,
    planned_review_distance_metres: float = 10.0,
    candidate_segment_count: int = 16,
) -> dict[str, Path | int]:
    """Create span/phase clearance observations and a transparent work register."""
    _finite_positive("priority_review_distance_metres", priority_review_distance_metres)
    _finite_positive("planned_review_distance_metres", planned_review_distance_metres)
    if priority_review_distance_metres >= planned_review_distance_metres:
        raise ValueError("priority_review_distance_metres must be less than planned_review_distance_metres")
    if not 1 <= candidate_segment_count <= 128:
        raise ValueError("candidate_segment_count must be between 1 and 128")

    model_path = Path(network_model_path)
    model = _read_model(model_path)
    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)

    source_crs = CRS.from_user_input(model["coordinate_reference_system"])
    analysis_crs = CRS.from_user_input(model["analysis_coordinate_reference_system"])
    transformer = Transformer.from_crs(source_crs, analysis_crs, always_xy=True)

    segments: list[dict[str, Any]] = []
    for conductor in model["conductors"]:
        coords = conductor.get("coordinates", [])
        if len(coords) < 2:
            continue
        transformed_x, transformed_y = transformer.transform(
            [float(item[0]) for item in coords],
            [float(item[1]) for item in coords],
        )
        xyz = np.column_stack((transformed_x, transformed_y, [float(item[2]) for item in coords]))
        for segment_index in range(len(xyz) - 1):
            start, end = xyz[segment_index], xyz[segment_index + 1]
            if not np.isfinite(start).all() or not np.isfinite(end).all():
                continue
            segments.append({
                "start": start,
                "end": end,
                "midpoint": (start + end) / 2.0,
                "asset_id": str(conductor.get("asset_id", "")),
                "span_id": str(conductor.get("span_id", "")),
                "corridor_id": str(conductor.get("corridor_id", "")),
                "phase": int(conductor.get("phase", 0)),
            })
    if not segments:
        raise ValueError("Network model contains no usable conductor segments")

    midpoint_tree = cKDTree(np.asarray([segment["midpoint"] for segment in segments]))
    k = min(candidate_segment_count, len(segments))
    observation_rows: list[dict[str, Any]] = []
    enriched_observations: list[dict[str, Any]] = []
    valid_observations: list[tuple[dict[str, Any], np.ndarray]] = []
    for observation in model["vegetation_observations"]:
        coords = observation.get("coordinates", [])
        if not coords:
            continue
        xyz = np.asarray(coords[0][:3], dtype=float)
        if np.isfinite(xyz).all():
            valid_observations.append((observation, xyz))

    if valid_observations:
        source_coordinates = np.asarray([item[1] for item in valid_observations], dtype=float)
        projected_x, projected_y = transformer.transform(
            source_coordinates[:, 0], source_coordinates[:, 1]
        )
        observation_points = np.column_stack((projected_x, projected_y, source_coordinates[:, 2]))
        finite_mask = np.isfinite(observation_points).all(axis=1)
        valid_observations = [
            item for item, is_finite in zip(valid_observations, finite_mask) if is_finite
        ]
        observation_points = observation_points[finite_mask]
        _, candidate_indices = midpoint_tree.query(observation_points, k=k)
        candidate_indices = np.asarray(candidate_indices, dtype=int).reshape(len(observation_points), k)

        for (observation, _), point, candidates in zip(
            valid_observations, observation_points, candidate_indices
        ):
            best: tuple[float, dict[str, Any], float, np.ndarray] | None = None
            for candidate_index in candidates:
                segment = segments[int(candidate_index)]
                distance, fraction, closest = _point_segment_distance(
                    point, segment["start"], segment["end"]
                )
                if best is None or distance < best[0]:
                    best = (distance, segment, fraction, closest)
            if best is None:
                continue

            distance, segment, fraction, closest = best
            horizontal = float(np.linalg.norm(point[:2] - closest[:2]))
            vertical = float(abs(point[2] - closest[2]))
            if distance < priority_review_distance_metres:
                priority = "Priority review"
                reason = f"Nearest conductor segment is within {priority_review_distance_metres:g} m"
            elif distance < planned_review_distance_metres:
                priority = "Planned review"
                reason = f"Nearest conductor segment is within {planned_review_distance_metres:g} m"
            else:
                priority = "Monitor"
                reason = f"Nearest conductor segment is at least {planned_review_distance_metres:g} m away"

            row = {
                "vegetation_point_id": str(observation.get("vegetation_point_id", len(observation_rows))),
                "corridor_id": str(observation.get("corridor_id", segment["corridor_id"])),
                "span_id": segment["span_id"],
                "conductor_asset_id": segment["asset_id"],
                "phase": segment["phase"],
                "classification": int(observation.get("classification", -1)),
                "distance_to_conductor_segment_3d_metres": distance,
                "horizontal_separation_metres": horizontal,
                "vertical_separation_source_units": vertical,
                "closest_segment_fraction": fraction,
                "priority": priority,
                "priority_reason": reason,
                "distance_method": f"3D point-to-segment projection; nearest {k} segment midpoints searched",
            }
            observation_rows.append(row)
            enriched = dict(observation)
            enriched.update(row)
            enriched["closest_conductor_point_analysis_crs"] = [float(value) for value in closest]
            enriched_observations.append(enriched)

    observations_frame = pd.DataFrame(observation_rows)
    span_keys = sorted({
        (str(conductor.get("span_id", "")), str(conductor.get("corridor_id", "")))
        for conductor in model["conductors"] if conductor.get("span_id")
    })
    work_rows: list[dict[str, Any]] = []
    for span_id, corridor_id in span_keys:
        group = observations_frame.loc[observations_frame["span_id"] == span_id] if not observations_frame.empty else pd.DataFrame()
        distances = group["distance_to_conductor_segment_3d_metres"] if not group.empty else pd.Series(dtype=float)
        if distances.empty:
            priority, reason = "No observations", "No matched vegetation observations assigned to this span"
            nearest = None
        else:
            nearest = float(distances.min())
            if nearest < priority_review_distance_metres:
                priority, reason = "Priority review", f"Closest observation is within {priority_review_distance_metres:g} m"
            elif nearest < planned_review_distance_metres:
                priority, reason = "Planned review", f"Closest observation is within {planned_review_distance_metres:g} m"
            else:
                priority, reason = "Monitor", f"Closest observation is at least {planned_review_distance_metres:g} m away"
        work_rows.append({
            "work_item_id": f"WORK-{span_id}",
            "corridor_id": corridor_id,
            "span_id": span_id,
            "priority": priority,
            "priority_reason": reason,
            "vegetation_observations": len(group),
            "nearest_conductor_segment_distance_3d_metres": nearest,
            "mean_conductor_segment_distance_3d_metres": float(distances.mean()) if not distances.empty else None,
            "observations_within_priority_review_distance": int((distances < priority_review_distance_metres).sum()),
            "observations_within_planned_review_distance": int((distances < planned_review_distance_metres).sum()),
            "class_3_observations": int((group["classification"] == 3).sum()) if not group.empty else 0,
            "class_4_observations": int((group["classification"] == 4).sum()) if not group.empty else 0,
            "class_5_observations": int((group["classification"] == 5).sum()) if not group.empty else 0,
        })

    priority_order = {"Priority review": 0, "Planned review": 1, "Monitor": 2, "No observations": 3}
    work_rows.sort(key=lambda row: (priority_order[row["priority"]], math.inf if row["nearest_conductor_segment_distance_3d_metres"] is None else row["nearest_conductor_segment_distance_3d_metres"], row["span_id"]))
    for rank, row in enumerate(work_rows, start=1):
        row["work_order"] = rank

    observations_csv = output / "span_clearance_observations.csv"
    pd.DataFrame(observation_rows).to_csv(observations_csv, index=False)
    work_csv = output / "vegetation_work_plan.csv"
    work_frame = pd.DataFrame(work_rows)
    work_frame.to_csv(work_csv, index=False)
    summary_csv = output / "span_risk_summary.csv"
    work_frame.to_csv(summary_csv, index=False)

    assets_path = Path(network_assets_path)
    if not assets_path.is_file():
        raise FileNotFoundError(f"Network assets GeoJSON was not found: {assets_path}")
    assets = gpd.read_file(assets_path)
    if assets.crs is None:
        raise ValueError("Network assets GeoJSON must declare a CRS")
    work_features: list[dict[str, Any]] = []
    for row in work_rows:
        matching = assets.loc[
            (assets.get("span_id", pd.Series(index=assets.index, dtype=object)).astype(str) == row["span_id"])
            & (assets.get("asset_type", pd.Series(index=assets.index, dtype=object)).astype(str) == "overhead_conductor")
        ]
        if matching.empty:
            continue
        representative = matching.iloc[0]
        properties = {key: (None if pd.isna(value) else value) for key, value in row.items()}
        work_features.append({"type": "Feature", "properties": properties, "geometry": representative.geometry})

    work_geojson = output / "vegetation_work_plan.geojson"
    if work_features:
        gpd.GeoDataFrame(
            geometry=[feature["geometry"] for feature in work_features],
            data=[feature["properties"] for feature in work_features],
            crs=assets.crs,
        ).to_file(work_geojson, driver="GeoJSON")
    else:
        work_geojson.write_text('{"type":"FeatureCollection","features":[]}\n', encoding="utf-8")

    summary_json = output / "vegetation_work_plan.json"
    summary_json.write_text(json.dumps({
        "model_type": "illustrative_vegetation_work_plan",
        "safety_notice": "Screening and prioritisation aid only. Not an engineering clearance assessment or operational work instruction.",
        "settings": {
            "priority_review_distance_metres": priority_review_distance_metres,
            "planned_review_distance_metres": planned_review_distance_metres,
            "candidate_segment_count": k,
            "distance_method": "3D point-to-segment projection on candidate conductor segments",
        },
        "span_count": len(work_rows),
        "observation_count": len(observation_rows),
        "priority_counts": {
            priority: sum(row["priority"] == priority for row in work_rows)
            for priority in ("Priority review", "Planned review", "Monitor", "No observations")
        },
        "work_items": work_rows,
    }, indent=2), encoding="utf-8")

    model["vegetation_observations"] = enriched_observations
    model["work_plan"] = {
        "summary_path": work_csv.name,
        "geojson_path": work_geojson.name,
        "priority_review_distance_metres": priority_review_distance_metres,
        "planned_review_distance_metres": planned_review_distance_metres,
        "items": work_rows,
    }
    model_path.write_text(json.dumps(model, indent=2), encoding="utf-8")

    return {
        "observations_csv_path": observations_csv,
        "work_plan_csv_path": work_csv,
        "work_plan_geojson_path": work_geojson,
        "summary_csv_path": summary_csv,
        "summary_json_path": summary_json,
        "span_count": len(work_rows),
        "observation_count": len(observation_rows),
    }
