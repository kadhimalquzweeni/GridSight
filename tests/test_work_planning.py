import json

import geopandas as gpd
import numpy as np
import pytest

from gridsight_pipeline.network_model import analyse_network_clearance
from gridsight_pipeline.work_planning import _point_segment_distance, assess_span_work_plan
from test_network_model import _write_test_inputs


def test_point_to_segment_projection_finds_interior_closest_point():
    distance, fraction, closest = _point_segment_distance(
        np.asarray([5.0, 3.0, 4.0]),
        np.asarray([0.0, 0.0, 4.0]),
        np.asarray([10.0, 0.0, 4.0]),
    )

    assert distance == pytest.approx(3.0)
    assert fraction == pytest.approx(0.5)
    assert closest.tolist() == pytest.approx([5.0, 0.0, 4.0])


def test_span_work_plan_assigns_observations_and_writes_outputs(tmp_path):
    corridor, vegetation, point_cloud = _write_test_inputs(tmp_path)
    network = analyse_network_clearance(
        corridor, vegetation, point_cloud, tmp_path / "output",
        pole_spacing_metres=250.0,
    )

    result = assess_span_work_plan(
        network["model_path"], network["assets_path"], tmp_path / "output",
        priority_review_distance_metres=5.0,
        planned_review_distance_metres=10.0,
    )

    assert result["span_count"] == network["conductor_span_count"]
    assert result["observation_count"] == 1
    for key in (
        "observations_csv_path", "work_plan_csv_path", "work_plan_geojson_path",
        "summary_csv_path", "summary_json_path",
    ):
        assert result[key].is_file()

    import pandas as pd
    observations = pd.read_csv(result["observations_csv_path"])
    assert observations.loc[0, "span_id"].startswith("LINE-A-R01-S")
    assert observations.loc[0, "conductor_asset_id"].startswith(observations.loc[0, "span_id"])
    assert observations.loc[0, "distance_to_conductor_segment_3d_metres"] >= 0
    assert observations.loc[0, "distance_method"].startswith("3D point-to-segment")

    work_plan = pd.read_csv(result["work_plan_csv_path"])
    assert len(work_plan) == network["conductor_span_count"]
    assert work_plan["work_order"].tolist() == list(range(1, len(work_plan) + 1))
    assert set(work_plan["priority"]).issubset(
        {"Priority review", "Planned review", "Monitor", "No observations"}
    )

    geojson = gpd.read_file(result["work_plan_geojson_path"])
    assert len(geojson) == network["conductor_span_count"]
    assert "work_item_id" in geojson.columns

    model = json.loads(network["model_path"].read_text(encoding="utf-8"))
    assert model["work_plan"]["items"]
    assert model["vegetation_observations"][0]["span_id"] == observations.loc[0, "span_id"]


@pytest.mark.parametrize(
    "high,planned",
    [(0.0, 10.0), (5.0, 5.0), (10.0, 5.0), (float("nan"), 10.0)],
)
def test_span_work_plan_rejects_invalid_priority_bands(tmp_path, high, planned):
    with pytest.raises(ValueError):
        assess_span_work_plan(
            "missing.json", "missing.geojson", tmp_path,
            priority_review_distance_metres=high,
            planned_review_distance_metres=planned,
        )
