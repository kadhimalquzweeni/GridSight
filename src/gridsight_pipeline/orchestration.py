"""Optional Prefect orchestration for GridSight analysis workflows.

The existing pipeline functions remain the source of truth. Prefect only
coordinates analysis and report-generation tasks.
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


@task(name="Generate GridSight visual report", persist_result=False)
def generate_report_task(
    corridor_path: str,
    output_dir: str,
    analysis_result: dict[str, Any],
) -> dict[str, str]:
    """Generate the map and HTML report for the current analysis run."""
    summary_paths = [analysis_result["summary_path"]]
    corridor_summary_path = analysis_result.get("corridor_summary_path")
    if corridor_summary_path:
        summary_paths.append(corridor_summary_path)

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
) -> dict[str, Any]:
    """Orchestrate one vector or LiDAR analysis and its visual report.

    Prefect runs locally by default. A Prefect server/worker is not required
    for this direct flow invocation.
    """
    if (vegetation_path is None) == (point_cloud_path is None):
        raise ValueError("Provide exactly one of vegetation_path or point_cloud_path")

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
    report_result = generate_report_task(
        corridor_path=corridor_path,
        output_dir=output_dir,
        analysis_result=analysis_result,
    )

    result = {**analysis_result, **report_result}
    LOGGER.info(
        "GridSight %s workflow completed: %d observations matched",
        result["workflow"],
        result["match_count"],
    )
    return result
