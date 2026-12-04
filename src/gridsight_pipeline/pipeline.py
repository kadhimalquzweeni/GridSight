"""Core geospatial corridor analysis operations."""

from __future__ import annotations

import logging
import math
from pathlib import Path

import geopandas as gpd
import pandas as pd

LOGGER = logging.getLogger(__name__)

CORRIDOR_GEOMETRY_TYPES = {"LineString", "MultiLineString"}
VEGETATION_GEOMETRY_TYPES = {"Point", "MultiPoint"}


def _load_vector_dataset(
    file_path: str | Path,
    dataset_name: str,
    allowed_geometry_types: set[str],
) -> tuple[gpd.GeoDataFrame, dict[str, int]]:
    """Load a vector file and remove unusable or unexpected geometries."""
    path = Path(file_path)
    if not path.is_file():
        raise FileNotFoundError(f"{dataset_name} file does not exist: {path}")

    try:
        dataset = gpd.read_file(path)
    except Exception as exc:
        raise ValueError(f"Could not read {dataset_name} file '{path}': {exc}") from exc

    if dataset.empty:
        raise ValueError(f"{dataset_name} dataset contains no features")
    if dataset.crs is None:
        raise ValueError(f"{dataset_name} dataset must define a coordinate reference system")

    geometry = dataset.geometry
    non_empty = (geometry.notna() & ~geometry.is_empty).fillna(False)
    valid = (non_empty & geometry.is_valid).fillna(False)
    supported = (valid & geometry.geom_type.isin(allowed_geometry_types)).fillna(False)

    counts = {
        "features_read": len(dataset),
        "missing_or_empty_geometries": len(dataset) - int(non_empty.sum()),
        "invalid_geometries": int(non_empty.sum()) - int(valid.sum()),
        "unsupported_geometry_types": int(valid.sum()) - int(supported.sum()),
        "features_used": int(supported.sum()),
    }

    cleaned = dataset.loc[supported].copy()
    if cleaned.empty:
        expected = ", ".join(sorted(allowed_geometry_types))
        raise ValueError(
            f"{dataset_name} dataset has no usable geometries. "
            f"Expected geometry types: {expected}"
        )

    discarded = counts["features_read"] - counts["features_used"]
    if discarded:
        LOGGER.warning(
            "%s: discarded %d of %d features "
            "(%d missing/empty, %d invalid, %d unsupported geometry type).",
            dataset_name,
            discarded,
            counts["features_read"],
            counts["missing_or_empty_geometries"],
            counts["invalid_geometries"],
            counts["unsupported_geometry_types"],
        )

    return cleaned, counts


def _unique_column_name(frame: gpd.GeoDataFrame, base_name: str) -> str:
    """Return a generated column name that does not overwrite input attributes."""
    candidate = base_name
    while candidate in frame.columns:
        candidate = f"_{candidate}"
    return candidate


def analyse_corridor(
    corridor_path: str | Path,
    vegetation_path: str | Path,
    output_dir: str | Path,
    buffer_meters: float = 25.0,
) -> tuple[Path, Path, int]:
    """Find vegetation observations inside an illustrative corridor buffer.

    Corridor inputs must contain LineString or MultiLineString features.
    Vegetation inputs must contain Point or MultiPoint features. Both inputs
    need a defined CRS; vegetation is reprojected to the corridor's local UTM
    CRS before the distance-based analysis.

    This is a learning demonstration, not an engineering clearance calculation.
    """
    if not math.isfinite(buffer_meters) or buffer_meters <= 0:
        raise ValueError("buffer_meters must be a finite number greater than zero")

    corridor, corridor_quality = _load_vector_dataset(
        corridor_path, "Corridor", CORRIDOR_GEOMETRY_TYPES
    )
    vegetation, vegetation_quality = _load_vector_dataset(
        vegetation_path, "Vegetation", VEGETATION_GEOMETRY_TYPES
    )

    source_crs = corridor.crs
    metric_crs = corridor.estimate_utm_crs()
    if metric_crs is None:
        raise ValueError("Could not determine a suitable projected CRS for corridor data")

    corridor_metric = corridor.to_crs(metric_crs).reset_index(drop=True)
    vegetation_metric = vegetation.to_crs(metric_crs)

    if "corridor_id" in corridor_metric.columns:
        raw_corridor_ids = corridor_metric["corridor_id"].tolist()
    else:
        raw_corridor_ids = [None] * len(corridor_metric)

    corridor_ids = [
        str(value) if pd.notna(value) else f"CORRIDOR-{index + 1:04d}"
        for index, value in enumerate(raw_corridor_ids)
    ]

    feature_id_column = _unique_column_name(
        vegetation_metric, "gridsight_corridor_feature_id"
    )
    corridor_id_column = _unique_column_name(
        vegetation_metric, "gridsight_corridor_id"
    )

    buffers = gpd.GeoDataFrame(
        {
            feature_id_column: range(len(corridor_metric)),
            corridor_id_column: corridor_ids,
        },
        geometry=corridor_metric.geometry.buffer(buffer_meters),
        crs=metric_crs,
    )

    matches = gpd.sjoin(
        vegetation_metric,
        buffers[[feature_id_column, corridor_id_column, "geometry"]],
        how="inner",
        predicate="intersects",
    ).drop(columns=["index_right"], errors="ignore")

    rename_columns = {
        feature_id_column: _unique_column_name(vegetation_metric, "matched_corridor_feature_id"),
        corridor_id_column: _unique_column_name(vegetation_metric, "matched_corridor_id"),
    }
    matches = matches.rename(columns=rename_columns)
    matched_feature_column = rename_columns[feature_id_column]
    from gridsight_pipeline.spatial_analysis import add_corridor_proximity_metrics
    matches = add_corridor_proximity_metrics(matches, corridor_metric, matched_feature_column)

    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)
    geojson_path = output / "nearby_vegetation.geojson"
    csv_path = output / "summary.csv"

    # GeoJSON uses WGS 84 coordinates regardless of the input CRS.
    if matches.empty:
        geojson_path.write_text(
            '{"type": "FeatureCollection", "features": []}\n',
            encoding="utf-8",
        )
    else:
        matches.to_crs("EPSG:4326").to_file(geojson_path, driver="GeoJSON")

    summary = {
        "corridor_features_read": corridor_quality["features_read"],
        "corridor_features_used": corridor_quality["features_used"],
        "corridor_features_discarded": (
            corridor_quality["features_read"] - corridor_quality["features_used"]
        ),
        "corridor_missing_or_empty_geometries": corridor_quality[
            "missing_or_empty_geometries"
        ],
        "corridor_invalid_geometries": corridor_quality["invalid_geometries"],
        "corridor_unsupported_geometry_types": corridor_quality[
            "unsupported_geometry_types"
        ],
        "vegetation_features_read": vegetation_quality["features_read"],
        "vegetation_features_used": vegetation_quality["features_used"],
        "vegetation_features_discarded": (
            vegetation_quality["features_read"] - vegetation_quality["features_used"]
        ),
        "vegetation_missing_or_empty_geometries": vegetation_quality[
            "missing_or_empty_geometries"
        ],
        "vegetation_invalid_geometries": vegetation_quality["invalid_geometries"],
        "vegetation_unsupported_geometry_types": vegetation_quality[
            "unsupported_geometry_types"
        ],
        "observations_within_buffer": len(matches),
        "buffer_distance_metres": buffer_meters,
        "source_crs": str(source_crs),
        "analysis_crs": str(metric_crs),
        "output_crs": "EPSG:4326",
        "nearest_corridor_distance_metres": float(matches["distance_to_corridor_metres"].min()) if not matches.empty else None,
        "mean_corridor_distance_metres": float(matches["distance_to_corridor_metres"].mean()) if not matches.empty else None,
        "observations_0_to_5m": int((matches["distance_band"] == "0-5 m").sum()),
        "observations_5_to_10m": int((matches["distance_band"] == "5-10 m").sum()),
        "observations_10_to_25m": int((matches["distance_band"] == "10-25 m").sum()),
        "observations_25_plus_m": int((matches["distance_band"] == "25+ m").sum()),
    }
    pd.DataFrame([summary]).to_csv(csv_path, index=False)

    grouped_matches = {
        int(feature_id): group
        for feature_id, group in matches.groupby(matched_feature_column)
    } if not matches.empty else {}
    corridor_rows: list[dict[str, object]] = []
    for feature_id, corridor_feature in corridor_metric.iterrows():
        corridor_matches = grouped_matches.get(feature_id)
        distances = corridor_matches["distance_to_corridor_metres"] if corridor_matches is not None else pd.Series(dtype="float64")
        bands = corridor_matches["distance_band"] if corridor_matches is not None else pd.Series(dtype="object")
        corridor_rows.append({
            "corridor_feature_id": feature_id,
            "corridor_id": corridor_ids[feature_id],
            "corridor_length_metres": float(corridor_feature.geometry.length),
            "observations_within_buffer": 0 if corridor_matches is None else len(corridor_matches),
            "nearest_observation_distance_metres": float(distances.min()) if not distances.empty else None,
            "mean_observation_distance_metres": float(distances.mean()) if not distances.empty else None,
            "observations_0_to_5m": int((bands == "0-5 m").sum()),
            "observations_5_to_10m": int((bands == "5-10 m").sum()),
            "observations_10_to_25m": int((bands == "10-25 m").sum()),
            "observations_25_plus_m": int((bands == "25+ m").sum()),
        })
    corridor_summary_path = output / "corridor_summary.csv"
    pd.DataFrame(corridor_rows).to_csv(corridor_summary_path, index=False)

    LOGGER.info(
        "Processed %d corridor features and %d vegetation features; %d observations matched.",
        corridor_quality["features_used"],
        vegetation_quality["features_used"],
        len(matches),
    )
    return geojson_path, csv_path, len(matches)
