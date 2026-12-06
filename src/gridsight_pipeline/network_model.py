"""Synthetic overhead-network modelling and illustrative 3D vegetation proximity.

All dimensions and results are educational examples, not engineering design data.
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
from pyproj import Transformer
from scipy.spatial import cKDTree
from shapely.geometry import LineString, MultiLineString
from shapely.ops import linemerge

from gridsight_pipeline.pipeline import CORRIDOR_GEOMETRY_TYPES, _load_vector_dataset

LOGGER = logging.getLogger(__name__)


def _line_parts(geometry: Any) -> list[LineString]:
    merged = linemerge(geometry) if isinstance(geometry, MultiLineString) else geometry
    if isinstance(merged, LineString):
        return [merged]
    if isinstance(merged, MultiLineString):
        return [line for line in merged.geoms if line.length > 0]
    return []


def _sample_line(line: LineString, spacing: float) -> tuple[list[float], list[tuple[float, float]]]:
    length = float(line.length)
    stations = list(np.arange(0.0, length, spacing))
    if not stations or not math.isclose(stations[-1], length, abs_tol=1e-6):
        stations.append(length)
    if len(stations) == 1:
        stations.append(length)
    points = [(float(line.interpolate(s).x), float(line.interpolate(s).y)) for s in stations]
    return stations, points


def _tangent(line: LineString, station: float) -> tuple[float, float]:
    length = float(line.length)
    delta = min(1.0, max(length / 1000.0, 0.1))
    before = max(0.0, station - delta)
    after = min(length, station + delta)
    a, b = line.interpolate(before), line.interpolate(after)
    dx, dy = b.x - a.x, b.y - a.y
    magnitude = math.hypot(dx, dy)
    if magnitude <= 1e-9:
        raise ValueError("Could not determine a direction along a corridor segment")
    return dx / magnitude, dy / magnitude


def _read_ground_points(
    point_cloud_path: str | Path, target_crs: Any, chunk_size: int, ground_class: int
) -> tuple[np.ndarray, str]:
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
            x, y, z = np.asarray(chunk.x)[mask], np.asarray(chunk.y)[mask], np.asarray(chunk.z)[mask]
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
    return np.vstack(chunks), str(source_crs)


def analyse_network_clearance(
    corridor_path: str | Path,
    vegetation_geojson_path: str | Path,
    point_cloud_path: str | Path,
    output_dir: str | Path,
    pole_spacing_metres: float = 150.0,
    conductor_height_metres: float = 18.0,
    conductor_sag_metres: float = 3.0,
    conductor_lateral_offset_metres: float = 3.0,
    ground_class: int = 2,
    chunk_size: int = 100_000,
    vegetation_buffer_metres: float = 25.0,
) -> dict[str, Path | int | float]:
    """Create synthetic support/conductor assets and estimate 3D point distances.

    LAS horizontal coordinates must be transformable to a local metric CRS and Z values
    are assumed to be metres. Conductor curves are sampled at approximately one-metre intervals. The
    nearest sampled 3D conductor point is used as a proximity estimate; this is
    deliberately not a certified point-to-wire clearance calculation.
    """
    numeric = {
        "pole_spacing_metres": pole_spacing_metres,
        "conductor_height_metres": conductor_height_metres,
        "conductor_sag_metres": conductor_sag_metres,
        "conductor_lateral_offset_metres": conductor_lateral_offset_metres,
        "vegetation_buffer_metres": vegetation_buffer_metres,
    }
    for name, value in numeric.items():
        if not math.isfinite(value) or value <= 0:
            raise ValueError(f"{name} must be a finite number greater than zero")
    if chunk_size <= 0:
        raise ValueError("chunk_size must be greater than zero")
    if not 0 <= ground_class <= 255:
        raise ValueError("ground_class must be a LAS classification value from 0 to 255")

    corridors, _ = _load_vector_dataset(corridor_path, "Corridor", CORRIDOR_GEOMETRY_TYPES)
    metric_crs = corridors.estimate_utm_crs()
    if metric_crs is None:
        raise ValueError("Could not determine a suitable projected CRS for corridor data")
    corridors = corridors.to_crs(metric_crs).reset_index(drop=True)
    corridor_ids = (
        corridors["corridor_id"].fillna("").astype(str).tolist()
        if "corridor_id" in corridors.columns
        else [f"CORRIDOR-{i + 1:04d}" for i in range(len(corridors))]
    )
    corridor_ids = [value.strip() or f"CORRIDOR-{i + 1:04d}" for i, value in enumerate(corridor_ids)]

    vegetation_path = Path(vegetation_geojson_path)
    if not vegetation_path.is_file():
        raise FileNotFoundError(f"Vegetation GeoJSON was not found: {vegetation_path}")
    vegetation = gpd.read_file(vegetation_path)
    if vegetation.crs is None:
        raise ValueError("Vegetation GeoJSON must define a coordinate reference system")
    if "z_coordinate" not in vegetation.columns:
        raise ValueError("Vegetation GeoJSON must contain z_coordinate values from the LiDAR pipeline")
    vegetation = vegetation.to_crs(metric_crs)
    vegetation = vegetation.loc[
        vegetation.geometry.notna()
        & ~vegetation.geometry.is_empty
        & vegetation.geometry.geom_type.eq("Point")
    ].copy()
    vegetation["z_coordinate"] = pd.to_numeric(vegetation["z_coordinate"], errors="coerce")
    vegetation = vegetation.loc[
        np.isfinite(vegetation["z_coordinate"].to_numpy())
    ].copy()

    buffers = gpd.GeoDataFrame(
        {"corridor_feature_id": range(len(corridors)), "corridor_id": corridor_ids},
        geometry=corridors.geometry.buffer(vegetation_buffer_metres),
        crs=metric_crs,
    )
    vegetation = gpd.sjoin(vegetation, buffers, how="inner", predicate="intersects")
    vegetation = vegetation.drop(columns=["index_right"], errors="ignore").reset_index(drop=True)

    ground_points, source_crs = _read_ground_points(
        point_cloud_path, metric_crs, chunk_size, ground_class
    )
    ground_tree = cKDTree(ground_points[:, :2])

    structures: list[dict[str, Any]] = []
    conductor_features: list[dict[str, Any]] = []
    conductor_samples: list[list[float]] = []
    sample_asset_ids: list[str] = []
    structure_features: list[dict[str, Any]] = []
    span_count = 0

    for corridor_index, corridor in corridors.iterrows():
        parts = _line_parts(corridor.geometry)
        for part_index, line in enumerate(parts, start=1):
            stations, xy_points = _sample_line(line, pole_spacing_metres)
            supports: list[dict[str, Any]] = []
            corridor_id = corridor_ids[corridor_index]
            route_id = f"{corridor_id}-R{part_index:02d}"
            for station_index, (station, (x, y)) in enumerate(zip(stations, xy_points), start=1):
                _, nearest = ground_tree.query([x, y], k=1)
                base_z = float(ground_points[int(nearest), 2])
                structure_id = f"{route_id}-P{station_index:03d}"
                support = {
                    "asset_id": structure_id, "corridor_id": corridor_id,
                    "station_metres": float(station), "x": x, "y": y,
                    "base_z": base_z, "top_z": base_z + conductor_height_metres,
                }
                supports.append(support)
                structures.append(support)
                structure_features.append({
                    "type": "Feature",
                    "properties": {
                        "asset_id": structure_id, "asset_type": "support_structure",
                        "corridor_id": corridor_id, "station_metres": float(station),
                        "illustrative_height_metres": conductor_height_metres,
                    },
                    "geometry": LineString([(x, y, base_z), (x, y, base_z + conductor_height_metres)]),
                })

            for span_index, (start, end) in enumerate(zip(supports[:-1], supports[1:]), start=1):
                span_count += 1
                span_id = f"{route_id}-S{span_index:03d}"
                dx, dy = end["x"] - start["x"], end["y"] - start["y"]
                span_length = math.hypot(dx, dy)
                sample_count = max(3, int(math.ceil(span_length)) + 1)
                t_values = np.linspace(0.0, 1.0, sample_count)
                for phase_index, lateral in enumerate(
                    (-conductor_lateral_offset_metres, 0.0, conductor_lateral_offset_metres),
                    start=1,
                ):
                    conductor_id = f"{span_id}-C{phase_index}"
                    tangent_x, tangent_y = _tangent(line, (start["station_metres"] + end["station_metres"]) / 2)
                    normal_x, normal_y = -tangent_y, tangent_x
                    xs = start["x"] + dx * t_values + normal_x * lateral
                    ys = start["y"] + dy * t_values + normal_y * lateral
                    base_start = start["top_z"]
                    base_end = end["top_z"]
                    sag = 4.0 * conductor_sag_metres * t_values * (1.0 - t_values)
                    zs = base_start + (base_end - base_start) * t_values - sag
                    coords = np.column_stack((xs, ys, zs))
                    conductor_samples.extend(coords.tolist())
                    sample_asset_ids.extend([conductor_id] * len(coords))
                    conductor_features.append({
                        "type": "Feature",
                        "properties": {
                            "asset_id": conductor_id, "asset_type": "overhead_conductor",
                            "corridor_id": corridor_id, "span_id": span_id,
                            "phase": phase_index, "span_length_metres": span_length,
                            "illustrative_sag_metres": conductor_sag_metres,
                        },
                        "geometry": LineString(coords.tolist()),
                    })

    if not conductor_samples:
        raise ValueError("No conductor spans could be generated; check corridor length and pole spacing")

    sample_array = np.asarray(conductor_samples, dtype=float)
    conductor_tree = cKDTree(sample_array)
    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)

    clearance_rows: list[dict[str, Any]] = []
    clearance_features: list[dict[str, Any]] = []
    if not vegetation.empty:
        vegetation_xyz = np.column_stack((
            vegetation.geometry.x.to_numpy(),
            vegetation.geometry.y.to_numpy(),
            vegetation["z_coordinate"].to_numpy(dtype=float),
        ))
        distances, nearest_indices = conductor_tree.query(vegetation_xyz, k=1)
        for index, (distance, nearest_index) in enumerate(zip(distances, nearest_indices)):
            source = vegetation.iloc[index]
            nearest_asset = sample_asset_ids[int(nearest_index)]
            band = "0-5 m" if distance < 5 else "5-10 m" if distance < 10 else "10+ m"
            row = {
                "vegetation_point_id": str(source.get("point_cloud_point_id", index)),
                "corridor_id": str(source["corridor_id"]),
                "classification": int(source.get("classification", -1)),
                "vegetation_z_source_units": float(source["z_coordinate"]),
                "nearest_conductor_asset_id": nearest_asset,
                "nearest_conductor_distance_3d_metres": float(distance),
                "illustrative_distance_band": band,
                "distance_method": "nearest sampled 3D conductor point",
            }
            clearance_rows.append(row)
            clearance_features.append({
                "type": "Feature",
                "properties": row,
                "geometry": source.geometry,
            })

    summary_rows: list[dict[str, Any]] = []
    clearance_frame = pd.DataFrame(clearance_rows)
    for corridor_id in corridor_ids:
        group = clearance_frame.loc[clearance_frame["corridor_id"] == corridor_id] if not clearance_frame.empty else pd.DataFrame()
        distances = group["nearest_conductor_distance_3d_metres"] if not group.empty else pd.Series(dtype=float)
        summary_rows.append({
            "corridor_id": corridor_id,
            "support_structure_count": sum(item["corridor_id"] == corridor_id for item in structures),
            "conductor_span_count": sum(1 for feature in conductor_features if feature["properties"]["corridor_id"] == corridor_id) // 3,
            "vegetation_points_assessed": len(group),
            "nearest_conductor_distance_3d_metres": float(distances.min()) if not distances.empty else None,
            "mean_nearest_conductor_distance_3d_metres": float(distances.mean()) if not distances.empty else None,
            "points_within_5m_of_sampled_conductor": int((distances < 5).sum()),
            "points_5_to_10m_from_sampled_conductor": int(((distances >= 5) & (distances < 10)).sum()),
            "points_10m_or_more_from_sampled_conductor": int((distances >= 10).sum()),
        })

    assets_gdf = gpd.GeoDataFrame(
        geometry=[item["geometry"] for item in structure_features + conductor_features],
        data=[item["properties"] for item in structure_features + conductor_features],
        crs=metric_crs,
    )
    assets_path = output / "network_assets.geojson"
    assets_gdf.to_crs("EPSG:4326").to_file(assets_path, driver="GeoJSON")

    clearance_path = output / "network_clearance_observations.geojson"
    if clearance_features:
        clearance_gdf = gpd.GeoDataFrame(
            geometry=[item["geometry"] for item in clearance_features],
            data=[item["properties"] for item in clearance_features],
            crs=metric_crs,
        )
        clearance_gdf.to_crs("EPSG:4326").to_file(clearance_path, driver="GeoJSON")
    else:
        clearance_path.write_text('{"type":"FeatureCollection","features":[]}\n', encoding="utf-8")

    summary_path = output / "network_clearance_summary.csv"
    pd.DataFrame(summary_rows).to_csv(summary_path, index=False)
    model_path = output / "network_model.json"
    viewer_transformer = Transformer.from_crs(metric_crs, source_crs, always_xy=True)
    viewer_structures = []
    for item in structures:
        viewer_x, viewer_y = viewer_transformer.transform(item["x"], item["y"])
        viewer_structures.append({
            **item, "x": float(viewer_x), "y": float(viewer_y),
        })
    viewer_conductors = []
    for feature in conductor_features:
        coordinates = []
        for x, y, z in feature["geometry"].coords:
            viewer_x, viewer_y = viewer_transformer.transform(x, y)
            coordinates.append([float(viewer_x), float(viewer_y), float(z)])
        viewer_conductors.append({
            "asset_id": feature["properties"]["asset_id"],
            "asset_type": feature["properties"]["asset_type"],
            "corridor_id": feature["properties"]["corridor_id"],
            "span_id": feature["properties"]["span_id"],
            "phase": feature["properties"]["phase"],
            "span_length_metres": feature["properties"]["span_length_metres"],
            "illustrative_sag_metres": feature["properties"]["illustrative_sag_metres"],
            "coordinates": coordinates,
        })
    viewer_vegetation = []
    for index in range(len(vegetation)):
        source = vegetation.iloc[index]
        viewer_x, viewer_y = viewer_transformer.transform(
            float(source.geometry.x), float(source.geometry.y)
        )
        viewer_vegetation.append({
            **clearance_rows[index],
            "coordinates": [[float(viewer_x), float(viewer_y), float(source["z_coordinate"])]],
        })

    model = {
        "model_type": "synthetic_overhead_network",
        "coordinate_reference_system": source_crs,
        "analysis_coordinate_reference_system": str(metric_crs),
        "source_point_cloud_crs": source_crs,
        "safety_notice": "Illustrative educational model only. Not an engineering or electrical safety assessment.",
        "settings": {
            "pole_spacing_metres": pole_spacing_metres,
            "conductor_height_metres": conductor_height_metres,
            "conductor_sag_metres": conductor_sag_metres,
            "conductor_lateral_offset_metres": conductor_lateral_offset_metres,
            "conductor_sample_spacing_target_metres": 1.0,
        },
        "structures": viewer_structures,
        "conductors": viewer_conductors,
        "vegetation_observations": viewer_vegetation,
    }
    model_path.write_text(json.dumps(model, indent=2), encoding="utf-8")
    LOGGER.info(
        "Generated %d support structures and %d conductor spans; assessed %d vegetation points.",
        len(structures), span_count, len(clearance_rows),
    )
    return {
        "assets_path": assets_path,
        "clearance_path": clearance_path,
        "summary_path": summary_path,
        "model_path": model_path,
        "support_structure_count": len(structures),
        "conductor_span_count": span_count,
        "vegetation_points_assessed": len(clearance_rows),
    }
