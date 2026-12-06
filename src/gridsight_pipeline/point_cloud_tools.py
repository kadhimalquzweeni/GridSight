"""Optional PDAL analysis and Open3D point-cloud preview utilities."""

from __future__ import annotations

import json
import logging
import math
from pathlib import Path
from typing import Any

import laspy
import numpy as np

LOGGER = logging.getLogger(__name__)


def generate_pdal_summary(
    point_cloud_path: str | Path,
    output_path: str | Path,
) -> tuple[Path, dict[str, Any]]:
    """Run PDAL's LAS reader and statistics filter, saving its metadata as JSON."""
    source = Path(point_cloud_path)
    if not source.is_file():
        raise FileNotFoundError(f"Point-cloud file does not exist: {source}")

    try:
        import pdal
    except ImportError as exc:
        raise ImportError(
            "PDAL's Python bindings are not installed. Install PDAL and its native "
            "library using the instructions in the GridSight README."
        ) from exc

    pipeline_definition = {
        "pipeline": [
            {"type": "readers.las", "filename": str(source.resolve())},
            {"type": "filters.stats", "dimensions": "X,Y,Z,Classification"},
        ]
    }

    try:
        pipeline = pdal.Pipeline(json.dumps(pipeline_definition))
        point_count = int(pipeline.execute())
        raw_metadata = pipeline.metadata
        metadata = json.loads(raw_metadata) if isinstance(raw_metadata, str) else raw_metadata
        result: dict[str, Any] = {
            "source_file": source.name,
            "points_processed": point_count,
            "dimensions": ["X", "Y", "Z", "Classification"],
            "pdal_metadata": metadata,
        }
        log_output = getattr(pipeline, "log", "")
        if log_output:
            result["pdal_log"] = str(log_output)
    except Exception as exc:
        raise RuntimeError(f"PDAL could not analyse '{source}': {exc}") from exc

    destination = Path(output_path)
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_text(json.dumps(result, indent=2, default=str) + "\n", encoding="utf-8")
    LOGGER.info("PDAL statistics written to %s (%d points)", destination, point_count)
    return destination, result


def create_open3d_preview(
    point_cloud_path: str | Path,
    output_path: str | Path,
    max_points: int = 250_000,
    voxel_size: float = 0.0,
    chunk_size: int = 100_000,
) -> tuple[Path, dict[str, int | float]]:
    """Create a classification-coloured PLY preview using a bounded point sample.

    The LAS/LAZ source is read in chunks. A deterministic stride limits the
    number of points passed to Open3D, keeping preview memory use predictable.
    Voxel downsampling is optional and uses the source coordinate units.
    """
    source = Path(point_cloud_path)
    if not source.is_file():
        raise FileNotFoundError(f"Point-cloud file does not exist: {source}")
    if max_points <= 0:
        raise ValueError("max_points must be greater than zero")
    if chunk_size <= 0:
        raise ValueError("chunk_size must be greater than zero")
    if not math.isfinite(voxel_size) or voxel_size < 0:
        raise ValueError("voxel_size must be a finite number greater than or equal to zero")

    try:
        import open3d as o3d
    except ImportError as exc:
        raise ImportError(
            "Open3D is not installed. Install it with: "
            'python -m pip install -e ".[open3d]"'
        ) from exc

    coordinate_chunks: list[np.ndarray] = []
    class_chunks: list[np.ndarray] = []
    with laspy.open(source) as reader:
        total_points = int(reader.header.point_count)
        if total_points == 0:
            raise ValueError("Point-cloud file contains no points")
        stride = max(1, math.ceil(total_points / max_points))
        point_offset = 0

        for chunk in reader.chunk_iterator(chunk_size):
            chunk_length = len(chunk)
            global_indices = np.arange(point_offset, point_offset + chunk_length)
            sample_mask = global_indices % stride == 0
            point_offset += chunk_length
            if not sample_mask.any():
                continue

            x = np.asarray(chunk.x)[sample_mask]
            y = np.asarray(chunk.y)[sample_mask]
            z = np.asarray(chunk.z)[sample_mask]
            classifications = np.asarray(chunk.classification)[sample_mask]
            finite = np.isfinite(x) & np.isfinite(y) & np.isfinite(z)
            if finite.any():
                coordinate_chunks.append(np.column_stack((x[finite], y[finite], z[finite])))
                class_chunks.append(classifications[finite].astype(np.uint8, copy=False))

    if not coordinate_chunks:
        raise ValueError("Point-cloud file contains no finite coordinates to preview")

    points = np.vstack(coordinate_chunks).astype(np.float64, copy=False)
    classifications = np.concatenate(class_chunks)
    point_cloud = o3d.geometry.PointCloud()
    point_cloud.points = o3d.utility.Vector3dVector(points)

    colours = np.tile(np.array([0.55, 0.55, 0.55]), (len(points), 1))
    colour_by_class = {
        2: (0.55, 0.55, 0.55),
        3: (0.20, 0.70, 0.25),
        4: (0.95, 0.70, 0.15),
        5: (0.85, 0.25, 0.20),
    }
    for classification, colour in colour_by_class.items():
        colours[classifications == classification] = colour
    point_cloud.colors = o3d.utility.Vector3dVector(colours)

    sampled_points = len(points)
    if voxel_size > 0:
        point_cloud = point_cloud.voxel_down_sample(voxel_size=float(voxel_size))

    destination = Path(output_path)
    destination.parent.mkdir(parents=True, exist_ok=True)
    if not o3d.io.write_point_cloud(str(destination), point_cloud, write_ascii=False):
        raise RuntimeError(f"Open3D could not write preview file: {destination}")

    metrics: dict[str, int | float] = {
        "source_points": total_points,
        "sampled_points": sampled_points,
        "preview_points": len(point_cloud.points),
        "sampling_stride": stride,
        "voxel_size_source_units": float(voxel_size),
    }
    LOGGER.info(
        "Open3D preview written to %s (%d sampled, %d preview points)",
        destination,
        sampled_points,
        len(point_cloud.points),
    )
    return destination, metrics


def visualize_open3d_preview(preview_path: str | Path) -> None:
    """Open a previously generated PLY preview in the Open3D desktop viewer."""
    preview = Path(preview_path)
    if not preview.is_file():
        raise FileNotFoundError(f"Open3D preview file does not exist: {preview}")

    try:
        import open3d as o3d
    except ImportError as exc:
        raise ImportError(
            "Open3D is not installed. Install it with: "
            'python -m pip install -e ".[open3d]"'
        ) from exc

    point_cloud = o3d.io.read_point_cloud(str(preview))
    if point_cloud.is_empty():
        raise ValueError(f"Open3D preview contains no points: {preview}")
    try:
        o3d.visualization.draw_geometries(
            [point_cloud], window_name="GridSight LiDAR preview"
        )
    except Exception as exc:
        raise RuntimeError(
            "Open3D could not open its visualisation window. Check that a desktop "
            f"display is available: {exc}"
        ) from exc


def create_desktop_preview(
    point_cloud_path: str | Path,
    output_path: str | Path,
    max_points: int = 100_000,
    chunk_size: int = 100_000,
) -> tuple[Path, dict[str, int]]:
    """Write a compact binary PLY for GridSight's native desktop 3D viewer.

    Uses only laspy and NumPy (both core pipeline dependencies); Open3D is not
    required. Coordinates are stored as float64 to preserve projected LAS
    precision, followed by RGB and the original LAS classification.
    """
    source = Path(point_cloud_path)
    if not source.is_file():
        raise FileNotFoundError(f"Point-cloud file does not exist: {source}")
    if max_points <= 0 or chunk_size <= 0:
        raise ValueError("max_points and chunk_size must be greater than zero")

    coordinate_chunks: list[np.ndarray] = []
    class_chunks: list[np.ndarray] = []
    with laspy.open(source) as reader:
        total_points = int(reader.header.point_count)
        if total_points == 0:
            raise ValueError("Point-cloud file contains no points")
        stride = max(1, math.ceil(total_points / max_points))
        point_offset = 0
        for chunk in reader.chunk_iterator(chunk_size):
            length = len(chunk)
            indices = np.arange(point_offset, point_offset + length)
            mask = indices % stride == 0
            point_offset += length
            if not mask.any():
                continue
            x = np.asarray(chunk.x)[mask]
            y = np.asarray(chunk.y)[mask]
            z = np.asarray(chunk.z)[mask]
            classification = np.asarray(chunk.classification)[mask].astype(np.uint8, copy=False)
            finite = np.isfinite(x) & np.isfinite(y) & np.isfinite(z)
            if finite.any():
                coordinate_chunks.append(np.column_stack((x[finite], y[finite], z[finite])))
                class_chunks.append(classification[finite])

    if not coordinate_chunks:
        raise ValueError("Point-cloud file contains no finite coordinates to preview")

    points = np.vstack(coordinate_chunks).astype(np.float64, copy=False)
    classes = np.concatenate(class_chunks)
    colours = np.full((len(points), 3), (140, 150, 158), dtype=np.uint8)
    colours[classes == 2] = (125, 139, 150)  # ground
    colours[classes == 3] = (58, 182, 105)   # low vegetation
    colours[classes == 4] = (235, 183, 74)   # medium vegetation
    colours[classes == 5] = (224, 105, 91)   # high vegetation

    vertices = np.empty(len(points), dtype=[
        ("x", "<f8"), ("y", "<f8"), ("z", "<f8"),
        ("red", "u1"), ("green", "u1"), ("blue", "u1"),
        ("classification", "u1"),
    ])
    vertices["x"], vertices["y"], vertices["z"] = points.T
    vertices["red"], vertices["green"], vertices["blue"] = colours.T
    vertices["classification"] = classes

    destination = Path(output_path)
    destination.parent.mkdir(parents=True, exist_ok=True)
    header = (
        "ply\\nformat binary_little_endian 1.0\\n"
        f"element vertex {len(vertices)}\\n"
        "property double x\\nproperty double y\\nproperty double z\\n"
        "property uchar red\\nproperty uchar green\\nproperty uchar blue\\n"
        "property uchar classification\\nend_header\\n"
    )
    with destination.open("wb") as stream:
        stream.write(header.encode("ascii"))
        vertices.tofile(stream)

    metrics = {"source_points": total_points, "preview_points": len(vertices), "sampling_stride": stride}
    LOGGER.info("Native desktop PLY preview written to %s (%d points)", destination, len(vertices))
    return destination, metrics
