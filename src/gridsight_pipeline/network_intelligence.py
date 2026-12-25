"""Fuse span clearance, repeat-survey growth and survey completeness evidence.

The resulting score is a transparent portfolio-screening index. It is not a
statutory clearance threshold, engineering risk model or safety determination.
"""
from __future__ import annotations

import json
import math
from pathlib import Path
from typing import Any

import geopandas as gpd
import numpy as np
import pandas as pd


def _read_quality(path: str | Path | None) -> tuple[float | None, list[str]]:
    if path is None:
        return None, ["Survey quality evidence was not supplied"]
    source = Path(path)
    if not source.is_file():
        return None, [f"Survey quality file was not found: {source.name}"]
    try:
        payload = json.loads(source.read_text(encoding="utf-8"))
        score = float(payload["data_quality_score"])
    except (OSError, ValueError, KeyError, TypeError, json.JSONDecodeError):
        return None, ["Survey quality summary could not be interpreted"]
    if not math.isfinite(score) or not 0 <= score <= 100:
        return None, ["Survey quality score is outside the expected 0–100 range"]
    return score, list(payload.get("warnings", []))


def assess_network_vegetation_intelligence(
    work_plan_csv: str | Path,
    work_plan_geojson: str | Path,
    output_dir: str | Path,
    *,
    change_geojson: str | Path | None = None,
    quality_summary_json: str | Path | None = None,
    growth_search_radius_metres: float = 25.0,
) -> dict[str, Path | int | float]:
    """Create per-span screening scores from clearance, growth and quality evidence.

    Growth is associated with the nearest span within the configured radius.
    Positive annualised growth is ranked relatively across the assessed network;
    its source vertical units are preserved and never assumed to be metres.
    Missing evidence is excluded from the weighted score and reported explicitly.
    """
    if not math.isfinite(growth_search_radius_metres) or growth_search_radius_metres <= 0:
        raise ValueError("growth_search_radius_metres must be finite and greater than zero")

    work_csv = Path(work_plan_csv)
    work_geo = Path(work_plan_geojson)
    if not work_csv.is_file() or not work_geo.is_file():
        raise FileNotFoundError("The span work-plan CSV and GeoJSON must both exist")
    work = pd.read_csv(work_csv)
    required = {"span_id", "nearest_conductor_segment_distance_3d_metres", "priority"}
    if not required.issubset(work.columns):
        raise ValueError("Work-plan CSV is missing required span clearance columns")
    if work["span_id"].isna().any() or work["span_id"].astype(str).duplicated().any():
        raise ValueError("Work-plan CSV must contain one unique, non-empty row per span")

    growth_by_span: dict[str, dict[str, Any]] = {}
    growth_rank_by_span: dict[str, float] = {}
    growth_warning: list[str] = []
    if change_geojson is not None:
        change_path = Path(change_geojson)
        if not change_path.is_file():
            growth_warning.append("Repeat-survey change GeoJSON was not found")
        else:
            spans = gpd.read_file(work_geo)
            changes = gpd.read_file(change_path)
            if spans.crs is None or changes.crs is None:
                growth_warning.append("Growth evidence was ignored because a layer has no declared CRS")
            elif spans.empty or changes.empty:
                growth_warning.append("Repeat-survey layer contains no span or change features")
            else:
                metric_crs = spans.estimate_utm_crs()
                if metric_crs is None:
                    growth_warning.append("Growth evidence was ignored because a metric analysis CRS could not be estimated")
                else:
                    spans_metric = spans.to_crs(metric_crs)
                    changes_metric = changes.to_crs(metric_crs)
                    if "span_id" not in spans_metric.columns:
                        raise ValueError("Work-plan GeoJSON is missing span_id attributes")
                    if "annualised_growth_source_units_per_year" not in changes_metric.columns:
                        growth_warning.append("Change GeoJSON has no annualised growth attribute")
                    else:
                        candidates = changes_metric.loc[
                            changes_metric.geometry.notna()
                            & ~changes_metric.geometry.is_empty
                            & changes_metric["annualised_growth_source_units_per_year"].notna()
                        ].copy()
                        if not candidates.empty:
                            candidates["annualised_growth_source_units_per_year"] = pd.to_numeric(
                                candidates["annualised_growth_source_units_per_year"], errors="coerce"
                            )
                            candidates = candidates.loc[
                                np.isfinite(candidates["annualised_growth_source_units_per_year"])
                            ]
                        if not candidates.empty:
                            joined = gpd.sjoin_nearest(
                                candidates,
                                spans_metric[["span_id", "geometry"]],
                                how="inner",
                                max_distance=growth_search_radius_metres,
                                distance_col="span_distance_metres",
                            )
                            joined = joined.loc[
                                joined["annualised_growth_source_units_per_year"] > 0
                            ]
                            for span_id, group in joined.groupby("span_id"):
                                values = group["annualised_growth_source_units_per_year"]
                                growth_by_span[str(span_id)] = {
                                    "positive_growth_cells": int(len(group)),
                                    "maximum_annualised_growth_source_units_per_year": float(values.max()),
                                    "mean_annualised_growth_source_units_per_year": float(values.mean()),
                                    "nearest_growth_cell_distance_metres": float(group["span_distance_metres"].min()),
                                }
                            if growth_by_span:
                                growth_values = pd.Series({
                                    key: value["maximum_annualised_growth_source_units_per_year"]
                                    for key, value in growth_by_span.items()
                                })
                                growth_rank_by_span = growth_values.rank(method="average", pct=True).to_dict()
                            else:
                                growth_warning.append("No positive growth cells were associated with a span")
                        else:
                            growth_warning.append("No usable annualised growth observations were available")

    quality_score, quality_warnings = _read_quality(quality_summary_json)
    rows: list[dict[str, Any]] = []
    for _, source in work.iterrows():
        span_id = str(source["span_id"])
        evidence: dict[str, float] = {}
        components: dict[str, float | None] = {"clearance": None, "growth": None, "survey_quality": None}
        distance = pd.to_numeric(pd.Series([source.get("nearest_conductor_segment_distance_3d_metres")]), errors="coerce").iloc[0]
        if pd.notna(distance) and math.isfinite(float(distance)):
            # A transparent, configurable-style screening curve, not a utility limit.
            components["clearance"] = 50.0 if distance <= 5 else 35.0 if distance <= 10 else 15.0 if distance <= 20 else 0.0
            evidence["clearance"] = components["clearance"]
        if span_id in growth_rank_by_span:
            components["growth"] = float(30.0 * growth_rank_by_span[span_id])
            evidence["growth"] = components["growth"]
        if quality_score is not None:
            components["survey_quality"] = quality_score * 0.20
            evidence["survey_quality"] = components["survey_quality"]

        available_weight = sum({"clearance": 50.0, "growth": 30.0, "survey_quality": 20.0}[key] for key in evidence)
        score = round(sum(evidence.values()) / available_weight * 100.0, 1) if available_weight else None
        missing = [key for key, value in components.items() if value is None]
        if score is None:
            band = "Insufficient evidence"
        elif score >= 70:
            band = "Higher review priority"
        elif score >= 40:
            band = "Moderate review priority"
        else:
            band = "Lower review priority"
        growth = growth_by_span.get(span_id, {})
        rows.append({
            "span_id": span_id,
            "corridor_id": None if pd.isna(source.get("corridor_id")) else str(source.get("corridor_id")),
            "screening_score": score,
            "review_band": band,
            "source_work_plan_priority": source.get("priority"),
            "nearest_conductor_segment_distance_3d_metres": None if pd.isna(distance) else float(distance),
            "clearance_component_0_to_50": components["clearance"],
            "growth_component_0_to_30": components["growth"],
            "survey_quality_component_0_to_20": components["survey_quality"],
            "positive_growth_cells": growth.get("positive_growth_cells", 0),
            "maximum_annualised_growth_source_units_per_year": growth.get("maximum_annualised_growth_source_units_per_year"),
            "mean_annualised_growth_source_units_per_year": growth.get("mean_annualised_growth_source_units_per_year"),
            "nearest_growth_cell_distance_metres": growth.get("nearest_growth_cell_distance_metres"),
            "missing_evidence": "; ".join(missing),
            "evidence_coverage": f"{len(evidence)}/3",
            "score_method": "Available components are weighted by 50% clearance, 30% relative growth and 20% survey completeness, then renormalised",
        })

    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)
    csv_path = output / "network_vegetation_intelligence.csv"
    json_path = output / "network_vegetation_intelligence.json"
    geojson_path = output / "network_vegetation_intelligence.geojson"
    frame = pd.DataFrame(rows).sort_values(
        ["screening_score", "span_id"], ascending=[False, True], na_position="last"
    )
    frame.to_csv(csv_path, index=False)

    source_geo = gpd.read_file(work_geo)
    if not source_geo.empty:
        merged = source_geo.merge(frame, on="span_id", how="left", suffixes=("", "_assessment"))
        merged.to_file(geojson_path, driver="GeoJSON")
    else:
        geojson_path.write_text('{"type":"FeatureCollection","features":[]}\n', encoding="utf-8")

    counts = {
        band: int((frame["review_band"] == band).sum())
        for band in ("Higher review priority", "Moderate review priority", "Lower review priority", "Insufficient evidence")
    }
    summary = {
        "model_type": "gridsight_network_vegetation_intelligence",
        "span_count": len(frame),
        "scored_span_count": int(frame["screening_score"].notna().sum()),
        "review_band_counts": counts,
        "growth_search_radius_metres": growth_search_radius_metres,
        "growth_association_method": "Nearest span geometry in an estimated projected metric CRS",
        "growth_vertical_units": "Source LAS Z units per year; not inferred or converted",
        "score_method": "Available weighted components are renormalised: clearance 50%, relative growth 30%, survey completeness 20%.",
        "quality_score": quality_score,
        "data_quality_warnings": quality_warnings,
        "growth_warnings": growth_warning,
        "limitations": [
            "This is a portfolio-screening index, not an engineering risk score or statutory clearance assessment.",
            "Clearance bands are illustrative and are not calibrated to voltage, asset-owner policy or regulation.",
            "Growth is a relative percentile of positive grid-cell growth, not a prediction of future tree position.",
            "Survey completeness is a global score applied equally to spans; corridor-specific quality is not spatially apportioned.",
            "Missing evidence is excluded from the score and explicitly reported; it must not be interpreted as low risk.",
            "Never use this output to make real-world electrical safety or field-work decisions.",
        ],
        "spans": rows,
    }
    json_path.write_text(json.dumps(summary, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    return {
        "csv_path": csv_path, "geojson_path": geojson_path, "summary_json_path": json_path,
        "span_count": len(frame), "scored_span_count": int(frame["screening_score"].notna().sum()),
    }
