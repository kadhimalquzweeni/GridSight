import json

import pytest

prefect = pytest.importorskip("prefect")

from gridsight_pipeline.orchestration import (
    generate_report_task,
    run_analysis_task,
    run_corridor_analysis,
    survey_quality_task,
)
from test_quality_assessment import _write_inputs


def _write_geojson(path, feature_collection):
    path.write_text(json.dumps(feature_collection), encoding="utf-8")


def test_prefect_tasks_run_vector_analysis_and_reporting(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    vegetation = tmp_path / "vegetation.geojson"
    output = tmp_path / "output"

    _write_geojson(
        corridor,
        {
            "type": "FeatureCollection",
            "name": "corridor",
            "crs": {
                "type": "name",
                "properties": {"name": "urn:ogc:def:crs:OGC:1.3:CRS84"},
            },
            "features": [
                {
                    "type": "Feature",
                    "properties": {"corridor_id": "TEST-1"},
                    "geometry": {
                        "type": "LineString",
                        "coordinates": [[-1.08, 53.96], [-1.07, 53.96]],
                    },
                }
            ],
        },
    )
    _write_geojson(
        vegetation,
        {
            "type": "FeatureCollection",
            "name": "vegetation",
            "crs": {
                "type": "name",
                "properties": {"name": "urn:ogc:def:crs:OGC:1.3:CRS84"},
            },
            "features": [
                {
                    "type": "Feature",
                    "properties": {"observation_id": "TREE-1"},
                    "geometry": {"type": "Point", "coordinates": [-1.075, 53.96005]},
                }
            ],
        },
    )

    # Exercise the task functions without starting a Prefect server or worker.
    analysis = run_analysis_task.fn(
        corridor_path=str(corridor),
        output_dir=str(output),
        vegetation_path=str(vegetation),
        point_cloud_path=None,
        buffer_meters=25.0,
        vegetation_classes=[3, 4, 5],
        chunk_size=100_000,
        ground_class=2,
        ground_search_distance=10.0,
    )
    report = generate_report_task.fn(
        corridor_path=str(corridor),
        output_dir=str(output),
        analysis_result=analysis,
    )

    assert analysis["workflow"] == "vector"
    assert analysis["match_count"] == 1
    assert (output / "nearby_vegetation.geojson").is_file()
    assert (output / "summary.csv").is_file()
    assert (output / "corridor_summary.csv").is_file()
    assert (output / "corridor_map.png").is_file()
    assert (output / "report.html").is_file()
    assert report["report_path"].endswith("report.html")



def test_prefect_quality_task_runs_after_lidar_analysis_and_adds_report_tables(tmp_path):
    corridor, point_cloud = _write_inputs(tmp_path)
    output = tmp_path / "output"
    output.mkdir()
    import pandas as pd

    pd.DataFrame([{
        "corridor_id": "LINE-A",
        "vegetation_points_within_buffer": 20,
        "points_with_ground_reference": 18,
        "ground_reference_missing_points": 2,
        "vegetation_points_per_hectare": 25.0,
    }]).to_csv(output / "corridor_lidar_summary.csv", index=False)
    summary = output / "point_cloud_summary.csv"
    pd.DataFrame([{"points_read": 320}]).to_csv(summary, index=False)
    observations = output / "nearby_lidar_vegetation.geojson"
    observations.write_text('{"type":"FeatureCollection","features":[]}', encoding="utf-8")

    quality = survey_quality_task.fn(
        str(corridor), str(point_cloud), str(output), 25.0, 10.0,
        100_000, 2, [3, 4, 5], True, 0.5,
    )
    report = generate_report_task.fn(
        corridor_path=str(corridor),
        output_dir=str(output),
        analysis_result={
            "geojson_path": str(observations),
            "summary_path": str(summary),
            "corridor_summary_path": str(output / "corridor_lidar_summary.csv"),
        },
        quality_result=quality,
    )

    assert quality["data_quality_score"] > 0
    assert (output / "survey_quality_summary.json").is_file()
    html = (output / "report.html").read_text(encoding="utf-8")
    assert "survey_quality_overview.csv" in html
    assert "survey_quality_components.csv" in html
    assert "survey_quality_by_corridor.csv" in html
    assert report["report_path"].endswith("report.html")


def test_orchestration_requires_exactly_one_analysis_input(tmp_path):
    corridor = tmp_path / "corridor.geojson"
    corridor.write_text("{}", encoding="utf-8")

    with pytest.raises(ValueError, match="exactly one"):
        run_corridor_analysis.fn(corridor_path=str(corridor))
