"""Environmental conductor scenarios and span-level comparison outputs.

This is an educational sensitivity model. It is not a conductor mechanics solver.
"""
from __future__ import annotations

import json
import logging
import math
from pathlib import Path
from typing import Any

import numpy as np
import pandas as pd
from pyproj import CRS, Transformer
from scipy.spatial import cKDTree
from shapely.geometry import Point, mapping

LOGGER = logging.getLogger(__name__)


def _scenario_definitions(
    reference_temperature_c: float,
    hot_temperature_c: float,
    wind_speed_mps: float,
    wind_direction_degrees: float,
    thermal_sag_coefficient_metres_per_c: float,
    wind_displacement_coefficient_metres_per_mps2: float,
    combined_tension_factor: float,
) -> list[dict[str, Any]]:
    return [
        {
            "scenario_id": "reference",
            "scenario_name": "Reference conditions",
            "description": "Reference temperature, no wind displacement and nominal tension.",
            "temperature_c": reference_temperature_c,
            "wind_speed_mps": 0.0,
            "wind_direction_degrees": wind_direction_degrees,
            "tension_factor": 1.0,
        },
        {
            "scenario_id": "high_temperature",
            "scenario_name": "High temperature",
            "description": "Elevated temperature increases the illustrative conductor sag.",
            "temperature_c": hot_temperature_c,
            "wind_speed_mps": 0.0,
            "wind_direction_degrees": wind_direction_degrees,
            "tension_factor": 1.0,
        },
        {
            "scenario_id": "high_wind",
            "scenario_name": "High wind",
            "description": "Crosswind displaces the illustrative conductor laterally.",
            "temperature_c": reference_temperature_c,
            "wind_speed_mps": wind_speed_mps,
            "wind_direction_degrees": wind_direction_degrees,
            "tension_factor": 1.0,
        },
        {
            "scenario_id": "combined_stress",
            "scenario_name": "Combined hot and windy",
            "description": "Combines elevated temperature, wind displacement and reduced illustrative tension factor.",
            "temperature_c": hot_temperature_c,
            "wind_speed_mps": wind_speed_mps,
            "wind_direction_degrees": wind_direction_degrees,
            "tension_factor": combined_tension_factor,
        },
    ]


def _scenario_coordinates(
    coordinates: list[list[float]],
    transformer_to_metric: Transformer,
    transformer_to_source: Transformer,
    temperature_delta_c: float,
    wind_speed_mps: float,
    wind_direction_degrees: float,
    tension_factor: float,
    base_sag_metres: float,
    thermal_coefficient: float,
    wind_coefficient: float,
) -> tuple[list[list[float]], np.ndarray]:
    source = np.asarray(coordinates, dtype=float)
    if source.ndim != 2 or source.shape[1] != 3 or len(source) < 2:
        raise ValueError("Every conductor must contain at least two XYZ coordinates")
    mx, my = transformer_to_metric.transform(source[:, 0], source[:, 1])
    metric = np.column_stack((mx, my, source[:, 2]))
    t = np.linspace(0.0, 1.0, len(metric))
    linear_z = metric[0, 2] + (metric[-1, 2] - metric[0, 2]) * t
    existing_sag = np.maximum(0.0, linear_z - metric[:, 2])
    if float(existing_sag.max(initial=0.0)) <= 1e-9:
        existing_sag = 4.0 * base_sag_metres * t * (1.0 - t)
    scenario_sag = (existing_sag + max(0.0, temperature_delta_c) * thermal_coefficient * 4.0 * t * (1.0 - t)) / tension_factor
    wind_displacement = wind_coefficient * wind_speed_mps**2 / tension_factor
    direction = math.radians(wind_direction_degrees)
    metric[:, 0] += wind_displacement * math.sin(direction)
    metric[:, 1] += wind_displacement * math.cos(direction)
    metric[:, 2] = linear_z - scenario_sag
    sx, sy = transformer_to_source.transform(metric[:, 0], metric[:, 1])
    viewer = np.column_stack((sx, sy, metric[:, 2]))
    return viewer.tolist(), metric


def _nearest_polyline_segments(
    observations: np.ndarray,
    segments_start: np.ndarray,
    segments_end: np.ndarray,
    segment_asset_ids: list[str],
    segment_span_ids: list[str],
    segment_corridor_ids: list[str],
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    if len(segments_start) == 0:
        raise ValueError("No conductor line segments are available for scenario assessment")
    vectors = segments_end - segments_start
    lengths_squared = np.einsum("ij,ij->i", vectors, vectors)
    midpoints = (segments_start + segments_end) / 2.0
    tree = cKDTree(midpoints)
    candidate_count = min(12, len(midpoints))
    _, candidate_indices = tree.query(observations, k=candidate_count)
    if candidate_count == 1:
        candidate_indices = np.asarray(candidate_indices).reshape(-1, 1)
    starts = segments_start[candidate_indices]
    candidate_vectors = vectors[candidate_indices]
    candidate_lengths = np.maximum(lengths_squared[candidate_indices], 1e-12)
    offsets = observations[:, None, :] - starts
    fractions = np.clip(
        np.einsum("nki,nki->nk", offsets, candidate_vectors) / candidate_lengths,
        0.0,
        1.0,
    )
    nearest = starts + fractions[:, :, None] * candidate_vectors
    distances = np.linalg.norm(observations[:, None, :] - nearest, axis=2)
    best_column = np.argmin(distances, axis=1)
    rows = np.arange(len(observations))
    best_segments = candidate_indices[rows, best_column]
    return (
        distances[rows, best_column],
        np.asarray(segment_asset_ids, dtype=object)[best_segments],
        np.asarray(segment_span_ids, dtype=object)[best_segments],
        np.asarray(segment_corridor_ids, dtype=object)[best_segments],
    )


def generate_conductor_scenarios(
    network_model_path: str | Path,
    output_dir: str | Path,
    reference_temperature_c: float = 15.0,
    hot_temperature_c: float = 40.0,
    wind_speed_mps: float = 20.0,
    wind_direction_degrees: float = 90.0,
    thermal_sag_coefficient_metres_per_c: float = 0.025,
    wind_displacement_coefficient_metres_per_mps2: float = 0.0025,
    combined_tension_factor: float = 0.9,
    review_distance_metres: float = 5.0,
    monitor_distance_metres: float = 10.0,
) -> dict[str, Path | int | float]:
    """Generate reference, hot, wind and combined conductor scenarios.

    Distances are exact point-to-segment distances against the generated sampled
    conductor polylines, not nearest sampled-point distances or physical catenary
    solutions. Horizontal and vertical units must be compatible with metres.
    """
    numeric = {
        "reference_temperature_c": reference_temperature_c,
        "hot_temperature_c": hot_temperature_c,
        "wind_speed_mps": wind_speed_mps,
        "wind_direction_degrees": wind_direction_degrees,
        "thermal_sag_coefficient_metres_per_c": thermal_sag_coefficient_metres_per_c,
        "wind_displacement_coefficient_metres_per_mps2": wind_displacement_coefficient_metres_per_mps2,
        "combined_tension_factor": combined_tension_factor,
        "review_distance_metres": review_distance_metres,
        "monitor_distance_metres": monitor_distance_metres,
    }
    for name, value in numeric.items():
        if not math.isfinite(value):
            raise ValueError(f"{name} must be finite")
    if hot_temperature_c < reference_temperature_c:
        raise ValueError("hot_temperature_c must not be below reference_temperature_c")
    if wind_speed_mps < 0 or thermal_sag_coefficient_metres_per_c < 0 or wind_displacement_coefficient_metres_per_mps2 < 0:
        raise ValueError("Wind speed and scenario coefficients must be non-negative")
    if combined_tension_factor <= 0:
        raise ValueError("combined_tension_factor must be greater than zero")
    if review_distance_metres <= 0 or monitor_distance_metres <= review_distance_metres:
        raise ValueError("monitor_distance_metres must be greater than review_distance_metres")

    model_path = Path(network_model_path)
    if not model_path.is_file():
        raise FileNotFoundError(f"Network model was not found: {model_path}")
    model = json.loads(model_path.read_text(encoding="utf-8"))
    if model.get("model_type") != "synthetic_overhead_network":
        raise ValueError("The input is not a supported GridSight network model")
    source_crs = model.get("source_point_cloud_crs") or model.get("coordinate_reference_system")
    metric_crs = model.get("analysis_coordinate_reference_system")
    if not source_crs or not metric_crs:
        raise ValueError("Network model must declare source and analysis coordinate reference systems")
    source_crs_obj = CRS.from_user_input(source_crs)
    metric_crs_obj = CRS.from_user_input(metric_crs)
    if not metric_crs_obj.is_projected:
        raise ValueError("Network model analysis CRS must be projected")
    to_metric = Transformer.from_crs(source_crs_obj, metric_crs_obj, always_xy=True)
    to_source = Transformer.from_crs(metric_crs_obj, source_crs_obj, always_xy=True)
    to_wgs84 = Transformer.from_crs(source_crs_obj, CRS.from_epsg(4326), always_xy=True)

    conductors = model.get("conductors", [])
    observations = model.get("vegetation_observations", [])
    if not conductors:
        raise ValueError("Network model contains no conductors")
    observation_xyz = []
    valid_observations = []
    for item in observations:
        coords = item.get("coordinates", [])
        if len(coords) != 1 or len(coords[0]) != 3:
            continue
        x, y = to_metric.transform(float(coords[0][0]), float(coords[0][1]))
        observation_xyz.append([x, y, float(coords[0][2])])
        valid_observations.append(item)
    observation_array = np.asarray(observation_xyz, dtype=float).reshape((-1, 3))

    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)
    model_root = output / "scenario_models"
    model_root.mkdir(parents=True, exist_ok=True)
    scenarios = _scenario_definitions(
        reference_temperature_c, hot_temperature_c, wind_speed_mps,
        wind_direction_degrees, thermal_sag_coefficient_metres_per_c,
        wind_displacement_coefficient_metres_per_mps2, combined_tension_factor,
    )
    observation_rows: list[dict[str, Any]] = []
    comparison_rows: list[dict[str, Any]] = []
    work_plan_rows: list[dict[str, Any]] = []
    geojson_features: list[dict[str, Any]] = []
    manifest_scenarios: list[dict[str, Any]] = []

    for scenario in scenarios:
        scenario_model = json.loads(json.dumps(model))
        scenario_model["scenario"] = {
            **scenario,
            "thermal_sag_coefficient_metres_per_c": thermal_sag_coefficient_metres_per_c,
            "wind_displacement_coefficient_metres_per_mps2": wind_displacement_coefficient_metres_per_mps2,
            "model_notice": "Illustrative sensitivity scenario; not a physical conductor mechanics or safety calculation.",
        }
        segment_starts: list[list[float]] = []
        segment_ends: list[list[float]] = []
        segment_asset_ids: list[str] = []
        segment_span_ids: list[str] = []
        segment_corridor_ids: list[str] = []
        scenario_conductors = []
        for conductor in conductors:
            viewer_coords, metric_coords = _scenario_coordinates(
                conductor["coordinates"], to_metric, to_source,
                scenario["temperature_c"] - reference_temperature_c,
                scenario["wind_speed_mps"], scenario["wind_direction_degrees"],
                scenario["tension_factor"],
                float(model.get("settings", {}).get("conductor_sag_metres", 3.0)),
                thermal_sag_coefficient_metres_per_c,
                wind_displacement_coefficient_metres_per_mps2,
            )
            updated = {**conductor, "coordinates": viewer_coords}
            updated["scenario_sag_max_metres"] = float(
                np.max(np.maximum(0.0, np.linspace(metric_coords[0, 2], metric_coords[-1, 2], len(metric_coords)) - metric_coords[:, 2]))
            )
            scenario_conductors.append(updated)
            for index in range(len(metric_coords) - 1):
                segment_starts.append(metric_coords[index].tolist())
                segment_ends.append(metric_coords[index + 1].tolist())
                segment_asset_ids.append(str(conductor["asset_id"]))
                segment_span_ids.append(str(conductor.get("span_id", conductor["asset_id"])))
                segment_corridor_ids.append(str(conductor.get("corridor_id", "")))
        scenario_model["conductors"] = scenario_conductors

        if len(observation_array):
            distances, nearest_assets, nearest_spans, nearest_corridors = _nearest_polyline_segments(
                observation_array, np.asarray(segment_starts, dtype=float),
                np.asarray(segment_ends, dtype=float), segment_asset_ids,
                segment_span_ids, segment_corridor_ids,
            )
        else:
            distances = np.asarray([], dtype=float)
            nearest_assets = nearest_spans = nearest_corridors = np.asarray([], dtype=object)

        scenario_observations = []
        for index, source in enumerate(valid_observations):
            distance = float(distances[index])
            band = "review" if distance < review_distance_metres else "monitor" if distance < monitor_distance_metres else "outside"
            updated = {
                **source,
                "nearest_conductor_asset_id": str(nearest_assets[index]),
                "nearest_span_id": str(nearest_spans[index]),
                "corridor_id": str(nearest_corridors[index]) or str(source.get("corridor_id", "")),
                "nearest_conductor_distance_3d_metres": distance,
                "scenario_distance_band": band,
                "distance_method": "exact point-to-segment distance on sampled conductor polyline",
                "scenario_id": scenario["scenario_id"],
                "scenario_name": scenario["scenario_name"],
            }
            scenario_observations.append(updated)
            observation_rows.append({
                "scenario_id": scenario["scenario_id"],
                "scenario_name": scenario["scenario_name"],
                "temperature_c": scenario["temperature_c"],
                "wind_speed_mps": scenario["wind_speed_mps"],
                "wind_direction_degrees": scenario["wind_direction_degrees"],
                "tension_factor": scenario["tension_factor"],
                "vegetation_point_id": updated.get("vegetation_point_id", index),
                "corridor_id": updated["corridor_id"],
                "nearest_span_id": updated["nearest_span_id"],
                "nearest_conductor_asset_id": updated["nearest_conductor_asset_id"],
                "nearest_conductor_distance_3d_metres": distance,
                "distance_band": band,
            })
            wx, wy = to_wgs84.transform(float(source["coordinates"][0][0]), float(source["coordinates"][0][1]))
            geojson_features.append({
                "type": "Feature",
                "properties": {key: value for key, value in updated.items() if key != "coordinates"},
                "geometry": mapping(Point(float(wx), float(wy))),
            })
        scenario_model["vegetation_observations"] = scenario_observations
        scenario_model["scenario_summary"] = {
            "vegetation_points_assessed": len(distances),
            "points_in_review_band": int(np.sum(distances < review_distance_metres)),
            "points_in_monitor_band": int(np.sum((distances >= review_distance_metres) & (distances < monitor_distance_metres))),
            "points_outside_monitor_band": int(np.sum(distances >= monitor_distance_metres)),
            "minimum_distance_metres": float(np.min(distances)) if len(distances) else None,
            "median_distance_metres": float(np.median(distances)) if len(distances) else None,
        }

        scenario_dir = model_root / scenario["scenario_id"]
        scenario_dir.mkdir(parents=True, exist_ok=True)
        scenario_model_path = scenario_dir / "network_model.json"
        scenario_model_json = json.dumps(scenario_model, indent=2)
        scenario_model_path.write_text(scenario_model_json, encoding="utf-8")
        flat_model_path = output / f"network_model_{scenario['scenario_id']}.json"
        flat_model_path.write_text(scenario_model_json, encoding="utf-8")
        manifest_scenarios.append({
            **scenario,
            "model_path": str(scenario_model_path.relative_to(output)).replace("\\", "/"),
            "flat_model_file": flat_model_path.name,
            "summary": scenario_model["scenario_summary"],
        })

        rows = [row for row in observation_rows if row["scenario_id"] == scenario["scenario_id"]]
        frame = pd.DataFrame(rows)
        for corridor_id in sorted({str(item.get("corridor_id", "")) for item in rows}):
            corridor_frame = frame.loc[frame["corridor_id"] == corridor_id]
            d = corridor_frame["nearest_conductor_distance_3d_metres"]
            comparison_rows.append({
                **{key: scenario[key] for key in ("scenario_id", "scenario_name", "temperature_c", "wind_speed_mps", "tension_factor")},
                "corridor_id": corridor_id,
                "vegetation_points_assessed": len(corridor_frame),
                "points_within_review_distance": int((d < review_distance_metres).sum()),
                "points_in_monitor_band": int(((d >= review_distance_metres) & (d < monitor_distance_metres)).sum()),
                "minimum_distance_metres": float(d.min()) if len(d) else None,
                "median_distance_metres": float(d.median()) if len(d) else None,
                "p95_distance_metres": float(d.quantile(0.95)) if len(d) else None,
            })
        if not frame.empty:
            grouped = frame.groupby(["corridor_id", "nearest_span_id"], dropna=False)
            for (corridor_id, span_id), group in grouped:
                d = group["nearest_conductor_distance_3d_metres"]
                review_count = int((d < review_distance_metres).sum())
                monitor_count = int(((d >= review_distance_metres) & (d < monitor_distance_metres)).sum())
                work_plan_rows.append({
                    "scenario_id": scenario["scenario_id"],
                    "scenario_name": scenario["scenario_name"],
                    "corridor_id": corridor_id,
                    "span_id": span_id,
                    "vegetation_points_assessed": len(group),
                    "points_within_review_distance": review_count,
                    "points_in_monitor_band": monitor_count,
                    "minimum_distance_metres": float(d.min()),
                    "median_distance_metres": float(d.median()),
                    "priority": "Review" if review_count else "Monitor" if monitor_count else "No proximity flag",
                })

    observation_csv = output / "scenario_clearance_observations.csv"
    comparison_csv = output / "scenario_comparison.csv"
    work_plan_csv = output / "scenario_work_plan.csv"
    observations_geojson = output / "scenario_clearance_observations.geojson"
    manifest_path = output / "conductor_scenarios.json"
    pd.DataFrame(observation_rows).to_csv(observation_csv, index=False)
    comparison_frame = pd.DataFrame(comparison_rows)
    if not comparison_frame.empty:
        reference = comparison_frame.loc[comparison_frame["scenario_id"] == "reference"].set_index("corridor_id")
        comparison_frame["change_in_review_points_vs_reference"] = comparison_frame.apply(
            lambda row: int(row["points_within_review_distance"] - reference.loc[row["corridor_id"], "points_within_review_distance"])
            if row["corridor_id"] in reference.index else 0, axis=1
        )
    comparison_frame.to_csv(comparison_csv, index=False)
    work_plan = pd.DataFrame(work_plan_rows)
    if not work_plan.empty:
        work_plan["_priority_order"] = work_plan["priority"].map({"Review": 0, "Monitor": 1, "No proximity flag": 2})
        work_plan = work_plan.sort_values(["scenario_id", "_priority_order", "minimum_distance_metres"])
        work_plan = work_plan.drop(columns="_priority_order")
    work_plan.to_csv(work_plan_csv, index=False)
    observations_geojson.write_text(json.dumps({
        "type": "FeatureCollection", "name": "scenario_clearance_observations",
        "features": geojson_features,
    }, indent=2), encoding="utf-8")
    manifest_path.write_text(json.dumps({
        "model_type": "gridsight_conductor_scenarios",
        "safety_notice": "Educational sensitivity analysis only. Not certified conductor sag, electrical clearance or vegetation safety assessment.",
        "reference_temperature_c": reference_temperature_c,
        "review_distance_metres": review_distance_metres,
        "monitor_distance_metres": monitor_distance_metres,
        "distance_method": "Exact point-to-segment distance against sampled conductor polylines.",
        "scenarios": manifest_scenarios,
        "outputs": {
            "observations_csv": observation_csv.name,
            "comparison_csv": comparison_csv.name,
            "work_plan_csv": work_plan_csv.name,
            "observations_geojson": observations_geojson.name,
        },
    }, indent=2), encoding="utf-8")
    LOGGER.info("Generated %d conductor scenarios and assessed %d vegetation observations per scenario.", len(scenarios), len(observations))
    return {
        "manifest_path": manifest_path,
        "observations_csv_path": observation_csv,
        "comparison_csv_path": comparison_csv,
        "work_plan_csv_path": work_plan_csv,
        "observations_geojson_path": observations_geojson,
        "scenario_count": len(scenarios),
        "scenario_observation_count": len(observation_rows),
    }
