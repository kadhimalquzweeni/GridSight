import json

import geopandas as gpd
import laspy
import numpy as np
import pandas as pd
import pytest
from pyproj import CRS, Transformer
from shapely.geometry import LineString, mapping

from gridsight_pipeline.quality_assessment import assess_survey_quality


def _write_inputs(tmp_path, ground_offset=0.0, suffix="current"):
    corridor = tmp_path / "corridor.geojson"
    corridor.write_text(
        '{"type":"FeatureCollection","name":"corridor",'
        '"crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:OGC:1.3:CRS84"}},'
        '"features":[{"type":"Feature","properties":{"corridor_id":"LINE-A"},'
        '"geometry":{"type":"LineString","coordinates":[[-1.08,53.96],[-1.07,53.96]]}}]}',
        encoding="utf-8",
    )
    transformer = Transformer.from_crs("EPSG:4326", "EPSG:32630", always_xy=True)
    x0, y0 = transformer.transform(-1.08, 53.96)
    x1, _ = transformer.transform(-1.07, 53.96)
    stations = np.linspace(x0 + 5, x1 - 5, 60)
    ground_x = np.repeat(stations, 5)
    ground_y = np.tile(y0 + np.array([-20, -10, 0, 10, 20]), len(stations))
    vegetation_x = np.linspace(x0 + 20, x1 - 20, 20)
    vegetation_y = np.full(20, y0 + 2.0)
    x = np.concatenate((ground_x, vegetation_x))
    y = np.concatenate((ground_y, vegetation_y))
    z = np.concatenate((np.full(len(ground_x), 100.0 + ground_offset), np.full(20, 120.0)))
    classes = np.concatenate((np.full(len(ground_x), 2), np.full(20, 5))).astype(np.uint8)

    header = laspy.LasHeader(point_format=3, version="1.2")
    header.add_crs(CRS.from_epsg(32630))
    header.scales = np.array([0.001, 0.001, 0.001])
    header.offsets = np.array([float(x.min()), float(y.min()), 0.0])
    cloud = laspy.LasData(header)
    cloud.x, cloud.y, cloud.z = x, y, z
    cloud.classification = classes
    cloud.return_number = np.ones(len(x), dtype=np.uint8)
    cloud.number_of_returns = np.ones(len(x), dtype=np.uint8)
    point_cloud = tmp_path / f"{suffix}.las"
    cloud.write(point_cloud)
    return corridor, point_cloud


def _write_existing_work_plan(output):
    pd.DataFrame([{
        "work_item_id": "WORK-LINE-A-R01-S001",
        "corridor_id": "LINE-A",
        "span_id": "LINE-A-R01-S001",
        "priority": "Priority review",
    }]).to_csv(output / "vegetation_work_plan.csv", index=False)
    pd.DataFrame([{
        "work_item_id": "WORK-LINE-A-R01-S001",
        "corridor_id": "LINE-A",
        "span_id": "LINE-A-R01-S001",
    }]).to_csv(output / "span_risk_summary.csv", index=False)
    pd.DataFrame([{
        "corridor_id": "LINE-A",
        "span_id": "LINE-A-R01-S001",
        "vegetation_point_id": "10",
    }]).to_csv(output / "span_clearance_observations.csv", index=False)
    feature = {
        "type": "Feature",
        "properties": {
            "work_item_id": "WORK-LINE-A-R01-S001",
            "corridor_id": "LINE-A",
            "span_id": "LINE-A-R01-S001",
        },
        "geometry": mapping(LineString([(-1.08, 53.96), (-1.07, 53.96)])),
    }
    (output / "vegetation_work_plan.geojson").write_text(
        json.dumps({"type": "FeatureCollection", "features": [feature]}),
        encoding="utf-8",
    )
    (output / "vegetation_work_plan.json").write_text(
        json.dumps({"work_items": [{"corridor_id": "LINE-A", "span_id": "LINE-A-R01-S001"}]}),
        encoding="utf-8",
    )
    (output / "network_model.json").write_text(
        json.dumps({
            "vegetation_observations": [{"corridor_id": "LINE-A"}],
            "work_plan": {"items": [{"corridor_id": "LINE-A"}]},
        }),
        encoding="utf-8",
    )


def test_survey_quality_writes_components_and_enriches_work_plan(tmp_path):
    corridor, point_cloud = _write_inputs(tmp_path)
    output = tmp_path / "output"
    output.mkdir()
    pd.DataFrame([{
        "corridor_id": "LINE-A",
        "vegetation_points_within_buffer": 20,
        "points_with_ground_reference": 18,
        "ground_reference_missing_points": 2,
        "vegetation_points_per_hectare": 25.0,
    }]).to_csv(output / "corridor_lidar_summary.csv", index=False)
    _write_existing_work_plan(output)

    result = assess_survey_quality(
        corridor, point_cloud, output,
        confirm_vertical_reference=True,
    )

    assert 0 <= result["data_quality_score"] <= 100
    assert result["data_confidence_band"] in {
        "Higher data completeness", "Moderate data completeness", "Lower data completeness"
    }
    for key in ("summary_json_path", "corridor_csv_path", "components_csv_path", "overview_csv_path"):
        assert result[key].is_file()

    summary = json.loads(result["summary_json_path"].read_text(encoding="utf-8"))
    assert 0 < summary["survey"]["points_in_corridor_buffer"] <= 320
    assert summary["survey"]["ground_points_in_corridor_buffer"] > 0
    assert summary["survey"]["vegetation_points_in_corridor_buffer"] > 0
    assert summary["survey"]["ground_points_in_corridor_buffer"] + summary["survey"]["vegetation_points_in_corridor_buffer"] == summary["survey"]["points_in_corridor_buffer"]
    assert summary["survey"]["ground_reference_coverage_ratio"] == pytest.approx(0.9)
    assert summary["survey"]["vertical_reference_confirmed_by_user"] is True
    assert len(summary["score_components"]) == 6
    overview = pd.read_csv(result["overview_csv_path"])
    assert overview.loc[0, "data_quality_score"] == pytest.approx(result["data_quality_score"])

    work = pd.read_csv(output / "vegetation_work_plan.csv")
    assert work.loc[0, "data_quality_score"] == pytest.approx(result["data_quality_score"])
    assert work.loc[0, "data_confidence_band"] == result["data_confidence_band"]
    assert "data_quality_warnings" in work.columns

    geo = gpd.read_file(output / "vegetation_work_plan.geojson")
    assert "data_quality_score" in geo.columns
    assert geo.loc[0, "data_quality_score"] == pytest.approx(result["data_quality_score"])

    model = json.loads((output / "network_model.json").read_text(encoding="utf-8"))
    assert model["data_quality"]["data_quality_score"] == pytest.approx(result["data_quality_score"])
    assert "data_quality_score" in model["vegetation_observations"][0]


def test_repeat_survey_alignment_requires_explicit_vertical_compatibility(tmp_path):
    corridor, current = _write_inputs(tmp_path, ground_offset=0.2, suffix="current")
    _, baseline = _write_inputs(tmp_path, ground_offset=0.0, suffix="baseline")
    output = tmp_path / "output"
    output.mkdir()
    pd.DataFrame([{
        "corridor_id": "LINE-A",
        "vegetation_points_within_buffer": 20,
        "points_with_ground_reference": 20,
        "ground_reference_missing_points": 0,
    }]).to_csv(output / "corridor_lidar_summary.csv", index=False)
    (output / "span_clearance_observations.csv").write_text("\\n", encoding="utf-8")

    unconfirmed = assess_survey_quality(
        corridor, current, output, baseline_point_cloud_path=baseline,
        confirm_vertical_reference=False,
    )
    assert unconfirmed["baseline_alignment"]["status"] == "Not assessed"

    confirmed = assess_survey_quality(
        corridor, current, output, baseline_point_cloud_path=baseline,
        confirm_vertical_reference=True,
        confirm_vertical_reference_compatibility=True,
    )
    alignment = confirmed["baseline_alignment"]
    assert alignment["status"] == "Assessed"
    assert alignment["shared_ground_grid_cells"] > 0
    assert alignment["horizontal_crs_equivalent"] is True
    assert alignment["baseline_valid_coordinate_ratio"] == pytest.approx(1.0)
    assert alignment["median_absolute_ground_difference_source_units"] == pytest.approx(0.2, abs=0.01)


@pytest.mark.parametrize(
    "grid_size,threshold",
    [(0.0, 0.5), (10.0, 0.0), (float("nan"), 0.5)],
)
def test_survey_quality_rejects_invalid_grid_and_alignment_settings(tmp_path, grid_size, threshold):
    corridor, point_cloud = _write_inputs(tmp_path)
    with pytest.raises(ValueError):
        assess_survey_quality(
            corridor, point_cloud, tmp_path / "output",
            grid_cell_size_metres=grid_size,
            alignment_threshold_source_units=threshold,
        )
