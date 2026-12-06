"""Generate a dense, reproducible synthetic utility-corridor LiDAR scene."""

from __future__ import annotations

import argparse
import json
from pathlib import Path

import laspy
import numpy as np
from pyproj import CRS, Transformer

ROOT = Path(__file__).resolve().parents[1]
CORRIDOR_PATH = ROOT / "sample-data" / "corridor.geojson"
OUTPUT = ROOT / "sample-data" / "corridor_lidar_sample.las"
SOURCE_CRS = CRS.from_epsg(32630)


def _sample_along_line(
    rng: np.random.Generator,
    count: int,
    vertices: np.ndarray,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Return centreline XY, unit normal XY and distance along a projected line."""
    starts = vertices[:-1]
    vectors = vertices[1:] - starts
    lengths = np.linalg.norm(vectors, axis=1)
    cumulative = np.concatenate(([0.0], np.cumsum(lengths)))
    distances = rng.uniform(0.0, cumulative[-1], count)
    segment_indices = np.minimum(
        np.searchsorted(cumulative[1:], distances, side="right"), len(lengths) - 1
    )
    fractions = (distances - cumulative[segment_indices]) / lengths[segment_indices]
    centres = starts[segment_indices] + vectors[segment_indices] * fractions[:, None]
    tangents = vectors[segment_indices] / lengths[segment_indices, None]
    normals = np.column_stack((-tangents[:, 1], tangents[:, 0]))
    return centres, normals, distances


def _terrain_elevation(distance: np.ndarray, offset: np.ndarray) -> np.ndarray:
    """A gently undulating synthetic ground surface in metres."""
    return (
        112.0
        + 0.012 * distance
        + 0.035 * offset
        + 1.4 * np.sin(distance / 95.0)
        + 0.55 * np.cos(offset / 13.0)
    )


def generate_point_cloud(
    output_path: str | Path = OUTPUT,
    ground_points: int = 80_000,
    vegetation_points: int = 18_000,
    outside_points: int = 2_000,
    seed: int = 42,
) -> tuple[Path, dict[str, int]]:
    """Create ground, clustered vegetation and out-of-buffer returns in LAS format."""
    counts = (ground_points, vegetation_points, outside_points)
    if any(value < 0 for value in counts) or sum(counts) == 0:
        raise ValueError("Point counts must be non-negative and their sum must be greater than zero")

    corridor = json.loads(CORRIDOR_PATH.read_text(encoding="utf-8"))
    coordinates = corridor["features"][0]["geometry"]["coordinates"]
    longitude = np.asarray([point[0] for point in coordinates], dtype=float)
    latitude = np.asarray([point[1] for point in coordinates], dtype=float)
    transformer = Transformer.from_crs("EPSG:4326", SOURCE_CRS, always_xy=True)
    line_x, line_y = transformer.transform(longitude, latitude)
    vertices = np.column_stack((line_x, line_y))

    rng = np.random.default_rng(seed)

    # Dense ground returns cover both sides of the corridor, giving vegetation
    # returns a nearby class-2 reference for height-above-ground estimation.
    ground_centres, ground_normals, ground_distance = _sample_along_line(
        rng, ground_points, vertices
    )
    ground_offset = rng.uniform(-42.0, 42.0, ground_points)
    ground_xy = ground_centres + ground_normals * ground_offset[:, None]
    ground_z = _terrain_elevation(ground_distance, ground_offset) + rng.normal(
        0.0, 0.045, ground_points
    )

    # Four separated canopy groups, with low/medium/high ASPRS vegetation
    # classes and realistic vertical spread above the synthetic terrain.
    cluster_fractions = np.array([0.16, 0.39, 0.66, 0.86])
    cluster_offsets = np.array([-8.0, 12.0, -15.0, 7.0])
    cluster_indices = rng.integers(0, len(cluster_fractions), vegetation_points)
    vegetation_distance = (
        cluster_fractions[cluster_indices] * np.linalg.norm(np.diff(vertices, axis=0), axis=1).sum()
        + rng.normal(0.0, 9.0, vegetation_points)
    )
    vegetation_offset = cluster_offsets[cluster_indices] + rng.normal(
        0.0, 3.2, vegetation_points
    )
    vegetation_distance = np.clip(
        vegetation_distance, 0.0, np.linalg.norm(np.diff(vertices, axis=0), axis=1).sum()
    )
    vegetation_centres, vegetation_normals, _ = _sample_along_line(
        rng, vegetation_points, vertices
    )
    # Use the cluster's along-line station rather than the independent sample
    # returned above, interpolating the matching centreline position directly.
    segment_lengths = np.linalg.norm(np.diff(vertices, axis=0), axis=1)
    cumulative = np.concatenate(([0.0], np.cumsum(segment_lengths)))
    segment = np.minimum(
        np.searchsorted(cumulative[1:], vegetation_distance, side="right"),
        len(segment_lengths) - 1,
    )
    fraction = (vegetation_distance - cumulative[segment]) / segment_lengths[segment]
    vegetation_centres = vertices[segment] + (
        vertices[segment + 1] - vertices[segment]
    ) * fraction[:, None]
    tangent = (vertices[segment + 1] - vertices[segment]) / segment_lengths[segment, None]
    vegetation_normals = np.column_stack((-tangent[:, 1], tangent[:, 0]))
    vegetation_xy = vegetation_centres + vegetation_normals * vegetation_offset[:, None]

    vegetation_classes = rng.choice(
        np.array([3, 4, 5], dtype=np.uint8),
        size=vegetation_points,
        p=[0.25, 0.35, 0.40],
    )
    vegetation_height = np.empty(vegetation_points, dtype=float)
    low = vegetation_classes == 3
    medium = vegetation_classes == 4
    high = vegetation_classes == 5
    vegetation_height[low] = rng.uniform(0.5, 2.0, low.sum())
    vegetation_height[medium] = rng.uniform(2.0, 5.0, medium.sum())
    vegetation_height[high] = rng.uniform(5.0, 18.0, high.sum())
    vegetation_z = (
        _terrain_elevation(vegetation_distance, vegetation_offset)
        + vegetation_height
        + rng.normal(0.0, 0.12, vegetation_points)
    )

    # Additional vegetation returns sit beyond the default 25 m buffer so the
    # analysis can demonstrate that spatial filtering excludes them.
    outside_centres, outside_normals, outside_distance = _sample_along_line(
        rng, outside_points, vertices
    )
    outside_offset = rng.choice([-1.0, 1.0], outside_points) * rng.uniform(
        38.0, 55.0, outside_points
    )
    outside_xy = outside_centres + outside_normals * outside_offset[:, None]
    outside_classes = rng.choice(
        np.array([3, 4, 5], dtype=np.uint8), size=outside_points
    )
    outside_height = rng.uniform(1.0, 16.0, outside_points)
    outside_z = (
        _terrain_elevation(outside_distance, outside_offset) + outside_height
    )

    x = np.concatenate((ground_xy[:, 0], vegetation_xy[:, 0], outside_xy[:, 0]))
    y = np.concatenate((ground_xy[:, 1], vegetation_xy[:, 1], outside_xy[:, 1]))
    z = np.concatenate((ground_z, vegetation_z, outside_z))
    classification = np.concatenate(
        (
            np.full(ground_points, 2, dtype=np.uint8),
            vegetation_classes,
            outside_classes,
        )
    )

    # Shuffle returns to avoid encoding class or spatial groups as file order.
    order = rng.permutation(len(classification))
    x, y, z, classification = (
        values[order] for values in (x, y, z, classification)
    )

    header = laspy.LasHeader(point_format=3, version="1.2")
    header.add_crs(SOURCE_CRS)
    header.scales = np.array([0.001, 0.001, 0.001])
    header.offsets = np.array([float(x.min()), float(y.min()), float(z.min())])
    cloud = laspy.LasData(header)
    cloud.x, cloud.y, cloud.z = x, y, z
    cloud.classification = classification
    cloud.return_number = np.ones(len(classification), dtype=np.uint8)
    cloud.number_of_returns = np.ones(len(classification), dtype=np.uint8)

    destination = Path(output_path)
    destination.parent.mkdir(parents=True, exist_ok=True)
    cloud.write(destination)
    metrics = {
        "total_points": len(classification),
        "ground_points": ground_points,
        "vegetation_points_inside_corridor_area": vegetation_points,
        "vegetation_points_outside_default_buffer": outside_points,
        "seed": seed,
    }
    return destination, metrics


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=OUTPUT)
    parser.add_argument("--ground-points", type=int, default=80_000)
    parser.add_argument("--vegetation-points", type=int, default=18_000)
    parser.add_argument("--outside-points", type=int, default=2_000)
    parser.add_argument("--seed", type=int, default=42)
    args = parser.parse_args()
    path, metrics = generate_point_cloud(
        args.output, args.ground_points, args.vegetation_points,
        args.outside_points, args.seed,
    )
    print(f"Created synthetic corridor point cloud: {path}")
    for name, value in metrics.items():
        print(f"{name.replace('_', ' ').title()}: {value:,}")


if __name__ == "__main__":
    main()
