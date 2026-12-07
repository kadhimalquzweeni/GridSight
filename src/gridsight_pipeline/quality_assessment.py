"""Survey data-quality scoring and evidence warnings for LiDAR corridor analysis.

The score is a transparent completeness index, not a statistical confidence
interval and not a measure of engineering clearance accuracy.
"""
from __future__ import annotations

import json
import logging
import math
from collections import Counter
from pathlib import Path
from typing import Any

import geopandas as gpd
import laspy
import numpy as np
import pandas as pd
import shapely
from pyproj import CRS, Transformer

from gridsight_pipeline.pipeline import CORRIDOR_GEOMETRY_TYPES, _load_vector_dataset

LOGGER = logging.getLogger(__name__)


def _confidence_band(score: float) -> str:
    if score >= 80:
        return "Higher data completeness"
    if score >= 60:
        return "Moderate data completeness"
    return "Lower data completeness"


def _scan_survey(
    point_cloud_path: str | Path,
    corridor_buffer: Any,
    analysis_crs: CRS,
    grid_origin: tuple[float, float],
    grid_cell_size_metres: float,
    chunk_size: int,
    ground_class: int,
    vegetation_classes: tuple[int, ...],
    collect_ground_grid: bool = False,
) -> dict[str, Any]:
    path = Path(point_cloud_path)
    if not path.is_file():
        raise FileNotFoundError(f"Point-cloud file does not exist: {path}")

    class_counts: Counter[int] = Counter()
    points_read = 0
    valid_source_points = 0
    valid_projected_points = 0
    points_in_buffer = 0
    ground_points_in_buffer = 0
    vegetation_points_in_buffer = 0
    ground_cells: dict[tuple[int, int], list[float]] = {}
    source_crs: CRS | None = None
    horizontal_units = "Unspecified"
    horizontal_unit_to_si_factor: float | None = None
    header_point_count = 0
    header_bounds_finite = False
    header_scales_valid = False

    with laspy.open(path) as reader:
        header = reader.header
        header_point_count = int(header.point_count)
        header_scales_valid = bool(np.isfinite(header.scales).all() and (np.asarray(header.scales) > 0).all())
        try:
            source_crs = header.parse_crs()
        except Exception as exc:
            raise ValueError(f"Could not parse LAS/LAZ CRS metadata: {exc}") from exc
        if source_crs is None:
            raise ValueError("LAS/LAZ survey does not declare a coordinate reference system")
        source_crs = CRS.from_user_input(source_crs)
        axes = source_crs.axis_info
        if axes:
            horizontal_units = axes[0].unit_name or "Unspecified"
            horizontal_unit_to_si_factor = axes[0].unit_conversion_factor
        if len(axes) > 1 and axes[1].unit_name:
            horizontal_units = f"{axes[0].unit_name} / {axes[1].unit_name}"
        try:
            mins = np.asarray(header.mins, dtype=float)
            maxs = np.asarray(header.maxs, dtype=float)
            header_bounds_finite = bool(
                np.isfinite(mins).all() and np.isfinite(maxs).all() and (mins <= maxs).all()
            )
        except Exception:
            header_bounds_finite = False

        transformer = Transformer.from_crs(source_crs, analysis_crs, always_xy=True)
        for chunk in reader.chunk_iterator(chunk_size):
            count = len(chunk)
            points_read += count
            classifications = np.asarray(chunk.classification, dtype=np.int64)
            class_counts.update(int(value) for value in classifications)

            x = np.asarray(chunk.x, dtype=float)
            y = np.asarray(chunk.y, dtype=float)
            z = np.asarray(chunk.z, dtype=float)
            finite = np.isfinite(x) & np.isfinite(y) & np.isfinite(z)
            valid_source_points += int(finite.sum())
            if not finite.any():
                continue

            projected_x, projected_y = transformer.transform(x[finite], y[finite])
            projected_x = np.asarray(projected_x, dtype=float)
            projected_y = np.asarray(projected_y, dtype=float)
            projected_valid = np.isfinite(projected_x) & np.isfinite(projected_y)
            valid_projected_points += int(projected_valid.sum())
            if not projected_valid.any():
                continue

            px = projected_x[projected_valid]
            py = projected_y[projected_valid]
            selected_classes = classifications[finite][projected_valid]
            inside = np.asarray(
                shapely.intersects(corridor_buffer, shapely.points(px, py)),
                dtype=bool,
            )
            if not inside.any():
                continue

            points_in_buffer += int(inside.sum())
            local_classes = selected_classes[inside]
            ground_mask = local_classes == ground_class
            vegetation_mask = np.isin(local_classes, vegetation_classes)
            ground_points_in_buffer += int(ground_mask.sum())
            vegetation_points_in_buffer += int(vegetation_mask.sum())

            if collect_ground_grid and ground_mask.any():
                ground_x = px[inside][ground_mask]
                ground_y = py[inside][ground_mask]
                ground_z = z[finite][projected_valid][inside][ground_mask]
                cell_x = np.floor((ground_x - grid_origin[0]) / grid_cell_size_metres).astype(np.int64)
                cell_y = np.floor((ground_y - grid_origin[1]) / grid_cell_size_metres).astype(np.int64)
                cell_ids = np.column_stack((cell_x, cell_y))
                unique_ids, inverse = np.unique(cell_ids, axis=0, return_inverse=True)
                sums = np.bincount(inverse, weights=ground_z)
                counts = np.bincount(inverse)
                for cell, total, cell_count in zip(unique_ids, sums, counts):
                    key = (int(cell[0]), int(cell[1]))
                    existing = ground_cells.get(key)
                    if existing is None:
                        ground_cells[key] = [float(total), int(cell_count)]
                    else:
                        existing[0] += float(total)
                        existing[1] += int(cell_count)

    return {
        "path": path,
        "header_point_count": header_point_count,
        "points_read": points_read,
        "valid_source_points": valid_source_points,
        "valid_projected_points": valid_projected_points,
        "class_counts": dict(sorted(class_counts.items())),
        "unclassified_points": int(class_counts.get(0, 0)),
        "classified_points": int(points_read - class_counts.get(0, 0)),
        "points_in_corridor_buffer": points_in_buffer,
        "ground_points_in_corridor_buffer": ground_points_in_buffer,
        "vegetation_points_in_corridor_buffer": vegetation_points_in_buffer,
        "source_crs": source_crs,
        "horizontal_units": horizontal_units,
        "horizontal_unit_to_si_factor": horizontal_unit_to_si_factor,
        "header_bounds_finite": header_bounds_finite,
        "header_scales_valid": header_scales_valid,
        "ground_cells": ground_cells,
    }


def _ground_reference_metrics(corridor_summary_path: Path) -> tuple[int, int, list[dict[str, Any]]]:
    if not corridor_summary_path.is_file():
        return 0, 0, []
    frame = pd.read_csv(corridor_summary_path)
    required = {"points_with_ground_reference", "ground_reference_missing_points"}
    if not required.issubset(frame.columns):
        return 0, 0, []
    frame["points_with_ground_reference"] = pd.to_numeric(
        frame["points_with_ground_reference"], errors="coerce"
    ).fillna(0)
    frame["ground_reference_missing_points"] = pd.to_numeric(
        frame["ground_reference_missing_points"], errors="coerce"
    ).fillna(0)
    referenced = int(frame["points_with_ground_reference"].sum())
    missing = int(frame["ground_reference_missing_points"].sum())
    rows = frame.to_dict(orient="records")
    return referenced, missing, rows


def _cell_means(cells: dict[tuple[int, int], list[float]]) -> dict[tuple[int, int], float]:
    return {
        key: float(values[0] / values[1])
        for key, values in cells.items()
        if values[1] > 0
    }


def _apply_quality_to_work_plan(
    output: Path,
    corridor_quality: list[dict[str, Any]],
    overall: dict[str, Any],
) -> None:
    quality_by_id = {
        str(row["corridor_id"]): row
        for row in corridor_quality
        if row.get("corridor_id") is not None
    }
    if not quality_by_id:
        return

    work_csv = output / "vegetation_work_plan.csv"
    if work_csv.is_file():
        work = pd.read_csv(work_csv)
        if "corridor_id" in work.columns:
            work["corridor_id"] = work["corridor_id"].astype(str)
            work["data_quality_score"] = work["corridor_id"].map(
                lambda key: quality_by_id.get(key, {}).get("data_quality_score", overall["data_quality_score"])
            )
            work["data_confidence_band"] = work["corridor_id"].map(
                lambda key: quality_by_id.get(key, {}).get("data_confidence_band", overall["data_confidence_band"])
            )
            work["data_quality_warnings"] = work["corridor_id"].map(
                lambda key: " | ".join(quality_by_id.get(key, {}).get("warnings", overall["warnings"]))
            )
            work.to_csv(work_csv, index=False)
            work.to_csv(output / "span_risk_summary.csv", index=False)

    observations_csv = output / "span_clearance_observations.csv"
    if observations_csv.is_file():
        try:
            observations = pd.read_csv(observations_csv)
        except pd.errors.EmptyDataError:
            observations = pd.DataFrame()
        if "corridor_id" in observations.columns:
            observations["corridor_id"] = observations["corridor_id"].astype(str)
            observations["data_quality_score"] = observations["corridor_id"].map(
                lambda key: quality_by_id.get(key, {}).get("data_quality_score", overall["data_quality_score"])
            )
            observations["data_confidence_band"] = observations["corridor_id"].map(
                lambda key: quality_by_id.get(key, {}).get("data_confidence_band", overall["data_confidence_band"])
            )
            observations["data_quality_warnings"] = observations["corridor_id"].map(
                lambda key: " | ".join(quality_by_id.get(key, {}).get("warnings", overall["warnings"]))
            )
            observations.to_csv(observations_csv, index=False)

    work_geojson = output / "vegetation_work_plan.geojson"
    if work_geojson.is_file():
        geo = gpd.read_file(work_geojson)
        if "corridor_id" in geo.columns:
            geo["corridor_id"] = geo["corridor_id"].astype(str)
            for field in ("data_quality_score", "data_confidence_band"):
                geo[field] = geo["corridor_id"].map(
                    lambda key: quality_by_id.get(key, {}).get(field, overall[field])
                )
            geo["data_quality_warnings"] = geo["corridor_id"].map(
                lambda key: " | ".join(quality_by_id.get(key, {}).get("warnings", overall["warnings"]))
            )
            geo.to_file(work_geojson, driver="GeoJSON")

    work_json = output / "vegetation_work_plan.json"
    if work_json.is_file():
        model = json.loads(work_json.read_text(encoding="utf-8"))
        for item in model.get("work_items", []):
            quality = quality_by_id.get(str(item.get("corridor_id", "")), overall)
            item["data_quality_score"] = quality["data_quality_score"]
            item["data_confidence_band"] = quality["data_confidence_band"]
            item["data_quality_warnings"] = quality["warnings"]
        model["data_quality_summary"] = {
            "data_quality_score": overall["data_quality_score"],
            "data_confidence_band": overall["data_confidence_band"],
            "warnings": overall["warnings"],
        }
        work_json.write_text(json.dumps(model, indent=2), encoding="utf-8")

    network_json = output / "network_model.json"
    if network_json.is_file():
        network = json.loads(network_json.read_text(encoding="utf-8"))
        network["data_quality"] = {
            "data_quality_score": overall["data_quality_score"],
            "data_confidence_band": overall["data_confidence_band"],
            "warnings": overall["warnings"],
        }
        for observation in network.get("vegetation_observations", []):
            quality = quality_by_id.get(str(observation.get("corridor_id", "")), overall)
            observation["data_quality_score"] = quality["data_quality_score"]
            observation["data_confidence_band"] = quality["data_confidence_band"]
            observation["data_quality_warnings"] = quality["warnings"]
        if isinstance(network.get("work_plan"), dict):
            for item in network["work_plan"].get("items", []):
                quality = quality_by_id.get(str(item.get("corridor_id", "")), overall)
                item["data_quality_score"] = quality["data_quality_score"]
                item["data_confidence_band"] = quality["data_confidence_band"]
                item["data_quality_warnings"] = quality["warnings"]
        network_json.write_text(json.dumps(network, indent=2), encoding="utf-8")


def assess_survey_quality(
    corridor_path: str | Path,
    point_cloud_path: str | Path,
    output_dir: str | Path,
    buffer_metres: float = 25.0,
    grid_cell_size_metres: float = 10.0,
    chunk_size: int = 100_000,
    ground_class: int = 2,
    vegetation_classes: tuple[int, ...] = (3, 4, 5),
    confirm_vertical_reference: bool = False,
    baseline_point_cloud_path: str | Path | None = None,
    confirm_vertical_reference_compatibility: bool = False,
    alignment_threshold_source_units: float = 0.5,
) -> dict[str, Any]:
    """Assess survey completeness and optionally compare repeat-survey ground grids."""
    numeric = {
        "buffer_metres": buffer_metres,
        "grid_cell_size_metres": grid_cell_size_metres,
        "alignment_threshold_source_units": alignment_threshold_source_units,
    }
    for name, value in numeric.items():
        if not math.isfinite(value) or value <= 0:
            raise ValueError(f"{name} must be a finite number greater than zero")
    if chunk_size <= 0:
        raise ValueError("chunk_size must be greater than zero")
    if not 0 <= ground_class <= 255:
        raise ValueError("ground_class must be between 0 and 255")
    if not vegetation_classes or len(set(vegetation_classes)) != len(vegetation_classes):
        raise ValueError("vegetation_classes must contain unique classification codes")
    if any(value < 0 or value > 255 for value in vegetation_classes):
        raise ValueError("vegetation_classes must be between 0 and 255")

    corridor, _ = _load_vector_dataset(corridor_path, "Corridor", CORRIDOR_GEOMETRY_TYPES)
    analysis_crs = corridor.estimate_utm_crs()
    if analysis_crs is None:
        raise ValueError("Could not determine a local metric CRS for survey quality analysis")
    corridor_metric = corridor.to_crs(analysis_crs)
    buffers = corridor_metric.geometry.buffer(buffer_metres)
    corridor_buffer = shapely.union_all(buffers.array)
    if corridor_buffer.is_empty:
        raise ValueError("Corridor buffer is empty")
    min_x, min_y, _, _ = corridor_buffer.bounds
    grid_origin = (float(min_x), float(min_y))
    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)

    current = _scan_survey(
        point_cloud_path, corridor_buffer, CRS.from_user_input(analysis_crs),
        grid_origin, grid_cell_size_metres, chunk_size, ground_class,
        tuple(vegetation_classes), collect_ground_grid=True,
    )
    expected_cells = max(1, int(math.ceil(float(corridor_buffer.area) / (grid_cell_size_metres ** 2))))
    current_ground_cells = _cell_means(current["ground_cells"])
    occupied_cells = len(current_ground_cells)
    ground_grid_coverage = min(1.0, occupied_cells / expected_cells)

    corridor_summary_path = output / "corridor_lidar_summary.csv"
    referenced, missing, corridor_rows = _ground_reference_metrics(corridor_summary_path)
    reference_total = referenced + missing
    ground_reference_coverage = referenced / reference_total if reference_total else 0.0
    total_points = max(1, current["points_read"])
    valid_ratio = current["valid_projected_points"] / total_points
    classification_ratio = current["classified_points"] / total_points
    crs_score = 15.0 if current["source_crs"] is not None else 0.0
    valid_score = 20.0 * min(1.0, valid_ratio)
    classification_score = 15.0 * min(1.0, classification_ratio)
    reference_score = 25.0 * min(1.0, ground_reference_coverage)
    grid_score = 15.0 * ground_grid_coverage
    vertical_score = 10.0 if confirm_vertical_reference else 0.0
    score = round(crs_score + valid_score + classification_score + reference_score + grid_score + vertical_score, 1)

    warnings: list[str] = []
    if current["points_read"] != current["header_point_count"]:
        warnings.append("LAS header point count does not match the number of records read")
    if not current["header_scales_valid"]:
        warnings.append("LAS header coordinate scales are missing, non-finite or non-positive")
    if not current["header_bounds_finite"]:
        warnings.append("LAS header coordinate bounds are missing or non-finite")
    if valid_ratio < 0.999:
        warnings.append(f"{current['points_read'] - current['valid_projected_points']} point records have invalid or untransformable coordinates")
    if classification_ratio < 0.8:
        warnings.append(f"{current['unclassified_points']} points use LAS classification 0 (unclassified)")
    if not any(current["class_counts"].get(code, 0) for code in vegetation_classes):
        warnings.append("No configured vegetation classifications were found in the source survey")
    if current["ground_points_in_corridor_buffer"] == 0:
        warnings.append("No ground-class returns were found inside the corridor buffer")
    if ground_grid_coverage < 0.25:
        warnings.append("Ground-return spatial coverage is sparse relative to the corridor buffer grid")
    if reference_total == 0:
        warnings.append("Ground-reference coverage could not be assessed from the corridor LiDAR summary")
    elif ground_reference_coverage < 0.8:
        warnings.append(f"Only {ground_reference_coverage:.1%} of matched vegetation observations have a nearby ground reference")
    if not confirm_vertical_reference:
        warnings.append("Vertical units and datum have not been confirmed by the data provider")
    if current["horizontal_unit_to_si_factor"] is None:
        warnings.append("Horizontal source coordinate units could not be determined from CRS metadata")

    baseline_alignment: dict[str, Any] = {"status": "Not requested"}
    if baseline_point_cloud_path is not None:
        if not confirm_vertical_reference_compatibility:
            baseline_alignment = {
                "status": "Not assessed",
                "reason": "Baseline/current vertical units and datum compatibility were not explicitly confirmed",
            }
            warnings.append("Repeat-survey ground alignment was not assessed because vertical compatibility was not confirmed")
        else:
            baseline = _scan_survey(
                baseline_point_cloud_path, corridor_buffer, CRS.from_user_input(analysis_crs),
                grid_origin, grid_cell_size_metres, chunk_size, ground_class,
                tuple(vegetation_classes), collect_ground_grid=True,
            )
            baseline_cells = _cell_means(baseline["ground_cells"])
            baseline_valid_ratio = baseline["valid_projected_points"] / max(1, baseline["points_read"])
            baseline_classification_ratio = baseline["classified_points"] / max(1, baseline["points_read"])
            if baseline_valid_ratio < 0.999:
                warnings.append(
                    f"Baseline survey has {baseline['points_read'] - baseline['valid_projected_points']} invalid or untransformable point records"
                )
            if baseline_classification_ratio < 0.8:
                warnings.append(
                    f"Baseline survey has {baseline['unclassified_points']} unclassified point records"
                )
            if baseline["ground_points_in_corridor_buffer"] == 0:
                warnings.append("Baseline survey has no ground-class returns inside the corridor buffer")
            shared = set(current_ground_cells) & set(baseline_cells)
            union = set(current_ground_cells) | set(baseline_cells)
            overlap_ratio = len(shared) / len(union) if union else 0.0
            differences = np.asarray(
                [current_ground_cells[key] - baseline_cells[key] for key in shared],
                dtype=float,
            )
            if len(differences):
                absolute = np.abs(differences)
                median_signed = float(np.median(differences))
                median_absolute = float(np.median(absolute))
                percentile_95 = float(np.percentile(absolute, 95))
            else:
                median_signed = median_absolute = percentile_95 = None
            baseline_alignment = {
                "status": "Assessed" if len(shared) else "Insufficient overlap",
                "baseline_file": Path(baseline_point_cloud_path).name,
                "baseline_horizontal_crs": str(baseline["source_crs"]),
                "current_horizontal_crs": str(current["source_crs"]),
                "horizontal_crs_equivalent": bool(baseline["source_crs"].equals(current["source_crs"])),
                "baseline_points_read": baseline["points_read"],
                "baseline_valid_coordinate_ratio": round(baseline_valid_ratio, 6),
                "baseline_classification_completeness_ratio": round(baseline_classification_ratio, 6),
                "baseline_ground_points_in_corridor_buffer": baseline["ground_points_in_corridor_buffer"],
                "shared_ground_grid_cells": len(shared),
                "baseline_ground_grid_cells": len(baseline_cells),
                "current_ground_grid_cells": len(current_ground_cells),
                "ground_grid_overlap_ratio": round(overlap_ratio, 4),
                "median_signed_ground_difference_source_units": median_signed,
                "median_absolute_ground_difference_source_units": median_absolute,
                "p95_absolute_ground_difference_source_units": percentile_95,
                "threshold_source_units": alignment_threshold_source_units,
                "method": "Difference between mean ground-return elevations in shared fixed horizontal grid cells",
            }
            if not len(shared) or overlap_ratio < 0.5:
                warnings.append("Repeat surveys have limited overlap between occupied ground grid cells")
            if median_absolute is not None and median_absolute > alignment_threshold_source_units:
                warnings.append(
                    f"Median absolute ground-surface difference ({median_absolute:.3f} source units) exceeds the configured review threshold"
                )

    overall = {
        "data_quality_score": score,
        "data_confidence_band": _confidence_band(score),
        "warnings": warnings,
    }

    per_corridor: list[dict[str, Any]] = []
    for row in corridor_rows:
        corridor_id = str(row.get("corridor_id", ""))
        local_referenced = int(row.get("points_with_ground_reference") or 0)
        local_missing = int(row.get("ground_reference_missing_points") or 0)
        local_total = local_referenced + local_missing
        local_coverage = local_referenced / local_total if local_total else 0.0
        local_reference_score = 25.0 * min(1.0, local_coverage)
        local_score = round(crs_score + valid_score + classification_score + local_reference_score + grid_score + vertical_score, 1)
        local_warnings = list(warnings)
        if local_total == 0:
            local_warnings.append("No matched vegetation observations were available for corridor-specific ground-reference assessment")
        elif local_coverage < 0.8:
            local_warnings.append(f"Ground-reference coverage for this corridor is {local_coverage:.1%}")
        per_corridor.append({
            "corridor_id": corridor_id,
            "vegetation_points_within_buffer": int(row.get("vegetation_points_within_buffer") or 0),
            "points_with_ground_reference": local_referenced,
            "ground_reference_missing_points": local_missing,
            "ground_reference_coverage": round(local_coverage, 4),
            "vegetation_points_per_hectare": row.get("vegetation_points_per_hectare"),
            "data_quality_score": local_score,
            "data_confidence_band": _confidence_band(local_score),
            "warnings": local_warnings,
        })

    quality_csv = output / "survey_quality_by_corridor.csv"
    quality_frame = pd.DataFrame(per_corridor)
    if not quality_frame.empty:
        quality_frame["warnings"] = quality_frame["warnings"].map(lambda values: " | ".join(values))
    quality_frame.to_csv(quality_csv, index=False)

    component_rows = [
        {"component": "Horizontal CRS metadata", "score": crs_score, "maximum": 15.0, "evidence": str(current["source_crs"])},
        {"component": "Valid and transformable coordinates", "score": round(valid_score, 2), "maximum": 20.0, "evidence": f"{valid_ratio:.2%} of source records"},
        {"component": "Classification completeness", "score": round(classification_score, 2), "maximum": 15.0, "evidence": f"{classification_ratio:.2%} non-zero classifications"},
        {"component": "Ground-reference coverage", "score": round(reference_score, 2), "maximum": 25.0, "evidence": f"{ground_reference_coverage:.2%} of matched vegetation observations"},
        {"component": "Ground grid distribution", "score": round(grid_score, 2), "maximum": 15.0, "evidence": f"{occupied_cells} occupied / {expected_cells} estimated cells"},
        {"component": "Vertical reference confirmation", "score": vertical_score, "maximum": 10.0, "evidence": "User confirmed" if confirm_vertical_reference else "Not confirmed"},
    ]
    summary = {
        "model_type": "gridsight_survey_quality",
        "data_quality_score": score,
        "data_confidence_band": _confidence_band(score),
        "score_interpretation": "A weighted data-completeness index; not a statistical confidence value or a prediction of clearance accuracy.",
        "score_components": component_rows,
        "survey": {
            "file": current["path"].name,
            "header_point_count": current["header_point_count"],
            "points_read": current["points_read"],
            "valid_source_points": current["valid_source_points"],
            "valid_projected_points": current["valid_projected_points"],
            "valid_coordinate_ratio": round(valid_ratio, 6),
            "unclassified_points": current["unclassified_points"],
            "classification_completeness_ratio": round(classification_ratio, 6),
            "class_counts": current["class_counts"],
            "points_in_corridor_buffer": current["points_in_corridor_buffer"],
            "vegetation_points_in_corridor_buffer": current["vegetation_points_in_corridor_buffer"],
            "ground_points_in_corridor_buffer": current["ground_points_in_corridor_buffer"],
            "ground_points_per_hectare": round(current["ground_points_in_corridor_buffer"] / max(float(corridor_buffer.area) / 10_000, 1e-12), 2),
            "ground_grid_cell_size_metres": grid_cell_size_metres,
            "occupied_ground_grid_cells": occupied_cells,
            "estimated_grid_cells_in_buffer": expected_cells,
            "ground_grid_coverage_ratio": round(ground_grid_coverage, 6),
            "ground_reference_observations": referenced,
            "ground_reference_missing_observations": missing,
            "ground_reference_coverage_ratio": round(ground_reference_coverage, 6),
            "horizontal_crs": str(current["source_crs"]),
            "horizontal_units": current["horizontal_units"],
            "horizontal_unit_to_si_factor": current["horizontal_unit_to_si_factor"],
            "vertical_reference_confirmed_by_user": confirm_vertical_reference,
            "header_scales_valid": current["header_scales_valid"],
            "header_bounds_finite": current["header_bounds_finite"],
            "analysis_crs": str(analysis_crs),
            "corridor_buffer_area_hectares": round(float(corridor_buffer.area) / 10_000, 4),
        },
        "baseline_alignment": baseline_alignment,
        "warnings": warnings,
        "limitations": [
            "The score is a heuristic completeness index, not a statistical confidence measure.",
            "Ground grid coverage is estimated from occupied cells divided by corridor-buffer area in grid-cell units.",
            "Ground surface comparison uses mean elevations in shared fixed horizontal cells and cannot independently prove survey registration.",
            "LAS vertical units and vertical datum are not inferred from the header.",
            "A user confirmation records an assertion; it does not validate source metadata.",
            "Educational prototype only; never use this output for engineering clearance or electrical safety decisions.",
        ],
    }
    summary_json = output / "survey_quality_summary.json"
    summary_json.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    component_csv = output / "survey_quality_components.csv"
    pd.DataFrame(component_rows).to_csv(component_csv, index=False)
    overview_csv = output / "survey_quality_overview.csv"
    pd.DataFrame([{
        "data_quality_score": score,
        "data_confidence_band": _confidence_band(score),
        "warning_count": len(warnings),
        "points_read": current["points_read"],
        "valid_coordinate_ratio": round(valid_ratio, 6),
        "classification_completeness_ratio": round(classification_ratio, 6),
        "ground_reference_coverage_ratio": round(ground_reference_coverage, 6),
        "ground_grid_coverage_ratio": round(ground_grid_coverage, 6),
        "vertical_reference_confirmed": confirm_vertical_reference,
        "baseline_alignment_status": baseline_alignment.get("status"),
        "baseline_median_absolute_ground_difference_source_units": baseline_alignment.get("median_absolute_ground_difference_source_units"),
    }]).to_csv(overview_csv, index=False)
    _apply_quality_to_work_plan(output, per_corridor, overall)

    LOGGER.info(
        "Survey quality: %.1f/100 (%s); %d warnings",
        score, _confidence_band(score), len(warnings),
    )
    return {
        "summary_json_path": summary_json,
        "corridor_csv_path": quality_csv,
        "components_csv_path": component_csv,
        "overview_csv_path": overview_csv,
        "data_quality_score": score,
        "data_confidence_band": _confidence_band(score),
        "warning_count": len(warnings),
        "baseline_alignment": baseline_alignment,
    }
