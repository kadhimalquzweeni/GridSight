"""Optional Prefect orchestration for GridSight analysis workflows.

The existing pipeline functions remain the source of truth. Prefect only
coordinates analysis, optional point-cloud tools and report generation.
"""

from __future__ import annotations

import logging
from pathlib import Path
from typing import Any

from prefect import flow, task

from gridsight_pipeline.pipeline import analyse_corridor
from gridsight_pipeline.point_cloud import DEFAULT_VEGETATION_CLASSES, analyse_point_cloud
from gridsight_pipeline.reporting import generate_visual_report

LOGGER = logging.getLogger(__name__)


@task(name="Run GridSight analysis", persist_result=False)
def run_analysis_task(
    corridor_path: str,
    output_dir: str,
    vegetation_path: str | None,
    point_cloud_path: str | None,
    buffer_meters: float,
    vegetation_classes: list[int],
    chunk_size: int,
    ground_class: int,
    ground_search_distance: float,
) -> dict[str, Any]:
    """Run the existing vector or LiDAR pipeline and return its output paths."""
    if vegetation_path is not None:
        geojson_path, summary_path, match_count = analyse_corridor(
            corridor_path, vegetation_path, output_dir, buffer_meters
        )
        workflow = "vector"
        corridor_summary_name = "corridor_summary.csv"
    else:
        geojson_path, summary_path, match_count = analyse_point_cloud(
            corridor_path,
            point_cloud_path,
            output_dir,
            buffer_meters,
            vegetation_classes,
            chunk_size,
            ground_class,
            ground_search_distance,
        )
        workflow = "lidar"
        corridor_summary_name = "corridor_lidar_summary.csv"

    corridor_summary_path = Path(output_dir) / corridor_summary_name
    return {
        "workflow": workflow,
        "geojson_path": str(geojson_path),
        "summary_path": str(summary_path),
        "corridor_summary_path": (
            str(corridor_summary_path) if corridor_summary_path.is_file() else None
        ),
        "match_count": match_count,
    }


@task(name="Run PDAL point-cloud statistics", persist_result=False)
def pdal_summary_task(point_cloud_path: str, output_dir: str) -> str:
    from gridsight_pipeline.point_cloud_tools import generate_pdal_summary

    path, _ = generate_pdal_summary(
        point_cloud_path, Path(output_dir) / "pdal_summary.json"
    )
    return str(path)


@task(name="Create Open3D point-cloud preview", persist_result=False)
def open3d_preview_task(
    point_cloud_path: str,
    output_dir: str,
    max_points: int,
    voxel_size: float,
    chunk_size: int,
) -> str:
    from gridsight_pipeline.point_cloud_tools import create_open3d_preview

    path, _ = create_open3d_preview(
        point_cloud_path,
        Path(output_dir) / "point_cloud_preview.ply",
        max_points=max_points,
        voxel_size=voxel_size,
        chunk_size=chunk_size,
    )
    return str(path)


@task(name="Open Open3D point-cloud viewer", persist_result=False)
def visualize_open3d_task(preview_path: str) -> None:
    from gridsight_pipeline.point_cloud_tools import visualize_open3d_preview

    visualize_open3d_preview(preview_path)


@task(name="Assess LiDAR survey data quality", persist_result=False)
def survey_quality_task(
    corridor_path: str,
    point_cloud_path: str,
    output_dir: str,
    buffer_meters: float,
    grid_cell_size_metres: float,
    chunk_size: int,
    ground_class: int,
    vegetation_classes: list[int],
    confirm_vertical_reference: bool,
    alignment_threshold_source_units: float,
) -> dict[str, Any]:
    from gridsight_pipeline.quality_assessment import assess_survey_quality

    result = assess_survey_quality(
        corridor_path, point_cloud_path, output_dir,
        buffer_metres=buffer_meters,
        grid_cell_size_metres=grid_cell_size_metres,
        chunk_size=chunk_size,
        ground_class=ground_class,
        vegetation_classes=tuple(vegetation_classes),
        confirm_vertical_reference=confirm_vertical_reference,
        alignment_threshold_source_units=alignment_threshold_source_units,
    )
    return {
        "summary_json_path": str(result["summary_json_path"]),
        "corridor_csv_path": str(result["corridor_csv_path"]),
        "components_csv_path": str(result["components_csv_path"]),
        "overview_csv_path": str(result["overview_csv_path"]),
        "data_quality_score": result["data_quality_score"],
        "data_confidence_band": result["data_confidence_band"],
        "warning_count": result["warning_count"],
    }


@task(name="Generate GridSight visual report", persist_result=False)
def generate_report_task(
    corridor_path: str,
    output_dir: str,
    analysis_result: dict[str, Any],
    quality_result: dict[str, Any] | None = None,
) -> dict[str, str]:
    """Generate the map and HTML report for the current analysis run."""
    summary_paths = [analysis_result["summary_path"]]
    corridor_summary_path = analysis_result.get("corridor_summary_path")
    if corridor_summary_path:
        summary_paths.append(corridor_summary_path)
    if quality_result:
        summary_paths.extend([quality_result["overview_csv_path"], quality_result["components_csv_path"], quality_result["corridor_csv_path"]])

    map_path, report_path = generate_visual_report(
        corridor_path,
        analysis_result["geojson_path"],
        output_dir,
        summary_paths,
    )
    return {"map_path": str(map_path), "report_path": str(report_path)}


@flow(name="GridSight corridor analysis", log_prints=True)
def run_corridor_analysis(
    corridor_path: str,
    output_dir: str = "output",
    vegetation_path: str | None = None,
    point_cloud_path: str | None = None,
    buffer_meters: float = 25.0,
    vegetation_classes: list[int] | None = None,
    chunk_size: int = 100_000,
    ground_class: int = 2,
    ground_search_distance: float = 10.0,
    pdal_summary: bool = False,
    open3d_preview: bool = False,
    visualize_point_cloud: bool = False,
    preview_max_points: int = 250_000,
    preview_voxel_size: float = 0.0,
    confirm_vertical_reference: bool = False,
    quality_grid_cell_size_metres: float = 10.0,
    alignment_threshold_source_units: float = 0.5,
) -> dict[str, Any]:
    """Orchestrate analysis, optional point-cloud tools and the visual report.

    Prefect runs locally by default. A Prefect server/worker is not required
    for this direct flow invocation.
    """
    if (vegetation_path is None) == (point_cloud_path is None):
        raise ValueError("Provide exactly one of vegetation_path or point_cloud_path")
    if (pdal_summary or open3d_preview or visualize_point_cloud) and point_cloud_path is None:
        raise ValueError("PDAL and Open3D tasks require a point_cloud_path")
    if not Path(corridor_path).is_file():
        raise FileNotFoundError(f"Corridor file does not exist: {corridor_path}")

    classes = list(
        DEFAULT_VEGETATION_CLASSES if vegetation_classes is None else vegetation_classes
    )
    analysis_result = run_analysis_task(
        corridor_path=corridor_path,
        output_dir=output_dir,
        vegetation_path=vegetation_path,
        point_cloud_path=point_cloud_path,
        buffer_meters=buffer_meters,
        vegetation_classes=classes,
        chunk_size=chunk_size,
        ground_class=ground_class,
        ground_search_distance=ground_search_distance,
    )

    result: dict[str, Any] = dict(analysis_result)
    quality_result = None
    if point_cloud_path is not None:
        quality_result = survey_quality_task(
            corridor_path, point_cloud_path, output_dir, buffer_meters,
            quality_grid_cell_size_metres, chunk_size, ground_class, classes,
            confirm_vertical_reference, alignment_threshold_source_units,
        )
        result.update(quality_result)
    if point_cloud_path is not None and pdal_summary:
        result["pdal_summary_path"] = pdal_summary_task(point_cloud_path, output_dir)
    if point_cloud_path is not None and (open3d_preview or visualize_point_cloud):
        preview_path = open3d_preview_task(
            point_cloud_path,
            output_dir,
            preview_max_points,
            preview_voxel_size,
            chunk_size,
        )
        result["open3d_preview_path"] = preview_path
        if visualize_point_cloud:
            visualize_open3d_task(preview_path)

    report_result = generate_report_task(
        corridor_path=corridor_path,
        output_dir=output_dir,
        analysis_result=analysis_result,
        quality_result=quality_result,
    )
    result.update(report_result)
    LOGGER.info(
        "GridSight %s workflow completed: %d observations matched",
        result["workflow"],
        result["match_count"],
    )
    return result
